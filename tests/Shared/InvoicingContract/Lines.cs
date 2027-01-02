using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.DataContract;

/// <summary>PRD I16 on a real database: the positions of the lines are unique there, so a save that reorders them must not collide, and a refused one leaves nothing.</summary>
public abstract partial class InvoicingDataContract
{
    [Fact]
    [Trait("requirement", "I16")]
    public async Task A_draft_saved_whole_reorders_adds_and_removes_its_lines_or_changes_nothing()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);

        static List<JsonElement> Lines(params object[] lines) => [.. lines.Select(static l => JsonSerializer.SerializeToElement(l))];
        object Line(string narration, Guid? id = null, Guid? tax = null) => new { id, taxRateId = tax ?? rate, narration, quantity = 1, unitPrice = 10 };
        Guid id;
        await using (var scope = host.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<InvoiceService>();
            id = (await service.CreateWithLinesAsync(new CreateInvoice(seller, CustomerCompany, new DateOnly(2026, 11, 24)), Lines(Line("a"), Line("b"), Line("c")), 500, CancellationToken.None)).Id;
        }

        async Task<List<InvoiceLine>> StoredAsync()
        {
            await using var scope = host.CreateAsyncScope();
            return [.. (await scope.ServiceProvider.GetRequiredService<InvoiceService>().GetRequiredAsync(id, CancellationToken.None)).Lines.OrderBy(static l => l.Position)];
        }

        async Task SaveAsync(List<JsonElement> lines)
        {
            await using var scope = host.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<InvoiceService>();
            var invoice = await service.GetRequiredAsync(id, CancellationToken.None);
            await service.UpdateWithLinesAsync(invoice, Patch.Read(JsonSerializer.SerializeToElement(new { }), []), lines, 500, CancellationToken.None);
        }

        var stored = await StoredAsync();
        Guid a = stored[0].Id, b = stored[1].Id, c = stored[2].Id;
        await SaveAsync(Lines(Line("c", c), Line("new"), Line("a", a)));
        stored = await StoredAsync();
        Assert.Equal(["c", "new", "a"], stored.Select(static l => l.Narration));
        Assert.Equal((c, a), (stored[0].Id, stored[2].Id));
        Assert.DoesNotContain(stored, l => l.Id == b);

        // Two lines change places: the positions of the rows must not collide while they are written.
        await SaveAsync(Lines(Line("a", a), Line("new", stored[1].Id), Line("c", c)));
        Assert.Equal(["a", "new", "c"], (await StoredAsync()).Select(static l => l.Narration));

        var refused = await Assert.ThrowsAsync<EolentValidationException>(() => SaveAsync(Lines(Line("changed", a), Line("x", tax: Guid.NewGuid()))));
        Assert.Equal(("Invoicing.Line.TaxRateNotFound", "/lines/1/taxRateId"), (refused.Items.Single().Code, refused.Items.Single().BodyPath));
        Assert.Equal(["a", "new", "c"], (await StoredAsync()).Select(static l => l.Narration));
    }
}
