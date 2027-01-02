using System.Linq;
using System.Threading.Tasks;
using Eolent.Invoicing.Api;
using Eolent.Invoicing.Application;
using Fixture = Eolent.Invoicing.Tests.ServiceTests.Fixture;

namespace Eolent.Invoicing.Tests;

/// <summary>The words of the printed invoice: every language of the platform has a complete table, and only a language that has been read prints in it (the languages plan, step L6).</summary>
public sealed class InvoicePrintLabelsTests
{
    private static readonly string[] Languages = ["en", "cs", "de", "es", "fr", "it", "pt-BR", "pl", "nl", "sk", "ja", "zh-Hans"];

    [Fact]
    [Trait("requirement", "I11")]
    public void Every_language_of_the_platform_has_a_table_with_exactly_the_words_of_English()
    {
        Assert.Equal(Languages.Order(), InvoicePrintLabels.Tables.Keys.Order());
        var english = InvoicePrintLabels.Tables["en"].Keys.Order().ToList();
        foreach (var (language, table) in InvoicePrintLabels.Tables)
        {
            Assert.True(english.SequenceEqual(table.Keys.Order()), $"the table of {language}");
            Assert.DoesNotContain(table.Values, static v => string.IsNullOrWhiteSpace(v));
        }
    }

    [Theory]
    [Trait("requirement", "I11")]
    [InlineData("cs-CZ", "cs")]
    [InlineData("DE_at", "de")]
    [InlineData("pt", "pt-BR")]
    [InlineData("pt-PT", "pt-BR")]
    [InlineData("zh", "zh-Hans")]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("zh-Hans-CN", "zh-Hans")]
    [InlineData("zh-Hans-HK", "zh-Hans")]
    [InlineData("zh-Hans-TW", "zh-Hans")]
    [InlineData("zh-Hant-HK", null)]
    [InlineData("zh-TW", null)]
    [InlineData("zh-Hant", null)]
    [InlineData("ru", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_language_of_the_list_is_matched_like_a_browser_language(string? tag, string? expected) => Assert.Equal(expected, InvoicePrintLabels.Supported(tag));

    [Fact]
    [Trait("requirement", "I11")]
    public void A_released_language_prints_in_its_own_words_and_every_other_one_in_English()
    {
        Assert.Equal(("cs", "Faktura"), (InvoicePrintLabels.ForTag("cs-CZ").Code, InvoicePrintLabels.ForTag("cs-CZ").Labels["title"]));
        foreach (var held in Languages.Except(InvoicePrintLabels.ReleasedCultures))
        {
            var (code, words) = InvoicePrintLabels.ForTag(held);
            Assert.Equal("en", code);
            Assert.Same(InvoicePrintLabels.Tables["en"], words);
        }

        Assert.Equal("en", InvoicePrintLabels.ForTag(null).Code);
        Assert.Equal("en", InvoicePrintLabels.ForTag("ru").Code);
        Assert.All(InvoicePrintLabels.ReleasedCultures, static c => Assert.True(InvoicePrintLabels.Tables.ContainsKey(c)));
        Assert.Contains("cs", InvoicePrintLabels.ReleasedCultures);
        Assert.Contains("en", InvoicePrintLabels.ReleasedCultures);
    }

    [Theory]
    [Trait("requirement", "I11")]
    [InlineData("de-DE", "en", "Invoice ")]
    [InlineData("zh-TW", "en", "Invoice ")]
    [InlineData("ja", "en", "Invoice ")]
    [InlineData("CS", "cs", "Faktura ")]
    public async Task A_confirmed_invoice_prints_in_a_released_language_and_in_English_when_the_language_is_held(string language, string lang, string title)
    {
        var f = new Fixture();
        var invoice = await f.ConfirmedAsync();
        // The page is in the language the document keeps (PRD IS1).
        var (code, words) = InvoicePrintLabels.ForTag(language);
        invoice.Snapshot = DocumentCopies.Write(DocumentCopies.Read(invoice.Snapshot!) with { Language = code, Labels = words });
        var page = InvoicePrint.Render(invoice);
        Assert.Contains($"<html lang=\"{lang}\">", page, System.StringComparison.Ordinal);
        Assert.Contains(title + invoice.DocumentNumber, page, System.StringComparison.Ordinal);
    }
}
