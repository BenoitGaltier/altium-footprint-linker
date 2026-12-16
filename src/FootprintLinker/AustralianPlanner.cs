namespace FootprintLinker;

public sealed record AustralianScanRequest(string Directory, string? FallbackFolderId = null);
public sealed record AustralianSelection(string ComponentId, string Item);
public sealed record AustralianApplyRequest(string PlanId, AustralianSelection[] Selections);
public sealed record AustralianChoice(AustralianEvidence Evidence, PlanRow[] Footprints, string? DefinitionIssue,
    string Status = "pending", string? AusId = null, bool SetAusId = false);
public sealed record AustralianRow(Component Component, string[] Values, string[] ParameterDescriptions, string[] References,
    AustralianChoice[] Choices, int CandidateCount, string? SuggestedItem, string Status);
public sealed record AustralianPlan(string Id, string Endpoint, string Directory, AustralianRow[] Rows,
    InventoryDiagnostics Diagnostics, string[] Warnings, string[] LibraryWarnings, int SupplierRows, int DefinitionRows);
public sealed record AustralianResult(string ComponentId, string Status, string? Item, string Parameter, string? Error, ApplyResult[] Footprints);

public static class AustralianPlanner
{
    public const string Field = "AUS_ID";
    public static string DescriptionKey(string description) => string.Join(" ", description.Normalize()
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    public static StringComparer Descriptions => StringComparer.OrdinalIgnoreCase;
    private static string NumericKey(string item) => item.All(char.IsAsciiDigit) ? item.TrimStart('0').PadLeft(1, '0') : item;

    public static AustralianRow[] Match(AustralianSources sources, IReadOnlyList<Component> components, LibraryCatalog catalog,
        CancellationToken ct = default)
    {
        var proposals = AustralianMatching.Find(sources.Suppliers, components, ct);
        var sharedTopItems = proposals.Where(options => options.Length > 0).ToLookup(options => options[0].Item, StringComparer.Ordinal);
        var definitions = sources.Definitions.ToLookup(r => r.Item, StringComparer.Ordinal);
        var numericDefinitions = sources.Definitions.ToLookup(r => NumericKey(r.Item), StringComparer.Ordinal);
        var files = catalog.Files.SelectMany(f => f.Names.Select(n => (File: f, Name: n))).ToLookup(f => f.Name, StringComparer.OrdinalIgnoreCase);
        return components.Select((component, i) =>
        {
            var options = proposals[i];
            var choices = options.Take(6).Select(proposal => Resolve(proposal, component)).ToArray();
            string? preferred = null;
            if (options.Length > 0 && options[0].Strong &&
                (options.Length == 1 || options[0].Score - options[1].Score >= 8) &&
                !sharedTopItems[options[0].Item].Skip(1).Any())
                preferred = options[0].Item;
            var trimmed = component with { Parameters = [], ItemParameters = [], PartChoices = [], Footprints = null };
            return new AustralianRow(trimmed, AustralianMatching.Values(component.Parameters, component.ItemParameters),
                AustralianMatching.Descriptions(component.Parameters, component.ItemParameters), AustralianMatching.References(component.PartChoices),
                choices, options.Length, preferred, options.Length == 0 ? (component.DetailError is null ? "unmatched" : "detailsUnavailable") : "pending");
        }).ToArray();

        AustralianChoice Resolve(AustralianEvidence proposal, Component component)
        {
            var item = proposal.Item;
            var found = definitions[item].ToArray();
            if (found.Length == 0)
            {
                found = numericDefinitions[NumericKey(item)].ToArray();
                if (found.Select(d => d.Item).Distinct(StringComparer.Ordinal).Skip(1).Any())
                    return new(proposal, [], "ambiguousDefinition");
            }
            var names = found.SelectMany(d => d.Footprints).Select(Planner.FootprintName).Distinct(StringComparer.OrdinalIgnoreCase);
            var footprints = names.Select(name =>
            {
                var matches = files[name].ToArray();
                var distinct = matches.DistinctBy(m => m.File.Sha256).ToArray();
                var issue = distinct.Length switch { 0 => "fileNotFound", 1 => null, _ => "ambiguousFile" };
                return new PlanRow(Guid.NewGuid().ToString("N"), new(0, item, proposal.SourceDescription, "", "", "", name), component.Id,
                    component.Name, component.Revision, issue is null ? "ready" : "blocked", issue,
                    issue is null ? distinct[0].File : null, issue is null ? distinct[0].Name : null, [], matches.Length);
            }).ToArray();
            return new(proposal, footprints, found.Length == 0 ? "definitionMissing" : footprints.Length == 0 ? "noFootprints" : null);
        }
    }


    public static (string? Value, string Action) ParameterState(ComponentDetails details, string item)
    {
        static string[] Values(IEnumerable<Parameter> parameters) => parameters.Where(p => p.Name.Trim().Equals(Field, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Value.Trim()).ToArray();
        var revision = Values(details.Parameters);
        var existing = Values(details.ItemParameters);
        var values = revision.Concat(existing).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (values.Any(v => v != item) || existing.Length > 1 || revision.Length > 1)
            return (string.Join(" / ", values), "parameterConflict");
        if (values.Length > 0) return (item, "present");
        if (revision.Length > 0) return ("", "revisionParameterEmpty");
        return (existing.FirstOrDefault(), "set");
    }
}
