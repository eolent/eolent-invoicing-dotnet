using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Contracts;
using Eolent.Invoicing.Api;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Testing;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.Tests;

/// <summary>A confirmed document keeps its own copy of everything it shows, and its PDF (PRD IS1 to IS6, hub ADR 0057).</summary>
public sealed class IssuedDocumentTests : IAsyncDisposable
{
    private static readonly string[] Recipients = ["buyer@example.com"];

    // The words of the module with a mark behind each, so a change of the table of words can be told from what a document keeps.
    private sealed class MarkedWords : IPrintLanguages
    {
        private readonly PrintLanguages _module = new();

        public string Mark { get; set; } = " (issued)";

        public string Printed(string? tag) => _module.Printed(tag);

        public IReadOnlyDictionary<string, string> Words(string language) => _module.Words(language).ToDictionary(static w => w.Key, w => w.Value + Mark, StringComparer.Ordinal);
    }

    private readonly MarkedWords _words = new();
    private readonly InvoicingHost _host;

    public IssuedDocumentTests() => _host = new InvoicingHost(languages: _words);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private async Task<(JsonElement Body, string ETag)> SendAsync(HttpClient client, HttpMethod method, string url, HttpStatusCode status, object? body = null, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = InvoicingHost.Json(body);
            if (method == HttpMethod.Patch)
            {
                request.Content.Headers.ContentType = new("application/merge-patch+json");
            }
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
        return (text.Length == 0 || !text.StartsWith('{') ? default : JsonDocument.Parse(text).RootElement.Clone(), response.Headers.ETag?.Tag ?? string.Empty);
    }

    private sealed record World(string SellerCompany, string CustomerCompany, string Seller, string Rate, string Unit, string Product, string Invoice, string Note);

    private async Task<(string Id, string ETag)> CreateAsync(HttpClient client, string url, object body, string? ifMatch = null)
    {
        var (read, tag) = await SendAsync(client, HttpMethod.Post, url, HttpStatusCode.Created, body, ifMatch);
        return (read.GetProperty("id").GetString()!, tag);
    }

    private async Task<World> IssueAsync(HttpClient client)
    {
        var sellerCompany = (await CreateAsync(client, "/api/v1/companies", new { name = "Seller Ltd", kind = "legalEntity", country = "CZ", registrationNumber = "111" })).Id;
        var customer = (await CreateAsync(client, "/api/v1/companies", new { name = "Customer Ltd", kind = "legalEntity", country = "CZ" })).Id;
        var (seller, sellerTag) = await CreateAsync(client, "/api/v1/sellers", new { companyId = sellerCompany, defaultCurrency = "CZK", defaultPrintLanguage = "cs" });
        var (account, accountTag) = await SendAsync(client, HttpMethod.Post, $"/api/v1/sellers/{seller}/bank-accounts", HttpStatusCode.Created, new { name = "Main", iban = "CZ6508000000192000145399" }, sellerTag);
        var bank = account.GetProperty("bankAccounts")[0].GetProperty("id").GetString()!;
        var (_, seriesTag) = await SendAsync(client, HttpMethod.Post, $"/api/v1/sellers/{seller}/series", HttpStatusCode.Created, new { format = "{yyyy}{counter:0000}", firstCounter = 1 }, accountTag);
        await SendAsync(client, HttpMethod.Post, $"/api/v1/sellers/{seller}/series", HttpStatusCode.Created, new { format = "CN{yyyy}{counter:000}", firstCounter = 1, documentType = "creditNote" }, seriesTag);
        var rate = (await CreateAsync(client, "/api/v1/tax-rates", new { name = "Standard", ratePercent = 21 })).Id;
        var unit = (await CreateAsync(client, "/api/v1/units", new { name = "pcs" })).Id;
        var product = (await CreateAsync(client, "/api/v1/products", new { name = "Widget", sku = "W-1", unitId = unit })).Id;

        var (draft, tag) = await SendAsync(client, HttpMethod.Post, "/api/v1/invoices", HttpStatusCode.Created, new { sellerId = seller, customerCompanyId = customer, issueDate = "2026-11-24", currency = "CZK", bankAccountId = bank });
        var id = draft.GetProperty("id").GetString()!;
        var (withLine, lineTag) = await SendAsync(client, HttpMethod.Post, $"/api/v1/invoices/{id}/lines", HttpStatusCode.Created, new { taxRateId = rate, productId = product, narration = "Widgets", quantity = 4, unitPrice = 25 }, tag);
        await SendAsync(client, HttpMethod.Post, $"/api/v1/invoices/{id}/confirm", HttpStatusCode.OK, ifMatch: lineTag);
        var line = withLine.GetProperty("lines")[0].GetProperty("id").GetString()!;
        var (noteDraft, noteTag) = await SendAsync(client, HttpMethod.Post, $"/api/v1/invoices/{id}/credit-notes", HttpStatusCode.Created, new { taxPointDate = "2026-11-25", reason = "Returned", lines = new[] { new { invoiceLineId = line, quantity = 1 } } });
        var note = noteDraft.GetProperty("id").GetString()!;
        await SendAsync(client, HttpMethod.Post, $"/api/v1/credit-notes/{note}/confirm", HttpStatusCode.OK, ifMatch: noteTag);
        return new World(sellerCompany, customer, seller, rate, unit, product, id, note);
    }

