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
            current.Progress("checkingPriorImports", 0, 0);
            deletedAustralianFootprints = await FindDeletedAustralianFootprints(connection, ct);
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
                diagnostics, warnings.ToArray(), catalog.Warnings, sources.Suppliers.Length, sources.Definitions.Length, deletedAustralianFootprints.Count);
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
        var destination = Planner.Destination(detail with { Footprints = detail.Footprints.Where(f => !deletedAustralianFootprints.Contains(f.Id)).ToArray() }, folders);
        if (destination.Folder is null && fallbackId is not null)
            destination = (folders.Single(f => f.Id == fallbackId), "chosenFolder");

        AustralianChoice Resolve(AustralianChoice choice)
        {
            var parameter = AustralianPlanner.ParameterState(detail, choice.Evidence.Item);
            var footprints = choice.Footprints.Select(f =>
            {
                var current = destination;
                var previous = f.File is null ? null : AustralianAssetRecords(connection, f).FirstOrDefault(e =>
                    e.Stage is "created" or "verified" && e.FootprintId is not null && !deletedAustralianFootprints.Contains(e.FootprintId));
                if (current.Folder is null && previous is not null)
                    current = (folders.SingleOrDefault(folder => folder.Id == previous.FolderId), "existingAsset");
                var knownDeleted = detail.Footprints.Any(fp => deletedAustralianFootprints.Contains(fp.Id) &&
                    fp.Comment.Equals(f.InternalName, StringComparison.OrdinalIgnoreCase));
                var resolved = f with { ReplaceDeletedLink = knownDeleted, ExistingFootprints = detail.Footprints.Where(fp => !deletedAustralianFootprints.Contains(fp.Id))
                    .Select(fp => fp.Name).ToArray(), Destination = current.Folder, DestinationSource = current.Source };
                if (f.Status != "ready") return resolved;
                if (previous is { Stage: "verified", FootprintId: { } known } && detail.Footprints.Any(fp => fp.Id == known) &&
                    !knownDeleted)
                    return resolved with { Status = "alreadyLinked" };
                return current.Folder is null ? resolved with { Status = "blocked", Reason = current.Source } : resolved;
            }).ToArray();
            var status = parameter.Action switch
            {
                "set" or "setRevision" => "ready",
                "present" => footprints.Any(f => f.Status == "ready") ? "ready" : "noChange",
                _ => parameter.Action
            };
            return choice with { AusId = parameter.Value, SetAusId = parameter.Action is "set" or "setRevision", NewRevision = parameter.Action == "setRevision", Status = status, Footprints = footprints };
        }
        var choices = row.Choices.Select(Resolve).ToArray();
        var preferred = choices.SingleOrDefault(choice => choice.Evidence.Item == row.SuggestedItem);
        return row with { Choices = choices, Status = preferred?.Status ?? "reviewRequired",
            CurrentAusId = AustralianPlanner.CurrentAusId(detail.Parameters, detail.ItemParameters) };
    }

    private (LibraryFolder? Folder, string Source) ResolveDestination(ComponentDetails detail, PlanRow row, LibraryFolder[] folders, bool australian = false)
    {
        var footprintDetail = australian
            ? detail with { Footprints = detail.Footprints.Where(f => !deletedAustralianFootprints.Contains(f.Id)).ToArray() } : detail;
        var current = Planner.Destination(footprintDetail, folders);
        if (current.Folder is null && row.DestinationSource is "chosenFolder" or "existingAsset")
            return (folders.SingleOrDefault(f => f.Id == row.Destination?.Id), row.DestinationSource!);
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

    private (WorkspaceConnection Connection, AustralianTarget[] Selected) AustralianTargets(AustralianApplyRequest request)
    {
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
        return (connection, selected);
    }

    public async Task<object> VerifyAustralian(AustralianApplyRequest request, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            Idle();
            var (connection, selected) = AustralianTargets(request);
            lock (sync)
            {
                job?.Cancellation.Dispose();
                job = new("australianVerify");
            }
            _ = RunAustralianVerification(job, connection, selected);
            return job.Snapshot();
        }
        finally { gate.Release(); }
    }

    private async Task RunAustralianVerification(ImportJob current, WorkspaceConnection connection, AustralianTarget[] selected)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(current.Cancellation.Token, lifetime.ApplicationStopping);
        var ct = linked.Token;
        try
        {
            current.Progress("verifyingSelection", 0, selected.Length);
            var destinations = await altium.Folders(connection, ct);
            var issues = new List<AustralianVerificationIssue>();
            var checkedFiles = new HashSet<(string Path, string Hash)>();
            var processed = 0;
            var parameters = 0;
            var revisions = 0;
            var associations = 0;
            foreach (var target in selected)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var detail = await altium.Details(connection, target.Row.Component.Id, ct);
                    var action = ValidateAustralianComponent(target.Row, target.Choice, detail);
                    var footprints = target.Choice.Footprints.Where(f => f.Status == "ready").ToArray();
                    foreach (var footprint in footprints)
                    {
                        if (ResolveDestination(detail, footprint, destinations, australian: true).Folder?.Id != footprint.Destination!.Id)
                            throw new AppException("destinationChanged");
                        var file = footprint.File!;
                        if (checkedFiles.Contains((file.Path, file.Sha256))) continue;
                        await CheckAustralianFile(file, ct);
                        checkedFiles.Add((file.Path, file.Sha256));
                    }
                    if (action is "set" or "setRevision") parameters++;
                    if (action == "setRevision") revisions++;
                    associations += footprints.Length;
                }
                catch (AppException ex) when (ex.Code != "apiAuth")
                {
                    issues.Add(new(target.Row.Component.Name, ex.Code));
                }
                current.Progress("verifyingSelection", ++processed, selected.Length);
            }
            ct.ThrowIfCancellationRequested();
            current.Complete(new { Count = selected.Length, Parameters = parameters, Revisions = revisions, Associations = associations, Issues = issues });
        }
        catch (OperationCanceledException) { current.Fail("cancelled"); }
        catch (AppException ex) { current.Fail(ex.Code, ex.Detail); }
        catch (Exception) { current.Fail("verificationFailed"); }
    }

    private sealed record AustralianVerificationIssue(string Component, string Error);

    private static string ValidateAustralianComponent(AustralianRow row, AustralianChoice choice, ComponentDetails detail)
    {
        if (!SameAustralianComponent(row, detail)) throw new AppException("componentChanged");
        var action = AustralianPlanner.ParameterState(detail, choice.Evidence.Item).Action;
        if (action == "present") return action;
        if (action is not ("set" or "setRevision")) throw new AppException(action);
        if (!choice.SetAusId || choice.NewRevision != (action == "setRevision")) throw new AppException("componentChanged");
        return action;
    }

    public async Task<object> ApplyAustralian(AustralianApplyRequest request, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            Idle();
            var (connection, selected) = AustralianTargets(request);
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
            var action = ValidateAustralianComponent(row, choice, before);
            if (action is "set" or "setRevision")
            {
                before = await WriteAustralianId(connection, before, item, choice.NewRevision, ct);
                parameter = choice.NewRevision ? "revisionUpdated" : "updated";
            }
            else parameter = "present";

            // The revision-level mutation can return a different component node ID.
            var target = before;
            var expected = row with { Component = row.Component with { Id = target.Id, Revision = target.Revision } };
            foreach (var footprint in choice.Footprints.Where(f => f.Status == "ready"))
            {
                string? footprintId = null;
                try
                {
                    var planned = footprint with { ComponentId = target.Id, Revision = target.Revision };
                    outcomes.Add(await ApplyAustralianFootprint(connection, planned,
                        detail => SameAustralianComponent(expected, detail) && AustralianPlanner.ParameterState(detail, item).Action == "present",
                        importedId => footprintId = importedId, ct));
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

    private async Task<ComponentDetails> WriteAustralianId(WorkspaceConnection connection, ComponentDetails before,
        string item, bool revision, CancellationToken ct)
    {
        if (revision && before.ItemInternalId.Length == 0) throw new AppException("apiFormat");
        var identity = before.ItemInternalId.Length > 0 ? before.ItemInternalId : before.Id;
        string Key(string value) => "aus:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(connection.Info.Endpoint + "\0" + value)));
        var key = Key(identity);
        if (state.Journal.GetValueOrDefault(key)?.Stage == "settingAusId" ||
            state.Journal.GetValueOrDefault(Key(before.Id))?.Stage == "settingAusId")
            throw new AppException("parameterOutcomeUnknown");
        Record(key, "settingAusId", null, item, "", before.Id);
        string? targetId = before.Id;
        try { targetId = await altium.SetAustralianId(connection, before, item, revision, ct); }
        catch (AppException ex) when (ex.Code == "apiMutationRejected")
        {
            Record(key, "rejected", null, item, "", before.Id);
            throw;
        }
        catch (AppException)
        {
            // An item write preserves its ID. A lost revision response cannot identify the new node safely.
            if (revision) targetId = null;
        }
        if (revision && (targetId is null || targetId == before.Id)) throw new AppException("parameterOutcomeUnknown");

        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
            ComponentDetails after;
            try { after = await altium.Details(connection, targetId!, ct); }
            catch (AppException) { continue; }
            if (AustralianPlanner.ParameterState(after, item).Action != "present") continue;
            if (before.ItemInternalId != after.ItemInternalId || before.Description != after.Description ||
                (!revision && before.Revision != after.Revision) ||
                !SameOtherParameters(before.Parameters, after.Parameters) || !SameOtherParameters(before.ItemParameters, after.ItemParameters) ||
                !before.Footprints.Where(f => !deletedAustralianFootprints.Contains(f.Id)).Select(f => f.Id)
                    .SequenceEqual(after.Footprints.Where(f => !deletedAustralianFootprints.Contains(f.Id)).Select(f => f.Id), StringComparer.Ordinal))
                throw new AppException("parameterOutcomeUnknown");
            Record(key, "complete", null, item, "", targetId);
            return after;
        }
        throw new AppException("parameterOutcomeUnknown");
    }

    private static bool SameOtherParameters(Parameter[] before, Parameter[] after)
    {
        static IEnumerable<Parameter> Other(Parameter[] parameters) => parameters.Where(p => !AustralianPlanner.IsAusId(p))
            .OrderBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Value, StringComparer.Ordinal)
            .ThenBy(p => p.Type, StringComparer.Ordinal).ThenBy(p => p.RealValue, StringComparer.Ordinal);
        return Other(before).SequenceEqual(Other(after));
    }
}
