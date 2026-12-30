using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Eolent.Invoicing.Contracts;
using SkiaSharp;

namespace Eolent.Invoicing.Pdf;

/// <summary>
/// The PDF with SkiaSharp: the layout first, then the drawing with fonts cut down to the characters the document uses. SkiaSharp's native library is built without a font subsetter and embeds a font as it is given,
/// so the subset is made here (<see cref="TrueTypeSubset"/>).
/// </summary>
internal sealed class SkiaInvoicePdfRenderer(IReadOnlyList<string> fontFiles) : IInvoicePdfRenderer, IDisposable
{
    private readonly PdfFonts _fonts = new(fontFiles);

    public byte[] Render(PrintedDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var pages = PdfLayout.Of(document, new PdfText(_fonts));
        var embedded = pages.SelectMany(static p => p.Texts).GroupBy(static t => t.Run.Font, static t => t.Run.Text).ToDictionary(static g => g.Key, Embedded);
        try
        {
            using var output = new MemoryStream();
            using (var pdf = SKDocument.CreatePdf(output, new SKDocumentPdfMetadata { Title = PdfText.Clean(document.Title) }))
            {
                using var ink = new SKPaint { Color = SKColors.Black, IsAntialias = true };
                using var grey = new SKPaint { Color = new SKColor(0xB0, 0xB0, 0xB0), StrokeWidth = 0.6f, IsStroke = true };
                foreach (var page in pages)
                {
                    var canvas = pdf.BeginPage(PdfLayout.PageWidth, PdfLayout.PageHeight);
                    foreach (var rule in page.Rules)
                    {
                        canvas.DrawLine(rule.Left, rule.Y, rule.Right, rule.Y, grey);
                    }

                    foreach (var text in page.Texts)
                    {
                        using var font = new SKFont(embedded[text.Run.Font], text.Size) { Subpixel = true, LinearMetrics = true, Hinting = SKFontHinting.None };
                        canvas.DrawText(text.Run.Text, text.X, text.Y, SKTextAlign.Left, font, ink);
                    }

                    pdf.EndPage();
                }

                pdf.Close();
            }

            return output.ToArray();
        }
        finally
        {
            foreach (var typeface in embedded.Values)
            {
                typeface.Dispose();
            }
        }
    }

    public void Dispose() => _fonts.Dispose();

    // A typeface of its own for this document, holding the outlines of the characters it prints.
    private static SKTypeface Embedded(IGrouping<PdfFont, string> texts)
    {
        using var lookup = new SKFont(texts.Key.Typeface);
        var glyphs = texts.SelectMany(t => lookup.GetGlyphs(t)).ToHashSet();
        using var data = SKData.CreateCopy(TrueTypeSubset.Of(texts.Key.Bytes, glyphs) ?? texts.Key.Bytes);
        return SKTypeface.FromData(data) ?? throw new InvalidOperationException("The subset of a font cannot be read.");
    }
}
