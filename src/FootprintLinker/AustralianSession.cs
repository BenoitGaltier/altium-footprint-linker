using System.Security.Cryptography;
using System.Text;

namespace FootprintLinker;

public sealed partial class ImportSession
{
    private sealed record AustralianTarget(AustralianRow Row, AustralianChoice Choice);
    private AustralianPlan? australianPlan;

    public object AustralianOptions()
    {
        lock (sync) return new { Directory = AustralianWorkbooks.DefaultDirectory, Folders = folders };
    }

    public async Task<object> ScanAustralian(AustralianScanRequest request, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            Idle();
            var connection = state.Connection;
            if (!connected || connection is null) throw new AppException("connectFirst");
            if (string.IsNullOrWhiteSpace(request.Directory)) throw new AppException("directoryMissing");
            var directory = Path.GetFullPath(request.Directory.Trim());
            if (!Directory.Exists(directory)) throw new AppException("directoryMissing");
            var resources = Path.Combine(directory, AustralianWorkbooks.ResourcesFolder);
            if (!Directory.Exists(resources)) throw new AppException("australianResourcesMissing");
            if (request.FallbackFolderId is not null && folders.All(f => f.Id != request.FallbackFolderId))
                throw new AppException("destinationChanged");
            lock (sync)
            {
                job?.Cancellation.Dispose();
                job = new("australianScan");
                australianPlan = null;
                plan = null;
                previewPlan = null;
            }
            _ = RunAustralianScan(job, connection, directory, resources, request.FallbackFolderId);
            return job.Snapshot();
        }
        finally { gate.Release(); }
    }

    private async Task RunAustralianScan(ImportJob current, WorkspaceConnection connection, string directory, string resources, string? fallbackId)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(current.Cancellation.Token, lifetime.ApplicationStopping);
        var ct = linked.Token;
        try
        {
            current.Progress("indexing", 0, 0);
            var (sources, catalog) = await Task.Run(() =>
                (AustralianWorkbooks.Read(directory), PcbLibrary.Catalog(resources, ct)), ct);
            InventoryDiagnostics? diagnostics = null;
            void Progress(ScanProgress p) => current.Progress(p.Phase, p.Loaded, p.Total);
            IReadOnlyList<Component> components;
            try
            {
                components = await altium.Load(connection, Progress, ct, d => diagnostics = d, includeAustralianDetails: true);
            }
            catch (AppException ex) when (ex.Code == "apiGraphql")
            {
                components = await altium.Load(connection, Progress, ct, d => diagnostics = d);
            }
            current.Progress("scoring", 0, components.Count);
            var rows = AustralianPlanner.Match(sources, components, catalog, ct);
            var matched = Enumerable.Range(0, rows.Length).Where(i => rows[i].Choices.Length > 0).ToArray();
            var completed = 0;
            current.Progress("matching", 0, matched.Length);
            await Parallel.ForEachAsync(matched, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (i, token) =>
            {
                var row = rows[i];
                var component = components[i];
                try
                {
                    var detail = component.Footprints is null ? await altium.Details(connection, component.Id, token) :
                        new ComponentDetails(component.Id, component.Name, component.Revision, component.Parameters.ToArray(),
                            component.ItemParameters.ToArray(), component.Footprints.ToArray(), component.Folder, component.Description, component.PartChoices);
                    rows[i] = DescribeAustralian(row, detail, connection, fallbackId);
                }
                catch (AppException ex) when (ex.Code != "apiAuth")
                {
                    rows[i] = row with { Status = "detailsUnavailable", Component = row.Component with { DetailError = ex.Code },
                        SuggestedItem = null };
                }
                current.Progress("matching", Interlocked.Increment(ref completed), matched.Length);
            });
            if (diagnostics is null) throw new AppException("apiFormat");
            var warnings = diagnostics.Warnings.ToList();
            if (components.Any(c => c.DetailError is not null)) warnings.Add("unreadParameters");
            var result = new AustralianPlan(Guid.NewGuid().ToString("N"), connection.Info.Endpoint, directory, rows,
                diagnostics, warnings.ToArray(), catalog.Warnings, sources.Suppliers.Length, sources.Definitions.Length);
            lock (sync) australianPlan = result;
            current.Complete(result);
        }
        catch (OperationCanceledException) { current.Fail("cancelled"); }
        catch (AppException ex) { current.Fail(ex.Code, ex.Detail); }
        catch (Exception) { current.Fail("analysisFailed"); }
    }

    private static bool SameAustralianComponent(AustralianRow row, ComponentDetails detail) =>
        row.Component.Revision == detail.Revision &&
        AustralianPlanner.Descriptions.Equals(AustralianPlanner.DescriptionKey(row.Component.Description),
            AustralianPlanner.DescriptionKey(detail.Description)) &&
        row.Values.SequenceEqual(AustralianMatching.Values(detail.Parameters, detail.ItemParameters), StringComparer.OrdinalIgnoreCase) &&
        row.ParameterDescriptions.SequenceEqual(AustralianMatching.Descriptions(detail.Parameters, detail.ItemParameters), StringComparer.OrdinalIgnoreCase) &&
        row.References.SequenceEqual(AustralianMatching.References(detail.PartChoices ?? []), StringComparer.Ordinal);

    private AustralianRow DescribeAustralian(AustralianRow row, ComponentDetails detail, WorkspaceConnection connection, string? fallbackId)
    {
        if (!SameAustralianComponent(row, detail)) return row with { Status = "componentChanged", SuggestedItem = null };
        var destination = Planner.Destination(detail, folders);
        if (destination.Folder is null && fallbackId is not null)
            destination = (folders.Single(f => f.Id == fallbackId), "chosenFolder");

        AustralianChoice Resolve(AustralianChoice choice)
        {
            var parameter = AustralianPlanner.ParameterState(detail, choice.Evidence.Item);
            var footprints = choice.Footprints.Select(f =>
            {
                var resolved = f with { ExistingFootprints = detail.Footprints.Select(fp => fp.Name).ToArray(),
                    Destination = destination.Folder, DestinationSource = destination.Source };
                if (f.Status != "ready") return resolved;
                var key = destination.Folder is null ? null : AssetKey(connection, destination.Folder.Id, f);
                var importedId = key is null ? null : state.Journal.GetValueOrDefault(key)?.FootprintId;
                if (detail.Footprints.Any(fp => fp.Id == importedId || fp.Name.Equals(f.InternalName, StringComparison.OrdinalIgnoreCase)))
                    return resolved with { Status = "alreadyLinked" };
                return destination.Folder is null ? resolved with { Status = "blocked", Reason = destination.Source } : resolved;
            }).ToArray();
            var status = parameter.Action switch
            {
                "set" => "ready",
                "present" => footprints.Any(f => f.Status == "ready") ? "ready" : "noChange",
                _ => parameter.Action
            };
            return choice with { AusId = parameter.Value, SetAusId = parameter.Action == "set", Status = status, Footprints = footprints };
        }
        var choices = row.Choices.Select(Resolve).ToArray();
        var preferred = choices.SingleOrDefault(choice => choice.Evidence.Item == row.SuggestedItem);
        return row with { Choices = choices, Status = preferred?.Status ?? "reviewRequired" };
    }

    private static (LibraryFolder? Folder, string Source) ResolveDestination(ComponentDetails detail, PlanRow row, LibraryFolder[] folders)
    {
        var current = Planner.Destination(detail, folders);
        if (current.Folder is null && row.DestinationSource == "chosenFolder")
            return (folders.SingleOrDefault(f => f.Id == row.Destination?.Id), "chosenFolder");
        return current;
    }

    public PlanRow AustralianPreview(PreviewRequest request)
    {
        lock (sync)
        {
            if (australianPlan?.Id != request.PlanId || australianPlan.Endpoint != state.Connection?.Info.Endpoint)
                throw new AppException("planExpired", status: 409);
            return australianPlan.Rows.SelectMany(r => r.Choices).SelectMany(c => c.Footprints).SingleOrDefault(f => f.Id == request.RowId && f.File is not null)
                ?? throw new AppException("previewUnavailable", status: 404);
        }
    }

    public async Task<object> ApplyAustralian(AustralianApplyRequest request, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            Idle();
            if (store is null) throw new AppException("persistenceRequired");
            var connection = state.Connection;
            if (!connected || connection is null) throw new AppException("connectFirst");
            var source = australianPlan;
            if (source is null || source.Id != request.PlanId || source.Endpoint != connection.Info.Endpoint)
                throw new AppException("planExpired", status: 409);
            if (source.Warnings.Length > 0) throw new AppException("partialPlan", status: 409);
            if (request.Selections is null || request.Selections.Length == 0 ||
                request.Selections.Select(s => s.ComponentId).Distinct(StringComparer.Ordinal).Count() != request.Selections.Length)
                throw new AppException("invalidSelection");
            if (request.Selections.Select(s => s.Item).Distinct(StringComparer.Ordinal).Count() != request.Selections.Length)
                throw new AppException("duplicateAustralianSelection");
            var byComponent = source.Rows.ToDictionary(r => r.Component.Id, StringComparer.Ordinal);
            var selected = request.Selections.Select(selection =>
            {
                var row = byComponent.GetValueOrDefault(selection.ComponentId) ?? throw new AppException("invalidSelection");
                if (row.Status is "detailsUnavailable" or "componentChanged") throw new AppException("invalidSelection");
                var choice = row.Choices.SingleOrDefault(c => c.Evidence.Item == selection.Item && c.Status == "ready")
                    ?? throw new AppException("invalidSelection");
                return new AustralianTarget(row, choice);
            }).ToArray();
            folders = await altium.Folders(connection, ct);
            Persist();
            lock (sync)
            {
                job?.Cancellation.Dispose();
                job = new("australianApply");
                australianPlan = null;
            }
            _ = RunAustralianApply(job, connection, selected);
            return job.Snapshot();
        }
        finally { gate.Release(); }
    }

    private async Task RunAustralianApply(ImportJob current, WorkspaceConnection connection, AustralianTarget[] selected)
    {
        var results = new List<AustralianResult>();
        foreach (var row in selected)
        {
            if (current.Cancellation.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested) break;
            current.Progress("importing", results.Count, selected.Length);
            results.Add(await UpdateAustralianComponent(connection, row.Row, row.Choice, lifetime.ApplicationStopping));
        }
        current.Progress("finished", results.Count, selected.Length);
        current.Complete(new { Results = results, Requested = selected.Length, Cancelled = results.Count < selected.Length });
    }

    private async Task<AustralianResult> UpdateAustralianComponent(WorkspaceConnection connection, AustralianRow row, AustralianChoice choice, CancellationToken ct)
    {
        var id = row.Component.Id;
        var item = choice.Evidence.Item;
        var parameter = "pending";
        var outcomes = new List<ApplyResult>();
        try
        {
            var before = await altium.Details(connection, id, ct);
            if (!SameAustralianComponent(row, before)) throw new AppException("componentChanged");
            var status = AustralianPlanner.ParameterState(before, item);
            if (status.Action is not ("set" or "present")) throw new AppException(status.Action);
            if (status.Action == "set")
            {
                if (!choice.SetAusId) throw new AppException("componentChanged");
                await WriteAustralianId(connection, id, item, ct);
                parameter = "updated";
            }
            else parameter = "present";

            foreach (var footprint in choice.Footprints.Where(f => f.Status == "ready"))
            {
                string? footprintId = null;
                try
                {
                    outcomes.Add(await ApplyFootprint(connection, footprint,
                        detail => SameAustralianComponent(row, detail) && AustralianPlanner.ParameterState(detail, item).Action == "present",
                        importedId => footprintId = importedId));
                }
                catch (AppException ex)
                {
                    outcomes.Add(new(footprint.Id, "failed", footprintId, ex.Code));
                    if (ex.Code == "componentChanged") break;
                }
            }
            return new(id, outcomes.Any(o => o.Error is not null) ? "partial" : "completed", item, parameter, null, outcomes.ToArray());
        }
        catch (AppException ex) { return new(id, ex.Code == "parameterOutcomeUnknown" ? "unknown" : "failed", item, parameter, ex.Code, outcomes.ToArray()); }
        catch (OperationCanceledException) { return new(id, "unknown", item, parameter, "operationInterrupted", outcomes.ToArray()); }
        catch (Exception) { return new(id, "failed", item, parameter, "importFailed", outcomes.ToArray()); }
    }

    private async Task WriteAustralianId(WorkspaceConnection connection, string componentId, string item, CancellationToken ct)
    {
        var key = "aus:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(connection.Info.Endpoint + "\0" + componentId)));
        if (state.Journal.GetValueOrDefault(key)?.Stage == "settingAusId") throw new AppException("parameterOutcomeUnknown");
        Record(key, "settingAusId", null, item, "", componentId);
        try { await altium.SetAustralianId(connection, componentId, item, ct); }
        catch (AppException ex) when (ex.Code == "apiMutationRejected")
        {
            Record(key, "rejected", null, item, "", componentId);
            throw;
        }
        catch (AppException) { /* Verify the remote value before deciding the outcome. */ }

        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
            try
            {
                var after = await altium.Details(connection, componentId, ct);
                if (AustralianPlanner.ParameterState(after, item).Action != "present") continue;
                Record(key, "complete", null, item, "", componentId);
                return;
            }
            catch (AppException) { /* An unreadable response is an unverified outcome. */ }
        }
        throw new AppException("parameterOutcomeUnknown");
    }
}
