using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SkiaSharp;

namespace Eolent.Invoicing.Pdf;

/// <summary>One font: the bytes of its file and the typeface that measures with it.</summary>
internal sealed class PdfFont : IDisposable
{
    private PdfFont(byte[] bytes, SKTypeface typeface)
    {
        Bytes = bytes;
        Typeface = typeface;
    }

    internal byte[] Bytes { get; }

    internal SKTypeface Typeface { get; }

    // A lookup font of its own for each question: the native object is not promised to be safe for requests at once.
    internal bool Has(int codePoint)
    {
        using var font = new SKFont(Typeface);
        return font.ContainsGlyph(codePoint);
    }

    internal static PdfFont Load(byte[] bytes, string name)
    {
        using var data = SKData.CreateCopy(bytes);
        return new PdfFont(bytes, SKTypeface.FromData(data) ?? throw new InvalidOperationException($"{name} is not a font file that can be read."));
    }

    public void Dispose() => Typeface.Dispose();
}

/// <summary>The bundled fonts and those of the deployment, and which of them prints a character.</summary>
internal sealed class PdfFonts : IDisposable
{
    private readonly List<PdfFont> _regular;
    private readonly List<PdfFont> _bold;

    internal PdfFonts(IReadOnlyList<string> files)
    {
        var regular = PdfFont.Load(Bundled("NotoSans-Regular.ttf"), "NotoSans-Regular.ttf");
        var bold = PdfFont.Load(Bundled("NotoSans-Bold.ttf"), "NotoSans-Bold.ttf");
        var extra = files.Select(static f => File.Exists(f) ? PdfFont.Load(File.ReadAllBytes(f), f) : throw new InvalidOperationException($"The font file {f} of Invoicing:Pdf:FontFiles does not exist.")).ToList();

        // For bold text a bold file of the deployment comes before its regular ones.
        _regular = [regular, .. extra.OrderBy(static f => f.Typeface.IsBold)];
        _bold = [bold, .. extra.OrderByDescending(static f => f.Typeface.IsBold)];
    }

    /// <summary>The first font that has the character, or null.</summary>
    internal PdfFont? For(int codePoint, bool bold) => (bold ? _bold : _regular).FirstOrDefault(f => f.Has(codePoint));

    public void Dispose()
    {
        foreach (var font in _regular.Union(_bold))
        {
            font.Dispose();
        }
    }

    private static byte[] Bundled(string name)
    {
        using var stream = typeof(PdfFonts).Assembly.GetManifestResourceStream("Fonts/" + name) ?? throw new InvalidOperationException($"The bundled font {name} is missing.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
