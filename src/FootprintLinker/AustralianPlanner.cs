namespace FootprintLinker;

public sealed record AustralianScanRequest(string Directory, string? FallbackFolderId = null);
public sealed record AustralianApplyRequest(string PlanId, string[] ComponentIds);
public sealed record AustralianRow(Component Component, string[] Items, string? Item, string Status, string? AusId,
    bool SetAusId, PlanRow[] Footprints, string? DefinitionIssue = null)
{
    public bool Selectable => Status == "ready";
}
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

    public static AustralianRow[] Match(AustralianSources sources, IReadOnlyList<Component> components, LibraryCatalog catalog)
    {
        var supplier = sources.Suppliers.ToLookup(r => DescriptionKey(r.Description), Descriptions);
        var globalDescriptions = components.ToLookup(c => DescriptionKey(c.Description), Descriptions);
        var definitions = sources.Definitions.ToLookup(r => r.Item, StringComparer.Ordinal);
        var numericDefinitions = sources.Definitions.ToLookup(r => NumericKey(r.Item), StringComparer.Ordinal);
        var files = catalog.Files.SelectMany(f => f.Names.Select(n => (File: f, Name: n))).ToLookup(f => f.Name, StringComparer.OrdinalIgnoreCase);
        return components.Select(component =>
        {
            var key = DescriptionKey(component.Description);
            var items = supplier[key].Select(s => s.Item).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (items.Length == 0) return new AustralianRow(component, items, null, "unmatched", null, false, []);
            if (items.Length != 1 || globalDescriptions[key].Count() != 1)
                return new AustralianRow(component, items, null, "ambiguousDescription", null, false, []);
            var item = items[0];
            var found = definitions[item].ToArray();
            if (found.Length == 0)
            {
                found = numericDefinitions[NumericKey(item)].ToArray();
                if (found.Select(d => d.Item).Distinct(StringComparer.Ordinal).Skip(1).Any())
                    return new AustralianRow(component, items, item, "pending", null, false, [], "ambiguousDefinition");
            }
            var names = found.SelectMany(d => d.Footprints).Select(Planner.FootprintName).Distinct(StringComparer.OrdinalIgnoreCase);
            var footprints = names.Select(name =>
            {
                var matches = files[name].ToArray();
                // Identical copies in different subfolders represent the same source footprint.
                var distinct = matches.DistinctBy(m => m.File.Sha256).ToArray();
                var issue = distinct.Length switch { 0 => "fileNotFound", 1 => null, _ => "ambiguousFile" };
                var file = issue is null ? distinct[0].File : null;
                return new PlanRow(Guid.NewGuid().ToString("N"), new(0, item, component.Description, "", "", "", name), component.Id,
                    component.Name, component.Revision, issue is null ? "ready" : "blocked", issue, file,
                    issue is null ? distinct[0].Name : null, [], matches.Length);
            }).ToArray();
            return new AustralianRow(component, items, item, "pending", null, false, footprints,
                found.Length == 0 ? "definitionMissing" : footprints.Length == 0 ? "noFootprints" : null);
        }).ToArray();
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
