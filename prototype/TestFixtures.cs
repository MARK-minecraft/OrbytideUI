using System.IO.Compression;
using System.Text;

namespace NativeAssistantPrototype;

/// <summary>
/// Builds the small documents the end-to-end test imports.
///
/// The fixtures are generated here rather than checked in: a plain text file and a markdown
/// file are written directly, and the PDF and DOCX are assembled from their smallest valid
/// structure. Nothing is copied from a third party, so the test files carry no licence
/// obligation and stay tiny.
/// </summary>
internal static class TestFixtures
{
    /// <summary>The one fact the retrieval test later asks about.</summary>
    public const string UniqueAnswer = "pineapple-lantern-7742";

    public static string Text => $"OrbytideUI knowledge fixture\n\nThe verification phrase is {UniqueAnswer}.\n";

    public static string Markdown => $"# Fixture\n\nThe verification phrase is **{UniqueAnswer}**.\n\n- one\n- two\n";

    /// <summary>Writes a minimal but valid PDF with the fixture text inside.</summary>
    public static void WritePdf(string path)
    {
        var content = $"BT /F1 12 Tf 72 720 Td (The verification phrase is {UniqueAnswer}.) Tj ET";
        var objects = new List<byte[]>
        {
            Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Encoding.ASCII.GetBytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
            Encoding.ASCII.GetBytes($"<< /Length {content.Length} >>\nstream\n{content}\nendstream"),
            Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
        };

        var offsets = new List<int>();
        var body = new MemoryStream();
        void WriteString(string text) => body.Write(Encoding.ASCII.GetBytes(text));

        WriteString("%PDF-1.4\n");
        foreach (var (objectBytes, index) in objects.Select((o, i) => (o, i + 1)))
        {
            offsets.Add((int)body.Length);
            WriteString($"{index} 0 obj\n");
            body.Write(objectBytes);
            WriteString("\nendobj\n");
        }

        var xrefOffset = (int)body.Length;
        WriteString($"xref\n0 {objects.Count + 1}\n");
        WriteString("0000000000 65535 f \n");
        foreach (var offset in offsets) WriteString($"{offset:D10} 00000 n \n");
        WriteString($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");

        File.WriteAllBytes(path, body.ToArray());
    }

    /// <summary>Writes a minimal but valid DOCX (an Office Open XML package) with the text.</summary>
    public static void WriteDocx(string path)
    {
        // The package is assembled in memory and written in one call. `ZipArchive` cannot open an
        // existing file for writing and deleting it first can lose to a handle the previous run's
        // collector has not released yet, so neither is used: File.WriteAllBytes truncates whatever
        // is already there, and the file is only open for the length of that single call.
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void AddEntry(string name, string content)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(content);
            }

            AddEntry("[Content_Types].xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/>" +
                "</Types>");

            AddEntry("_rels/.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/>" +
                "</Relationships>");

            AddEntry("word/document.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p>" +
                "<w:r><w:t>The verification phrase is " + UniqueAnswer + ".</w:t></w:r>" +
                "</w:p></w:body></w:document>");
        }

        File.WriteAllBytes(path, buffer.ToArray());
    }
}
