using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Eolent.Invoicing.Contracts;
using SkiaSharp;

namespace Eolent.Invoicing.Pdf;

/// <summary>A piece of a line in one font.</summary>
internal readonly record struct TextRun(PdfFont Font, string Text, float Width);

/// <summary>Cleans, measures and wraps the texts of one document. Nothing here shapes text: a script that needs it (right to left, Indic and alike) is refused like a missing character, never printed wrong.</summary>
internal sealed class PdfText(PdfFonts fonts)
{
    private readonly Dictionary<(int CodePoint, bool Bold), PdfFont> _chosen = [];

    // Hebrew to Sinhala, Thai, Lao, Tibetan, Myanmar, Khmer, Mongolian, the presentation forms of Hebrew and Arabic, and the right-to-left planes: without a shaping engine their letters come out in the wrong order or
    // form.
    private static readonly (int First, int Last)[] NeedShaping =
        [(0x0590, 0x109F), (0x1780, 0x18AF), (0x1900, 0x1AAF), (0x1B00, 0x1C4F), (0xA800, 0xABFF), (0xFB1D, 0xFDFF), (0xFE70, 0xFEFE), (0x10800, 0x11FFF), (0x1E800, 0x1EFFF)];

    /// <summary>The text as it is printed: composed, with <c>\n</c> as the only line break, without what is invisible.</summary>
    internal static string Clean(string? text)
    {
        var clean = new StringBuilder();
        foreach (var rune in (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            if (rune.Value is '\n' or '\r' or 0x2028 or 0x2029)
            {
                clean.Append('\n');
            }
            else if (rune.Value == '\t')
            {
                clean.Append(' ');
            }
            else if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format) && rune.Value is not (>= 0xFE00 and <= 0xFE0F))
            {
                clean.Append(rune.ToString());
            }
        }

        return clean.ToString();
    }

    private PdfFont FontFor(Rune rune, bool bold)
    {
        if (!_chosen.TryGetValue((rune.Value, bold), out var font))
        {
            var needsShaping = NeedShaping.Any(r => rune.Value >= r.First && rune.Value <= r.Last);
            font = (needsShaping ? null : fonts.For(rune.Value, bold)) ?? throw new PdfCharacterNotSupportedException(rune.Value);
            _chosen[(rune.Value, bold)] = font;
        }

        return font;
    }

    /// <summary>The runs of one line (without a line break).</summary>
    internal List<TextRun> Runs(string text, bool bold, float size)
    {
        var runs = new List<TextRun>();
        var piece = new StringBuilder();
        PdfFont? current = null;

        void Flush()
        {
            if (current is not null && piece.Length > 0)
            {
                using var font = new SKFont(current.Typeface, size);
                var part = piece.ToString();
                runs.Add(new TextRun(current, part, font.MeasureText(part)));
                piece.Clear();
            }
        }

        foreach (var rune in text.EnumerateRunes())
        {
            var next = FontFor(rune, bold);
            if (next != current)
            {
                Flush();
                current = next;
            }

            piece.Append(rune.ToString());
        }

        Flush();
        return runs;
    }

    internal float Width(string text, bool bold, float size) => Runs(text, bold, size).Sum(static r => r.Width);

    /// <summary>The lines of a text no wider than <paramref name="width"/>: broken at spaces, and inside a word only when the word alone is too wide.</summary>
    internal List<string> Wrap(string text, bool bold, float size, float width)
    {
        var lines = new List<string>();
        foreach (var paragraph in text.Split('\n'))
        {
            var line = string.Empty;
            foreach (var word in paragraph.Split(' '))
            {
                var joined = line.Length == 0 ? word : line + " " + word;
                if (Width(joined, bold, size) <= width)
                {
                    line = joined;
                    continue;
                }

                if (line.Length > 0)
                {
                    lines.Add(line);
                }

                line = string.Empty;
                var used = 0f;
                var elements = StringInfo.GetTextElementEnumerator(word);
                while (elements.MoveNext())
                {
                    var element = elements.GetTextElement();
                    var wide = Width(element, bold, size);
                    if (line.Length > 0 && used + wide > width)
                    {
                        lines.Add(line);
                        (line, used) = (string.Empty, 0f);
                    }

                    line += element;
                    used += wide;
                }
            }

            lines.Add(line);
        }

        return lines;
    }
}
