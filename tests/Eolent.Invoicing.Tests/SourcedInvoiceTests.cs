using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Contracts;
using Eolent.Kernel.Errors;

namespace Eolent.Invoicing.Tests;

/// <summary>The host's grant and the checks of a source (PRD O1); the rest is in the data contract, on real databases.</summary>
public sealed class SourcedInvoiceTests
{
    private static SourcedInvoiceService Service(ServiceTests.Fixture f, bool granted)
        => new(f.Invoicing, f.Invoices, f.Events, new ServiceTests.Clock(), new SourcedInvoiceGrant(granted));

    private static SourcedInvoiceRequest Request(ServiceTests.Fixture f, InvoiceSource source)
        => new(source, f.Seller.Id, ServiceTests.Fixture.CustomerCompany, [new SourcedInvoiceLine("Goods", 1m, f.Standard.Id, 10m)]);

    [Fact]
    [Trait("requirement", "O1")]
    public async Task Without_the_grant_of_the_host_nothing_is_created_but_a_source_can_be_looked_up()
    {
        var f = new ServiceTests.Fixture();
        var service = Service(f, false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateDraftAsync(Request(f, new InvoiceSource("Sales", "order", "1")), CancellationToken.None));

        Assert.Empty(f.Invoices.Rows);
        Assert.Null(await service.FindBySourceAsync("Sales", "order", "1", CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "O1")]
    [Trait("requirement", "O3")]
    public async Task A_draft_for_a_source_takes_todays_date_no_number_and_does_not_commit()
    {
        var f = new ServiceTests.Fixture();

        var created = await Service(f, true).CreateDraftAsync(Request(f, new InvoiceSource("Sales", "order", "1")), CancellationToken.None);

        var invoice = Assert.Single(f.Invoices.Rows);
        Assert.Equal((created.Id, "draft", null), (invoice.Id, created.Status, created.DocumentNumber));
        Assert.Equal((new DateOnly(2026, 11, 24), new DateOnly(2026, 12, 8)), (invoice.IssueDate, invoice.DueDate));
        Assert.Equal(0, f.Unit.Commits);
        Assert.Equal("invoicing.invoice.created", Assert.Single(f.Events.Published).Type);
    }

    [Theory]
    [Trait("requirement", "O1")]
    [InlineData("", "order", "1", 0, "/source/module")]
    [InlineData("Sales", " ", "1", 0, "/source/type")]
    [InlineData("Sales", "order", "", 0, "/source/id")]
    [InlineData("Sales", "order", "1", 256, "/source/label")]
    public async Task A_source_has_its_three_parts_within_their_lengths(string module, string type, string id, int label, string field)
    {
        var f = new ServiceTests.Fixture();
        var request = Request(f, new InvoiceSource(module, type, id, new string('x', label)));

        var error = await Assert.ThrowsAsync<EolentValidationException>(() => Service(f, true).CreateDraftAsync(request, CancellationToken.None));

        Assert.Equal(field, Assert.Single(error.Items).BodyPath);
        Assert.Empty(f.Invoices.Rows);
    }

    [Fact]
    [Trait("requirement", "DC6")]
    public async Task A_line_from_another_module_may_carry_a_line_discount()
    {
        var f = new ServiceTests.Fixture();
        var request = Request(f, new InvoiceSource("Sales", "order", "1")) with { Lines = [new SourcedInvoiceLine("Goods", 3m, f.Standard.Id, 33.33m, DiscountPercent: 10m)] };

        await Service(f, true).CreateDraftAsync(request, CancellationToken.None);

        var line = Assert.Single(Assert.Single(f.Invoices.Rows).Lines);
        Assert.Equal((10m, 89.99m), (line.DiscountPercent, line.LineTotal));
    }
}
