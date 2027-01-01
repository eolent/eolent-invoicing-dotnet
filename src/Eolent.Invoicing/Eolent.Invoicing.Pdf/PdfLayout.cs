using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Invoicing.Contracts;

namespace Eolent.Invoicing.Pdf;

/// <summary>A run of text at its place: the left end of its baseline, in points from the top left of the page.</summary>
internal readonly record struct PlacedText(float X, float Y, float Size, TextRun Run);

/// <summary>A horizontal rule.</summary>
internal readonly record struct PlacedRule(float Left, float Right, float Y);

/// <summary>What one page holds.</summary>
internal sealed class PdfPage
{
    internal List<PlacedText> Texts { get; } = [];

    internal List<PlacedRule> Rules { get; } = [];
}

/// <summary>Places the blocks of a document on A4 pages: what does not fit goes to the next page, a table repeats its column titles there, and every page says which of how many it is.</summary>
internal sealed class PdfLayout
{
    internal const float PageWidth = 595f;
    internal const float PageHeight = 842f;
    private const float Margin = 42f;
    private const float Content = PageWidth - (2 * Margin);
    private const float Bottom = PageHeight - 56f;
    private const float Size = 9.5f;
    private const float Gap = 10f;
    private const float Pad = 4f;

    private readonly PdfText _text;
    private readonly List<PdfPage> _pages = [];
    private readonly string _title;
    private float _y;

    private PdfLayout(PdfText text, string title)
    {
        _text = text;
        _title = title;
        NewPage();
    }

    private PdfPage Page => _pages[^1];

    private static float LineHeight(float size) => size * 1.4f;

    internal static List<PdfPage> Of(PrintedDocument document, PdfText text)
    {
        var layout = new PdfLayout(text, PdfText.Clean(document.Title));
        layout.Paragraph(layout._title, bold: true, 16f);
        layout._y += Gap;
        foreach (var block in document.Blocks)
        {
            switch (block)
            {
                case PrintedParties parties:
                    layout.Parties(parties);
                    break;
                case PrintedFacts facts:
                    layout.Facts(facts);
                    break;
                case PrintedTable table:
                    layout.Table(table);
                    break;
                case PrintedText paragraph:
                    layout.Styled(paragraph);
                    break;
                default:
                    throw new ArgumentException($"A printed block of type {block.GetType().Name} is not known.", nameof(document));
            }
        }

        layout.Number();
        return layout._pages;
    }

    private void NewPage()
    {
        _pages.Add(new PdfPage());
        _y = Margin;

        // A page after the first says whose page it is.
        if (_pages.Count > 1)
        {
            Place(Margin, _y + 8f, _title, bold: false, 8f);
            _y += 20f;
        }
    }

    private void Need(float height)
    {
        if (_y + height > Bottom)
        {
            NewPage();
        }
    }

    private void Place(float x, float baseline, string line, bool bold, float size)
    {
        foreach (var run in _text.Runs(line, bold, size))
        {
            Page.Texts.Add(new PlacedText(x, baseline, size, run));
            x += run.Width;
        }
    }

    // Writes lines from the current place down, going on to new pages.
    private void Paragraph(string text, bool bold, float size, float x = Margin, float width = Content)
    {
        foreach (var line in _text.Wrap(PdfText.Clean(text), bold, size, width))
        {
            Need(LineHeight(size));
            Place(x, _y + size, line, bold, size);
            _y += LineHeight(size);
        }
    }

    private void Styled(PrintedText text)
    {
        var (bold, size) = text.Style switch
        {
            PrintedTextStyle.Strong => (true, Size),
            PrintedTextStyle.Heading => (true, 11f),
            PrintedTextStyle.Total => (true, 13f),
            _ => (false, Size),
        };

        // A heading does not stay alone at the foot of a page.
        if (text.Style == PrintedTextStyle.Heading)
        {
            _y += Pad;
            Need(70f);
        }

        Paragraph(text.Text, bold, size);
        _y += text.Style == PrintedTextStyle.Total ? Gap : Pad;
    }

    private void Parties(PrintedParties block)
    {
        if (block.Parties.Count == 0)
        {
            return;
        }

        var width = (Content - (Gap * (block.Parties.Count - 1))) / block.Parties.Count;
        var columns = block.Parties.Select(party => new[] { (Text: party.Caption, Bold: false, Size: 8.5f), (Text: party.Name, Bold: true, Size: 11f) }
            .Concat(party.Lines.Select(static l => (Text: l, Bold: false, Size: PdfLayout.Size)))
            .SelectMany(part => _text.Wrap(PdfText.Clean(part.Text), part.Bold, part.Size, width).Select(line => (Text: line, part.Bold, part.Size)))
            .ToList()).ToList();

        // The columns run side by side, row by row, so a very long name or address goes on to the next page like any text.
        for (var row = 0; row < columns.Max(static c => c.Count); row++)
        {
            var height = LineHeight(columns.Max(c => row < c.Count ? c[row].Size : 0f));
            Need(height);
            for (var i = 0; i < columns.Count; i++)
            {
                if (row < columns[i].Count)
                {
                    var (line, bold, size) = columns[i][row];
                    Place(Margin + (i * (width + Gap)), _y + size, line, bold, size);
                }
            }

            _y += height;
        }

        _y += Gap;
    }

