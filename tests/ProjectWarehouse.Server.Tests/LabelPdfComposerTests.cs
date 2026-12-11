using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Content;
using PdfSharp.Pdf.Content.Objects;
using PdfSharp.Pdf.IO;
using ProjectWarehouse.Server.Infrastructure.Labels;
using ProjectWarehouse.Server.Infrastructure.Marketplaces;

namespace ProjectWarehouse.Server.Tests;

public class LabelPdfComposerTests
{
    [Fact]
    public void Merge_KeepsIdenticalCopiesOfEachPageTogether()
    {
        using var source = new PdfDocument();
        source.AddPage().Width = XUnit.FromPoint(100);
        source.AddPage().Width = XUnit.FromPoint(150);
        using var input = new MemoryStream();
        source.Save(input, false);

        var result = LabelPdfComposer.Merge([input.ToArray()], copies: 2);

        using var output = PdfReader.Open(new MemoryStream(result), PdfDocumentOpenMode.Import);
        var widths = Enumerable.Range(0, output.PageCount).Select(i => output.Pages[i].Width.Point);
        Assert.Equal(new double[] { 100, 100, 150, 150 }, widths);
    }

    [Theory]
    [InlineData(LabelKind.OzonScanitLabel, 9, 1, 152, 18, 21, false)]
    [InlineData(LabelKind.OzonScanitLabel, 64, 1, 152, 3.8, 4.1, false)]
    [InlineData(LabelKind.OzonScanitLabel, 9, 3, 152, 3.5, 4.5, false)]
    [InlineData(LabelKind.OzonScanitLabel, 9, 1, 200, 5, 5, false)]
    [InlineData(LabelKind.OzonScanitLabel, 9, 1, 152, 5, 5, true)]
    [InlineData(LabelKind.OzonPostingLabel, 9, 1, 152, 5, 5, false)]
    public void Overlay_FitsScanitTextWhenSmallArticleIsOffAndTheAreaFits(LabelKind kind, int articleLength,
        int articleCount, double areaWidth, double minFontSize, double maxFontSize, bool smallArticle)
    {
        var options = new MarketplacesOptions();
        options.Labels.FontSize = 5;
        options.Labels.Layouts.For(kind).TextArea = new LabelTextArea
        {
            X = 8, Y = 53, Width = areaWidth, Height = 15
        };
        GlobalFontSettings.FontResolver ??= new EmbeddedLabelFontResolver(options.Labels.FontResourceName,
            NullLogger<EmbeddedLabelFontResolver>.Instance);
        var composer = new LabelPdfComposer(Options.Create(options));
        var articles = Enumerable.Repeat(new LabelArticle(new string('A', articleLength), 1), articleCount).ToArray();
        using var source = new PdfDocument();
        var page = source.AddPage();
        page.Width = XUnit.FromPoint(164.25);
        page.Height = XUnit.FromPoint(113.25);
        using var input = new MemoryStream();
        source.Save(input, false);

        var result = composer.Overlay(input.ToArray(), articles, kind, smallArticle: smallArticle);
        using var output = PdfReader.Open(new MemoryStream(result), PdfDocumentOpenMode.Import);
        var fontSizes = ContentReader.ReadContent(output.Pages[0]).OfType<COperator>()
            .Where(op => op.Name == "Tf").Select(op => Number(op.Operands[1])).Distinct();
        Assert.InRange(Assert.Single(fontSizes), minFontSize, maxFontSize);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void FromPdf_FitsVisiblePageAtRightEdgeAndVerticalCenter(int rotation)
    {
        using var source = new PdfDocument();
        var original = source.AddPage();
        original.Width = XUnit.FromPoint(rotation % 180 == 0 ? 164 : 113);
        original.Height = XUnit.FromPoint(rotation % 180 == 0 ? 113 : 164);
        original.Rotate = rotation;
        using (var gfx = XGraphics.FromPdfPage(original))
            gfx.DrawRectangle(XBrushes.Black, 0, 0, original.Width.Point, original.Height.Point);
        using var input = new MemoryStream();
        source.Save(input, false);

        var result = LabelPdfComposer.FromPdf(input.ToArray(), 58, 40, 0.92);
        using var output = PdfReader.Open(new MemoryStream(result), PdfDocumentOpenMode.Import);
        var page = output.Pages[0];
        var transform = Assert.Single(ContentReader.ReadContent(page).OfType<COperator>(), op => op.Name == "cm");
        var placement = Matrix(transform.Operands.Select(Number).ToArray());
        var forms = page.Resources.Elements.GetDictionary("/XObject")!;
        var form = forms.Elements.GetDictionary(forms.Elements.Keys.Single())!;
        var bounds = form.Elements.GetRectangle("/BBox");
        var matrix = form.Elements.GetArray("/Matrix");
        var formTransform = matrix is null ? XMatrix.Identity
            : Matrix(Enumerable.Range(0, 6).Select(i => matrix.Elements.GetReal(i)).ToArray());
        var corners = new[]
        {
            new XPoint(bounds.X1, bounds.Y1), new XPoint(bounds.X1, bounds.Y2),
            new XPoint(bounds.X2, bounds.Y1), new XPoint(bounds.X2, bounds.Y2),
        }.Select(p => placement.Transform(formTransform.Transform(p))).ToArray();
        var left = corners.Min(p => p.X);
        var right = corners.Max(p => p.X);
        var bottom = corners.Min(p => p.Y);
        var top = corners.Max(p => p.Y);

        Assert.Equal(page.Width.Point, right, 2);
        Assert.Equal(page.Height.Point / 2, (bottom + top) / 2, 2);
        Assert.Equal(page.Width.Point * 0.92, right - left, 2);
        Assert.Equal(164d / 113, (right - left) / (top - bottom), 3);
    }

    private static double Number(CObject value) => double.Parse(value.ToString()!, CultureInfo.InvariantCulture);

    private static XMatrix Matrix(double[] values) => new(values[0], values[1], values[2], values[3], values[4], values[5]);
}
