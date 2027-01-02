using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Invoicing.Tests;

/// <summary>A draft saved whole (PRD I16) and the preview of unsaved input (I17) over HTTP. The operations on one line are covered by <see cref="HttpTests"/> and stay as they were.</summary>
public sealed class LinesHttpTests : IDisposable
{
    private readonly InvoicingHost _host = new();

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private sealed record World(HttpClient Client, string Seller, string Customer, string Standard, string Reduced, string Product);

    private async Task<(JsonElement Body, string ETag)> SendAsync(HttpClient client, HttpMethod method, string url, object? body, HttpStatusCode status, string? ifMatch = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = InvoicingHost.Json(body, method == HttpMethod.Patch ? "application/merge-patch+json" : "application/json");
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        Assert.True(response.StatusCode == status, $"{(int)response.StatusCode} instead of {(int)status}: {await response.Content.ReadAsStringAsync()} {string.Join(Environment.NewLine, _host.Errors)}");
        return (status == HttpStatusCode.NoContent ? default : await InvoicingHost.ReadAsync(response), response.Headers.ETag?.Tag ?? string.Empty);
    }

    private async Task<World> SetUpAsync()
    {
        var client = _host.Client(InvoicingHost.Admin);
        async Task<(string Id, string ETag)> PostAsync(string url, object body, string? ifMatch = null)
        {
            var (created, tag) = await SendAsync(client, HttpMethod.Post, url, body, HttpStatusCode.Created, ifMatch);
            return (created.GetProperty("id").GetString()!, tag);
        }

        var company = (await PostAsync("/api/v1/companies", new { name = "Seller Ltd", kind = "legalEntity", country = "CZ", registrationNumber = "11111111" })).Id;
        var customer = (await PostAsync("/api/v1/companies", new { name = "Customer Ltd", kind = "legalEntity" })).Id;
        var (seller, sellerTag) = await PostAsync("/api/v1/sellers", new { companyId = company, defaultCurrency = "CZK", defaultPaymentTermDays = 14 });
        await PostAsync($"/api/v1/sellers/{seller}/series", new { format = "{yyyy}{counter:0000}", firstCounter = 1 }, sellerTag);
        var standard = (await PostAsync("/api/v1/tax-rates", new { name = "Standard", ratePercent = 21 })).Id;
        var reduced = (await PostAsync("/api/v1/tax-rates", new { name = "Reduced", ratePercent = 12 })).Id;
        var unit = (await PostAsync("/api/v1/units", new { name = "piece", symbol = "pc" })).Id;
        var product = (await PostAsync("/api/v1/products", new { name = "Widget", unitId = unit })).Id;
        var group = (await PostAsync("/api/v1/customer-groups", new { name = "Retail" })).Id;
        await SendAsync(client, HttpMethod.Put, $"/api/v1/customers/{customer}/invoicing-settings", new { customerGroupId = group }, HttpStatusCode.OK);
        var list = (await PostAsync("/api/v1/price-lists", new { name = "2026", customerGroupId = group })).Id;
        await PostAsync($"/api/v1/price-lists/{list}/prices", new { productId = product, unitPrice = 19.99m });
        return new World(client, seller, customer, standard, reduced, product);
    }

    private static string[] Refused(JsonElement problem) => [.. problem.GetProperty("errors").EnumerateArray()
        .Select(static e => $"{e.GetProperty("code").GetString()} {e.GetProperty("pointer").GetString()}").Order(StringComparer.Ordinal)];

    private static string[] Narrations(JsonElement invoice) => [.. invoice.GetProperty("lines").EnumerateArray().Select(static l => l.GetProperty("narration").GetString()!)];

    private static string Id(JsonElement invoice, int line) => invoice.GetProperty("lines")[line].GetProperty("id").GetString()!;

    [Fact]
    [Trait("requirement", "I16")]
    public async Task A_draft_is_created_and_changed_with_all_its_lines_in_one_request()
    {
        var w = await SetUpAsync();
        var (draft, tag) = await SendAsync(w.Client, HttpMethod.Post, "/api/v1/invoices", new
        {
            sellerId = w.Seller,
            customerCompanyId = w.Customer,
            issueDate = "2026-11-24",
            lines = new object[]
            {
                new { taxRateId = w.Standard, narration = "Widgets", productId = w.Product, quantity = 3, unitPrice = 1 },
                new { taxRateId = w.Reduced, narration = "Work", lineTotal = 50 },
            },
        }, HttpStatusCode.Created);
        Assert.Equal(["Widgets", "Work"], Narrations(draft));
        // The price list wins over the price that was sent (P4).
        Assert.Equal(59.97m, draft.GetProperty("lines")[0].GetProperty("lineTotal").GetDecimal());
        var url = "/api/v1/invoices/" + draft.GetProperty("id").GetString();

        var (changed, next) = await SendAsync(w.Client, HttpMethod.Patch, url, new
        {
            note = "n",
            lines = new object[]
            {
                new { taxRateId = w.Standard, narration = "Delivery", quantity = 1, unitPrice = 5 },
                new { id = Id(draft, 1), taxRateId = w.Reduced, narration = "Work done", lineTotal = 60 },
            },
        }, HttpStatusCode.OK, tag);
        Assert.Equal(["Delivery", "Work done"], Narrations(changed));
        Assert.Equal(Id(draft, 1), Id(changed, 1));
        Assert.NotEqual(tag, next);

        // Without lines they stay, and an empty list removes them.
        var (header, after) = await SendAsync(w.Client, HttpMethod.Patch, url, new { note = "m" }, HttpStatusCode.OK, next);
        Assert.Equal(2, header.GetProperty("lines").GetArrayLength());
        await SendAsync(w.Client, HttpMethod.Patch, url, new { lines = Array.Empty<object>() }, HttpStatusCode.PreconditionFailed, next);
        var (empty, _) = await SendAsync(w.Client, HttpMethod.Patch, url, new { lines = Array.Empty<object>() }, HttpStatusCode.OK, after);
        Assert.Equal(0, empty.GetProperty("lines").GetArrayLength());
    }

