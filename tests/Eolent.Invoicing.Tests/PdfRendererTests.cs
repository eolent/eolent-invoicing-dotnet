using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Eolent.Invoicing.Api;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Pdf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.Tests;

/// <summary>The layout and the fonts of the PDF package (PRD PD2).</summary>
public sealed class PdfRendererTests
{
    private static IInvoicePdfRenderer Renderer(params string[] fontFiles)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(fontFiles.Select(static (f, i) => KeyValuePair.Create($"Invoicing:Pdf:FontFiles:{i}", (string?)f))).Build();
        return new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddEolentInvoicingPdf().BuildServiceProvider().GetRequiredService<IInvoicePdfRenderer>();
    }

    private static PrintedDocument Document(params PrintedBlock[] blocks) => new("cs", "Faktura 20260001", blocks);

    private static PrintedTable Lines(int count) => new(
        [new("Popis", Grows: true), new("Množství", IsNumber: true), new("Celkem", IsNumber: true)],
        [.. Enumerable.Range(1, count).Select(static i => (IReadOnlyList<string>)[$"Položka {i:000} " + (i % 10 == 0 ? new string('x', 200) : "služba"), "1", $"{i}.00"])]);

    [Fact]
    [Trait("requirement", "PD2")]
    public void A_long_document_continues_on_further_pages_with_the_column_titles_repeated_and_page_numbers()
    {
        var pages = PdfReading.Pages(Renderer().Render(Document(Lines(120), new PrintedText("Celkem k úhradě: 7 260.00 CZK", PrintedTextStyle.Total))));

        Assert.True(pages.Count >= 3, $"{pages.Count} pages");
        foreach (var (page, i) in pages.Select(static (p, i) => (p, i)))
        {
            Assert.Contains("Popis", page, StringComparison.Ordinal);
            Assert.Contains("Množství", page, StringComparison.Ordinal);
            Assert.Contains($"{i + 1} / {pages.Count}", page, StringComparison.Ordinal);
            Assert.Contains("Faktura 20260001", page, StringComparison.Ordinal);
        }

        var all = string.Concat(pages);
        Assert.All(Enumerable.Range(1, 120), i => Assert.Contains($"Položka {i:000}", all, StringComparison.Ordinal));
        Assert.Contains("Celkem k úhradě: 7 260.00 CZK", pages[^1], StringComparison.Ordinal);

        // A word with no space is broken, not cut off.
        Assert.Equal(12 * 200, all.Count(static c => c == 'x'));
    }

    [Fact]
    [Trait("requirement", "PD2")]
    public void A_text_longer_than_a_page_and_a_cell_longer_than_a_page_are_printed_whole()
    {
        var note = string.Join('\n', Enumerable.Range(1, 90).Select(static i => $"řádek {i:00}"));
        var cell = string.Join('\n', Enumerable.Range(1, 90).Select(static i => $"bod {i:00}"));

        var all = PdfReading.Text(Renderer().Render(Document(new PrintedTable([new("Popis", Grows: true)], [[cell]]), new PrintedText(note))));

        Assert.All(Enumerable.Range(1, 90), i => Assert.Contains($"řádek {i:00}", all, StringComparison.Ordinal));
        Assert.All(Enumerable.Range(1, 90), i => Assert.Contains($"bod {i:00}", all, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("requirement", "PD2")]
    public void The_font_is_embedded_as_a_subset_and_Greek_and_Cyrillic_are_printed()
    {
        var pdf = Renderer().Render(Document(new PrintedText("Ελληνικά Кириллица Zürich łódź ğ"), new PrintedText("tučně", PrintedTextStyle.Strong)));

        Assert.Contains("Ελληνικά Кириллица Zürich łódź ğ", PdfReading.Text(pdf), StringComparison.Ordinal);
        Assert.All(PdfReading.Fonts(pdf), static name => Assert.Matches("^[A-Z]{6}\\+NotoSans", name));
        // The two font files are 620 kB each.
        Assert.InRange(pdf.Length, 1_000, 150_000);
    }

    [Theory]
    [Trait("requirement", "PD2")]
    [InlineData("\u8336", 0x8336)]
    [InlineData("\U0001F600", 0x1F600)]
    [InlineData("שלום", 0x05E9)]
    [InlineData("مرحبا", 0x0645)]
    [InlineData("क", 0x0915)]
    public void A_character_no_font_has_or_that_needs_shaping_is_refused(string text, int codePoint)
        => Assert.Equal(codePoint, Assert.Throws<PdfCharacterNotSupportedException>(() => Renderer().Render(Document(new PrintedText("a " + text)))).CodePoint);

    [Fact]
    [Trait("requirement", "PD2")]
    public void Composed_and_invisible_characters_do_not_make_a_document_refused()
    {
        // A decomposed r with a caron, a soft hyphen, a zero width space, a byte order mark and a tab.
        var text = PdfReading.Text(Renderer().Render(Document(new PrintedText("R\u030cehor\u030c\u00ad\u200b\ufeff\ta\r\nb"))));

        Assert.Contains("Řehoř a", text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("requirement", "PD2")]
    public void The_words_of_every_released_print_language_can_be_printed_with_the_bundled_font()
    {
        var renderer = Renderer();
        Assert.All(InvoicePrintLabels.ReleasedCultures, culture =>
            Assert.NotEmpty(renderer.Render(Document([.. InvoicePrintLabels.Tables[culture].Values.Select(static v => new PrintedText(v)), .. InvoicePrintLabels.Tables[culture].Values.Select(static v => new PrintedText(v, PrintedTextStyle.Strong))]))));
    }

    [Fact]
    [Trait("requirement", "PD2")]
    public void A_font_file_of_the_deployment_prints_what_the_bundled_font_does_not_have()
    {
        var file = Path.Combine(Path.GetTempPath(), $"eolent-test-{Guid.NewGuid():N}.ttf");
        File.WriteAllBytes(file, FontWithOnly(0xE000));
        try
        {
            var document = Document(new PrintedText("A \ue000"));
            Assert.Throws<PdfCharacterNotSupportedException>(() => Renderer().Render(document));

            var pdf = Renderer(file).Render(document);

            Assert.Contains("\ue000", PdfReading.Text(pdf), StringComparison.Ordinal);
            Assert.InRange(pdf.Length, 1_000, 150_000);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    [Trait("requirement", "PD2")]
    public void A_font_file_that_is_missing_or_is_no_font_stops_the_application_with_its_name()
    {
        var missing = Assert.Throws<InvalidOperationException>(() => Renderer("no-such-font.ttf"));
        Assert.Contains("no-such-font.ttf", missing.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => Renderer(typeof(PdfRendererTests).Assembly.Location));
    }

    // The bundled Noto Sans with another character map, which names one code point of the private use area and gives it the outline of the letter A. Readers of fonts do not check the checksums.
    private static byte[] FontWithOnly(ushort codePoint)
    {
        using var stream = typeof(InvoicingPdfOptions).Assembly.GetManifestResourceStream("Fonts/NotoSans-Regular.ttf")!;
        var copy = new MemoryStream();
        stream.CopyTo(copy);
        var font = copy.ToArray();
        using var typeface = SkiaSharp.SKTypeface.FromData(SkiaSharp.SKData.CreateCopy(font));
        using var lookup = new SkiaSharp.SKFont(typeface);
        var glyph = lookup.GetGlyphs("A")[0];

        // A cmap with one subtable of format 4: the segment of the code point and the closing segment.
        ushort[] values = [0, 1, 3, 1, 0, 12, 4, 32, 0, 4, 4, 1, 0, codePoint, 0xFFFF, 0, codePoint, 0xFFFF, (ushort)(glyph - codePoint), 1, 0, 0];
        var cmap = new byte[values.Length * 2];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(i * 2), values[i]);
        }

        var at = (font.Length + 3) & ~3;
        var changed = new byte[at + cmap.Length];
        font.CopyTo(changed, 0);
        cmap.CopyTo(changed, at);
        for (var i = 0; i < BinaryPrimitives.ReadUInt16BigEndian(changed.AsSpan(4)); i++)
        {
            var record = 12 + (16 * i);
            if (Encoding.ASCII.GetString(changed, record, 4) == "cmap")
            {
                BinaryPrimitives.WriteUInt32BigEndian(changed.AsSpan(record + 8), (uint)at);
                BinaryPrimitives.WriteUInt32BigEndian(changed.AsSpan(record + 12), (uint)cmap.Length);
            }
        }

        return changed;
    }
}
