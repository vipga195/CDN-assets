using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

public static class DocumentInfo
{
    private static readonly byte[] PdfSig = Encoding.ASCII.GetBytes("%PDF-");
    private static readonly byte[] OleSig = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
    private static readonly byte[] ZipSig = [0x50, 0x4B, 0x03, 0x04];

    public static string? Detect(string? fileName, Stream s)
    {
        if (fileName is null) return null;
        string ext = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        if (!new[] { "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx" }.Contains(ext)) return null;

        try
        {
            s.Position = 0;
            var head = new byte[8];
            int n = s.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);

            if (ext == "pdf") return n >= 5 && Has(head, n, PdfSig) ? ext : null;

            bool ole = n == 8 && Has(head, n, OleSig);
            if (ext is "doc" or "xls" or "ppt") return ole ? ext : null;

            if (ole) return ext;

            bool zipSig = n >= 4 && Has(head, n, ZipSig);
            if (!zipSig) return null;

            s.Position = 0;
            using var zip = new ZipArchive(s, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.GetEntry("[Content_Types].xml") == null) return null;

            string prefix = ext == "docx" ? "word/" : ext == "xlsx" ? "xl/" : "ppt/";
            return zip.Entries.Any(e => e.FullName.StartsWith(prefix, StringComparison.Ordinal)) ? ext : null;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException or NotSupportedException) { return null; }
    }

    public static string CleanName(string fileName, string ext)
    {
        string stem = Path.GetFileNameWithoutExtension(Path.GetFileName(fileName));
        stem = new string(stem.Where(c => !char.IsControl(c) && !char.IsSurrogate(c) && c != '/' && c != '\\').ToArray()).Trim();
        if (stem.Length == 0) stem = "document";
        int max = 200 - ext.Length - 1;
        if (stem.Length > max) stem = stem.Substring(0, max);
        return stem + "." + ext;
    }

    private static bool Has(byte[] head, int n, byte[] sig)
    {
        if (n < sig.Length) return false;
        for (int i = 0; i < sig.Length; i++)
        {
            if (head[i] != sig[i]) return false;
        }
        return true;
    }
}
