using System.Text;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace MatryoshkaMind.Library;

/// <summary>Pulls plain text out of the file types the library understands. No OCR.</summary>
public static class TextExtractor
{
    public const int MaxChars = 2_000_000;

    public static string? Extract(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var text = ext switch
        {
            ".docx" or ".docm" or ".dotx" => Docx(path),
            ".doc" => LegacyDoc.Extract(path),
            ".pdf" => Pdf(path),
            _ => PlainText(path),
        };
        if (text is null) return null;
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return text.Length > MaxChars ? text[..MaxChars] : text;
    }

    public static string? PlainText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length == 0) return "";

        // BOM-aware decode
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        // Binary sniff: lots of NULs in the first 4 KB means this isn't text.
        var probe = Math.Min(bytes.Length, 4096);
        var nuls = 0;
        for (var i = 0; i < probe; i++) if (bytes[i] == 0) nuls++;
        if (nuls > probe / 10)
        {
            // Could be BOM-less UTF-16LE (common for PowerShell output redirected to .txt)
            var oddNuls = 0;
            for (var i = 1; i < probe; i += 2) if (bytes[i] == 0) oddNuls++;
            return oddNuls > probe / 3 ? Encoding.Unicode.GetString(bytes) : null;
        }

        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    private static string? Docx(string path)
    {
        using var doc = WordprocessingDocument.Open(path, false);
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body is null) return "";
        var sb = new StringBuilder();
        foreach (var p in body.Descendants<W.Paragraph>())
        {
            foreach (var node in p.Descendants())
            {
                switch (node)
                {
                    case W.Text t: sb.Append(t.Text); break;
                    case W.TabChar: sb.Append('\t'); break;
                    case W.Break: sb.Append('\n'); break;
                }
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static string? Pdf(string path)
    {
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
        var sb = new StringBuilder();
        foreach (var page in pdf.GetPages())
        {
            sb.AppendLine(UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor.ContentOrderTextExtractor.GetText(page));
            if (sb.Length > MaxChars) break;
        }
        var text = sb.ToString();
        // Scanned PDFs have no text layer; OCR is out of scope.
        return text.Count(char.IsLetter) < 40 ? null : text;
    }
}

/// <summary>
/// Minimal Word 97–2003 (.doc) text reader: walks the piece table (CLX) in the table stream.
/// Good enough for search and reading; ignores fields, footnotes and formatting.
/// </summary>
public static class LegacyDoc
{
    public static string? Extract(string path)
    {
        using var root = OpenMcdf.RootStorage.OpenRead(path);
        var wordDoc = ReadAll(root, "WordDocument");
        if (wordDoc.Length < 0x01AA || BitConverter.ToUInt16(wordDoc, 0) != 0xA5EC) return null;

        var flags = BitConverter.ToUInt16(wordDoc, 0x000A);
        var tableName = (flags & 0x0200) != 0 ? "1Table" : "0Table";
        var table = ReadAll(root, tableName);
        var fcClx = BitConverter.ToInt32(wordDoc, 0x01A2);
        var lcbClx = BitConverter.ToInt32(wordDoc, 0x01A6);
        if (fcClx <= 0 || lcbClx <= 0 || fcClx + lcbClx > table.Length) return null;

        // Skip Prc entries (0x01) to reach the Pcdt (0x02).
        var pos = fcClx;
        while (pos < fcClx + lcbClx && table[pos] == 0x01)
            pos += 3 + BitConverter.ToInt16(table, pos + 1);
        if (pos >= fcClx + lcbClx || table[pos] != 0x02) return null;

        var lcb = BitConverter.ToInt32(table, pos + 1);
        var plc = pos + 5;
        var n = (lcb - 4) / 12; // (n+1) CPs of 4 bytes + n PCDs of 8 bytes
        var sb = new StringBuilder();
        for (var i = 0; i < n; i++)
        {
            var cpStart = BitConverter.ToInt32(table, plc + i * 4);
            var cpEnd = BitConverter.ToInt32(table, plc + (i + 1) * 4);
            var pcd = plc + (n + 1) * 4 + i * 8;
            var fc = BitConverter.ToUInt32(table, pcd + 2);
            var compressed = (fc & 0x40000000) != 0;
            var count = cpEnd - cpStart;
            if (count <= 0) continue;
            if (compressed)
            {
                var offset = (int)((fc & ~0x40000000u) / 2);
                if (offset + count > wordDoc.Length) break;
                sb.Append(Encoding.Latin1.GetString(wordDoc, offset, count));
            }
            else
            {
                var offset = (int)fc;
                if (offset + count * 2 > wordDoc.Length) break;
                sb.Append(Encoding.Unicode.GetString(wordDoc, offset, count * 2));
            }
        }

        // Word control characters → plain text
        var text = sb.ToString()
            .Replace('\r', '\n').Replace('\v', '\n').Replace('\a', '\t').Replace('\f', '\n');
        return new string(text.Where(c => c >= ' ' || c is '\n' or '\t').ToArray());
    }

    private static byte[] ReadAll(OpenMcdf.RootStorage root, string name)
    {
        using var s = root.OpenStream(name);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