    private void Facts(PrintedFacts block)
    {
        if (block.Facts.Count == 0)
        {
            return;
        }

        var labels = block.Facts.Select(static f => PdfText.Clean(f.Label) + ":").ToList();
        var column = Math.Min(Content * 0.4f, labels.Max(l => _text.Width(l, false, Size)) + 12f);
        for (var i = 0; i < labels.Count; i++)
        {
            var left = _text.Wrap(labels[i], false, Size, column - 6f);
            var right = _text.Wrap(PdfText.Clean(block.Facts[i].Value), true, Size, Content - column);
            for (var row = 0; row < Math.Max(left.Count, right.Count); row++)
            {
                Need(LineHeight(Size));
                if (row < left.Count)
                {
                    Place(Margin, _y + Size, left[row], false, Size);
                }

                if (row < right.Count)
                {
                    Place(Margin + column, _y + Size, right[row], true, Size);
                }

                _y += LineHeight(Size);
            }
        }

        _y += Gap;
    }

    private void Table(PrintedTable table)
    {
        var (size, widths) = Columns(table);
        var height = LineHeight(size);
        var titles = table.Columns.Select((c, i) => _text.Wrap(PdfText.Clean(c.Title), true, size, widths[i] - (2 * Pad))).ToList();
        var titleHeight = (titles.Max(static t => t.Count) * height) + Pad;
        var rows = table.Rows.Select(row => table.Columns.Select((c, i) => _text.Wrap(PdfText.Clean(row[i]), false, size, widths[i] - (2 * Pad))).ToList()).ToList();

        void Cells(List<List<string>> cells, bool bold, int first, int count)
        {
            var x = Margin;
            for (var i = 0; i < widths.Length; i++)
            {
                for (var line = 0; line < count && first + line < cells[i].Count; line++)
                {
                    var text = cells[i][first + line];
                    var left = table.Columns[i].IsNumber ? x + widths[i] - Pad - _text.Width(text, bold, size) : x + Pad;
                    Place(left, _y + (line * height) + size, text, bold, size);
                }

                x += widths[i];
            }
        }

        void Titles()
        {
            Cells(titles, true, 0, titles.Max(static t => t.Count));
            _y += titleHeight;
            Page.Rules.Add(new PlacedRule(Margin, Margin + Content, _y - 2f));
        }

        // The titles never stand without a row below them.
        Need(titleHeight + (rows.Count > 0 ? height + Pad : 0f));
        Titles();
        foreach (var row in rows)
        {
            var lines = row.Max(static c => c.Count);
            var needed = (lines * height) + Pad;

            // A row is kept on one page unless no page can hold it.
            if (_y + needed > Bottom && needed <= Bottom - Margin - 20f - titleHeight)
            {
                NewPage();
                Titles();
            }

            var done = 0;
            while (done < lines)
            {
                var fit = (int)((Bottom - _y - Pad) / height);
                if (fit < 1)
                {
                    NewPage();
                    Titles();
                    continue;
                }

                var count = Math.Min(fit, lines - done);
                Cells(row, false, done, count);
                _y += (count * height) + Pad;
                done += count;
            }

            Page.Rules.Add(new PlacedRule(Margin, Margin + Content, _y - 2f));
        }

        _y += Gap;
    }

    // A column is as wide as its widest number or text; its title wraps between words when there is no room. The growing column takes the rest. Large numbers make the letters smaller before the columns overlap.
    private (float Size, float[] Widths) Columns(PrintedTable table)
    {
        for (var size = 9f; ; size -= 0.5f)
        {
            var widths = table.Columns.Select((column, i) =>
            {
                var words = PdfText.Clean(column.Title).Split(' ', '\n').Select(w => _text.Width(w, true, size));
                var cells = column.Grows ? [] : table.Rows.Select(row => _text.Width(PdfText.Clean(row[i]), false, size));
                return words.Concat(cells).DefaultIfEmpty(0f).Max() + (2 * Pad);
            }).ToArray();
            var free = Content - widths.Sum();
            var growing = table.Columns.Count(static c => c.Grows);
            var least = growing * 110f;
            if (free >= least || size <= 5f)
            {
                // A title stays on one line while the growing column keeps room enough.
                for (var i = 0; i < widths.Length; i++)
                {
                    var whole = _text.Width(PdfText.Clean(table.Columns[i].Title).Replace('\n', ' '), true, size) + (2 * Pad);
                    if (!table.Columns[i].Grows && whole > widths[i] && free - (whole - widths[i]) >= growing * 180f)
                    {
                        free -= whole - widths[i];
                        widths[i] = whole;
                    }
                }

                var share = growing > 0 ? growing : widths.Length;
                for (var i = 0; i < widths.Length; i++)
                {
                    if (growing == 0 || table.Columns[i].Grows)
                    {
                        widths[i] += free / share;
                    }
                }

                return (size, widths);
            }
        }
    }

    private void Number()
    {
        for (var i = 0; i < _pages.Count; i++)
        {
            var label = $"{i + 1} / {_pages.Count}";
            var x = (PageWidth - _text.Width(label, false, 8f)) / 2;
            foreach (var run in _text.Runs(label, false, 8f))
            {
                _pages[i].Texts.Add(new PlacedText(x, PageHeight - 30f, 8f, run));
                x += run.Width;
            }
        }
    }
}
