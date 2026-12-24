using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

public class DocumentInfoTests
{
    private static byte[] MakeZip(params (string name, string text)[] entries)
    {
        using var ms = new MemoryStream();
        using var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var (name, text) in entries)
        {
            var entry = zip.CreateEntry(name);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(text);
        }
        zip.Dispose(); // writes the central directory
        return ms.ToArray();
    }

    private static MemoryStream Ms(byte[] b) => new MemoryStream(b);

    private static byte[] Ole() => new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };

    [Fact]
    public void Detect_PdfBytes_ReturnsPdf()
    {
        var bytes = Encoding.ASCII.GetBytes("%PDF-1.7\n");
        Assert.Equal("pdf", DocumentInfo.Detect("a.pdf", Ms(bytes)));
    }

    [Fact]
    public void Detect_OleBytes_ReturnsDoc()
    {
        Assert.Equal("doc", DocumentInfo.Detect("a.doc", Ms(Ole())));
    }

    [Fact]
    public void Detect_OleBytes_ReturnsXls()
    {
        Assert.Equal("xls", DocumentInfo.Detect("a.xls", Ms(Ole())));
    }

    [Fact]
    public void Detect_OleBytes_ReturnsPpt()
    {
        Assert.Equal("ppt", DocumentInfo.Detect("a.ppt", Ms(Ole())));
    }

    [Fact]
    public void Detect_MakeZipDocx_ReturnsDocx()
    {
        var zip = MakeZip(("[Content_Types].xml", ""), ("word/document.xml", ""));
        Assert.Equal("docx", DocumentInfo.Detect("a.docx", Ms(zip)));
    }

    [Fact]
    public void Detect_MakeZipDocxUpperCase_ReturnsDocx()
    {
        var zip = MakeZip(("[Content_Types].xml", ""), ("word/document.xml", ""));
        Assert.Equal("docx", DocumentInfo.Detect("a.DOCX", Ms(zip)));
    }

    [Fact]
    public void Detect_MakeZipXlsx_ReturnsXlsx()
    {
        var zip = MakeZip(("[Content_Types].xml", ""), ("xl/workbook.xml", ""));
        Assert.Equal("xlsx", DocumentInfo.Detect("a.xlsx", Ms(zip)));
    }

    [Fact]
    public void Detect_MakeZipPptx_ReturnsPptx()
    {
        var zip = MakeZip(("[Content_Types].xml", ""), ("ppt/presentation.xml", ""));
        Assert.Equal("pptx", DocumentInfo.Detect("a.pptx", Ms(zip)));
    }

    [Fact]
    public void Detect_OleBytesWithDocx_ReturnsDocx()
    {
        Assert.Equal("docx", DocumentInfo.Detect("a.docx", Ms(Ole())));
    }

    [Fact]
    public void Detect_OleBytesWithXlsx_ReturnsXlsx()
    {
        Assert.Equal("xlsx", DocumentInfo.Detect("a.xlsx", Ms(Ole())));
    }

    [Fact]
    public void Detect_OleBytesWithPptx_ReturnsPptx()
    {
        Assert.Equal("pptx", DocumentInfo.Detect("a.pptx", Ms(Ole())));
    }

    [Fact]
    public void Detect_PdfBytesWithDocx_ReturnsNull()
    {
        var bytes = Encoding.ASCII.GetBytes("%PDF-1.7\n");
        Assert.Null(DocumentInfo.Detect("a.docx", Ms(bytes)));
    }

    [Fact]
    public void Detect_MakeZipXlsxWithDocx_ReturnsNull()
    {
        var zip = MakeZip(("[Content_Types].xml", ""), ("xl/workbook.xml", ""));
        Assert.Null(DocumentInfo.Detect("a.docx", Ms(zip)));
        Assert.Null(DocumentInfo.Detect("a.doc", Ms(zip)));
    }

    [Fact]
    public void Detect_ZipWithoutContentTypes_ReturnsNull()
    {
        var zip = MakeZip(("word/document.xml", ""));
        Assert.Null(DocumentInfo.Detect("a.docx", Ms(zip)));
    }

    [Fact]
    public void Detect_PdfBytesWithDoc_ReturnsNull()
    {
        var bytes = Encoding.ASCII.GetBytes("%PDF-1.7\n");
        Assert.Null(DocumentInfo.Detect("a.doc", Ms(bytes)));
    }

    [Fact]
    public void Detect_HtmlBytesWithPdf_ReturnsNull()
    {
        var bytes = Encoding.ASCII.GetBytes("<html><body>hi</body></html>");
        Assert.Null(DocumentInfo.Detect("a.pdf", Ms(bytes)));
    }

    [Fact]
    public void Detect_ExeBytesWithPdf_ReturnsNull()
    {
        var bytes = new byte[] { 0x4D, 0x5A, 0, 0 };
        Assert.Null(DocumentInfo.Detect("a.exe", Ms(bytes)));
        Assert.Null(DocumentInfo.Detect("a.txt", Ms(bytes)));
    }

    [Fact]
    public void Detect_NullFileName_ReturnsNull()
    {
        Assert.Null(DocumentInfo.Detect(null, new MemoryStream()));
    }

    [Fact]
    public void Detect_EmptyStreamWithPdf_ReturnsNull()
    {
        Assert.Null(DocumentInfo.Detect("a.pdf", new MemoryStream()));
    }

    [Fact]
    public void Detect_First40BytesOfMakeZipDocx_ReturnsNull()
    {
        var zip = MakeZip(("[Content_Types].xml", ""), ("word/document.xml", ""));
        var bytes = zip.Take(40).ToArray();
        Assert.Null(DocumentInfo.Detect("a.docx", Ms(bytes)));
    }

    [Fact]
    public void CleanName_InvalidFileName_ReturnsDocumentPdf()
    {
        Assert.Equal("document.pdf", DocumentInfo.CleanName(".pdf", "pdf"));
    }

    [Fact]
    public void CleanName_InvalidFileName_ReturnsEvilNaPdf()
    {
        Assert.Equal("evilna.pdf", DocumentInfo.CleanName("ev\r\nil\0na.pdf", "pdf"));
    }

    [Fact]
    public void CleanName_InvalidFileName_ReturnsXyPdf()
    {
        Assert.Equal("xy.pdf", DocumentInfo.CleanName("dir/x\\y.pdf", "pdf"));
    }

    [Fact]
    public void CleanName_LongFileName_ReturnsCorrectLength()
    {
        var name = new string('a', 296) + ".pdf";
        var result = DocumentInfo.CleanName(name, "pdf");
        Assert.Equal(200, result.Length);
        Assert.EndsWith(".pdf", result);
    }
}
