using System.IO.Compression;
using System.Xml.Linq;

namespace FootprintLinker.Tests;

internal static class AustralianFixture
{
    internal static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    internal static void Write(string directory, bool ambiguous = false, bool shared = false)
    {
        WriteSheet(Path.Combine(directory, AustralianWorkbooks.SupplierFile),
        [
            [Inline("Item"), Inline("Description")],
            [Inline("00042"), Inline("Switch IC")],
            [Inline("00042"), Inline(" SWITCH  IC ")],
            [Inline("00043"), Inline("Other component")],
            .. (ambiguous ? new XElement[][] { [Inline("00999"), Inline("Switch IC")] } : [])
        ]);
        WriteSheet(Path.Combine(directory, AustralianWorkbooks.DefinitionsFile),
        [
            [Inline("Item_ID"), Inline("Footprint 1"), Inline("Footprint 2"), Inline("Footprint 3"), Inline("Footprint 4")],
            [Number("42"), Inline("SOT-23"), Inline("SOIC-8"), Inline("NULL"), Inline("IGNORE-FOOTPRINT")],
            [Number("43"), Inline(shared ? "SOT-23" : "MISSING")]
        ]);
    }

    private static XElement Inline(string value) =>
        new(Main + "c", new XAttribute("t", "inlineStr"), new XElement(Main + "is", new XElement(Main + "t", value)));
    private static XElement Number(string value) => new(Main + "c", new XElement(Main + "v", value));

    private static void WriteSheet(string path, XElement[][] rows)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Add(string name, XElement xml)
        {
            using var stream = zip.CreateEntry(name).Open();
            xml.Save(stream);
        }
        Add("xl/workbook.xml", new(Main + "workbook", new XElement(Main + "sheets",
            new XElement(Main + "sheet", new XAttribute(Rel + "id", "rId1")))));
        Add("xl/_rels/workbook.xml.rels", new("Relationships", new XElement("Relationship",
            new XAttribute("Id", "rId1"), new XAttribute("Type", Rel.NamespaceName + "/worksheet"), new XAttribute("Target", "worksheets/sheet7.xml"))));
        var sheetData = rows.Select((row, i) => new XElement(Main + "row", row.Select((cell, j) =>
        {
            cell.SetAttributeValue("r", ((char)('A' + j)).ToString() + (i + 1));
            return cell;
        })));
        Add("xl/worksheets/sheet7.xml", new(Main + "worksheet", new XElement(Main + "sheetData", sheetData)));
    }
}
