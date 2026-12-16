namespace FootprintLinker;

public sealed record AustralianEvidence(string Item, string SourceDescription, string GlobalField, string GlobalText,
    int Score, string[] Reasons, bool Strong);

internal static class AustralianMatching
{
    private static readonly string[] MainValues = ["ohm", "F", "H"];
    private static readonly string[] Ratings = ["V", "W", "A", "%", "package", "dielectric", "mounting", "technology", "pins", "pitch", "voltageType", "polarity", "orientation", "gender"];
    private sealed record Source(AustralianSupplier Row, ElectronicDescription Text);
    private sealed record Field(string Name, string Value, ElectronicDescription Text);

    public static string[] Values(IEnumerable<Parameter> revision, IEnumerable<Parameter> item) => FieldValues(revision, item, "Value");
    public static string[] Descriptions(IEnumerable<Parameter> revision, IEnumerable<Parameter> item) => FieldValues(revision, item, "Description");
    public static string[] References(IEnumerable<PartChoice> partChoices) => partChoices.Select(part => part.Mpn)
        .Select(ElectronicDescription.ReferenceKey).Where(ElectronicDescription.IsReference).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static string[] FieldValues(IEnumerable<Parameter> revision, IEnumerable<Parameter> item, string name) =>
        revision.Concat(item).Where(p => p.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
        .Select(p => p.Value.Trim()).Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    public static AustralianEvidence[][] Find(AustralianSupplier[] suppliers, IReadOnlyList<Component> components, CancellationToken ct)
    {
        var sources = suppliers.Select(r => new Source(r, ElectronicDescription.Parse(r.Description)))
            .DistinctBy(r => (r.Row.Item, r.Text.Key)).ToArray();
        var index = sources.SelectMany(s => Anchors(s.Text).Select(key => (Key: key, Source: s))).ToLookup(x => x.Key, x => x.Source, StringComparer.Ordinal);
        return components.Select(component =>
        {
            ct.ThrowIfCancellationRequested();
            return FindForComponent(component, index);
        }).ToArray();
    }

    private static AustralianEvidence[] FindForComponent(Component component, ILookup<string, Source> index)
    {
        if (component.DetailError is not null) return [];
        var descriptions = Descriptions(component.Parameters, component.ItemParameters).Prepend(component.Description)
            .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var descriptionFields = descriptions.Select(s => new Field("Description", s, ElectronicDescription.Parse(s))).ToArray();
        var category = ElectronicDescription.Parse(component.Category?.Path ?? "").Facts.GetValueOrDefault("type");
        var explicitTypes = descriptionFields.SelectMany(field => field.Text.Facts.GetValueOrDefault("type") ?? []).Distinct().ToArray();
        var type = explicitTypes.Length == 1 ? explicitTypes[0] : category?.Count == 1 ? category.Single() : null;
        var values = Values(component.Parameters, component.ItemParameters);
        var manufacturer = References(component.PartChoices);
        var fields = descriptionFields.Concat(values.Select(v => new Field("Value", v, ElectronicDescription.Parse(v, type)))).ToArray();
        if (fields.Length == 0 && manufacturer.Length == 0) return [];

        var combined = fields.SelectMany(field => field.Text.Facts.SelectMany(f => f.Value.Select(v => (Key: f.Key, Value: v))))
            .ToLookup(f => f.Key, f => f.Value, StringComparer.Ordinal);
        var valueConflict = MainValues.Concat(["V", "package"]).Any(key =>
        {
            var descFacts = descriptionFields.SelectMany(f => f.Text.Facts.GetValueOrDefault(key) ?? []).ToHashSet(StringComparer.Ordinal);
            var valueFacts = fields.Where(f => f.Name == "Value").SelectMany(f => f.Text.Facts.GetValueOrDefault(key) ?? []).ToArray();
            return descFacts.Count > 0 && valueFacts.Any(v => !descFacts.Contains(v));
        });
        var keys = fields.SelectMany(f => Anchors(f.Text)).Concat(manufacturer.SelectMany(ReferenceAnchors));
        return keys.Distinct(StringComparer.Ordinal).SelectMany(key => index[key]).Distinct()
            .Select(s => Evaluate(s, fields, combined, type, manufacturer, valueConflict, index))
            .OfType<AustralianEvidence>()
            .GroupBy(e => e.Item, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(e => e.Score).ThenByDescending(e => e.Strong).ThenBy(e => e.SourceDescription, StringComparer.Ordinal).First())
            .OrderByDescending(e => e.Score).ThenBy(e => e.Item, StringComparer.Ordinal).ToArray();
    }

    private static IEnumerable<string> Anchors(ElectronicDescription description) =>
        description.Words.Select(w => "word:" + w)
            .Concat(description.References.SelectMany(ReferenceAnchors))
            .Concat(description.Facts.Where(f => MainValues.Contains(f.Key))
                .SelectMany(f => f.Value.Select(v => f.Key + ":" + v)))
            .Append("text:" + description.Key);

    private static IEnumerable<string> ReferenceAnchors(string reference)
    {
        for (var length = reference.Length; length >= Math.Max(5, reference.Length - 3); length--)
            yield return "ref:" + reference[..length];
    }

    private static bool ReferenceVariant(string a, string b) =>
        a != b && Math.Abs(a.Length - b.Length) <= 3 &&
        (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal));

