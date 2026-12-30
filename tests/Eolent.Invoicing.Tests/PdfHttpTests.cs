using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Testing;

namespace Eolent.Invoicing.Tests;

/// <summary>The PDF operations over HTTP (PRD PD1, PD2): the file, its headers and name, and what is refused.</summary>
public sealed class PdfHttpTests : IAsyncDisposable
{
    private readonly InvoicingHost _host = new();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private async Task<(JsonElement Body, string ETag)> SendAsync(HttpClient client, HttpMethod method, string url, HttpStatusCode status, object? body = null, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = InvoicingHost.Json(body);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (method == HttpMethod.Post)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString());
        }

        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{method} {url}: {(int)response.StatusCode} instead of {(int)status}: {text} {string.Join(Environment.NewLine, _host.Errors)}");
        return (text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone(), response.Headers.ETag?.Tag ?? string.Empty);
    }

    private sealed record Shop(string Seller, string Customer, string Rate);

    private sealed record Document(string Id, string Number, string Line);

    private async Task<Shop> ShopAsync(HttpClient client, string format = "{yyyy}{counter:0000}")
    {
        async Task<(string Id, string ETag)> Post(string url, object body, string? ifMatch = null)
        {
            var (read, tag) = await SendAsync(client, HttpMethod.Post, url, HttpStatusCode.Created, body, ifMatch);
            return (read.GetProperty("id").GetString()!, tag);
        }

        var sellerCompany = (await Post("/api/v1/companies", new { name = "Dodavatel Žluťoučký s.r.o.", kind = "legalEntity", country = "CZ" })).Id;
        var customer = (await Post("/api/v1/companies", new { name = "Odběratel Řehoř a.s.", kind = "legalEntity" })).Id;
        var (seller, tag) = await Post("/api/v1/sellers", new { companyId = sellerCompany, defaultCurrency = "CZK", defaultPrintLanguage = "cs" });
        var (_, seriesTag) = await SendAsync(client, HttpMethod.Post, $"/api/v1/sellers/{seller}/series", HttpStatusCode.Created, new { format, firstCounter = 1 }, tag);
        await SendAsync(client, HttpMethod.Post, $"/api/v1/sellers/{seller}/series", HttpStatusCode.Created, new { format = "CN{yyyy}{counter:000}", firstCounter = 1, documentType = "creditNote" }, seriesTag);
        var rate = (await Post("/api/v1/tax-rates", new { name = "Standard", ratePercent = 21 })).Id;
        return new Shop(seller, customer, rate);
    }

    private async Task<(string Id, string ETag, string Line)> DraftAsync(HttpClient client, Shop shop, string narration)
    {
        var (draft, tag) = await SendAsync(client, HttpMethod.Post, "/api/v1/invoices", HttpStatusCode.Created, new { sellerId = shop.Seller, customerCompanyId = shop.Customer, issueDate = "2026-11-24", currency = "EUR", conversionRate = 25 });
        var id = draft.GetProperty("id").GetString()!;
        var (withLine, lineTag) = await SendAsync(client, HttpMethod.Post, $"/api/v1/invoices/{id}/lines", HttpStatusCode.Created, new { taxRateId = shop.Rate, narration, quantity = 4, unitPrice = 25 }, tag);
        return (id, lineTag, withLine.GetProperty("lines")[0].GetProperty("id").GetString()!);
    }

    private async Task<Document> InvoiceAsync(HttpClient client, Shop shop, string narration = "Příliš žluťoučký kůň úpěl ďábelské ódy")
    {
        var (id, tag, line) = await DraftAsync(client, shop, narration);
        var (confirmed, _) = await SendAsync(client, HttpMethod.Post, $"/api/v1/invoices/{id}/confirm", HttpStatusCode.OK, ifMatch: tag);
        return new Document(id, confirmed.GetProperty("documentNumber").GetString()!, line);
    }

    private async Task<Document> CreditNoteAsync(HttpClient client, Document invoice)
    {
        var (draft, tag) = await SendAsync(client, HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/credit-notes", HttpStatusCode.Created, new { taxPointDate = "2026-11-25", reason = "Vrácené zboží", lines = new[] { new { invoiceLineId = invoice.Line, quantity = 1 } } });
        var id = draft.GetProperty("id").GetString()!;
        var (confirmed, _) = await SendAsync(client, HttpMethod.Post, $"/api/v1/credit-notes/{id}/confirm", HttpStatusCode.OK, ifMatch: tag);
        return new Document(id, confirmed.GetProperty("documentNumber").GetString()!, string.Empty);
    }

    private static async Task<byte[]> FileAsync(HttpResponseMessage response, string name)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        var disposition = response.Content.Headers.ContentDisposition!;
        Assert.Equal("attachment", disposition.DispositionType);
        Assert.Equal(name, disposition.FileNameStar ?? disposition.FileName?.Trim('"'));
        Assert.Equal("nosniff", string.Join(",", response.Headers.GetValues("X-Content-Type-Options")));
        Assert.True(response.Headers.CacheControl is { Private: true, NoStore: true });
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal("%PDF-"u8.ToArray(), bytes[..5]);
        return bytes;
    }

    private async Task RefusedAsync(HttpClient client, string url, HttpStatusCode status, string? code = null)
    {
        var (problem, _) = await SendAsync(client, HttpMethod.Get, url, status);
        if (code is not null)
        {
            Assert.Equal(code, problem.GetProperty("code").GetString());
        }
    }

    [Fact]
    [Trait("requirement", "PD1")]
    public async Task A_confirmed_invoice_and_its_credit_note_are_downloaded_as_files_that_are_not_cached_and_say_what_the_print_says()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var invoice = await InvoiceAsync(client, await ShopAsync(client));
        var note = await CreditNoteAsync(client, invoice);

        var text = PdfReading.Text(await FileAsync(await client.GetAsync($"/api/v1/invoices/{invoice.Id}/pdf"), invoice.Number + ".pdf"));
        foreach (var expected in new[] { "Faktura " + invoice.Number, "Dodavatel Žluťoučký s.r.o.", "Odběratel Řehoř a.s.", "Příliš žluťoučký kůň úpěl ďábelské ódy", "Celkem k úhradě: 121.00 EUR", "V účetní měně: 3 025.00 (× 25)", "1 / 1" })
        {
            Assert.Contains(expected, text, StringComparison.Ordinal);
        }

        var credited = PdfReading.Text(await FileAsync(await client.GetAsync($"/api/v1/credit-notes/{note.Id}/pdf"), note.Number + ".pdf"));
        foreach (var expected in new[] { "Opravný daňový doklad " + note.Number, "Opravovaná faktura:", invoice.Number, "Důvod opravy:", "Vrácené zboží", "Celkový rozdíl: -30.25 EUR", "Směnný kurz: 25", "V účetní měně: CZK", "-756.25" })
        {
            Assert.Contains(expected, credited, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("Splatnost", credited, StringComparison.Ordinal);

        // A reader may download it; the file is made again on every request.
        await FileAsync(await _host.Client(InvoicingHost.Reader).GetAsync($"/api/v1/invoices/{invoice.Id}/pdf"), invoice.Number + ".pdf");
    }

    [Fact]
    [Trait("requirement", "PD1")]
    public async Task The_file_name_is_the_document_number_with_what_a_file_system_refuses_replaced()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var invoice = await InvoiceAsync(client, await ShopAsync(client, "FA Ž/{yyyy}:\"*?<>|\\;{counter:0000}"));
        Assert.Equal("FA Ž/2026:\"*?<>|\\;0001", invoice.Number);

        await FileAsync(await client.GetAsync($"/api/v1/invoices/{invoice.Id}/pdf"), "FA Ž-2026--------;0001.pdf");
    }

    [Fact]
    [Trait("requirement", "PD1")]
    public async Task A_draft_another_tenant_and_a_caller_without_the_permission_get_no_file()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var shop = await ShopAsync(client);
        var invoice = await InvoiceAsync(client, shop);
        var note = await CreditNoteAsync(client, invoice);
        var (draft, _, _) = await DraftAsync(client, shop, "Work");
        var (noteDraft, _) = await SendAsync(client, HttpMethod.Post, $"/api/v1/invoices/{invoice.Id}/credit-notes", HttpStatusCode.Created, new { taxPointDate = "2026-11-25", reason = "r" });

        await RefusedAsync(client, $"/api/v1/invoices/{draft}/pdf", HttpStatusCode.Conflict, "Invoicing.Invoice.NotConfirmed");
        await RefusedAsync(client, $"/api/v1/credit-notes/{noteDraft.GetProperty("id").GetString()}/pdf", HttpStatusCode.Conflict, "Invoicing.CreditNote.NotConfirmed");

        var beta = _host.Client(ConformanceFixture.UserB.Subject, ConformanceFixture.TenantB);
        await RefusedAsync(beta, $"/api/v1/invoices/{invoice.Id}/pdf", HttpStatusCode.NotFound);
        await RefusedAsync(beta, $"/api/v1/credit-notes/{note.Id}/pdf", HttpStatusCode.NotFound);
        await RefusedAsync(client, $"/api/v1/invoices/{note.Id}/pdf", HttpStatusCode.NotFound);
        await RefusedAsync(client, "/api/v1/credit-notes/not-an-id/pdf", HttpStatusCode.NotFound);

        await RefusedAsync(_host.Client(InvoicingHost.CreditWriter), $"/api/v1/invoices/{invoice.Id}/pdf", HttpStatusCode.Forbidden);
        await RefusedAsync(_host.Client(InvoicingHost.InvoiceStaff), $"/api/v1/credit-notes/{note.Id}/pdf", HttpStatusCode.Forbidden);
    }

    [Fact]
    [Trait("requirement", "PD2")]
    public async Task A_document_with_a_character_no_font_has_is_refused_and_not_printed_with_gaps()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var invoice = await InvoiceAsync(client, await ShopAsync(client), "Tea 茶");

        var (problem, _) = await SendAsync(client, HttpMethod.Get, $"/api/v1/invoices/{invoice.Id}/pdf", HttpStatusCode.Conflict);

        Assert.Equal("Invoicing.Pdf.CharacterNotSupported", problem.GetProperty("code").GetString());
        Assert.Contains("U+8336", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("requirement", "PD1")]
    public async Task An_application_without_the_PDF_package_says_that_it_has_none()
    {
        await using var without = new InvoicingHost(pdf: false);
        var client = without.Client(InvoicingHost.Admin);
        var invoice = await InvoiceAsync(client, await ShopAsync(client));
        var note = await CreditNoteAsync(client, invoice);

        foreach (var url in new[] { $"/api/v1/invoices/{invoice.Id}/pdf", $"/api/v1/credit-notes/{note.Id}/pdf" })
        {
            using var response = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("Invoicing.Pdf.NotAvailable", (await InvoicingHost.ReadAsync(response)).GetProperty("code").GetString());
        }
    }
}
