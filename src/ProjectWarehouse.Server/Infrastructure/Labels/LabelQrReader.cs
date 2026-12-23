using PDFtoImage;
using PDFtoImage.Exceptions;
using ZXing;

namespace ProjectWarehouse.Server.Infrastructure.Labels;

internal static class LabelQrReader
{
    internal static string? Read(byte[] pdf, ILogger? logger = null)
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
            return null;

        try
        {
            if (Conversion.GetPageCount(pdf) is < 1 or > 16 ||
                Conversion.GetPageSizes(pdf).Any(size => size.Width <= 0 || size.Height > size.Width * 2))
                return null;

            var reader = new BarcodeReaderGeneric { AutoRotate = true };
            reader.Options.PossibleFormats = [BarcodeFormat.QR_CODE];
            reader.Options.TryHarder = true;
            var options = new RenderOptions(Width: 480, WithAspectRatio: true);
            string? payload = null;
            foreach (var page in Conversion.ToImages(pdf, options: options))
            {
                using (page)
                {
                    var results = reader.DecodeMultiple(page.Bytes, page.Width, page.Height,
                        RGBLuminanceSource.BitmapFormat.BGRA32);
                    foreach (var code in results ?? [])
                    {
                        if (string.IsNullOrWhiteSpace(code.Text))
                            continue;
                        if (payload is not null && payload != code.Text)
                            return null;
                        payload = code.Text;
                    }
                }
            }
            return payload;
        }
        catch (PdfException)
        {
            return null;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Could not decode a QR code from a marketplace label");
            return null;
        }
    }
}
