using System.IO.Compression;
using System.Text;
using OrderTrackerBot.Infrastructure.Export;
using Xunit;

namespace OrderTrackerBot.Tests;

// A few hundred bytes of repeated rows must not unpack into unbounded memory, however many sheets they are spread over.
public class OdsLimitTests
{
    private static byte[] Ods(int sheets, int rowsPerSheet)
    {
        var xml = new StringBuilder("<office:document-content xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\">");
        for (var i = 0; i < sheets; i++)
            xml.Append($"<table:table table:name=\"s{i}\"><table:table-row table:number-rows-repeated=\"{rowsPerSheet}\"><table:table-cell><text:p>x</text:p></table:table-cell></table:table-row></table:table>");
        xml.Append("</office:document-content>");

        var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("content.xml").Open()))
            writer.Write(xml.ToString());
        return buffer.ToArray();
    }

    [Theory]
    [InlineData(20, 20000)]
    [InlineData(1000, 0)]
    public void TooManyRowsOrSheetsAcrossTheFile_IsRefused(int sheets, int rows) =>
        Assert.Null(new ImportFileReader().Read(Ods(sheets, rows), "a.ods"));

    [Fact]
    public void OneOversizedSheet_IsStillRead_SoTooManyRowsCanBeReported() =>
        Assert.Equal(20000, Assert.Single(new ImportFileReader().Read(Ods(1, 1_000_000), "a.ods")!).Rows.Count);
}
