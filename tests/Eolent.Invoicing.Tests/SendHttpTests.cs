using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Testing;

namespace Eolent.Invoicing.Tests;

#pragma warning disable CA1861 // The arrays are the values of single requests and assertions.

/// <summary>Sending by e-mail over HTTP (PRD PD3 to PD5): what is sent and to whom, what is refused, and the traces. The database and the mail module are in the data contract.</summary>
public sealed class SendHttpTests : IAsyncDisposable
{
    // A credit note is issued today, and its number starts with that year.
    private static readonly int ThisYear = DateTime.UtcNow.Year;

    private readonly InvoicingHost _host = new();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private sealed record Documents(string Invoice, string Number, string Note, string Customer, string Draft, string NoteDraft);

    private static HttpRequestMessage Request(HttpMethod method, string url, object? body = null, string? ifMatch = null, string? key = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = InvoicingHost.Json(body);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        return request;
    }

    private async Task<(JsonElement Body, string ETag)> ExpectAsync(HttpClient client, HttpRequestMessage request, HttpStatusCode status)
    {
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{request.Method} {request.RequestUri}: {(int)response.StatusCode} instead of {(int)status}: {text} {string.Join(Environment.NewLine, _host.Errors)}");
        return (text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone(), response.Headers.ETag?.Tag ?? string.Empty);
    }

    private static HttpRequestMessage Send(string url, object? body = null, string? key = null) => Request(HttpMethod.Post, url + "/actions/send", body, key: key ?? Guid.NewGuid().ToString());

    private async Task<Documents> SetUpAsync(InvoicingHost host, string? sellerEmail = "office@seller.test")
    {
        var client = host.Client(InvoicingHost.Admin);
        async Task<(string Id, string ETag)> Post(string url, object body, string? ifMatch = null, HttpStatusCode status = HttpStatusCode.Created)
        {
            var (read, tag) = await ExpectAsync(client, Request(HttpMethod.Post, url, body, ifMatch, Guid.NewGuid().ToString()), status);
            return (read.GetProperty("id").GetString()!, tag);
        }

        var sellerCompany = (await Post("/api/v1/companies", new { name = "Seller Ltd", kind = "legalEntity", country = "CZ", email = sellerEmail })).Id;
        var customer = (await Post("/api/v1/companies", new { name = "Customer Ltd", kind = "legalEntity" })).Id;
        var (seller, tag) = await Post("/api/v1/sellers", new { companyId = sellerCompany, defaultCurrency = "CZK", defaultPrintLanguage = "cs" });
        var (_, seriesTag) = await ExpectAsync(client, Request(HttpMethod.Post, $"/api/v1/sellers/{seller}/series", new { format = "{yyyy}{counter:0000}", firstCounter = 1 }, tag, "s1"), HttpStatusCode.Created);
        await ExpectAsync(client, Request(HttpMethod.Post, $"/api/v1/sellers/{seller}/series", new { format = "CN{yyyy}{counter:000}", firstCounter = 1, documentType = "creditNote" }, seriesTag, "s2"), HttpStatusCode.Created);
        var rate = (await Post("/api/v1/tax-rates", new { name = "Standard", ratePercent = 21 })).Id;

        async Task<(string Id, string ETag)> Draft()
        {
            var (id, etag) = await Post("/api/v1/invoices", new { sellerId = seller, customerCompanyId = customer, issueDate = "2026-11-24" });
            var (_, lineTag) = await ExpectAsync(client, Request(HttpMethod.Post, $"/api/v1/invoices/{id}/lines", new { taxRateId = rate, narration = "Work", quantity = 4, unitPrice = 25 }, etag, Guid.NewGuid().ToString()), HttpStatusCode.Created);
            return (id, lineTag);
        }

        var (invoice, invoiceTag) = await Draft();
        var (confirmed, _) = await ExpectAsync(client, Request(HttpMethod.Post, $"/api/v1/invoices/{invoice}/confirm", ifMatch: invoiceTag, key: "c1"), HttpStatusCode.OK);
        var line = confirmed.GetProperty("lines")[0].GetProperty("id").GetString();
        var (note, noteTag) = await Post($"/api/v1/invoices/{invoice}/credit-notes", new { taxPointDate = "2026-11-25", reason = "Returned", lines = new[] { new { invoiceLineId = line, quantity = 1 } } });
        await ExpectAsync(client, Request(HttpMethod.Post, $"/api/v1/credit-notes/{note}/confirm", ifMatch: noteTag, key: "c2"), HttpStatusCode.OK);
        var noteDraft = (await Post($"/api/v1/invoices/{invoice}/credit-notes", new { taxPointDate = "2026-11-25", reason = "r" })).Id;
        var draft = (await Draft()).Id;
        return new Documents(invoice, confirmed.GetProperty("documentNumber").GetString()!, note, customer, draft, noteDraft);
    }

