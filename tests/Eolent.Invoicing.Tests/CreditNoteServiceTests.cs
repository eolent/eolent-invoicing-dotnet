using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Fixture = Eolent.Invoicing.Tests.ServiceTests.Fixture;

namespace Eolent.Invoicing.Tests;

/// <summary>The use cases of credit notes (PRD CN1 to CN11), with the stores and the sequence replaced by lists in memory.</summary>
public sealed class CreditNoteServiceTests
{
    private static readonly DateOnly Day = new(2026, 11, 24);

    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);

    private static CancellationToken None => CancellationToken.None;

    /// <summary>A fixture whose seller has a credit note series.</summary>
    internal static async Task<Fixture> ShopAsync()
    {
        var f = new Fixture();
        await f.SellerService.AddSeriesAsync(f.Seller, new CreateSeries("CN{yyyy}{counter:000}", 1, DocumentTypes.CreditNote), None);
        return f;
    }

    // 2 x 50 at 21 % and a typed 10 at 12 %: 100 + 21 and 10 + 1.20.
    private static async Task<Invoice> SoldAsync(Fixture f, string currency = "CZK", decimal? rate = null)
    {
        var invoice = await f.Invoicing.CreateAsync(new CreateInvoice(f.Seller.Id, Fixture.CustomerCompany, Day, currency, Note: "Thank you", ConversionRate: rate), None);
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Goods", 2m, 50m), None);
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Reduced.Id, "Delivery", LineTotal: 10m), None);
        await f.Invoicing.ConfirmAsync(invoice, None);
        return invoice;
    }

    private static CreateCreditNote Request(IReadOnlyList<CreditNoteLineRequest>? lines = null, string? reason = "Goods returned") => new(TaxPointDate: Day, Reason: reason, Lines: lines);

    private static CreditNoteLineRequest ByLine(Invoice invoice, int position, decimal? quantity = null) => new(invoice.Lines.Single(l => l.Position == position).Id, quantity);

    private static CreditNoteLineRequest ByRate(decimal percent, decimal amount) => new(RatePercent: percent, Narration: "Rebate", Amount: amount);

    private static async Task<Invoice> CreditAsync(Fixture f, Invoice invoice, params CreditNoteLineRequest[] lines)
    {
        var note = await f.CreditNotes.CreateAsync(invoice.Id, Request(lines.Length == 0 ? null : lines), None);
        await f.CreditNotes.ConfirmAsync(note, None);
        return note;
    }

    private static async Task<string> RefusedAsync(Func<Task> action) => (await Assert.ThrowsAsync<EolentValidationException>(action)).Items.Single().Code;

    private static async Task<(string Code, int Status)> ConflictAsync(Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<EolentException>(action);
        return (error.Code, error.Status);
    }

    [Fact]
    [Trait("requirement", "CN1")]
    [Trait("requirement", "CN2")]
    public async Task A_draft_credit_note_repeats_the_invoice_and_is_dated_today_with_the_tax_point_date_of_the_user()
    {
        var f = await ShopAsync();
        var invoice = await SoldAsync(f, "EUR", 24.335m);
        var note = await f.CreditNotes.CreateAsync(invoice.Id, new CreateCreditNote(new DateOnly(2026, 11, 20), Note: " sorry "), None);

        Assert.Equal((DocumentTypes.CreditNote, InvoiceStatuses.Draft, invoice.Id, invoice.DocumentNumber), (note.DocumentType, note.Status, note.CorrectsInvoiceId, note.CorrectedDocumentNumber));
        Assert.Equal((new DateOnly(2026, 11, 24), new DateOnly(2026, 11, 20), "sorry"), (note.IssueDate, note.TaxPointDate, note.Note));
        Assert.Equal((invoice.SellerId, invoice.CustomerCompanyId, "EUR", 24.335m, "CZK", "cs", invoice.PaymentMethod), (note.SellerId, note.CustomerCompanyId, note.Currency, note.ConversionRate, note.AccountingCurrency, note.PrintLanguage, note.PaymentMethod));
        Assert.Equal((0, (Guid?)null, false), (note.PaymentTermDays, note.BankAccountId, note.PaidAtConfirmation));
        Assert.Null(note.DocumentNumber);
        Assert.Null(note.GrandTotal);
        Assert.Null(note.Reason);

        Assert.Equal("Invoicing.CreditNote.IssueDateBeforeInvoice", await RefusedAsync(() => f.CreditNotes.CreateAsync(invoice.Id, new CreateCreditNote(Day, IssueDate: Day.AddDays(-1)), None)));
        await Assert.ThrowsAsync<EolentValidationException>(() => f.CreditNotes.CreateAsync(invoice.Id, new CreateCreditNote(null), None));
    }

    [Fact]
    [Trait("requirement", "CN2")]
    [Trait("requirement", "I3b")]
    public async Task Only_a_confirmed_invoice_with_a_total_above_zero_can_be_credited()
    {
        var f = await ShopAsync();
        var draft = await f.DraftAsync();
        Assert.Equal(("Invoicing.CreditNote.InvoiceNotConfirmed", 409), await ConflictAsync(() => f.CreditNotes.CreateAsync(draft.Id, Request(), None)));

        var free = await f.ConfirmedAsync(total: 0m);
        Assert.Equal(("Invoicing.CreditNote.InvoiceNotCreditable", 409), await ConflictAsync(() => f.CreditNotes.CreateAsync(free.Id, Request(), None)));

        // A negative invoice issued before the rule: read as it was, and not creditable.
        var old = await f.ConfirmedAsync();
        (old.TotalLines, old.GrandTotal) = (-100m, -121m);
        Assert.Equal(-121m, (await f.Invoicing.GetAsync(old.Id, None))!.GrandTotal);
        Assert.Equal(("Invoicing.CreditNote.InvoiceNotCreditable", 409), await ConflictAsync(() => f.CreditNotes.CreateAsync(old.Id, Request(), None)));

        await Assert.ThrowsAsync<EolentException>(() => f.CreditNotes.CreateAsync(Guid.NewGuid(), Request(), None));
        var note = await CreditAsync(f, await SoldAsync(f));
        Assert.Equal(404, (await Assert.ThrowsAsync<EolentException>(() => f.CreditNotes.CreateAsync(note.Id, Request(), None))).Status);
    }

    [Fact]
    [Trait("requirement", "CN2")]
    public async Task No_tax_rate_of_today_is_read_and_an_invoice_without_a_known_accounting_currency_is_not_credited()
    {
        var f = await ShopAsync();
        var invoice = await SoldAsync(f);
        var older = await SoldAsync(f);
        f.Standard.Status = MasterStatuses.Deactivated;
        f.Standard.ValidTo = Day.AddDays(-30);
        f.Standard.RatePercent = 30m;
        f.RateStore.Rows.Remove(f.Reduced);
        var note = await CreditAsync(f, invoice);
        Assert.Equal([12m, 21m], note.VatRows.Select(static r => r.RatePercent));
        Assert.Equal(-132.2m, note.GrandTotal);

        // A row from before the invoice kept its accounting currency takes the seller's.
        older.AccountingCurrency = null;
        Assert.Equal("CZK", (await f.CreditNotes.CreateAsync(older.Id, Request(), None)).AccountingCurrency);

        // Its rate says it was converted to another currency than the seller's of today, which is its own: the old one is not known.
        older.ConversionRate = 24m;
        Assert.Equal(("Invoicing.CreditNote.AccountingCurrencyUnknown", 409), await ConflictAsync(() => f.CreditNotes.CreateAsync(older.Id, Request(), None)));
    }

    [Fact]
    [Trait("requirement", "CN3")]
    public async Task A_line_is_credited_by_line_or_by_rate_and_a_draft_without_lines_takes_all_that_remains()
    {
        var f = await ShopAsync();
        var invoice = await SoldAsync(f);
        var all = await f.CreditNotes.CreateAsync(invoice.Id, Request(), None);
        Assert.Equal([(invoice.Lines[0].Id, -2m, -100m), (invoice.Lines[1].Id, -1m, -10m)], all.Lines.Select(static l => (l.CorrectsLineId!.Value, l.Quantity, l.LineTotal)));

        var mixed = await f.CreditNotes.CreateAsync(invoice.Id, Request([ByLine(invoice, 1, 0.5m), ByRate(12m, 4m), ByLine(invoice, 1)]), None);
        Assert.Equal([(-0.5m, -25m, 50m, "Goods"), (-1m, -4m, null, "Rebate"), (-1.5m, -75m, 50m, "Goods")], mixed.Lines.OrderBy(static l => l.Position).Select(static l => (l.Quantity, l.LineTotal, l.UnitPrice, l.Narration)));
        Assert.Equal([1, 2, 3], mixed.Lines.Select(static l => l.Position).Order());

        foreach (var (line, code) in new (CreditNoteLineRequest, string)[]
        {
            (ByLine(invoice, 1, 3m), "Invoicing.CreditNote.LineExceeded"),
            (ByLine(invoice, 1, -1m), "Invoicing.CreditNote.LineExceeded"),
            (ByLine(invoice, 2, 0.5m), "Invoicing.CreditNote.TypedLineOnlyWhole"),
            (new CreditNoteLineRequest(Guid.NewGuid()), "Invoicing.CreditNote.LineNotOnInvoice"),
            (ByRate(15m, 1m), "Invoicing.CreditNote.RateNotOnInvoice"),
            (ByRate(21m, 100.01m), "Invoicing.CreditNote.RateExceeded"),
        })
        {
            Assert.Equal(code, await RefusedAsync(() => f.CreditNotes.CreateAsync(invoice.Id, Request([line]), None)));
        }

        // Neither form is mixed with the other, and the client gives positive amounts.
        foreach (var line in new[]
        {
            new CreditNoteLineRequest(invoice.Lines[0].Id, Amount: 1m), new CreditNoteLineRequest(invoice.Lines[0].Id, 0m), new CreditNoteLineRequest(invoice.Lines[0].Id, 0.00001m),
            new CreditNoteLineRequest(invoice.Lines[0].Id, RatePercent: 21m), new CreditNoteLineRequest(), new CreditNoteLineRequest(RatePercent: 21m, Narration: "x"),
            new CreditNoteLineRequest(RatePercent: 21m, Amount: 1m), ByRate(21m, -1m), ByRate(21m, 0m), ByRate(21m, 0.001m), new CreditNoteLineRequest(RatePercent: 21m, Narration: "x", Amount: 1m, Quantity: 1m),
        })
        {
            await Assert.ThrowsAsync<EolentValidationException>(() => f.CreditNotes.CreateAsync(invoice.Id, Request([line]), None));
        }
    }

    [Fact]
    [Trait("requirement", "CN4")]
    public async Task An_erased_customer_and_an_erased_and_deactivated_seller_do_not_stop_a_credit_note()
    {
        var f = await ShopAsync();
        var account = new SellerBankAccount { Id = Guid.CreateVersion7(), SellerId = f.Seller.Id, Name = "Main", Iban = "CZ65" };
        f.Seller.BankAccounts.Add(account);
        var invoice = await SoldAsync(f);
        invoice.BankAccountId = account.Id;
        var snapshot = JsonSerializer.Deserialize<InvoiceSnapshot>(invoice.Snapshot!, SnapshotJson)! with { Bank = new BankSnapshot("Main", "CZ65", null, null) };
        invoice.Snapshot = JsonSerializer.Serialize(snapshot, SnapshotJson);

        // Nothing is read from Parties: not even that the companies are there.
        f.Companies.Rows.Clear();
        f.Seller.Status = MasterStatuses.Deactivated;

        var note = await CreditAsync(f, invoice);
        var taken = JsonSerializer.Deserialize<InvoiceSnapshot>(note.Snapshot!, SnapshotJson)!;
        Assert.Equal((snapshot.Seller.Name, snapshot.Customer.Name, snapshot.Customer.TaxNumber, (BankSnapshot?)null), (taken.Seller.Name, taken.Customer.Name, taken.Customer.TaxNumber, taken.Bank));
        Assert.Equal(invoice.SnapshotSource, note.SnapshotSource);
        Assert.Null(note.BankAccountId);
    }

    [Fact]
    [Trait("requirement", "CN5")]
    public async Task More_than_was_invoiced_is_refused_when_a_draft_is_saved_and_again_when_it_is_confirmed()
    {
        var f = await ShopAsync();
        var invoice = await SoldAsync(f);

        // Two drafts of the whole invoice: a draft reserves nothing.
        var first = await f.CreditNotes.CreateAsync(invoice.Id, Request([ByLine(invoice, 1), ByLine(invoice, 2)]), None);
        var second = await f.CreditNotes.CreateAsync(invoice.Id, Request([ByRate(21m, 0.01m)]), None);
        await f.CreditNotes.ConfirmAsync(first, None);

        Assert.Equal("Invoicing.CreditNote.RateExceeded", await RefusedAsync(() => f.CreditNotes.ConfirmAsync(second, None)));
        Assert.True(second.IsDraft);
        Assert.Null(second.DocumentNumber);
        Assert.Equal("Invoicing.CreditNote.RateExceeded", await RefusedAsync(() => f.CreditNotes.CreateAsync(invoice.Id, Request([ByRate(21m, 0.01m)]), None)));
        Assert.Equal(-132.2m, invoice.CreditedTotal);

        // Nothing remains: a draft without lines has none, and is not confirmed.
        var empty = await f.CreditNotes.CreateAsync(invoice.Id, Request(), None);
        Assert.Empty(empty.Lines);
        Assert.Equal("Invoicing.CreditNote.NoLines", await RefusedAsync(() => f.CreditNotes.ConfirmAsync(empty, None)));
    }

    [Fact]
    [Trait("requirement", "CN7")]
    [Trait("requirement", "CN8")]
    [Trait("requirement", "CN9")]
    [Trait("requirement", "N2")]
    public async Task Confirming_takes_a_number_of_the_credit_note_series_and_lowers_what_the_invoice_charged()
    {
        var f = await ShopAsync();
        var invoice = await SoldAsync(f, "EUR", 24.335m);
        Assert.Equal((0m, 0m), (invoice.CreditedTotal, invoice.CreditedTotalAccounting));
        var note = await CreditAsync(f, invoice, ByLine(invoice, 1, 1m));

        Assert.Equal((InvoiceStatuses.Confirmed, "CN2026001", new DateOnly(2026, 11, 24)), (note.Status, note.DocumentNumber, note.IssueDate));
        Assert.NotNull(note.ConfirmedAt);
        Assert.Equal((-50m, -60.5m, -1216.75m), (note.TotalLines, note.GrandTotal, note.TotalLinesAccounting));
        var row = Assert.Single(note.VatRows);
        Assert.Equal((21m, -50m, -10.5m, -60.5m, -1216.75m, -255.52m, -1472.27m), (row.RatePercent, row.Base, row.Vat, row.Total, row.BaseAccounting, row.VatAccounting, row.TotalAccounting));
        Assert.Equal((-60.5m, -1472.27m), (invoice.CreditedTotal, invoice.CreditedTotalAccounting));

        var rest = await CreditAsync(f, invoice);
        Assert.Equal("CN2026002", rest.DocumentNumber);
        Assert.Equal((-invoice.GrandTotal, -invoice.GrandTotalAccounting), (invoice.CreditedTotal, invoice.CreditedTotalAccounting));
    }

    [Fact]
    [Trait("requirement", "CN7")]
    public async Task A_credit_note_needs_a_line_a_reason_something_to_credit_and_a_series()
    {
        var f = new Fixture();
        var invoice = await SoldAsync(f);
        var note = await f.CreditNotes.CreateAsync(invoice.Id, Request(reason: null), None);
        Assert.Equal("Invoicing.CreditNote.ReasonRequired", await RefusedAsync(() => f.CreditNotes.ConfirmAsync(note, None)));
        await f.CreditNotes.UpdateAsync(note, Header("""{ "reason": "Wrong quantity" }"""), None);
        Assert.Equal("Invoicing.CreditNote.SellerHasNoCreditNoteSeries", await RefusedAsync(() => f.CreditNotes.ConfirmAsync(note, None)));
        await f.SellerService.AddSeriesAsync(f.Seller, new CreateSeries("CN{counter:00}", 1, DocumentTypes.CreditNote), None);

        await f.CreditNotes.UpdateAsync(note, new CreditNotePatch(Patch.Read(JsonDocument.Parse("{}").RootElement, []), []), None);
        Assert.Equal("Invoicing.CreditNote.NoLines", await RefusedAsync(() => f.CreditNotes.ConfirmAsync(note, None)));
        await Assert.ThrowsAsync<EolentValidationException>(() => f.CreditNotes.CreateAsync(invoice.Id, Request(reason: new string('x', 1001)), None));
        await Assert.ThrowsAsync<EolentValidationException>(() => f.CreditNotes.UpdateAsync(note, Header($$"""{ "reason": "{{new string('x', 1001)}}" }"""), None));

        // A part so small that it rounds to nothing credits nothing.
        var cheap = await f.DraftAsync();
        await f.Invoicing.AddLineAsync(cheap, new CreateLine(f.Standard.Id, "Screws", 100m, 0.01m), None);
        await f.Invoicing.ConfirmAsync(cheap, None);
        var nothing = await f.CreditNotes.CreateAsync(cheap.Id, Request([ByLine(cheap, 1, 0.4m)]), None);
        Assert.Equal("Invoicing.CreditNote.NothingCredited", await RefusedAsync(() => f.CreditNotes.ConfirmAsync(nothing, None)));
        Assert.Equal(0m, cheap.CreditedTotal);
    }

    private static CreditNotePatch Header(string json) => new(Patch.Read(JsonDocument.Parse(json).RootElement, ["issueDate", "taxPointDate", "reason", "note"]), null);

    [Fact]
    [Trait("requirement", "CN10")]
    [Trait("requirement", "I5")]
    public async Task A_draft_credit_note_is_changed_and_deleted_and_a_confirmed_one_is_final()
    {
        var f = await ShopAsync();
        var invoice = await SoldAsync(f);
        var note = await f.CreditNotes.CreateAsync(invoice.Id, Request(), None);
        await f.CreditNotes.UpdateAsync(note, Header("""{ "issueDate": "2026-11-30", "taxPointDate": "2026-11-26", "reason": " Damaged ", "note": "n" }"""), None);
        Assert.Equal((new DateOnly(2026, 11, 30), new DateOnly(2026, 11, 26), "Damaged", "n", new DateOnly(2026, 11, 30), 2), (note.IssueDate, note.TaxPointDate, note.Reason, note.Note, note.DueDate, note.Lines.Count));
        await Assert.ThrowsAsync<EolentValidationException>(() => f.CreditNotes.UpdateAsync(note, Header("""{ "taxPointDate": null }"""), None));
        Assert.Equal("Invoicing.CreditNote.IssueDateBeforeInvoice", await RefusedAsync(() => f.CreditNotes.UpdateAsync(note, Header("""{ "issueDate": "2026-11-01" }"""), None)));

        // The lines are replaced as a whole; a set that breaks a rule changes nothing.
        var patch = Patch.Read(JsonDocument.Parse("{}").RootElement, []);
        await Assert.ThrowsAsync<EolentValidationException>(() => f.CreditNotes.UpdateAsync(note, new CreditNotePatch(patch, [ByRate(21m, 1000m)]), None));
        Assert.Equal(2, note.Lines.Count);
        await f.CreditNotes.UpdateAsync(note, new CreditNotePatch(patch, [ByRate(21m, 1m)]), None);
        Assert.Equal(-1m, Assert.Single(note.Lines).LineTotal);
        Assert.Equal(-1.21m, (await f.CreditNotes.CalculateAsync(note, None)).Totals.GrandTotal);

        var other = await f.CreditNotes.CreateAsync(invoice.Id, Request(), None);
        await f.CreditNotes.DeleteDraftAsync(other, None);
        await Assert.ThrowsAsync<EolentException>(() => f.CreditNotes.GetRequiredAsync(other.Id, None));

        await f.CreditNotes.ConfirmAsync(note, None);
        foreach (var refused in new Func<Task>[]
        {
            () => f.CreditNotes.UpdateAsync(note, Header("""{ "note": "x" }"""), None),
            () => f.CreditNotes.DeleteDraftAsync(note, None),
            () => f.CreditNotes.ConfirmAsync(note, None),
        })
        {
            Assert.Equal(("Invoicing.CreditNote.NotDraft", 409), await ConflictAsync(refused));
        }
    }

    [Fact]
    [Trait("requirement", "CN10")]
    public async Task A_draft_shows_the_totals_that_a_confirmation_now_would_store()
    {
        var f = await ShopAsync();
        var invoice = await f.DraftAsync();
        await f.Invoicing.AddLineAsync(invoice, new CreateLine(f.Standard.Id, "Screws", 3m, 0.05m), None);
        await f.Invoicing.ConfirmAsync(invoice, None);
        var third = await f.CreditNotes.CreateAsync(invoice.Id, Request([ByLine(invoice, 1, 1m)]), None);
        Assert.Equal(-0.06m, (await f.CreditNotes.CalculateAsync(third, None)).Totals.GrandTotal);
        foreach (var amount in new[] { 0.03m, 0.03m, 0.04m })
        {
            await CreditAsync(f, invoice, ByRate(21m, amount));
        }

        // The three took the whole VAT of 0.03: what was 0.05 + 0.01 is now what remains, 0.05 and nothing.
        Assert.Equal(-0.05m, (await f.CreditNotes.CalculateAsync(third, None)).Totals.GrandTotal);
        await f.CreditNotes.ConfirmAsync(third, None);
        Assert.Equal((-0.05m, -invoice.GrandTotal!.Value), (third.GrandTotal!.Value, invoice.CreditedTotal));
    }

    [Fact]
    [Trait("requirement", "CN11")]
    [Trait("requirement", "I10")]
    [Trait("requirement", "K1")]
    [Trait("requirement", "K3")]
    public async Task No_invoice_operation_or_lookup_knows_a_credit_note_and_the_other_way_round()
    {
        var f = await ShopAsync();
        var invoice = await SoldAsync(f);
        f.Events.Clear();
        var note = await CreditAsync(f, invoice, ByLine(invoice, 1, 1m));
        Assert.DoesNotContain(f.Events.Published, static e => e.Type.StartsWith("invoicing.invoice.", StringComparison.Ordinal));

        await Assert.ThrowsAsync<EolentException>(() => f.Invoicing.GetRequiredAsync(note.Id, None));
        await Assert.ThrowsAsync<EolentException>(() => f.CreditNotes.GetRequiredAsync(invoice.Id, None));
        var filter = new InvoiceFilter(null, null, null, null, null, null);
        Assert.Equal([invoice.Id], (await f.Invoicing.ListAsync(10, null, filter, None)).Items.Select(static i => i.Id));
        Assert.Equal(1, await f.Invoicing.CountAsync(filter, None));
        Assert.Equal([note.Id], (await f.CreditNotes.ListAsync(10, null, filter, None)).Items.Select(static i => i.Id));
        Assert.Equal(invoice.DocumentNumber, (await f.CreditNotes.ListAsync(10, null, filter, None)).Items[0].CorrectedDocumentNumber);
        Assert.Equal(1, await f.CreditNotes.CountAsync(filter with { CorrectsInvoiceId = invoice.Id }, None));
        Assert.Equal(0, await f.CreditNotes.CountAsync(filter with { CorrectsInvoiceId = Guid.NewGuid() }, None));

        Assert.Null(await f.Invoicing.GetAsync(note.Id, None));
        Assert.Equal([invoice.Id], (await f.Invoicing.GetManyAsync([invoice.Id, note.Id], None)).Select(static i => i.Id));
        Assert.Empty(await f.Invoicing.SearchAsync("CN2026", 10, None));
        Assert.Equal([invoice.Id], (await f.Invoicing.ListByTaxPointAsync(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 10, null, None)).Select(static i => i.Id));

        var writer = new InvoicePaymentStateWriter(f.Invoices, f.Unit, f.Events, new ServiceTests.Clock(), new PaymentStateGrant(true));
        await Assert.ThrowsAsync<EolentException>(() => writer.UpdateAsync(note.Id, InvoicePaymentStates.Paid, 1m, 1, None));
        Assert.Null(note.PaymentState);
    }

    [Fact]
    [Trait("requirement", "K5")]
    [Trait("requirement", "CN7")]
    public async Task The_events_of_a_credit_note_are_its_own_and_the_confirmed_one_carries_the_facts()
    {
        var f = await ShopAsync();
        var invoice = await SoldAsync(f, "EUR", 25m);
        f.Events.Clear();
        var other = await f.CreditNotes.CreateAsync(invoice.Id, Request(), None);
        await f.CreditNotes.UpdateAsync(other, Header("""{ "note": "x" }"""), None);
        await f.CreditNotes.DeleteDraftAsync(other, None);
        var note = await CreditAsync(f, invoice, ByRate(21m, 10m));

        Assert.Equal(["invoicing.credit-note.created", "invoicing.credit-note.updated", "invoicing.credit-note.deleted", "invoicing.credit-note.created", "invoicing.credit-note.confirmed"], f.Events.Published.Select(static e => e.Type));
        var draft = (CreditNoteEventData)f.Events.Published[0].Data;
        Assert.Equal((other.Id, invoice.Id, f.Seller.Id), (draft.CreditNoteId, draft.CorrectedInvoiceId, draft.SellerId));
        var data = JsonSerializer.SerializeToElement(f.Events.Published[^1].Data, f.Events.Published[^1].Data.GetType(), SnapshotJson);
        Assert.Equal(
            ["accountingCurrency", "accountingGrandTotal", "confirmedAt", "conversionRate", "correctedDocumentNumber", "correctedInvoiceId", "creditNoteId", "currency", "customerCompanyId", "documentNumber", "grandTotal", "sellerId", "taxPointDate"],
            data.EnumerateObject().Select(static p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal((note.Id, invoice.Id, invoice.DocumentNumber, note.DocumentNumber, "2026-11-24"), (data.GetProperty("creditNoteId").GetGuid(), data.GetProperty("correctedInvoiceId").GetGuid(), data.GetProperty("correctedDocumentNumber").GetString(), data.GetProperty("documentNumber").GetString(), data.GetProperty("taxPointDate").GetString()));
        Assert.Equal((-12.1m, "EUR", "CZK", 25m, -302.5m), (data.GetProperty("grandTotal").GetDecimal(), data.GetProperty("currency").GetString(), data.GetProperty("accountingCurrency").GetString(), data.GetProperty("conversionRate").GetDecimal(), data.GetProperty("accountingGrandTotal").GetDecimal()));
    }

    [Fact]
    [Trait("requirement", "CN5")]
    [Trait("requirement", "CN6")]
    [Trait("requirement", "CN9")]
    public async Task Through_the_use_cases_an_invoice_credited_in_parts_and_then_in_full_nets_to_zero_in_both_currencies()
    {
        var f = await ShopAsync();
        for (var seed = 0; seed < 100; seed++)
        {
            var random = new Random(seed);
            var invoice = await f.Invoicing.CreateAsync(new CreateInvoice(f.Seller.Id, Fixture.CustomerCompany, Day, "EUR", ConversionRate: random.Next(1, 40_000_000) / 1_000_000m), None);
            for (var i = random.Next(1, 6); i > 0; i--)
            {
                var rate = random.Next(2) == 0 ? f.Standard : f.Reduced;
                await f.Invoicing.AddLineAsync(invoice, new CreateLine(rate.Id, "Item", random.Next(1, 50_000) / 1000m, random.Next(1, 10_000) / 100m), None);
            }

            await f.Invoicing.ConfirmAsync(invoice, None);
            if (invoice.GrandTotal <= 0m)
            {
                continue;
            }

            var credited = new List<Invoice>();
            for (var attempt = 0; attempt < 6; attempt++)
            {
                var source = invoice.Lines[random.Next(invoice.Lines.Count)];
                var line = random.Next(2) == 0
                    ? new CreditNoteLineRequest(source.Id, Math.Round(source.Quantity * random.Next(1, 60) / 100m, 4))
                    : ByRate(source.TaxRatePercent, random.Next(1, (int)(source.LineTotal * 100m) + 2) / 100m);
                try
                {
                    credited.Add(await CreditAsync(f, invoice, line));
                }
                catch (EolentValidationException)
                {
                    // More than remains, or so little that it credits nothing: refused, and nothing is stored.
                }
            }

            var last = await f.CreditNotes.CreateAsync(invoice.Id, Request(), None);
            if (last.Lines.Count > 0)
            {
                await f.CreditNotes.ConfirmAsync(last, None);
                credited.Add(last);
            }

            var rows = invoice.VatRows.Concat(credited.SelectMany(static c => c.VatRows)).GroupBy(static r => r.RatePercent);
            Assert.All(rows, g => Assert.True((0m, 0m, 0m, 0m) == (g.Sum(static r => r.Base), g.Sum(static r => r.Vat), g.Sum(static r => r.BaseAccounting), g.Sum(static r => r.VatAccounting)), $"seed {seed}, {g.Key} %"));
            Assert.Equal((invoice.TotalLines!.Value, invoice.GrandTotal!.Value, invoice.TotalLinesAccounting!.Value, invoice.GrandTotalAccounting!.Value),
                (-credited.Sum(static c => c.TotalLines!.Value), -credited.Sum(static c => c.GrandTotal!.Value), -credited.Sum(static c => c.TotalLinesAccounting!.Value), -credited.Sum(static c => c.GrandTotalAccounting!.Value)));
            Assert.Equal((-invoice.GrandTotal, -invoice.GrandTotalAccounting), (invoice.CreditedTotal, invoice.CreditedTotalAccounting));
        }
    }

    [Fact]
    [Trait("requirement", "CN9")]
    [Trait("requirement", "K1")]
    public async Task The_invoice_lookup_says_what_was_credited_against_an_invoice()
    {
        var f = await ShopAsync();
        var invoice = await SoldAsync(f, "EUR", 25m);
        var before = (await f.Invoicing.GetAsync(invoice.Id, None))!;
        Assert.Equal((0m, 0m), (before.CreditedTotal, before.CreditedTotalAccounting));
        var draft = await f.CreditNotes.CreateAsync(invoice.Id, Request([ByRate(21m, 10m)]), None);
        Assert.Equal(0m, (await f.Invoicing.GetAsync(invoice.Id, None))!.CreditedTotal);
        await f.CreditNotes.ConfirmAsync(draft, None);
        var after = (await f.Invoicing.GetAsync(invoice.Id, None))!;
        Assert.Equal((-12.1m, -302.5m, before.GrandTotal), (after.CreditedTotal, after.CreditedTotalAccounting, after.GrandTotal));
    }

    [Fact]
    [Trait("requirement", "K5")]
    [Trait("requirement", "CN8")]
    public async Task The_credit_note_lookup_returns_confirmed_credit_notes_with_their_signed_figures()
    {
        var f = await ShopAsync();
        var lookup = f.CreditNotes;
        var invoice = await SoldAsync(f, "EUR", 25m);
        var note = await CreditAsync(f, invoice, ByRate(21m, 10m));
        var draft = await f.CreditNotes.CreateAsync(invoice.Id, Request(), None);

        var found = (await lookup.GetAsync(note.Id, None))!;
        Assert.Equal((note.Id, "CN2026001", invoice.Id, invoice.DocumentNumber, "Goods returned", invoice.SellerId, invoice.CustomerCompanyId), (found.Id, found.DocumentNumber, found.CorrectedInvoiceId, found.CorrectedDocumentNumber, found.Reason, found.SellerId, found.CustomerCompanyId));
        Assert.Equal(("EUR", "CZK", 25m, note.IssueDate, note.TaxPointDate, false), (found.Currency, found.AccountingCurrency, found.ConversionRate, found.IssueDate, found.TaxPointDate, found.IsReverseCharge));
        Assert.Equal((-10m, -12.1m, -250m, -302.5m), (found.TotalLines, found.GrandTotal, found.TotalLinesAccounting, found.GrandTotalAccounting));
        Assert.Equal(new InvoiceVatInfo(21m, -10m, -2.1m, -12.1m, -250m, -52.5m, -302.5m), Assert.Single(found.VatRows));
        Assert.Equal(note.Snapshot, found.Snapshot);

        Assert.Null(await lookup.GetAsync(draft.Id, None));
        Assert.Null(await lookup.GetAsync(invoice.Id, None));
        Assert.Equal([note.Id], (await lookup.GetManyAsync([note.Id, draft.Id, invoice.Id], None)).Select(static n => n.Id));
        Assert.Equal([note.Id], (await lookup.SearchAsync("CN2026", 10, None)).Select(static n => n.Id));
        Assert.Empty(await lookup.SearchAsync(invoice.DocumentNumber!, 10, None));
        Assert.Equal([note.Id], (await lookup.ListByTaxPointAsync(Day, Day, 10, null, None)).Select(static n => n.Id));
        Assert.Equal([note.Id], (await lookup.ListByInvoiceAsync(invoice.Id, None)).Select(static n => n.Id));
        Assert.Empty(await lookup.ListByInvoiceAsync(note.Id, None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => lookup.SearchAsync("x", 201, None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => lookup.ListByTaxPointAsync(Day, Day.AddDays(-1), 10, null, None));
    }
}

