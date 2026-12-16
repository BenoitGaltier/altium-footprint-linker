using System.Security.Cryptography;
using System.Text;
using OriginalCircuit.Altium;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Rendering.Raster;
using OriginalCircuit.Eda.Rendering;

namespace FootprintLinker;

public sealed partial class ImportSession
{
    private HashSet<string> deletedAustralianFootprints = new(StringComparer.Ordinal);

    private static string AustralianAssetKey(WorkspaceConnection connection, PlanRow row) => "au-footprint:" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(connection.Info.Endpoint + "\0" + row.File!.Sha256 + "\0" +
            row.InternalName!.ToUpperInvariant())));

    private IEnumerable<JournalEntry> AustralianAssetRecords(WorkspaceConnection connection, PlanRow row)
    {
        if (state.Journal.TryGetValue(AustralianAssetKey(connection, row), out var pooled)) yield return pooled;
        // The pre-1.5 application keyed imports by folder. Those records still identify the exact source.
        foreach (var folder in folders)
            if (state.Journal.TryGetValue(AssetKey(connection, folder.Id, row), out var previous)) yield return previous;
    }

    private async Task<HashSet<string>> FindDeletedAustralianFootprints(WorkspaceConnection connection, CancellationToken ct)
    {
        var entries = state.Journal.Values.Where(e => e.Endpoint == connection.Info.Endpoint && e.FootprintId is not null &&
            (e.Key.Length == 64 || e.Key.StartsWith("au-footprint:", StringComparison.Ordinal) && e.Key.Length == 77))
            .Select(e => e.FootprintId!).Distinct(StringComparer.Ordinal).ToArray();
        var deleted = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(entries, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (id, token) =>
        {
            var model = await altium.GetVaultFootprint(connection, id, token);
            if (model is null || await altium.IsDeletedFootprintRevision(connection, model.RevisionId, token)) deleted.TryAdd(id, 0);
        });
        return deleted.Keys.ToHashSet(StringComparer.Ordinal);
    }

    private static async Task<(byte[] Small, byte[] Full)> AustralianFootprintImages(byte[] bytes, string name, CancellationToken ct)
    {
        using var source = new MemoryStream(bytes, writable: false);
        var library = await AltiumLibrary.OpenPcbLibAsync(source, ct);
        if (library[name] is not PcbComponent footprint || !footprint.Children.Any()) throw new AppException("previewEmpty");
        var renderer = new RasterRenderer();
        async Task<byte[]> Render(int size)
        {
            using var output = new MemoryStream();
            await renderer.RenderAsync(footprint, output, new RenderOptions { Width = size, Height = size }, ct);
            return output.ToArray();
        }
        return (await Render(96), await Render(512));
    }

    private async Task<ReleaseFile[]> UploadAustralianRelease(WorkspaceConnection connection, string name, byte[] bytes, CancellationToken ct)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safeName = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        if (safeName.Length == 0) throw new AppException("footprintMissing");
        var filename = safeName[..Math.Min(safeName.Length, 125)] + ".PcbLib";
        var previews = await AustralianFootprintImages(bytes, name, ct);
        return
        [
            new(await altium.Upload(connection, bytes, filename, ct), "Released/" + filename),
            new(await altium.Upload(connection, previews.Small, "2D-S.png", ct, "image/png"), "Preview/2D-S.png"),
            new(await altium.Upload(connection, previews.Full, "2D-F.png", ct, "image/png"), "Preview/2D-F.png")
        ];
    }

    private async Task<VaultFootprint> VerifyNewAustralianModel(WorkspaceConnection connection, string id, byte[] bytes, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
            var model = await altium.GetVaultFootprint(connection, id, ct);
            if (model is null || await altium.IsDeletedFootprintRevision(connection, model.RevisionId, ct)) continue;
            if (await altium.MatchesReleasedModel(connection, model, bytes, ct)) return model;
        }
        throw new AppException("footprintReleaseUnverified");
    }

    private async Task<(VaultFootprint Model, bool Reused)> GetOrCreateAustralianModel(WorkspaceConnection connection,
        PlanRow row, LibraryFolder folder, byte[] bytes, Action<string?> reportFootprint, CancellationToken ct)
    {
        var key = AustralianAssetKey(connection, row);
        var prior = state.Journal.GetValueOrDefault(key);
        if (prior?.FootprintId is { } savedId)
        {
            var model = await altium.GetVaultFootprint(connection, savedId, ct);
            if (model is null || await altium.IsDeletedFootprintRevision(connection, model.RevisionId, ct))
            {
                deletedAustralianFootprints.Add(savedId);
                Record(key, "deleted", savedId, row.InternalName!, prior.FolderId);
            }
            else
            {
                reportFootprint(savedId);
                var verified = await VerifyNewAustralianModel(connection, savedId, bytes, ct);
                Record(key, "verified", savedId, row.InternalName!, verified.FolderId);
                return (verified, true);
            }
        }

        // Altium may omit image URLs for a valid release. Verify the downloadable PCB library.
        foreach (var candidate in await altium.FindVaultFootprintsByComment(connection, row.InternalName!, ct))
        {
            if (candidate.Id.Length == 0 || !candidate.Comment.Equals(row.InternalName, StringComparison.OrdinalIgnoreCase) ||
                deletedAustralianFootprints.Contains(candidate.Id))
                continue;
            if (await altium.IsDeletedFootprintRevision(connection, candidate.RevisionId, ct)) continue;
            if (!await altium.MatchesReleasedModel(connection, candidate, bytes, ct))
                continue;
            Record(key, "verified", candidate.Id, row.InternalName!, candidate.FolderId);
            return (candidate, true);
        }
        if (prior?.Stage == "creating") throw new AppException("creationOutcomeUnknown");
        var scheme = await altium.AustralianFootprintScheme(connection, ct);
        var files = await UploadAustralianRelease(connection, row.InternalName!, bytes, ct);
        Record(key, "creating", null, row.InternalName!, folder.Id);
        string footprintId;
        try { footprintId = await altium.CreateAustralianFootprint(connection, folder.Id, row.InternalName!, row.File!.Sha256, scheme, files, ct); }
        catch (AppException ex) when (ex.Code == "apiMutationRejected")
        {
            Record(key, "rejected", null, row.InternalName!, folder.Id);
            throw;
        }
        catch (Exception ex) when (ex is AppException or HttpRequestException or OperationCanceledException)
        { throw new AppException("creationOutcomeUnknown"); }
        reportFootprint(footprintId);
        Record(key, "created", footprintId, row.InternalName!, folder.Id);
        var published = await VerifyNewAustralianModel(connection, footprintId, bytes, ct);
        if (published.FolderId != folder.Id || published.Description != AltiumClient.AustralianFootprintDescription)
            throw new AppException("verificationFailed");
        Record(key, "verified", footprintId, row.InternalName!, folder.Id);
        return (published, false);
    }

    private async Task<ApplyResult> ApplyAustralianFootprint(WorkspaceConnection connection, PlanRow row,
        Func<ComponentDetails, bool> approved, Action<string?> reportFootprint, CancellationToken ct)
    {
        var before = await altium.Details(connection, row.ComponentId!, ct);
        if (!approved(before)) throw new AppException("componentChanged");
        var destination = ResolveDestination(before, row, folders, australian: true);
        if (destination.Folder is null || destination.Folder.Id != row.Destination!.Id) throw new AppException("destinationChanged");
        var file = row.File!;
        await CheckAustralianFile(file, ct);
        var bytes = PcbLibrary.Extract(file.Path, row.InternalName!);
        await CheckAustralianFile(file, ct);

        var obsolete = AustralianAssetRecords(connection, row).Select(e => e.FootprintId).OfType<string>()
            .Concat(before.Footprints.Where(f => f.Comment.Equals(row.InternalName, StringComparison.OrdinalIgnoreCase)).Select(f => f.Id))
            .Where(deletedAustralianFootprints.Contains).ToHashSet(StringComparer.Ordinal);
        var (model, reused) = await GetOrCreateAustralianModel(connection, row, destination.Folder, bytes, reportFootprint, ct);
        reportFootprint(model.Id);

        before = await altium.Details(connection, row.ComponentId!, ct);
        if (!approved(before)) throw new AppException("componentChanged");
        if (ResolveDestination(before, row, folders, australian: true).Folder?.Id != destination.Folder.Id) throw new AppException("destinationChanged");
        var linkKey = AustralianAssetKey(connection, row) + ":" + row.ComponentId;
        var alreadyLinked = before.Footprints.Any(f => f.Id == model.Id);
        if (!alreadyLinked)
        {
            var link = state.Journal.GetValueOrDefault(linkKey);
            if (link?.Stage == "adding" && link.FootprintId == model.Id) throw new AppException("linkOutcomeUnknown");
            Record(linkKey, "adding", model.Id, row.InternalName!, model.FolderId);
            try { await altium.Add(connection, before.Id, model.Id, ct); }
            catch (AppException ex) when (ex.Code == "apiMutationRejected")
            {
                Record(linkKey, "rejected", model.Id, row.InternalName!, model.FolderId);
                throw;
            }
            catch (AppException) { /* Reconcile the association before reporting or repeating it. */ }
        }

        var after = before;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
            after = await altium.Details(connection, before.Id, ct);
            if (approved(after) && after.Footprints.Any(f => f.Id == model.Id)) break;
        }
        if (!approved(after) || !after.Footprints.Any(f => f.Id == model.Id) ||
            !SameFootprintOrder(before.Footprints, after.Footprints, model.Id, obsolete))
            throw new AppException("verificationFailed");
        Record(linkKey, "complete", model.Id, row.InternalName!, model.FolderId);

        foreach (var old in after.Footprints.Where(f => obsolete.Contains(f.Id)))
        {
            try { await altium.RemoveDeletedFootprint(connection, after.Id, old.Id, ct); }
            catch (AppException) { /* A deleted association can be rejected or removed concurrently. Re-read below. */ }
        }
        if (after.Footprints.Any(f => obsolete.Contains(f.Id)))
        {
            after = await altium.Details(connection, before.Id, ct);
            if (after.Footprints.Any(f => obsolete.Contains(f.Id))) throw new AppException("obsoleteFootprintLinkRemains");
            if (!approved(after) || !after.Footprints.Any(f => f.Id == model.Id) ||
                !SameFootprintOrder(before.Footprints, after.Footprints, model.Id, obsolete))
                throw new AppException("verificationFailed");
        }
        return new(row.Id, alreadyLinked ? "alreadyLinked" : reused ? "reused" : "imported", model.Id, null);
    }

    private static bool SameFootprintOrder(FootprintRef[] before, FootprintRef[] after, string linked, HashSet<string> obsolete)
    {
        IEnumerable<string> Existing(FootprintRef[] values) =>
            values.Where(f => f.Id != linked && !obsolete.Contains(f.Id)).Select(f => f.Id);
        return Existing(before).SequenceEqual(Existing(after), StringComparer.Ordinal) &&
            (before.Any(f => f.Id == linked) || after.LastOrDefault(f => !obsolete.Contains(f.Id))?.Id == linked);
    }

    private static async Task CheckAustralianFile(LibraryFile file, CancellationToken ct)
    {
        try
        {
            await using var input = File.OpenRead(file.Path);
            if (Convert.ToHexString(await SHA256.HashDataAsync(input, ct)) != file.Sha256)
                throw new AppException("fileChanged");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AppException("fileChanged");
        }
    }
}
