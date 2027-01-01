using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Testing;

namespace Eolent.Invoicing.Tests;

/// <summary>What the credit note endpoints do over HTTP in the real pipeline: the operations (CN11), the version and idempotency rules (X1, X2), permissions and the tenant boundary (X3).</summary>
public sealed class CreditNoteHttpTests : IDisposable
{
    // A credit note is issued today, and its number starts with that year.
    private static readonly int ThisYear = DateTime.UtcNow.Year;

    private readonly InvoicingHost _host = new();

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, HttpStatusCode status, object? body = null, string? ifMatch = null, string? key = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = InvoicingHost.Json(body, method == HttpMethod.Patch ? "application/merge-patch+json" : "application/json");
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        var response = await client.SendAsync(request);
        Assert.True(response.StatusCode == status, $"{method} {url}: {(int)response.StatusCode} instead of {(int)status}: {await response.Content.ReadAsStringAsync()} {string.Join(Environment.NewLine, _host.Errors)}");
        return response;
    }

    private async Task<(JsonElement Body, string ETag)> ReadAsync(HttpClient client, HttpMethod method, string url, HttpStatusCode status, object? body = null, string? ifMatch = null, string? key = null)
    {
        var response = await SendAsync(client, method, url, status, body, ifMatch, key);
        return (await InvoicingHost.ReadAsync(response), response.Headers.ETag?.Tag ?? string.Empty);
    }

    private async Task<(string Id, string ETag)> PostAsync(HttpClient client, string url, object? body, string? ifMatch = null)
    {
        var (read, tag) = await ReadAsync(client, HttpMethod.Post, url, HttpStatusCode.Created, body, ifMatch, Guid.NewGuid().ToString());
        return (read.GetProperty("id").GetString()!, tag);
    }

    private sealed record Sold(string Seller, string Invoice, string Number, string Line);

    private async Task<Sold> SellAsync(HttpClient client)
    {
        var sellerCompany = (await PostAsync(client, "/api/v1/companies", new { name = "Seller Ltd", kind = "legalEntity", country = "CZ" })).Id;
        var customer = (await PostAsync(client, "/api/v1/companies", new { name = "Customer Ltd", kind = "legalEntity" })).Id;
        var (seller, tag) = await PostAsync(client, "/api/v1/sellers", new { companyId = sellerCompany, defaultCurrency = "CZK", defaultPrintLanguage = "cs" });
        var series = await SendAsync(client, HttpMethod.Post, $"/api/v1/sellers/{seller}/series", HttpStatusCode.Created, new { format = "{yyyy}{counter:0000}", firstCounter = 1 }, tag, "s1");
        await SendAsync(client, HttpMethod.Post, $"/api/v1/sellers/{seller}/series", HttpStatusCode.Created, new { format = "CN{yyyy}{counter:000}", firstCounter = 1, documentType = "creditNote" }, series.Headers.ETag!.Tag, "s2");
        var rate = (await PostAsync(client, "/api/v1/tax-rates", new { name = "Standard", ratePercent = 21 })).Id;
        var (invoice, draft) = await PostAsync(client, "/api/v1/invoices", new { sellerId = seller, customerCompanyId = customer, issueDate = "2026-11-24" });
        var (withLine, lineTag) = await ReadAsync(client, HttpMethod.Post, $"/api/v1/invoices/{invoice}/lines", HttpStatusCode.Created, new { taxRateId = rate, narration = "Work", quantity = 4, unitPrice = 25 }, draft, "l1");
        var (confirmed, _) = await ReadAsync(client, HttpMethod.Post, $"/api/v1/invoices/{invoice}/confirm", HttpStatusCode.OK, ifMatch: lineTag, key: "ci");
        return new Sold(seller, invoice, confirmed.GetProperty("documentNumber").GetString()!, withLine.GetProperty("lines")[0].GetProperty("id").GetString()!);
    }

    [Fact]
    [Trait("requirement", "CN10")]
    [Trait("requirement", "CN11")]
    [Trait("requirement", "X1")]
    public async Task A_credit_note_is_created_under_its_invoice_changed_confirmed_and_listed_by_its_own_operations()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var sold = await SellAsync(client);
        var (draft, tag) = await ReadAsync(client, HttpMethod.Post, $"/api/v1/invoices/{sold.Invoice}/credit-notes", HttpStatusCode.Created, new { taxPointDate = "2026-11-25", lines = new[] { new { invoiceLineId = sold.Line, quantity = 1 } } }, key: "n1");
        var url = "/api/v1/credit-notes/" + draft.GetProperty("id").GetString();
        Assert.Equal((sold.Invoice, sold.Number, "draft"), (draft.GetProperty("correctedInvoiceId").GetString(), draft.GetProperty("correctedDocumentNumber").GetString(), draft.GetProperty("status").GetString()));
        Assert.Equal((-25m, -30.25m), (draft.GetProperty("totalLines").GetDecimal(), draft.GetProperty("grandTotal").GetDecimal()));
        Assert.Equal((sold.Line, -1m, -25m), (draft.GetProperty("lines")[0].GetProperty("invoiceLineId").GetString(), draft.GetProperty("lines")[0].GetProperty("quantity").GetDecimal(), draft.GetProperty("lines")[0].GetProperty("lineTotal").GetDecimal()));

        await SendAsync(client, HttpMethod.Patch, url, HttpStatusCode.PreconditionRequired, new { reason = "x" });
        await SendAsync(client, HttpMethod.Patch, url, HttpStatusCode.BadRequest, new { lines = "all" }, tag);
        await SendAsync(client, HttpMethod.Patch, url, HttpStatusCode.BadRequest, new { lines = new[] { new { quantity = "one" } } }, tag);
        await SendAsync(client, HttpMethod.Patch, url, HttpStatusCode.BadRequest, new { lines = (object?)null }, tag);
        var (changed, current) = await ReadAsync(client, HttpMethod.Patch, url, HttpStatusCode.OK, new { reason = "One returned", lines = new[] { new { invoiceLineId = sold.Line, quantity = 2 } } }, tag);
        Assert.Equal(("One returned", -60.5m), (changed.GetProperty("reason").GetString(), changed.GetProperty("grandTotal").GetDecimal()));
        await SendAsync(client, HttpMethod.Patch, url, HttpStatusCode.PreconditionFailed, new { note = "y" }, tag);
        await SendAsync(client, HttpMethod.Post, url + "/confirm", HttpStatusCode.PreconditionFailed, ifMatch: tag, key: "c0");
        await SendAsync(client, HttpMethod.Post, url + "/confirm", HttpStatusCode.PreconditionRequired, key: "c00");

        var (confirmed, final) = await ReadAsync(client, HttpMethod.Post, url + "/confirm", HttpStatusCode.OK, ifMatch: current, key: "c1");
        Assert.Equal(($"CN{ThisYear}001", "confirmed", -60.5m), (confirmed.GetProperty("documentNumber").GetString(), confirmed.GetProperty("status").GetString(), confirmed.GetProperty("grandTotal").GetDecimal()));
        await SendAsync(client, HttpMethod.Patch, url, HttpStatusCode.Conflict, new { note = "z" }, final);
        await SendAsync(client, HttpMethod.Delete, url, HttpStatusCode.Conflict, ifMatch: final);

        var list = (await ReadAsync(client, HttpMethod.Get, $"/api/v1/credit-notes?filter[correctedInvoiceId]={sold.Invoice}&filter[status]=confirmed&filter[sellerId]={sold.Seller}&filter[taxPointFrom]=2026-11-25&filter[taxPointTo]=2026-11-25&filter[issuedFrom]=2026-01-01&q=CN{ThisYear}&includeTotal=true", HttpStatusCode.OK)).Body;
        Assert.Equal((1, $"CN{ThisYear}001", sold.Number, 0), (list.GetProperty("totalCount").GetInt32(), list.GetProperty("items")[0].GetProperty("documentNumber").GetString(), list.GetProperty("items")[0].GetProperty("correctedDocumentNumber").GetString(), list.GetProperty("items")[0].GetProperty("lines").GetArrayLength()));
        Assert.Equal(0, (await ReadAsync(client, HttpMethod.Get, "/api/v1/credit-notes?filter[taxPointFrom]=2026-11-26", HttpStatusCode.OK)).Body.GetProperty("items").GetArrayLength());
        await SendAsync(client, HttpMethod.Get, "/api/v1/credit-notes?filter[status]=sent", HttpStatusCode.BadRequest);
        await SendAsync(client, HttpMethod.Get, "/api/v1/credit-notes?filter[status]=draft,confirmed", HttpStatusCode.BadRequest);
        await SendAsync(client, HttpMethod.Get, "/api/v1/credit-notes?filter[status]=", HttpStatusCode.BadRequest);
        await SendAsync(client, HttpMethod.Get, "/api/v1/credit-notes?filter[taxPointFrom]=", HttpStatusCode.BadRequest);

        // The invoice operations neither list nor find it.
        var id = confirmed.GetProperty("id").GetString();
        var invoices = (await ReadAsync(client, HttpMethod.Get, "/api/v1/invoices", HttpStatusCode.OK)).Body.GetProperty("items");
        Assert.Equal([sold.Invoice], invoices.EnumerateArray().Select(static i => i.GetProperty("id").GetString()));
        foreach (var path in new[] { "", "/preview", "/print" })
        {
            await SendAsync(client, HttpMethod.Get, $"/api/v1/invoices/{id}{path}", HttpStatusCode.NotFound);
        }

        await SendAsync(client, HttpMethod.Post, $"/api/v1/invoices/{id}/duplicate", HttpStatusCode.NotFound, key: "d");
        await SendAsync(client, HttpMethod.Post, $"/api/v1/invoices/{id}/print-link", HttpStatusCode.NotFound);
        await SendAsync(client, HttpMethod.Delete, $"/api/v1/invoices/{id}", HttpStatusCode.NotFound, ifMatch: final);
        await SendAsync(client, HttpMethod.Get, $"/api/v1/credit-notes/{sold.Invoice}", HttpStatusCode.NotFound);

        // A confirmed credit note is printed and has print links.
        var printed = await SendAsync(client, HttpMethod.Get, url + "/print", HttpStatusCode.OK);
        Assert.Contains(sold.Number, await printed.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var link = (await ReadAsync(client, HttpMethod.Post, url + "/print-link", HttpStatusCode.Created)).Body.GetProperty("url").GetString()!;
        var page = await SendAsync(_host.Anonymous(), HttpMethod.Get, new Uri(link).PathAndQuery, HttpStatusCode.OK);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains($"CN{ThisYear}001", html, StringComparison.Ordinal);
        Assert.Contains("<strong>" + sold.Number, html, StringComparison.Ordinal);
        await SendAsync(_host.Anonymous(), HttpMethod.Get, new Uri(link).PathAndQuery, HttpStatusCode.Gone);

        // The invoice and the list say what was credited against it; a draft invoice says nothing.
        var read = (await ReadAsync(client, HttpMethod.Get, "/api/v1/invoices/" + sold.Invoice, HttpStatusCode.OK)).Body;
        Assert.Equal((-60.5m, -60.5m, 121m), (read.GetProperty("creditedTotal").GetDecimal(), read.GetProperty("creditedTotalAccounting").GetDecimal(), read.GetProperty("grandTotal").GetDecimal()));
        Assert.Equal(-60.5m, (await ReadAsync(client, HttpMethod.Get, "/api/v1/invoices", HttpStatusCode.OK)).Body.GetProperty("items")[0].GetProperty("creditedTotal").GetDecimal());
        var (copy, _) = await ReadAsync(client, HttpMethod.Post, $"/api/v1/invoices/{sold.Invoice}/duplicate", HttpStatusCode.Created, key: "dup");
        Assert.Equal(JsonValueKind.Null, copy.GetProperty("creditedTotal").ValueKind);

        // A draft is not printed.
        var (unprinted, _) = await PostAsync(client, $"/api/v1/invoices/{sold.Invoice}/credit-notes", new { taxPointDate = "2026-11-25" });
        await SendAsync(client, HttpMethod.Get, $"/api/v1/credit-notes/{unprinted}/print", HttpStatusCode.Conflict);
        await SendAsync(client, HttpMethod.Post, $"/api/v1/credit-notes/{unprinted}/print-link", HttpStatusCode.Conflict);

        // A draft is deleted with the version.
        var (other, otherTag) = await PostAsync(client, $"/api/v1/invoices/{sold.Invoice}/credit-notes", new { taxPointDate = "2026-11-25" });
        await SendAsync(client, HttpMethod.Delete, "/api/v1/credit-notes/" + other, HttpStatusCode.NoContent, ifMatch: otherTag);
        await SendAsync(client, HttpMethod.Get, "/api/v1/credit-notes/" + other, HttpStatusCode.NotFound);

    }

    [Fact]
    [Trait("requirement", "X2")]
    public async Task Creating_and_confirming_a_credit_note_again_with_the_same_key_makes_one_and_takes_one_number()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var sold = await SellAsync(client);
        var body = new { taxPointDate = "2026-11-25", reason = "Cancelled" };
        var (first, tag) = await ReadAsync(client, HttpMethod.Post, $"/api/v1/invoices/{sold.Invoice}/credit-notes", HttpStatusCode.Created, body, key: "same");
        var (again, _) = await ReadAsync(client, HttpMethod.Post, $"/api/v1/invoices/{sold.Invoice}/credit-notes", HttpStatusCode.Created, body, key: "same");
        Assert.Equal(first.GetProperty("id").GetString(), again.GetProperty("id").GetString());
        var url = "/api/v1/credit-notes/" + first.GetProperty("id").GetString();
        var (one, _) = await ReadAsync(client, HttpMethod.Post, url + "/confirm", HttpStatusCode.OK, ifMatch: tag, key: "confirm");
        var (two, _) = await ReadAsync(client, HttpMethod.Post, url + "/confirm", HttpStatusCode.OK, ifMatch: tag, key: "confirm");
        Assert.Equal(($"CN{ThisYear}001", $"CN{ThisYear}001"), (one.GetProperty("documentNumber").GetString(), two.GetProperty("documentNumber").GetString()));
        Assert.Equal(1, (await ReadAsync(client, HttpMethod.Get, "/api/v1/credit-notes", HttpStatusCode.OK)).Body.GetProperty("items").GetArrayLength());
    }

    [Fact]
    [Trait("requirement", "CN11")]
    [Trait("requirement", "X3")]
    public async Task Each_credit_note_operation_has_its_own_permission_and_another_tenant_sees_nothing()
    {
        var admin = _host.Client(InvoicingHost.Admin);
        var sold = await SellAsync(admin);
        var (note, tag) = await PostAsync(admin, $"/api/v1/invoices/{sold.Invoice}/credit-notes", new { taxPointDate = "2026-11-25", reason = "Cancelled" });
        var url = "/api/v1/credit-notes/" + note;
        var create = $"/api/v1/invoices/{sold.Invoice}/credit-notes";

        // Every permission on invoices gives none on credit notes.
        var invoicing = _host.Client(InvoicingHost.InvoiceStaff);
        await SendAsync(invoicing, HttpMethod.Get, "/api/v1/credit-notes", HttpStatusCode.Forbidden);
        await SendAsync(invoicing, HttpMethod.Get, url, HttpStatusCode.Forbidden);
        await SendAsync(invoicing, HttpMethod.Post, create, HttpStatusCode.Forbidden, new { taxPointDate = "2026-11-25" }, key: "a");
        await SendAsync(invoicing, HttpMethod.Patch, url, HttpStatusCode.Forbidden, new { note = "x" }, tag);
        await SendAsync(invoicing, HttpMethod.Delete, url, HttpStatusCode.Forbidden, ifMatch: tag);
        await SendAsync(invoicing, HttpMethod.Post, url + "/confirm", HttpStatusCode.Forbidden, ifMatch: tag, key: "b");
        await SendAsync(invoicing, HttpMethod.Get, url + "/print", HttpStatusCode.Forbidden);
        await SendAsync(invoicing, HttpMethod.Post, url + "/print-link", HttpStatusCode.Forbidden);

        // Writing drafts does not confirm them, and confirming invoices does not confirm credit notes.
        var writer = _host.Client(InvoicingHost.CreditWriter);
        await SendAsync(writer, HttpMethod.Get, url, HttpStatusCode.OK);
        await SendAsync(writer, HttpMethod.Post, create, HttpStatusCode.Created, new { taxPointDate = "2026-11-25" }, key: "c");
        await SendAsync(writer, HttpMethod.Post, url + "/confirm", HttpStatusCode.Forbidden, ifMatch: tag, key: "d");

        var foreign = _host.Client(ConformanceFixture.UserB.Subject, ConformanceFixture.TenantB);
        await SendAsync(foreign, HttpMethod.Get, url, HttpStatusCode.NotFound);
        await SendAsync(foreign, HttpMethod.Post, create, HttpStatusCode.NotFound, new { taxPointDate = "2026-11-25" }, key: "e");
        await SendAsync(foreign, HttpMethod.Patch, url, HttpStatusCode.NotFound, new { note = "x" }, tag);
        await SendAsync(foreign, HttpMethod.Delete, url, HttpStatusCode.NotFound, ifMatch: tag);
        await SendAsync(foreign, HttpMethod.Post, url + "/confirm", HttpStatusCode.NotFound, ifMatch: tag, key: "f");
        await SendAsync(foreign, HttpMethod.Get, url + "/print", HttpStatusCode.NotFound);
        await SendAsync(foreign, HttpMethod.Post, url + "/print-link", HttpStatusCode.NotFound);
        Assert.Equal(0, (await ReadAsync(foreign, HttpMethod.Get, "/api/v1/credit-notes", HttpStatusCode.OK)).Body.GetProperty("items").GetArrayLength());

        await SendAsync(admin, HttpMethod.Post, url + "/confirm", HttpStatusCode.OK, ifMatch: tag, key: "g");
    }
}
