using System.Collections.Generic;
using System.Linq;
using UglyToad.PdfPig;

namespace Eolent.Invoicing.Tests;

/// <summary>Reads a PDF back: the text of each page and how large the embedded fonts are.</summary>
internal static class PdfReading
{
    internal static List<string> Pages(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        return [.. document.GetPages().Select(static p => p.Text)];
    }

    internal static string Text(byte[] pdf) => string.Join('\n', Pages(pdf));

    internal static List<string> Fonts(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        return [.. document.GetPages().SelectMany(static p => p.Letters).Select(static l => l.FontName!).Distinct()];
    }
}
