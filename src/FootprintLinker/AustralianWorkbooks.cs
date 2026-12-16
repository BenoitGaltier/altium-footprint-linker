using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;

namespace FootprintLinker;

public sealed record AustralianSupplier(string Item, string Description);
public sealed record AustralianDefinition(string Item, string[] Footprints);
public sealed record AustralianSources(AustralianSupplier[] Suppliers, AustralianDefinition[] Definitions);

public static class AustralianWorkbooks
{
    private static readonly string[] FootprintColumns = ["Footprint 1", "Footprint 2", "Footprint 3"];
    public const string SupplierFile = "ComponentSupplierInformation.xlsx";
    public const string DefinitionsFile = "ComponentDefinitions_withHeader.xlsx";
    public const string ResourcesFolder = "anz_altium_resources";

    public static string DefaultDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads", "01_Groupe Electronique", "Altium project", "Australian Database");

    public static AustralianSources Read(string directory)
    {
        var supplier = ReadTable(Path.Combine(directory, SupplierFile), ["Item", "Description"])
            .Select(r => new AustralianSupplier(r[0], r[1])).Where(r => r.Item.Length > 0 && r.Description.Length > 0).ToArray();
        var definitions = ReadTable(Path.Combine(directory, DefinitionsFile), ["Item_ID", .. FootprintColumns])
            .Where(r => r[0].Length > 0).Select(r => new AustralianDefinition(r[0], r[1..]
                .Where(f => f.Length > 0 && !f.Equals("NULL", StringComparison.OrdinalIgnoreCase)).ToArray())).ToArray();
        if (supplier.Length == 0 || definitions.Length == 0) throw new AppException("australianEmptyWorkbook");
        return new(supplier, definitions);
    }

    private static string[][] ReadTable(string path, string[] headers)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var zip = new ZipArchive(stream);
            XNamespace main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            XNamespace rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            XDocument? Load(string name)
            {
                var entry = zip.GetEntry(name);
                if (entry is null) return null;
                if (entry.Length > 32_000_000) throw new InvalidDataException();
                using var xml = entry.Open();
                return XDocument.Load(xml);
            }
            string Strings(XElement parent) => string.Concat(parent.Elements(main + "t")
                .Concat(parent.Elements(main + "r").SelectMany(r => r.Elements(main + "t"))).Select(t => t.Value));
            var shared = Load("xl/sharedStrings.xml")?.Root?.Elements(main + "si").Select(Strings).ToArray() ?? [];
            var styles = Load("xl/styles.xml")?.Root;
            var formats = styles?.Element(main + "numFmts")?.Elements(main + "numFmt")
                .ToDictionary(f => (int)f.Attribute("numFmtId")!, f => (string)f.Attribute("formatCode")!) ?? [];
            var styleIds = styles?.Element(main + "cellXfs")?.Elements(main + "xf")
                .Select(s => (int?)s.Attribute("numFmtId") ?? 0).ToArray() ?? [];
            var workbook = Load("xl/workbook.xml") ?? throw new InvalidDataException();
            var links = Load("xl/_rels/workbook.xml.rels") ?? throw new InvalidDataException();
            var tables = new List<string[][]>();
            foreach (var sheet in workbook.Descendants(main + "sheet"))
            {
                var link = links.Root?.Elements().SingleOrDefault(e => (string?)e.Attribute("Id") == (string?)sheet.Attribute(rel + "id"));
                if (link is null || (string?)link.Attribute("TargetMode") == "External" ||
                    !((string?)link.Attribute("Type") ?? "").EndsWith("/worksheet", StringComparison.Ordinal)) continue;
                var target = (string?)link.Attribute("Target") ?? throw new InvalidDataException();
                var part = new Uri(new Uri("https://workbook.invalid/xl/workbook.xml"), target);
                if (part.Host != "workbook.invalid") throw new InvalidDataException();
                var rows = Load(part.AbsolutePath.TrimStart('/'))?.Descendants(main + "row").Select(ReadRow).ToArray()
                    ?? throw new InvalidDataException();
                var header = rows.FirstOrDefault(r => r.Values.Any(v => v.Length > 0));
                if (header is null) continue;
                var columns = headers.Select(h => header.Where(pair => pair.Value.Equals(h, StringComparison.OrdinalIgnoreCase))
                    .Select(pair => pair.Key).ToArray()).ToArray();
                if (columns.Any(c => c.Length != 1)) continue;
                tables.Add(rows.SkipWhile(row => row != header).Skip(1)
                    .Select(row => columns.Select(c => row.GetValueOrDefault(c[0], "")).ToArray()).ToArray());
            }
            if (tables.Count != 1) throw new AppException("australianWorkbookHeaders", Path.GetFileName(path));
            return tables[0];

            Dictionary<string, string> ReadRow(XElement row) => row.Elements(main + "c").ToDictionary(
                c => new string(((string?)c.Attribute("r") ?? "").TakeWhile(char.IsAsciiLetter).ToArray()), ReadCell);
            string ReadCell(XElement cell)
            {
                var type = (string?)cell.Attribute("t");
                var value = (string?)cell.Element(main + "v") ?? "";
                if (type == "s") return shared[int.Parse(value, CultureInfo.InvariantCulture)].Trim();
                if (type == "inlineStr") return cell.Element(main + "is") is { } inline ? Strings(inline).Trim() : "";
                if (type == "e") return "";
                var style = (int?)cell.Attribute("s") ?? 0;
                if (type is null or "n" && decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
                    number == decimal.Truncate(number))
                {
                    if (style >= 0 && style < styleIds.Length && formats.TryGetValue(styleIds[style], out var format) &&
                        format.Length is > 1 and <= 64 && format.All(c => c == '0'))
                        return number.ToString(format, CultureInfo.InvariantCulture);
                    return number.ToString("0", CultureInfo.InvariantCulture);
                }
                return value.Trim();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            System.Xml.XmlException or FormatException or ArgumentException or InvalidOperationException or IndexOutOfRangeException or OverflowException)
        {
            throw new AppException("australianWorkbookUnreadable", Path.GetFileName(path));
        }
    }
}
