using System.Globalization;
using Microsoft.Extensions.Options;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using ProjectWarehouse.Server.Infrastructure.Marketplaces;

namespace ProjectWarehouse.Server.Infrastructure.Labels;

/// <summary>
/// PDF surgery for marketplace labels: slice a batch into per-posting documents, stamp WMS articles
/// into a configured page area, merge the result for printing. No database, no HTTP.
/// </summary>
public class LabelPdfComposer(IOptions<MarketplacesOptions> options)
{
    private readonly LabelsOptions _options = options.Value.Labels;

    public static int PageCount(byte[] pdf)
    {
        // Import rather than InformationOnly — PDFsharp 6 marks the latter as not implemented
        using var document = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        return document.PageCount;
    }

    /// <summary>One single-page document per page, in order.</summary>
    public static IReadOnlyList<byte[]> SplitPages(byte[] pdf)
    {
        // Import, not Modify: this document is only a source of pages
        using var source = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);

        var pages = new List<byte[]>(source.PageCount);
        for (var i = 0; i < source.PageCount; i++)
        {
            using var single = new PdfDocument();
            single.AddPage(source.Pages[i]);
            pages.Add(Save(single));
        }

        return pages;
    }

    /// <summary>
    /// A one-page PDF of <paramref name="widthMm"/> × <paramref name="heightMm"/> with the image scaled to
    /// <paramref name="scale"/> of the page, centred vertically and resting on the right edge.
    /// </summary>
    public static byte[] FromImage(byte[] image, double widthMm, double heightMm, double scale)
    {
        using var document = new PdfDocument();
        var page = document.AddPage();
        page.Width = XUnit.FromMillimeter(widthMm);
        page.Height = XUnit.FromMillimeter(heightMm);

        using (var gfx = XGraphics.FromPdfPage(page))
        using (var picture = XImage.FromStream(new MemoryStream(image)))
        {
            var width = page.Width.Point * scale;
            var height = page.Height.Point * scale;
            gfx.DrawImage(picture, page.Width.Point - width, (page.Height.Point - height) / 2, width, height);
        }

        return Save(document);
    }

    public static byte[] Merge(IReadOnlyList<byte[]> documents, int copies)
    {
        using var merged = new PdfDocument();
        foreach (var document in documents)
        {
            using var source = PdfReader.Open(new MemoryStream(document), PdfDocumentOpenMode.Import);
            foreach (var page in source.Pages)
            {
                for (var copy = 0; copy < copies; copy++)
                    merged.AddPage(page);
            }
        }

        return Save(merged);
    }

    public static byte[] FromPdf(byte[] pdf, double widthMm, double heightMm, double scale)
    {
        using var form = XPdfForm.FromStream(new MemoryStream(pdf));
        using var document = new PdfDocument();
        var page = document.AddPage();
        page.Width = XUnit.FromMillimeter(widthMm);
        page.Height = XUnit.FromMillimeter(heightMm);
        var quarterTurn = form.Page.Rotate % 180 != 0;
        var visibleWidth = quarterTurn ? form.PointHeight : form.PointWidth;
        var visibleHeight = quarterTurn ? form.PointWidth : form.PointHeight;
        var fittedScale = scale * Math.Min(page.Width.Point / visibleWidth,
            page.Height.Point / visibleHeight);
        var width = visibleWidth * fittedScale;
        var height = visibleHeight * fittedScale;
        var drawWidth = form.PointWidth * fittedScale;
        var drawHeight = form.PointHeight * fittedScale;
        // PDFsharp applies /Rotate to the form, but positions it using the unrotated height.
        var y = (page.Height.Point + height) / 2 - drawHeight;
        using (var gfx = XGraphics.FromPdfPage(page))
            gfx.DrawImage(form, page.Width.Point - width, y, drawWidth, drawHeight);
        return Save(document);
    }

    /// <summary>
    /// Writes the article lines using the layout of <paramref name="kind"/>, on every page
    /// in the document.
    /// </summary>
    /// <remarks>
    /// Corners take no rotation: Ozon already hands the label over rotated, so the page arrives in the
    /// orientation it is printed in and the text only has to follow it.
    /// </remarks>
    public byte[] Overlay(byte[] pdf, IReadOnlyList<LabelArticle> articles, LabelKind kind,
        string? accountName = null, bool smallArticle = false)
    {
        var lines = BuildLines(articles, accountName);
        if (lines.Count == 0)
            return pdf;

        // Modify, because this document is the one being edited
        using var document = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Modify);
        var font = new XFont(EmbeddedLabelFontResolver.FamilyName, _options.FontSize);
        var lineHeight = _options.FontSize * 1.25;

        var layout = _options.Layouts.For(kind);
        var corner = layout.TextCorner;
        var atTop = corner is LabelTextCorner.TopLeft or LabelTextCorner.TopRight;
        var atLeft = corner is LabelTextCorner.TopLeft or LabelTextCorner.BottomLeft;
        var format = atTop
            ? (atLeft ? XStringFormats.TopLeft : XStringFormats.TopRight)
            : (atLeft ? XStringFormats.BottomLeft : XStringFormats.BottomRight);

        foreach (var page in document.Pages)
        {
            using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);

            if (!smallArticle && kind == LabelKind.OzonScanitLabel && layout.TextArea is { } area
                && area.X >= 0 && area.Y >= 0 && area.Width > 0 && area.Height > 0
                && area.X + area.Width <= page.Width.Point && area.Y + area.Height <= page.Height.Point)
            {
                DrawFittedLines(gfx, lines, area);
                continue;
            }

            if (corner == LabelTextCorner.LeftEdge)
            {
                var anchor = new XPoint(layout.MarginX, page.Height.Point / 2);
                // a quarter turn counter-clockwise: lines read upwards and stack towards the right
                gfx.RotateAtTransform(-90, anchor);
                for (var i = 0; i < lines.Count; i++)
                    gfx.DrawString(lines[i], font, XBrushes.Black, anchor.X, anchor.Y + i * lineHeight,
                        XStringFormats.TopCenter);
                continue;
            }

            var x = atLeft ? layout.MarginX : page.Width.Point - layout.MarginX;
            var edge = atTop ? layout.MarginY : page.Height.Point - layout.MarginY;

            // Anchored at the bottom the block grows upwards, so the first article keeps the outermost
            // line and the reading order stays the same in every corner.
            for (var i = 0; i < lines.Count; i++)
            {
                var y = atTop
                    ? edge + i * lineHeight
                    : edge - (lines.Count - 1 - i) * lineHeight;
                gfx.DrawString(lines[i], font, XBrushes.Black, x, y, format);
            }
        }

        return Save(document);
    }

    private static void DrawFittedLines(XGraphics gfx, IReadOnlyList<string> lines, LabelTextArea area)
    {
        const double lineSpacing = 1.1;
        const double verticalPadding = 0.5;
        var unitFont = new XFont(EmbeddedLabelFontResolver.FamilyName, 1);
        var lineHeight = unitFont.GetHeight();
        var baselineStep = lineHeight * lineSpacing;
        var ascent = (double)unitFont.CellAscent / unitFont.Metrics.UnitsPerEm;
        var fontData = GlobalFontSettings.FontResolver is EmbeddedLabelFontResolver resolver
            ? resolver.FontData
            : default;
        var glyphBounds = new LabelGlyphBounds(fontData);
        var top = double.PositiveInfinity;
        var bottom = double.NegativeInfinity;
        for (var i = 0; i < lines.Count; i++)
        {
            var (lineTop, lineBottom) = glyphBounds.MeasureLine(lines[i], unitFont) ?? (-ascent, lineHeight - ascent);
            top = Math.Min(top, i * baselineStep + lineTop);
            bottom = Math.Max(bottom, i * baselineStep + lineBottom);
        }

        var maxLineWidth = lines.Max(line => gfx.MeasureString(line, unitFont).Width);
        var blockHeight = bottom - top;
        var padding = Math.Min(verticalPadding, area.Height / 4);
        var fontSize = Math.Min(area.Width / maxLineWidth, (area.Height - 2 * padding) / blockHeight);
        var font = new XFont(EmbeddedLabelFontResolver.FamilyName, fontSize);
        var x = area.X + area.Width / 2;
        var y = area.Y + (area.Height - fontSize * blockHeight) / 2 - top * fontSize;
        for (var i = 0; i < lines.Count; i++)
            gfx.DrawString(lines[i], font, XBrushes.Black, x, y + i * baselineStep * fontSize,
                XStringFormats.BaseLineCenter);
    }

    /// <summary>
    /// Articles in posting order, quantities appended, the tail collapsed into "+N". The account name heads
    /// the block, sharing the line with a lone article.
    /// </summary>
    public IReadOnlyList<string> BuildLines(IReadOnlyList<LabelArticle> articles, string? accountName = null)
    {
        var lines = articles
            .Take(_options.MaxArticlesOnLabel)
            .Select(a => a.Quantity > 1
                ? $"{a.Article} ×{a.Quantity.ToString(CultureInfo.InvariantCulture)}"
                : a.Article)
            .ToList();

        var remaining = articles.Count - lines.Count;
        if (remaining > 0)
            lines.Add($"+{remaining.ToString(CultureInfo.InvariantCulture)}");

        if (string.IsNullOrWhiteSpace(accountName))
            return lines;

        if (lines.Count == 1)
            lines[0] = $"{accountName} · {lines[0]}";
        else
            lines.Insert(0, accountName);

        return lines;
    }

    private static byte[] Save(PdfDocument document)
    {
        using var buffer = new MemoryStream();
        document.Save(buffer, closeStream: false);
        return buffer.ToArray();
    }
}

public record LabelArticle(string Article, int Quantity);