    [Fact]
    [Trait("requirement", "I16")]
    public async Task The_lines_of_a_create_are_saved_whatever_the_casing_of_the_name()
    {
        var w = await SetUpAsync();
        var (draft, _) = await SendAsync(w.Client, HttpMethod.Post, "/api/v1/invoices", new
        {
            sellerId = w.Seller,
            customerCompanyId = w.Customer,
            issueDate = "2026-11-24",
            Lines = new[] { new { taxRateId = w.Standard, narration = "a", unitPrice = 1 } },
        }, HttpStatusCode.Created);
        Assert.Equal(["a"], Narrations(draft));
        var (preview, _) = await SendAsync(w.Client, HttpMethod.Post, "/api/v1/invoices/actions/preview", new { sellerId = w.Seller, Lines = new[] { new { taxRateId = w.Standard, unitPrice = 1 } } }, HttpStatusCode.OK);
        Assert.Equal(1, preview.GetProperty("lines").GetArrayLength());
    }

    [Fact]
    [Trait("requirement", "I16")]
    public async Task One_wrong_line_saves_nothing_and_every_wrong_one_is_named()
    {
        var w = await SetUpAsync();
        var header = new { sellerId = w.Seller, customerCompanyId = w.Customer, issueDate = "2026-11-24" };
        var (refused, _) = await SendAsync(w.Client, HttpMethod.Post, "/api/v1/invoices", new
        {
            header.sellerId,
            header.customerCompanyId,
            header.issueDate,
            lines = new object?[]
            {
                new { taxRateId = w.Standard, narration = "Good", unitPrice = 1 },
                new { taxRateId = w.Standard, narration = "", quantity = 0, unitPrice = 1 },
                new { taxRateId = w.Standard, narration = "Typed", quantity = "two" },
                null,
                new { id = Guid.NewGuid(), taxRateId = w.Standard, narration = "Foreign", unitPrice = 1 },
            },
        }, HttpStatusCode.BadRequest);
        Assert.Equal(
            [
                "Eolent.Validation.Invalid /lines/1/quantity",
                "Eolent.Validation.Invalid /lines/2/quantity",
                "Eolent.Validation.Invalid /lines/3",
                "Eolent.Validation.Required /lines/1/narration",
                "Eolent.Validation.UnknownValue /lines/4/id",
            ],
            Refused(refused));
        var (list, _) = await SendAsync(w.Client, HttpMethod.Get, "/api/v1/invoices", null, HttpStatusCode.OK);
        Assert.Equal(0, list.GetProperty("items").GetArrayLength());

        var (draft, tag) = await SendAsync(w.Client, HttpMethod.Post, "/api/v1/invoices", new { header.sellerId, header.customerCompanyId, header.issueDate, lines = new[] { new { taxRateId = w.Standard, narration = "a", unitPrice = 1 } } }, HttpStatusCode.Created);
        var url = "/api/v1/invoices/" + draft.GetProperty("id").GetString();
        var line = new { id = Id(draft, 0), taxRateId = w.Standard, narration = "a", unitPrice = 2 };
        var (twice, _) = await SendAsync(w.Client, HttpMethod.Patch, url, new { lines = new[] { line, line } }, HttpStatusCode.BadRequest, tag);
        Assert.Equal(["Eolent.Validation.Duplicate /lines/0/id", "Eolent.Validation.Duplicate /lines/1/id"], Refused(twice));
        var (none, _) = await SendAsync(w.Client, HttpMethod.Patch, url, new { lines = (object?)null }, HttpStatusCode.BadRequest, tag);
        Assert.Equal(["Eolent.Validation.Invalid /lines"], Refused(none));
        var (tooMany, _) = await SendAsync(w.Client, HttpMethod.Patch, url, new { lines = Enumerable.Repeat(new { narration = "x" }, 501) }, HttpStatusCode.BadRequest, tag);
        Assert.Equal(["Eolent.Validation.OutOfRange /lines"], Refused(tooMany));
        var (stored, _) = await SendAsync(w.Client, HttpMethod.Get, url, null, HttpStatusCode.OK);
        Assert.Equal(1m, stored.GetProperty("lines")[0].GetProperty("unitPrice").GetDecimal());
    }

