using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FootprintLinker;

internal sealed record ElectronicDescription(string Key, HashSet<string> Words, HashSet<string> References,
    Dictionary<string, HashSet<string>> Facts)
{
    private static Regex Pattern(string pattern, bool ignoreCase = true) => new(pattern,
        RegexOptions.Compiled | RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None));

    private const string DecimalNumber = @"\d+(?:[.,]\d+)?";
    private static readonly Regex Units = Pattern(@"(?<![\p{L}\d])(?<!\d[.,])(?<number>" + DecimalNumber +
        @")\s*(?<prefix>[pnuµμmkMgG]?)(?<unit>OHMS?|Ω|F|H|V(?:DC|AC)?|W|A|%)(?![\p{L}\d])");
    private static readonly Regex InlineValue = Pattern(@"(?<![\p{L}\d])(?<!\d[.,])(?<whole>\d+)(?<mark>[rkmungp])(?<fraction>\d+)(?![\p{L}\d])");
    private static readonly Regex ShortValue = Pattern(@"(?<![\p{L}\d])(?<!\d[.,])(?<number>" + DecimalNumber +
        @")\s*(?<mark>[rkmungp])(?![\p{L}\d])");
    private static readonly Regex Fractions = Pattern(@"(?<!\d)(?<numerator>\d+)\s*/\s*(?<denominator>\d+)\s*W\b");
    private static readonly Regex Package = Pattern(@"\b(?:01005|0201|0402|0603|0805|1005|1206|1210|1808|1812|1825|2010|2220|2512)\b|\b(?:SOT|TO|SOIC|SOP|TSSOP|SSOP|MSOP|SC|DO|DFN|QFN|DIP)[ -]?\d{1,4}(?:[A-Z])?(?:-\d{1,2})?\b");
    private static readonly Regex PinCount = Pattern(@"\b(?:(?<rows>\d{1,2})\s*[x×]\s*(?<columns>\d{1,2})\b(?!\s*mm)|(?<count>\d{1,3})\s*(?:pins?|ways?|voies?|positions?|pos)\b)");
    private static readonly Regex Pitch = Pattern(@"\b(?:p(?<pitch>" + DecimalNumber + @")|(?<pitch>" + DecimalNumber + @")\s*mm\s+pitch)\b");
    private static readonly Regex Dielectric = Pattern(@"\b(?:NP0|NPO|C0G|COG|(?:X[5678]|Y[5]|Z[5])[A-Z]|U2J)\b");
    private static readonly Regex ReferencesPattern = Pattern(@"\b[A-Z0-9]+(?:[./,\-][A-Z0-9]+)*\b");
    private static readonly Regex WordPattern = Pattern(@"\p{L}[\p{L}\d]*|\d+");
    private static readonly Regex SplitPattern = Pattern(@"[^\p{L}\d]+");

    private static readonly (string Key, string Value, Regex Terms)[] Categories =
    [
        ("type", "thermistor", Pattern(@"\b(?:thermistors?|thermistances?)\b")),
        ("type", "capacitor", Pattern(@"\b(?:cap(?:acitors?)?|condensateurs?|mlcc)\b")),
        ("type", "resistor", Pattern(@"\b(?:res(?:istors?)?|resistance|résistance)s?\b")),
        ("type", "inductor", Pattern(@"\b(?:ind(?:uctors?)?|inductances?|chokes?)\b")),
        ("type", "diode", Pattern(@"\b(?:diodes?|rectifiers?)\b")),
        ("type", "transistor", Pattern(@"\b(?:transistors?|mosfets?|bjt|igbt)\b")),
        ("type", "connector", Pattern(@"\b(?:conn(?:ectors?)?|connecteurs?|headers?|tblock|terminal blocks?)\b")),
        ("type", "relay", Pattern(@"\b(?:relays?|relais)\b")),
        ("type", "fuse", Pattern(@"\b(?:fuses?|fusibles?)\b")),
        ("type", "switch", Pattern(@"\b(?:switch(?:es)?|interrupteurs?)\b")),
        ("type", "led", Pattern(@"\b(?:leds?)\b")),
        ("type", "crystal", Pattern(@"\b(?:crystals?|quartz)\b")),
        ("mounting", "SMD", Pattern(@"\b(?:smd|smt|cms|surface[ -]mount)\b")),
        ("mounting", "THT", Pattern(@"\b(?:tht|th|through[ -]hole|traversant)\b")),
        ("technology", "ceramic", Pattern(@"\b(?:cer|ceramic|céramique|mlcc)\b")),
        ("technology", "electrolytic", Pattern(@"\b(?:el|electrolytic|électrolytique)\b")),
        ("technology", "tantalum", Pattern(@"\b(?:tant|tantalum|tantale)\b")),
        ("polarity", "NPN", Pattern(@"\bnpn\b")),
        ("polarity", "PNP", Pattern(@"\bpnp\b")),
        ("polarity", "N-channel", Pattern(@"\bn[ -]?channel\b")),
        ("polarity", "P-channel", Pattern(@"\bp[ -]?channel\b")),
        ("orientation", "rightAngle", Pattern(@"\b(?:ra|right[ -]angle|coudé)\b")),
        ("orientation", "vertical", Pattern(@"\b(?:vertical|vert)\b")),
        ("gender", "male", Pattern(@"\b(?:male|mâle)\b")),
        ("gender", "female", Pattern(@"\b(?:female|femelle)\b"))
    ];

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "A","AN","AND","AT","BY","FOR","IN","OF","OR","THE","TO","WITH","W","DE","DU","DES","ET","POUR",
        "S","T","R","TR","PAD","TYPE","STANDARD","ROHS","REACH","COMPLIANT","COMPONENT","COMPONENTS",
        "BODY","PCS","TAPE","REEL","BULK","GENERIC","SMALL","LARGE","NONE","NULL"
    };

    internal static string NormalizedText(string text) => SplitPattern.Replace(text.Normalize(NormalizationForm.FormKC).ToUpperInvariant(), " ").Trim();
    internal static string ReferenceKey(string text) => new(text.Normalize(NormalizationForm.FormKC).ToUpperInvariant()
        .Where(char.IsAsciiLetterOrDigit).ToArray());

    internal static ElectronicDescription Parse(string input, string? inferredType = null)
    {
        var text = input.Normalize(NormalizationForm.FormKC).Trim();
        var facts = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void Add(string kind, string value)
        {
            if (!facts.TryGetValue(kind, out var values)) facts.Add(kind, values = new(StringComparer.Ordinal));
            values.Add(value);
        }
        foreach (var category in Categories)
        {
            if (category.Terms.IsMatch(text)) Add(category.Key, category.Value);
        }
        var type = facts.TryGetValue("type", out var types) && types.Count == 1 ? types.Single() : inferredType;

        string Use(string kind, decimal value)
        {
            Add(kind, value.ToString("G29", CultureInfo.InvariantCulture));
            return " ";
        }
        // Strip fractions first so the denominator cannot be read as a separate power rating.
        var remaining = Fractions.Replace(text, m => Number(m.Groups["denominator"].Value) is var divisor && divisor != 0
            ? Use("W", Number(m.Groups["numerator"].Value) / divisor) : m.Value);
        remaining = Units.Replace(remaining, m =>
        {
            var rawUnit = m.Groups["unit"].Value;
            var unit = rawUnit.ToUpperInvariant().TrimEnd('S');
            if (unit is "OHM" or "Ω") unit = "ohm";
            if (unit is "VDC" or "VAC")
            {
                Add("voltageType", unit);
                unit = "V";
            }
            // Avoid using design references such as 1A within a part number as anchors.
            var rawPrefix = m.Groups["prefix"].Value;
            if (unit == "A" && rawPrefix.Length == 0 && type is "resistor" or "capacitor" or "inductor") return m.Value;
            return Use(unit, Number(m.Groups["number"].Value) * Scale(rawPrefix));
        });
        var shortUnit = type switch { "resistor" or "thermistor" => "ohm", "capacitor" => "F", "inductor" => "H", _ => null };
        if (shortUnit is not null)
        {
            remaining = InlineValue.Replace(remaining, m => AcceptMark(m.Groups["mark"].Value, shortUnit)
                ? Use(shortUnit, Number(m.Groups["whole"].Value + "." + m.Groups["fraction"].Value) * Scale(m.Groups["mark"].Value))
                : m.Value);
            remaining = ShortValue.Replace(remaining, m => AcceptMark(m.Groups["mark"].Value, shortUnit)
                ? Use(shortUnit, Number(m.Groups["number"].Value) * Scale(m.Groups["mark"].Value)) : m.Value);
            if (shortUnit == "ohm" && Regex.IsMatch(text, @"^(?:0|[1-9]\d*)(?:[.,]\d+)?$") && !Package.IsMatch(text))
                remaining = Use(shortUnit, Number(text));
        }
        remaining = Package.Replace(remaining, m => { Add("package", ReferenceKey(m.Value)); return " "; });
        remaining = Dielectric.Replace(remaining, m =>
        {
            var value = m.Value.ToUpperInvariant();
            Add("dielectric", value is "NP0" or "NPO" or "COG" ? "C0G" : value);
            return " ";
        });
        remaining = Pitch.Replace(remaining, m => Use("pitch", Number(m.Groups["pitch"].Value)));
        if (type == "connector")
            remaining = PinCount.Replace(remaining, m => m.Groups["count"].Success
                ? Use("pins", Number(m.Groups["count"].Value))
                : Use("pins", Number(m.Groups["rows"].Value) * Number(m.Groups["columns"].Value)));
        foreach (var category in Categories) remaining = category.Terms.Replace(remaining, " ");

        var references = ReferencesPattern.Matches(remaining).Select(m => ReferenceKey(m.Value))
            .Where(IsReference).ToHashSet(StringComparer.Ordinal);
        var words = WordPattern.Matches(remaining.ToUpperInvariant()).Select(m => m.Value)
            .Where(s => s.Length >= 3 && s.Any(char.IsLetter) && !StopWords.Contains(s)).ToHashSet(StringComparer.Ordinal);
        return new(NormalizedText(text), words, references, facts);
    }

    internal static bool IsReference(string value) => value.Length >= 5 && value.Any(char.IsAsciiLetter) &&
        value.Any(char.IsAsciiDigit) && !Regex.IsMatch(value, @"^\d+(?:MM|MAH|PPM|MPA|RPM|KHZ|MHZ|GHZ|VAC|VDC|SMD|CEL|DEG)$");

    private static bool AcceptMark(string value, string unit) => unit == "ohm" ? "rkm".Contains(value, StringComparison.OrdinalIgnoreCase) :
        "pnum".Contains(value, StringComparison.OrdinalIgnoreCase);

    private static decimal Number(string value) => decimal.TryParse(value.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
        CultureInfo.InvariantCulture, out var number) ? number : 0m;

    private static decimal Scale(string prefix) => prefix switch
    {
        "p" or "P" => 0.000000000001m,
        "n" or "N" => 0.000000001m,
        "u" or "U" or "μ" or "µ" => 0.000001m,
        "m" => 0.001m,
        "M" => 1000000m,
        "k" or "K" => 1000m,
        "g" or "G" => 1000000000m,
        _ => 1m
    };
}
