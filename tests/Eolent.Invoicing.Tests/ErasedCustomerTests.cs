using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Invoicing.Tests;

/// <summary>The settings of a customer and the erasure of its company in Parties (PRD C1), in the real pipeline with the real Parties module.</summary>
public sealed class ErasedCustomerTests : IAsyncDisposable
{
    private readonly InvoicingHost _host = new();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private static async Task<string> CompanyAsync(HttpClient client, string name)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/companies") { Content = InvoicingHost.Json(new { name, kind = "legalEntity" }) };
        request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await InvoicingHost.ReadAsync(response)).GetProperty("id").GetString()!;
    }

    private static async Task<HttpResponseMessage> ActionAsync(HttpClient client, string company, string action)
    {
        var current = await client.GetAsync($"/api/v1/companies/{company}");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/companies/{company}/{action}");
        request.Headers.TryAddWithoutValidation("If-Match", current.Headers.ETag!.Tag);
        request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return response;
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, string company, object body)
        => client.PutAsync($"/api/v1/customers/{company}/invoicing-settings", InvoicingHost.Json(body));

    [Fact]
    [Trait("requirement", "C1")]
    public async Task Settings_are_refused_for_an_unknown_or_an_erased_company_and_allowed_for_a_deactivated_one()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var unknown = await PutAsync(client, Guid.NewGuid().ToString(), new { invoicingEmail = "billing@example.test" });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var deactivated = await CompanyAsync(client, "Sleeping Ltd");
        await ActionAsync(client, deactivated, "deactivate");
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(client, deactivated, new { invoicingEmail = "billing@example.test" })).StatusCode);

        var erased = await CompanyAsync(client, "Gone Ltd");
        await ActionAsync(client, erased, "erase");
        var refused = await PutAsync(client, erased, new { invoicingEmail = "billing@example.test" });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var text = await refused.Content.ReadAsStringAsync();
        Assert.Contains("Invoicing.Invoice.CustomerNotActive", text, StringComparison.Ordinal);
        Assert.Contains("customerCompanyId", text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("requirement", "C1")]
    public async Task The_erasure_of_a_company_removes_its_invoicing_email_and_keeps_its_group()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var company = await CompanyAsync(client, "Customer Ltd");
        using var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/customer-groups") { Content = InvoicingHost.Json(new { name = "Wholesale" }) };
        create.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString());
        var group = (await InvoicingHost.ReadAsync(await client.SendAsync(create))).GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(client, company, new { customerGroupId = group, invoicingEmail = "billing@example.test" })).StatusCode);

        await ActionAsync(client, company, "erase");
        JsonElement settings = default;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            settings = await InvoicingHost.ReadAsync(await client.GetAsync($"/api/v1/customers/{company}/invoicing-settings"));
            if (settings.GetProperty("invoicingEmail").ValueKind == JsonValueKind.Null)
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.Equal(JsonValueKind.Null, settings.GetProperty("invoicingEmail").ValueKind);
        Assert.Equal(group, settings.GetProperty("customerGroupId").GetString());
    }
}