    [Fact]
    [Trait("requirement", "I17")]
    public async Task The_preview_of_unsaved_input_says_what_the_save_then_stores_and_writes_nothing()
    {
        var w = await SetUpAsync();
        var body = new
        {
            sellerId = w.Seller,
            customerCompanyId = w.Customer,
            issueDate = "2026-11-24",
            discountPercent = 10,
            lines = new object[]
            {
                new { taxRateId = w.Standard, narration = "Widgets", productId = w.Product, quantity = 3 },
                new { taxRateId = w.Reduced, narration = "Work", quantity = 1.5, unitPrice = 10.01, discountPercent = 5 },
                new { taxRateId = w.Reduced, narration = "Fee", lineTotal = 7 },
            },
        };
        var (preview, _) = await SendAsync(w.Client, HttpMethod.Post, "/api/v1/invoices/actions/preview", body, HttpStatusCode.OK);
        var (list, _) = await SendAsync(w.Client, HttpMethod.Get, "/api/v1/invoices", null, HttpStatusCode.OK);
        Assert.Equal(0, list.GetProperty("items").GetArrayLength());

        var (draft, tag) = await SendAsync(w.Client, HttpMethod.Post, "/api/v1/invoices", body, HttpStatusCode.Created);
        var url = "/api/v1/invoices/" + draft.GetProperty("id").GetString();
        var (saved, _) = await SendAsync(w.Client, HttpMethod.Get, url + "/preview", null, HttpStatusCode.OK);
        foreach (var name in (string[])["subtotal", "totalLines", "grandTotal", "totalLinesAccounting", "grandTotalAccounting"])
        {
            Assert.Equal(saved.GetProperty(name).GetDecimal(), preview.GetProperty(name).GetDecimal());
        }

        foreach (var (previewed, line) in preview.GetProperty("lines").EnumerateArray().Zip(draft.GetProperty("lines").EnumerateArray()))
        {
            Assert.Equal(line.GetProperty("lineTotal").GetDecimal(), previewed.GetProperty("lineTotal").GetDecimal());
            Assert.Equal(line.GetProperty("discountAmount").GetDecimal(), previewed.GetProperty("discountAmount").GetDecimal());
        }

        // Of a saved invoice, without lines: the stored ones. No version moves.
        var (again, _) = await SendAsync(w.Client, HttpMethod.Post, "/api/v1/invoices/actions/preview", new { id = draft.GetProperty("id").GetString() }, HttpStatusCode.OK);
        Assert.Equal(saved.GetProperty("grandTotal").GetDecimal(), again.GetProperty("grandTotal").GetDecimal());
        var (_, now) = await SendAsync(w.Client, HttpMethod.Get, url, null, HttpStatusCode.OK);
        Assert.Equal(tag, now);
    }

    [Fact]
    [Trait("requirement", "I17")]
    public async Task Unfinished_input_is_previewed_and_what_cannot_be_read_is_refused()
    {
        var w = await SetUpAsync();
        var (empty, _) = await SendAsync(w.Client, HttpMethod.Post, "/api/v1/invoices/actions/preview", new
        {
            sellerId = w.Seller,
            customerCompanyId = "",
            issueDate = "",
            lines = new object[] { new { narration = "" }, new { taxRateId = w.Standard, quantity = 2, unitPrice = 3 }, new { taxRateId = w.Standard, quantity = 0, unitPrice = 3 } },
        }, HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("lines")[0].GetProperty("lineTotal").ValueKind);
        Assert.Equal(6m, empty.GetProperty("lines")[1].GetProperty("lineTotal").GetDecimal());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("lines")[2].GetProperty("lineTotal").ValueKind);
        Assert.Equal(7.26m, empty.GetProperty("grandTotal").GetDecimal());

        var (wrong, _) = await SendAsync(w.Client, HttpMethod.Post, "/api/v1/invoices/actions/preview", new { lines = new object[] { new { quantity = "2" } } }, HttpStatusCode.BadRequest);
        Assert.Equal(["Eolent.Validation.Invalid /lines/0/quantity"], Refused(wrong));
        await SendAsync(w.Client, HttpMethod.Post, "/api/v1/invoices/actions/preview", new { id = Guid.NewGuid() }, HttpStatusCode.NotFound);
        var (foreign, _) = await SendAsync(w.Client, HttpMethod.Post, "/api/v1/invoices/actions/preview", new { lines = new[] { new { id = Guid.NewGuid() } } }, HttpStatusCode.BadRequest);
        Assert.Equal(["Eolent.Validation.UnknownValue /lines/0/id"], Refused(foreign));
        await SendAsync(_host.Client(InvoicingHost.Reader), HttpMethod.Post, "/api/v1/invoices/actions/preview", new { }, HttpStatusCode.OK);
    }
}
