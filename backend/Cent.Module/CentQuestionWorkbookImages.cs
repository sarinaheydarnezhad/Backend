using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace Cent.Module;

internal static class CentQuestionWorkbookImages
{
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Drawing = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
    private static readonly XNamespace Picture = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Reference = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Relationship = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly Uri Package = new("https://workbook.invalid/");

    internal static Dictionary<int, string> Read(ZipArchive zip, int column, List<CentQuestionImport.RowError> errors)
    {
        var images = new Dictionary<int, string>();
        const string main = "xl/workbook.xml";
        var sheetId = (string?)ReadPart(zip, main)?.Descendants(Sheet + "sheet")
            .FirstOrDefault(s => string.Equals((string?)s.Attribute("name"), "Questions", StringComparison.OrdinalIgnoreCase))
            ?.Attribute(Reference + "id");
        if (sheetId is null) return images;
        var sheetPath = Follow(zip, main, sheetId);
        var sheet = ReadPart(zip, sheetPath) ?? throw new InvalidDataException();
        var columnName = column < 26 ? $"{(char)('A' + column)}" : $"{(char)('A' + column / 26 - 1)}{(char)('A' + column % 26)}";
        foreach (var row in sheet.Descendants(Sheet + "row")) {
            var cell = row.Elements(Sheet + "c").FirstOrDefault(c => (string?)c.Attribute("r") == columnName + (string?)row.Attribute("r"));
            if (cell?.Attribute("vm") is not null ||
                ((string?)cell?.Element(Sheet + "f"))?.Contains("IMAGE(", StringComparison.OrdinalIgnoreCase) == true) {
                errors.Add(new((int?)row.Attribute("r") ?? 1, "تصویر را با گزینه Place over Cells روی سلول image قرار دهید."));
            }
        }
        var seenRows = new HashSet<int>();
        long remainingBytes = CentQuestionImport.MaxFileBytes;
        foreach (var drawing in sheet.Root!.Elements(Sheet + "drawing")) {
            var drawingPath = Follow(zip, sheetPath, (string?)drawing.Attribute(Reference + "id"));
            var anchors = ReadPart(zip, drawingPath)?.Root?.Elements() ?? throw new InvalidDataException();
            foreach (var anchor in anchors) {
                var picture = anchor.Element(Drawing + "pic");
                if (picture is null) continue;
                var origin = anchor.Element(Drawing + "from");
                var row = ((int?)origin?.Element(Drawing + "row") ?? 0) + 1;
                var col = (int?)origin?.Element(Drawing + "col");
                if (row is < 2 or > 10001 || col != column) {
                    errors.Add(new(row, "گوشه بالای تصویر باید در سلول ستون image همان سؤال باشد."));
                    continue;
                }
                if (!seenRows.Add(row)) {
                    errors.Add(new(row, "برای هر سؤال فقط یک تصویر وارد کنید."));
                    continue;
                }
                try {
                    var imageId = (string?)picture.Descendants(Picture + "blip").FirstOrDefault()?.Attribute(Reference + "embed");
                    var image = zip.GetEntry(Follow(zip, drawingPath, imageId)) ?? throw new InvalidDataException();
                    CentModule.Check(image.Length is > 0 and <= CentQuestionImages.MaxBytes, "حجم تصویر سؤال باید حداکثر ۱ مگابایت باشد.");
                    CentModule.Check(image.Length <= remainingBytes, "حجم مجموع تصاویر این فایل بیش از ۴ مگابایت است.");
                    remainingBytes -= image.Length;
                    var bytes = new byte[(int)image.Length];
                    using var stream = image.Open();
                    stream.ReadExactly(bytes);
                    images.Add(row, CentQuestionImages.Encode(bytes));
                } catch (CentException ex) { errors.Add(new(row, ex.Message)); }
                catch (InvalidDataException) { errors.Add(new(row, "تصویر باید داخل فایل اکسل درج شده باشد.")); }
            }
        }
        return images;
    }

    private static string Follow(ZipArchive zip, string part, string? id)
    {
        if (id is null) throw new InvalidDataException();
        var separator = part.LastIndexOf('/') + 1;
        var relationships = ReadPart(zip, part[..separator] + "_rels/" + part[separator..] + ".rels");
        var relationship = relationships?.Root?.Elements(Relationship + "Relationship")
            .FirstOrDefault(item => (string?)item.Attribute("Id") == id);
        var target = (string?)relationship?.Attribute("Target");
        if (string.IsNullOrEmpty(target) || (string?)relationship?.Attribute("TargetMode") == "External" ||
            !Uri.TryCreate(new Uri(Package, part), target, out var uri) || !Package.IsBaseOf(uri) ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException();
        return Uri.UnescapeDataString(uri.AbsolutePath[1..]);
    }

    private static XDocument? ReadPart(ZipArchive zip, string name)
    {
        if (zip.GetEntry(name) is not { } entry) return null;
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        return XDocument.Load(reader);
    }
}
