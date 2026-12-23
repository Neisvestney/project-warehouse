using PdfSharp.Drawing;
using PdfSharp.Pdf;
using ProjectWarehouse.Server.Infrastructure.Labels;
using ZXing;
using ZXing.QrCode;

namespace ProjectWarehouse.Server.Tests;

public class LabelQrReaderTests
{
    [Theory]
    [InlineData("000315411322000", "000315411322000", "000315411322000")]
    [InlineData("000315411322000", "000315411322001", null)]
    public void Read_RequiresOneDistinctQrPayload(string first, string second, string? expected)
    {
        using var pdf = new PdfDocument();
        AddPage(pdf, first);
        AddPage(pdf, second);
        using var stream = new MemoryStream();
        pdf.Save(stream, closeStream: false);

        Assert.Equal(expected, LabelQrReader.Read(stream.ToArray()));
    }

    private static void AddPage(PdfDocument pdf, string payload)
    {
        var page = pdf.AddPage();
        page.Width = XUnit.FromPoint(165);
        page.Height = XUnit.FromPoint(113);
        using var graphics = XGraphics.FromPdfPage(page);
        var matrix = new QRCodeWriter().encode(payload, BarcodeFormat.QR_CODE, 0, 0);
        const int moduleSize = 2;
        for (var y = 0; y < matrix.Height; y++)
            for (var x = 0; x < matrix.Width; x++)
                if (matrix[x, y])
                    graphics.DrawRectangle(XBrushes.Black, x * moduleSize, y * moduleSize, moduleSize, moduleSize);
    }
}