    private static AustralianEvidence? Evaluate(Source source, Field[] fields, ILookup<string, string> global,
        string? type, string[] manufacturer, bool valueConflict, ILookup<string, Source> index)
    {
        var text = source.Text;
        if (text.Facts.TryGetValue("type", out var supplierTypes) && type is not null && !supplierTypes.Contains(type)) return null;
        var dimensions = MainValues.Concat(Ratings).ToArray();
        bool Agrees(string key) => text.Facts.TryGetValue(key, out var values) && values.Overlaps(global[key]);
        if (dimensions.Any(key => text.Facts.TryGetValue(key, out var values) && global.Contains(key) && !values.Overlaps(global[key]))) return null;

        var exact = fields.FirstOrDefault(f => f.Text.Key == text.Key && text.Key.Contains(' '));
        var mfr = manufacturer.FirstOrDefault(text.References.Contains);
        var fieldRef = fields.SelectMany(f => f.Text.References.Where(text.References.Contains).Select(r => (Field: f, Reference: r)))
            .OrderByDescending(r => r.Reference.Length).FirstOrDefault();
        var common = fields.SelectMany(f => f.Text.Words).Distinct(StringComparer.Ordinal).Where(text.Words.Contains).ToArray();
        var ratings = Ratings.Where(Agrees).ToArray();
        var mainValue = MainValues.FirstOrDefault(Agrees);
        var matchingType = supplierTypes is not null && type is not null && supplierTypes.Contains(type);
        var matchField = exact ?? fieldRef.Field ?? fields.OrderByDescending(f => FieldStrength(f, text)).FirstOrDefault();
        var rareWords = common.Count(word => index["word:" + word].Select(s => s.Row.Item).Distinct().Take(8).Count() < 8);
        var similar = common.Length > 0 && fields.Any(f => f.Text.Words.Any(a => a.Length >= 5 && !text.Words.Contains(a) &&
            text.Words.Any(b => b.Length >= 5 && !f.Text.Words.Contains(b) && NearWord(a, b))));
        var ratingEvidence = ratings.Count(key => key is not ("technology" or "mounting"));
        var reference = mfr ?? fieldRef.Reference;
        var relatedReference = reference is null ? manufacturer.Concat(fields.SelectMany(f => f.Text.References))
            .FirstOrDefault(globalReference => text.References.Any(sourceReference => ReferenceVariant(globalReference, sourceReference))) : null;
        var strong = exact is not null || reference is not null ||
            (mainValue is not null && matchingType && ratings.Contains("package") && ratingEvidence >= 3);
        int score;
        if (mfr is not null) score = 100;
        else if (exact is not null) score = 98;
        else if (reference is not null) score = 94;
        else if (relatedReference is not null && mainValue is null) score = 76;
        else if (mainValue is not null)
        {
            // A nominal can identify a useful candidate, but it does not identify a unique procurement part.
            score = 51 + Math.Min(ratingEvidence, 5) * 7 + (matchingType ? 5 : 0) + Math.Min(common.Length, 3) * 2;
        }
        else
        {
            var enoughEvidence = common.Length >= 2 && (rareWords > 0 || matchingType || ratingEvidence > 0) ||
                common.Length == 1 && rareWords == 1 && (similar || ratingEvidence > 0) ||
                matchingType && ratingEvidence >= 3;
            if (!enoughEvidence) return null;
            score = 48 + Math.Min(common.Length, 5) * 4 + Math.Min(rareWords, 3) * 3 +
                Math.Min(ratingEvidence, 4) * 5 + (similar ? 4 : 0) + (matchingType ? 4 : 0);
        }

        var reasons = new List<string>();
        if (exact is not null) reasons.Add(exact.Name + " équivalente");
        if (reference is not null) reasons.Add("Référence " + reference);
        else if (relatedReference is not null) reasons.Add("Variante de référence " + relatedReference);
        if (mainValue is not null) reasons.Add("Même " + (mainValue switch { "F" => "capacité", "H" => "inductance", _ => "résistance" }));
        reasons.AddRange(ratings.Select(key => key switch
        {
            "V" => "Tension", "W" => "Puissance", "A" => "Courant", "%" => "Tolérance", "package" => "Boîtier",
            "dielectric" => "Diélectrique", "mounting" => "Montage", "technology" => "Technologie", "pins" => "Nombre de broches",
            "pitch" => "Pas", "voltageType" => "Type de tension", "polarity" => "Polarité", "orientation" => "Orientation", _ => "Genre"
        }));
        if (common.Length > 0) reasons.Add("Mots communs : " + string.Join(", ", common.Order(StringComparer.Ordinal).Take(4)));
        if (similar) reasons.Add("Variante orthographique");
        if (valueConflict) reasons.Add("Value et description Global divergent");

        var reliable = strong && !valueConflict && relatedReference is null;
        return new(source.Row.Item, source.Row.Description, mfr is not null ? "Référence fabricant" : matchField?.Name ?? "Description",
            mfr ?? matchField?.Value ?? "", Math.Min(score, 100), reasons.ToArray(), reliable);
    }

    private static int FieldStrength(Field field, ElectronicDescription source) =>
        3 * field.Text.Facts.Count(f => source.Facts.TryGetValue(f.Key, out var values) && values.Overlaps(f.Value)) +
        field.Text.Words.Count(source.Words.Contains);

    private static bool NearWord(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 1 || a[0] != b[0] || a.Any(char.IsAsciiDigit) || b.Any(char.IsAsciiDigit)) return false;
        int i = 0, j = 0, differences = 0;
        while (i < a.Length && j < b.Length)
        {
            if (a[i] == b[j]) { i++; j++; continue; }
            if (++differences > 1) return false;
            if (a.Length == b.Length && i + 1 < a.Length && a[i + 1] == b[j] && a[i] == b[j + 1]) { i += 2; j += 2; }
            else
            {
                if (a.Length >= b.Length) i++;
                if (a.Length <= b.Length) j++;
            }
        }
        return differences + a.Length - i + b.Length - j <= 1;
    }
}