    private static List<string> Recipients(JsonElement send) => [.. send.GetProperty("recipients").EnumerateArray().Select(static r => r.GetString()!)];

    [Fact]
    [Trait("requirement", "PD3")]
    [Trait("requirement", "PD4")]
    public async Task A_confirmed_document_is_sent_with_its_PDF_in_its_language_and_leaves_a_trace()
    {
        var documents = await SetUpAsync(_host);
        var client = _host.Client(InvoicingHost.Admin);
        await ExpectAsync(client, Request(HttpMethod.Put, $"/api/v1/customers/{documents.Customer}/invoicing-settings", new { invoicingEmail = "billing@customer.test" }), HttpStatusCode.OK);
        var url = $"/api/v1/invoices/{documents.Invoice}";
        var (before, version) = await ExpectAsync(client, Request(HttpMethod.Get, url), HttpStatusCode.OK);

        // No body: to the customer's invoicing e-mail. The same key again sends nothing more.
        var (send, _) = await ExpectAsync(client, Send(url, key: "one"), HttpStatusCode.Accepted);
        var (repeat, _) = await ExpectAsync(client, Send(url, key: "one"), HttpStatusCode.Accepted);
        Assert.Equal(send.GetProperty("id").GetString(), repeat.GetProperty("id").GetString());

        var mail = Assert.Single(_host.Mail.Queued);
        Assert.Equal(["billing@customer.test"], mail.To);
        Assert.Equal("office@seller.test", mail.ReplyTo);
        Assert.Equal($"Faktura {documents.Number} od Seller Ltd", mail.Subject);
        Assert.Equal($"V příloze posíláme fakturu {documents.Number} od Seller Ltd.", mail.Text);
        Assert.Equal("invoicing:send:" + send.GetProperty("id").GetString(), mail.Key);
        var file = Assert.Single(mail.Attachments!);
        Assert.Equal(documents.Number + ".pdf", file.Name);
        Assert.Contains("Faktura " + documents.Number, PdfReading.Text(file.Content), StringComparison.Ordinal);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(file.Content)), send.GetProperty("pdfSha256").GetString());
        Assert.Equal(("queued", documents.Invoice), (send.GetProperty("status").GetString(), send.GetProperty("invoiceId").GetString()));
        Assert.NotEqual(Guid.Empty, send.GetProperty("sentBy").GetGuid());

        var (sends, _) = await ExpectAsync(client, Request(HttpMethod.Get, url + "/sends"), HttpStatusCode.OK);
        Assert.Equal(send.GetProperty("id").GetString(), Assert.Single(sends.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());

        // The document does not change.
        var (after, unchanged) = await ExpectAsync(client, Request(HttpMethod.Get, url), HttpStatusCode.OK);
        Assert.Equal((version, before.GetProperty("updatedAt").GetString()), (unchanged, after.GetProperty("updatedAt").GetString()));

        // A credit note, to given addresses, with a message before the standard text.
        var noteUrl = $"/api/v1/credit-notes/{documents.Note}";
        var (noteSend, _) = await ExpectAsync(client, Send(noteUrl, new { recipients = new[] { " a@b.test ", "A@B.TEST", "c@d.test" }, message = "Dobrý den,\nposíláme opravu." }), HttpStatusCode.Accepted);
        Assert.Equal(["a@b.test", "c@d.test"], Recipients(noteSend));
        var second = _host.Mail.Queued[1];
        Assert.StartsWith($"Opravný daňový doklad CN{ThisYear}001 od Seller Ltd", second.Subject, StringComparison.Ordinal);
        Assert.Equal($"Dobrý den,\nposíláme opravu.\n\nV příloze posíláme opravný daňový doklad CN{ThisYear}001 od Seller Ltd.", second.Text);
        var (noteSends, _) = await ExpectAsync(client, Request(HttpMethod.Get, noteUrl + "/sends"), HttpStatusCode.OK);
        Assert.Single(noteSends.GetProperty("items").EnumerateArray());

        // Neither an address nor the message is in an event.
        var events = await _host.OutboxAndRowsAsText();
        Assert.DoesNotContain("billing@customer.test", events, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("a@b.test", events, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_host.Logs, static l => l.Contains("@customer.test", StringComparison.Ordinal) || l.Contains("a@b.test", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("requirement", "PD3")]
    public async Task A_send_without_a_recipient_with_a_bad_value_or_without_a_key_is_refused_and_sends_nothing()
    {
        var documents = await SetUpAsync(_host, sellerEmail: null);
        var client = _host.Client(InvoicingHost.Admin);
        var url = $"/api/v1/invoices/{documents.Invoice}";

        async Task RefusedAsync(HttpRequestMessage request, string code, string pointer)
        {
            var (problem, _) = await ExpectAsync(client, request, HttpStatusCode.BadRequest);
            Assert.Contains(problem.GetProperty("errors").EnumerateArray(), e => e.GetProperty("code").GetString() == code
                && (e.TryGetProperty("pointer", out var at) ? at.GetString() : e.GetProperty("parameter").GetString()) == pointer);
        }

        await RefusedAsync(Send(url), "Invoicing.Send.NoRecipient", "/recipients");
        await RefusedAsync(Send(url, new { recipients = Array.Empty<string>() }), "Invoicing.Send.NoRecipient", "/recipients");
        await RefusedAsync(Send(url, new { recipients = new[] { "a@b.test", "Ann <a@b.test>" } }), "Eolent.Validation.Invalid", "/recipients/1");
        await RefusedAsync(Send(url, new { recipients = Enumerable.Range(0, 11).Select(static i => $"a{i}@b.test") }), "Eolent.Validation.Invalid", "/recipients");
        await RefusedAsync(Send(url, new { recipients = new[] { "a@b.test" }, message = new string('x', 2001) }), "Eolent.Validation.Invalid", "/message");
        await RefusedAsync(Send(url, new { recipients = new[] { "a@b.test" }, message = "a\u0000b" }), "Eolent.Validation.Invalid", "/message");
        await RefusedAsync(Request(HttpMethod.Post, url + "/actions/send", new { recipients = new[] { "a@b.test" } }), "Eolent.Validation.Invalid", "Idempotency-Key");
        Assert.Empty(_host.Mail.Queued);

        // The longest there can be is accepted and stored: ten addresses of 254 characters, which is the most the mail module takes, and a message of 2000. A seller without an e-mail gives no reply-to.
        static string Address(int i, int length)
        {
            var domain = $".{new string('b', 60)}.{new string('c', 60)}.{new string('d', 50)}.test";
            var start = $"a{i}@";
            var local = new string('a', 50);
            return local + start + new string('e', length - local.Length - start.Length - domain.Length) + domain;
        }

        await RefusedAsync(Send(url, new { recipients = new[] { Address(0, 255) } }), "Eolent.Validation.Invalid", "/recipients/0");
        Assert.Empty(_host.Mail.Queued);
        var longest = Enumerable.Range(0, 10).Select(static i => Address(i, 254)).ToArray();
        var (accepted, _) = await ExpectAsync(client, Send(url, new { recipients = longest, message = new string('x', 2000) }), HttpStatusCode.Accepted);
        Assert.Equal(longest, Recipients(accepted));
        Assert.Null(Assert.Single(_host.Mail.Queued).ReplyTo);
    }

    [Fact]
    [Trait("requirement", "PD3")]
    public async Task A_draft_another_tenant_and_a_caller_without_the_permission_send_and_see_nothing()
    {
        var documents = await SetUpAsync(_host);
        var admin = _host.Client(InvoicingHost.Admin);
        var body = new { recipients = new[] { "a@b.test" } };

        var (draft, _) = await ExpectAsync(admin, Send($"/api/v1/invoices/{documents.Draft}", body), HttpStatusCode.Conflict);
        Assert.Equal("Invoicing.Invoice.NotConfirmed", draft.GetProperty("code").GetString());
        var (noteDraft, _) = await ExpectAsync(admin, Send($"/api/v1/credit-notes/{documents.NoteDraft}", body), HttpStatusCode.Conflict);
        Assert.Equal("Invoicing.CreditNote.NotConfirmed", noteDraft.GetProperty("code").GetString());

        var beta = _host.Client(ConformanceFixture.UserB.Subject, ConformanceFixture.TenantB);
        await ExpectAsync(beta, Send($"/api/v1/invoices/{documents.Invoice}", body), HttpStatusCode.NotFound);
        await ExpectAsync(beta, Request(HttpMethod.Get, $"/api/v1/invoices/{documents.Invoice}/sends"), HttpStatusCode.NotFound);
        await ExpectAsync(beta, Send($"/api/v1/credit-notes/{documents.Note}", body), HttpStatusCode.NotFound);

        // Reading is not sending, and the permission of invoices gives nothing on credit notes.
        await ExpectAsync(_host.Client(InvoicingHost.Reader), Send($"/api/v1/invoices/{documents.Invoice}", body), HttpStatusCode.Forbidden);
        await ExpectAsync(_host.Client(InvoicingHost.InvoiceStaff), Send($"/api/v1/invoices/{documents.Invoice}", body), HttpStatusCode.Forbidden);
        await ExpectAsync(_host.Client(InvoicingHost.CreditWriter), Send($"/api/v1/credit-notes/{documents.Note}", body), HttpStatusCode.Forbidden);
        await ExpectAsync(_host.Client(InvoicingHost.Reader), Request(HttpMethod.Get, "/api/v1/invoice-sends?filter[recipient]=a@b.test"), HttpStatusCode.Forbidden);
        await ExpectAsync(_host.Client(InvoicingHost.Reader), Request(HttpMethod.Post, $"/api/v1/invoice-sends/{Guid.NewGuid()}/actions/forget-recipients"), HttpStatusCode.Forbidden);
        Assert.Empty(_host.Mail.Queued);
    }

    [Fact]
    [Trait("requirement", "PD4")]
    [Trait("requirement", "PD5")]
    public async Task The_traces_of_an_address_are_found_and_lose_it()
    {
        var documents = await SetUpAsync(_host);
        var admin = _host.Client(InvoicingHost.Admin);
        var (first, _) = await ExpectAsync(admin, Send($"/api/v1/invoices/{documents.Invoice}", new { recipients = new[] { "Contact@person.test" } }), HttpStatusCode.Accepted);
        await ExpectAsync(admin, Send($"/api/v1/credit-notes/{documents.Note}", new { recipients = new[] { "contact@person.test", "x@y.test" } }), HttpStatusCode.Accepted);

        const string Find = "/api/v1/invoice-sends?filter[recipient]=contact%40PERSON.test";
        var (page, _) = await ExpectAsync(admin, Request(HttpMethod.Get, Find + "&limit=1"), HttpStatusCode.OK);
        var (next, _) = await ExpectAsync(admin, Request(HttpMethod.Get, Find + "&limit=1&cursor=" + Uri.EscapeDataString(page.GetProperty("nextCursor").GetString()!)), HttpStatusCode.OK);
        Assert.Equal(first.GetProperty("id").GetString(), Assert.Single(next.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        await ExpectAsync(admin, Request(HttpMethod.Get, "/api/v1/invoice-sends"), HttpStatusCode.BadRequest);
        var (other, _) = await ExpectAsync(_host.Client(ConformanceFixture.UserB.Subject, ConformanceFixture.TenantB), Request(HttpMethod.Get, Find), HttpStatusCode.OK);
        Assert.Empty(other.GetProperty("items").EnumerateArray());

        var forget = $"/api/v1/invoice-sends/{first.GetProperty("id").GetString()}/actions/forget-recipients";
        await ExpectAsync(_host.Client(ConformanceFixture.UserB.Subject, ConformanceFixture.TenantB), Request(HttpMethod.Post, forget), HttpStatusCode.NotFound);
        for (var i = 0; i < 2; i++)
        {
            var (forgotten, _) = await ExpectAsync(admin, Request(HttpMethod.Post, forget), HttpStatusCode.OK);
            Assert.Equal(JsonValueKind.Null, forgotten.GetProperty("recipients").ValueKind);
            Assert.Equal(first.GetProperty("pdfSha256").GetString(), forgotten.GetProperty("pdfSha256").GetString());
        }

        var (left, _) = await ExpectAsync(admin, Request(HttpMethod.Get, Find), HttpStatusCode.OK);
        Assert.Single(left.GetProperty("items").EnumerateArray());
    }

    [Theory]
    [Trait("requirement", "PD3")]
    [InlineData(true, false, "Invoicing.Send.NotAvailable")]
    [InlineData(false, true, "Invoicing.Pdf.NotAvailable")]
    public async Task An_application_without_the_mail_module_or_the_PDF_package_sends_nothing(bool pdf, bool mail, string code)
    {
        await using var host = new InvoicingHost(pdf: pdf, mail: mail);
        var documents = await SetUpAsync(host);
        var client = host.Client(InvoicingHost.Admin);

        var (problem, _) = await ExpectAsync(client, Send($"/api/v1/invoices/{documents.Invoice}", new { recipients = new[] { "a@b.test" } }), HttpStatusCode.Conflict);

        Assert.Equal(code, problem.GetProperty("code").GetString());
        Assert.Empty(host.Mail.Queued);
        var (sends, _) = await ExpectAsync(client, Request(HttpMethod.Get, $"/api/v1/invoices/{documents.Invoice}/sends"), HttpStatusCode.OK);
        Assert.Empty(sends.GetProperty("items").EnumerateArray());
    }
}