    private async Task PatchAsync(HttpClient client, string url, object body)
    {
        var (_, tag) = await SendAsync(client, HttpMethod.Get, url, HttpStatusCode.OK);
        await SendAsync(client, HttpMethod.Patch, url, HttpStatusCode.OK, body, tag);
    }

    private async Task<(string Snapshot, string Print, byte[] Pdf)> ShownAsync(HttpClient client, string url)
    {
        var (read, _) = await SendAsync(client, HttpMethod.Get, url, HttpStatusCode.OK);
        return (read.GetProperty("snapshot").GetRawText(), await client.GetStringAsync(url + "/print"), await client.GetByteArrayAsync(url + "/pdf"));
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, EolentDbContext, Task<T>> work)
    {
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        await using var scope = _host.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<EolentDbContext>());
    }

    [Fact]
    [Trait("requirement", "IS1")]
    [Trait("requirement", "IS2")]
    [Trait("requirement", "IS3")]
    [Trait("requirement", "IS6")]
    public async Task What_an_issued_document_shows_does_not_change_when_everything_it_came_from_changes()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await IssueAsync(client);
        var invoice = $"/api/v1/invoices/{world.Invoice}";
        var note = $"/api/v1/credit-notes/{world.Note}";
        var invoiceBefore = await ShownAsync(client, invoice);
        var noteBefore = await ShownAsync(client, note);
        var copy = JsonDocument.Parse(invoiceBefore.Snapshot).RootElement;
        Assert.Equal("cs", copy.GetProperty("language").GetString());
        Assert.Equal("1", copy.GetProperty("layout").GetString());
        var line = copy.GetProperty("lines")[0];
        Assert.Equal(("W-1", "Widget", "pcs", "Standard"), (line.GetProperty("productCode").GetString(), line.GetProperty("productName").GetString(), line.GetProperty("unit").GetString(), line.GetProperty("taxRateName").GetString()));
        Assert.Contains("\"correctedDocumentNumber\":\"20260001\"", noteBefore.Snapshot, StringComparison.Ordinal);
        Assert.Equal("Faktura (issued)", copy.GetProperty("labels").GetProperty("title").GetString());
        Assert.Contains("Faktura (issued)", invoiceBefore.Print, StringComparison.Ordinal);
        Assert.Contains("(issued)", noteBefore.Print, StringComparison.Ordinal);

        await PatchAsync(client, $"/api/v1/companies/{world.SellerCompany}", new { name = "Seller Renamed", registrationNumber = "999" });
        await PatchAsync(client, $"/api/v1/companies/{world.CustomerCompany}", new { name = "Customer Renamed" });
        await PatchAsync(client, $"/api/v1/products/{world.Product}", new { name = "Gadget", sku = "G-2" });
        await InScopeAsync(async (_, context) =>
        {
            (await context.Set<Unit>().SingleAsync()).Name = "box";
            (await context.Set<TaxRate>().SingleAsync()).Name = "Renamed rate";
            (await context.Set<Seller>().SingleAsync()).AccountingCurrency = "EUR";
            (await context.Set<SellerBankAccount>().SingleAsync()).Iban = "CZ0000000000000000000000";
            await context.SaveChangesAsync();
            return true;
        });

        // The table of words changes too, as with a release.
        _words.Mark = " (changed)";

        var invoiceAfter = await ShownAsync(client, invoice);
        var noteAfter = await ShownAsync(client, note);
        Assert.Equal(invoiceBefore.Snapshot, invoiceAfter.Snapshot);
        Assert.Equal(invoiceBefore.Print, invoiceAfter.Print);
        Assert.Equal(invoiceBefore.Pdf, invoiceAfter.Pdf);
        Assert.Equal(noteBefore.Snapshot, noteAfter.Snapshot);
        Assert.Equal(noteBefore.Print, noteAfter.Print);
        Assert.Equal(noteBefore.Pdf, noteAfter.Pdf);
        // What a PDF made now would say, and not only the stored file.
        var documents = await InScopeAsync(static (_, context) => context.Set<Invoice>().AsNoTracking().Include(static i => i.Lines).Include(static i => i.VatRows).Include(static i => i.Instalments).ToListAsync());
        Assert.All(documents, static d => Assert.Contains("(issued)", InvoicePdfContent.Of(d).Title, StringComparison.Ordinal));

        // The list shows the names the document keeps, without the lines.
        var (list, _) = await SendAsync(client, HttpMethod.Get, "/api/v1/invoices", HttpStatusCode.OK);
        var listed = list.GetProperty("items")[0].GetProperty("snapshot");
        Assert.Equal("Customer Ltd", listed.GetProperty("customer").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("lines").ValueKind);
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("labels").ValueKind);

        // Stored at the confirmation, with its hash; the send attaches that file.
        var rows = await InScopeAsync(static (_, context) => context.Set<IssuedFile>().AsNoTracking().ToListAsync());
        Assert.Equal(2, rows.Count);
        var stored = rows.Single(r => r.DocumentId == Guid.Parse(world.Invoice));
        Assert.Equal((IssuedFileOrigins.Issued, Convert.ToHexString(SHA256.HashData(invoiceBefore.Pdf))), (stored.Origin, Convert.ToHexString(stored.Sha256)));
        await SendAsync(client, HttpMethod.Post, invoice + "/actions/send", HttpStatusCode.Accepted, new { recipients = Recipients });
        var mail = Assert.Single(_host.Mail.Queued);
        Assert.Equal(invoiceBefore.Pdf, Assert.Single(mail.Attachments!).Content.ToArray());
        Assert.Contains("(issued)", mail.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain("(changed)", mail.Text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("requirement", "IS4")]
    public async Task Documents_without_a_copy_are_completed_once_and_marked()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await IssueAsync(client);
        // As documents issued before: the parties and the account only, and no stored file.
        await InScopeAsync(static async (_, context) =>
        {
            foreach (var document in await context.Set<Invoice>().ToListAsync())
            {
                var old = JsonSerializer.Deserialize<System.Text.Json.Nodes.JsonObject>(document.Snapshot!)!;
                // The invoice keeps its words, the credit note has none.
                foreach (var name in old.Select(static p => p.Key).Where(k => k is not ("seller" or "customer" or "bank") && !(k == "labels" && !document.IsCreditNote)).ToList())
                {
                    old.Remove(name);
                }

                document.Snapshot = old.ToJsonString();
            }

            context.RemoveRange(await context.Set<IssuedFile>().ToListAsync());
            await context.SaveChangesAsync();
            return true;
        });
        const string Url = "/api/v1/issued-documents/actions/complete";
        _words.Mark = " (later)";

        var (copies, _) = await SendAsync(client, HttpMethod.Post, Url, HttpStatusCode.OK);
        var (files, _) = await SendAsync(client, HttpMethod.Post, Url, HttpStatusCode.OK);
        var (again, _) = await SendAsync(client, HttpMethod.Post, Url, HttpStatusCode.OK);

        Assert.Equal((2, 2), (copies.GetProperty("completed").GetInt32(), copies.GetProperty("remaining").GetInt32()));
        Assert.Equal((2, 0), (files.GetProperty("completed").GetInt32(), files.GetProperty("remaining").GetInt32()));
        Assert.Equal((0, 0), (again.GetProperty("completed").GetInt32(), again.GetProperty("remaining").GetInt32()));
        var (read, _) = await SendAsync(client, HttpMethod.Get, $"/api/v1/invoices/{world.Invoice}", HttpStatusCode.OK);
        var copy = read.GetProperty("snapshot");
        Assert.True(copy.GetProperty("completedLater").GetBoolean());
        Assert.Equal("Seller Ltd", copy.GetProperty("seller").GetProperty("name").GetString());
        Assert.Equal("Faktura (issued)", copy.GetProperty("labels").GetProperty("title").GetString());
        var (note, _) = await SendAsync(client, HttpMethod.Get, $"/api/v1/credit-notes/{world.Note}", HttpStatusCode.OK);
        Assert.EndsWith("(later)", note.GetProperty("snapshot").GetProperty("labels").GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.All(await InScopeAsync(static (_, context) => context.Set<IssuedFile>().AsNoTracking().ToListAsync()), static r => Assert.Equal(IssuedFileOrigins.CompletedLater, r.Origin));
    }

    [Fact]
    [Trait("requirement", "IS5")]
    public async Task The_old_systems_own_file_of_a_loaded_document_is_its_stored_file()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await IssueAsync(client);
        var old = Encoding.ASCII.GetBytes("%PDF-1.4 of the old system");
        await InScopeAsync(async (services, context) =>
        {
            var document = await context.Set<Invoice>().SingleAsync(i => i.Id == Guid.Parse(world.Invoice));
            document.SnapshotSource = SnapshotSources.Migration;
            context.RemoveRange(await context.Set<IssuedFile>().ToListAsync());
            using var content = new MemoryStream(old);
            await services.GetRequiredService<IRecordFiles>().AddAsync(new FileOwner("Invoicing.Invoice", document.Id), new FileUpload("scan.pdf", content), CancellationToken.None);
            await context.SaveChangesAsync();
            return true;
        });

        Assert.Equal(old, await client.GetByteArrayAsync($"/api/v1/invoices/{world.Invoice}/pdf"));
        var row = await InScopeAsync(static (_, context) => context.Set<IssuedFile>().AsNoTracking().SingleAsync());
        Assert.Equal(IssuedFileOrigins.OldSystem, row.Origin);
    }

    [Fact]
    [Trait("requirement", "IS4")]
    [Trait("requirement", "IS5")]
    public async Task The_completion_copies_the_old_file_of_a_loaded_document_and_the_copy_stays_when_the_records_file_changes()
    {
        var client = _host.Client(InvoicingHost.Admin);
        var world = await IssueAsync(client);
        var old = Encoding.ASCII.GetBytes("%PDF-1.4 of the old system");
        var id = Guid.Parse(world.Invoice);
        var owner = new FileOwner("Invoicing.Invoice", id);
        // As after a load: a copy of the current version, the old system's file on the record and no stored file.
        var scan = await InScopeAsync(async (services, context) =>
        {
            var document = await context.Set<Invoice>().SingleAsync(i => i.Id == id);
            document.SnapshotSource = SnapshotSources.Migration;
            context.RemoveRange(await context.Set<IssuedFile>().ToListAsync());
            using var content = new MemoryStream(old);
            var added = await services.GetRequiredService<IRecordFiles>().AddAsync(owner, new FileUpload("scan.pdf", content), CancellationToken.None);
            await context.SaveChangesAsync();
            return added.Id;
        });
        const string Url = "/api/v1/issued-documents/actions/complete";

        var (first, _) = await SendAsync(client, HttpMethod.Post, Url, HttpStatusCode.OK);

        Assert.Equal((2, 0), (first.GetProperty("completed").GetInt32(), first.GetProperty("remaining").GetInt32()));
        var copied = await InScopeAsync((_, context) => context.Set<IssuedFile>().AsNoTracking().SingleAsync(f => f.DocumentId == id));
        Assert.Equal(IssuedFileOrigins.OldSystem, copied.Origin);

        // The file of the record is removed and another takes its place, named as the download is.
        var (read, _) = await SendAsync(client, HttpMethod.Get, $"/api/v1/invoices/{world.Invoice}", HttpStatusCode.OK);
        await InScopeAsync(async (services, context) =>
        {
            var files = services.GetRequiredService<IRecordFiles>();
            Assert.True(await files.RemoveAsync(owner, scan, CancellationToken.None));
            using var content = new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.4 put there later"));
            await files.AddAsync(owner, new FileUpload(read.GetProperty("documentNumber").GetString() + ".pdf", content), CancellationToken.None);
            await context.SaveChangesAsync();
            return true;
        });

        var (again, _) = await SendAsync(client, HttpMethod.Post, Url, HttpStatusCode.OK);

        Assert.Equal((0, 0), (again.GetProperty("completed").GetInt32(), again.GetProperty("remaining").GetInt32()));
        Assert.Equal(old, await client.GetByteArrayAsync($"/api/v1/invoices/{world.Invoice}/pdf"));
        var kept = await InScopeAsync((_, context) => context.Set<IssuedFile>().AsNoTracking().SingleAsync(f => f.DocumentId == id));
        Assert.Equal((copied.FileId, copied.Origin, copied.CreatedAt), (kept.FileId, kept.Origin, kept.CreatedAt));
    }
}
