using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Validation;

namespace Eolent.Invoicing.Application;

/// <summary>What the created, updated and deleted events of a credit note carry (PRD K5): identifiers.</summary>
/// <param name="CreditNoteId">The credit note.</param>
/// <param name="CorrectedInvoiceId">The invoice it corrects.</param>
/// <param name="SellerId">The seller.</param>
public sealed record CreditNoteEventData(Guid CreditNoteId, Guid CorrectedInvoiceId, Guid SellerId);

/// <summary>What the confirmed event of a credit note carries (PRD K5): the facts, amounts as signed differences. The reason is not in it: it may name a person.</summary>
/// <param name="CreditNoteId">The credit note.</param>
/// <param name="CorrectedInvoiceId">The invoice it corrects.</param>
/// <param name="CorrectedDocumentNumber">The number of that invoice.</param>
/// <param name="DocumentNumber">The number of the credit note.</param>
/// <param name="SellerId">The seller.</param>
/// <param name="CustomerCompanyId">The customer.</param>
/// <param name="TaxPointDate">The day the reason for the correction arose.</param>
/// <param name="GrandTotal">The grand total in the currency of the invoice, below zero.</param>
/// <param name="Currency">That currency.</param>
/// <param name="ConfirmedAt">When it was confirmed, in UTC.</param>
/// <param name="AccountingCurrency">The accounting currency of the corrected invoice.</param>
/// <param name="ConversionRate">The conversion rate of the corrected invoice.</param>
/// <param name="AccountingGrandTotal">The grand total in the accounting currency.</param>
public sealed record CreditNoteConfirmedData(Guid CreditNoteId, Guid CorrectedInvoiceId, string CorrectedDocumentNumber, string DocumentNumber, Guid SellerId, Guid CustomerCompanyId, DateOnly TaxPointDate, decimal GrandTotal, string Currency, DateTimeOffset ConfirmedAt, string AccountingCurrency, decimal ConversionRate, decimal AccountingGrandTotal);

/// <summary>
/// The use cases of credit notes (PRD CN1 to CN11). A credit note repeats its invoice: it reads no company, price, tax rate or conversion rate of today, so that it can always be issued and always cancels exactly what was
/// charged (CN2, CN4). It never publishes an event of an invoice (K5).
/// </summary>
public sealed class CreditNoteService : ICreditNoteLookup
{
    /// <summary>The event type of a new draft.</summary>
    public const string Created = "invoicing.credit-note.created";

    /// <summary>The event type of a changed draft.</summary>
    public const string Updated = "invoicing.credit-note.updated";

    /// <summary>The event type of a confirmed credit note.</summary>
    public const string Confirmed = "invoicing.credit-note.confirmed";

    /// <summary>The event type of a deleted draft.</summary>
    public const string Deleted = "invoicing.credit-note.deleted";

    private readonly IInvoiceStore _store;
    private readonly ISellerStore _sellers;
    private readonly ISequenceAdmin _sequences;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IOutbox _outbox;
    private readonly DocumentCopies _copies;

    /// <summary>Creates the service.</summary>
    public CreditNoteService(IInvoiceStore store, ISellerStore sellers, ISequenceAdmin sequences, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, IOutbox outbox, DocumentCopies copies)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(sellers);
        ArgumentNullException.ThrowIfNull(sequences);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(outbox);
        _store = store;
        _sellers = sellers;
        _sequences = sequences;
        _unit = unit;
        _ids = ids;
        _time = time;
        _outbox = outbox;
        ArgumentNullException.ThrowIfNull(copies);
        _copies = copies;
    }

    /// <summary>Creates a draft credit note for one confirmed invoice (PRD CN1 to CN4). Without lines it takes everything that remains (CN3).</summary>
    public async Task<Invoice> CreateAsync(Guid invoiceId, CreateCreditNote request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        new CreateCreditNoteValidator().Validate(request).ThrowIfInvalid();
        var invoice = await _store.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        if (invoice.IsDraft)
        {
            throw EolentException.Of("Invoicing.CreditNote.InvoiceNotConfirmed", 409);
        }

        if (invoice.GrandTotal is not > 0m)
        {
            throw EolentException.Of("Invoicing.CreditNote.InvoiceNotCreditable", 409);
        }

        var now = _time.GetUtcNow();
        var issue = request.IssueDate ?? DateOnly.FromDateTime(now.UtcDateTime);
        RequireNotBefore(issue, invoice);
        var note = new Invoice
        {
            Id = _ids.NewId(),
            DocumentType = DocumentTypes.CreditNote,
            CorrectsInvoiceId = invoice.Id,
            CorrectedDocumentNumber = invoice.DocumentNumber,
            SellerId = invoice.SellerId,
            CustomerCompanyId = invoice.CustomerCompanyId,
            Currency = invoice.Currency,
            ConversionRate = invoice.ConversionRate,
            AccountingCurrency = await AccountingCurrencyAsync(invoice, cancellationToken).ConfigureAwait(false),
            IsReverseCharge = invoice.IsReverseCharge,
            PrintLanguage = invoice.PrintLanguage,
            DiscountPercent = invoice.DiscountPercent,
            PaymentMethod = invoice.PaymentMethod,
            IssueDate = issue,
            DueDate = issue,
            TaxPointDate = request.TaxPointDate!.Value,
            Reason = Text(request.Reason),
            Note = Text(request.Note),
            CreatedAt = now,
            UpdatedAt = now,
        };
        var confirmed = await _store.ListConfirmedCreditNotesAsync(invoice.Id, cancellationToken).ConfigureAwait(false);
        var lines = request.Lines is { Count: > 0 } asked ? Build(invoice, confirmed, asked) : CreditNoteCalculator.Everything(invoice, confirmed);
        if (lines.Count == 0)
        {
            // Everything was credited already: such a draft could never be confirmed.
            throw new EolentValidationException([new ValidationItem("Invoicing.CreditNote.NothingCredited", "/lines")]);
        }

        WriteTotals(lines, Calculated(invoice, confirmed, lines));
        _store.Add(note);
        AddLines(note, lines, now);
        Publish(Created, note);
        await _unit.CommitCheckedAsync(cancellationToken).ConfigureAwait(false);
        return note;
    }

    /// <summary>One credit note with its lines, VAT rows and the number of the invoice it corrects; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<Invoice> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
    {
        var note = await _store.GetCreditNoteAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        await NameCorrectedAsync([note], cancellationToken).ConfigureAwait(false);
        return note;
    }

    /// <summary>
    /// The line totals, VAT rows and totals of a draft as a confirmation now would compute them (PRD CN10), saved nowhere. The lines are taken in their order. A draft that breaks a limit of CN5 by now is shown as it is:
    /// confirming it says what is wrong.
    /// </summary>
    public async Task<CreditCalculation> CalculateAsync(Invoice note, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(note);
        var invoice = await CorrectedAsync(note, cancellationToken).ConfigureAwait(false);
        var confirmed = await _store.ListConfirmedCreditNotesAsync(invoice.Id, cancellationToken).ConfigureAwait(false);
        return CreditNoteCalculator.Calculate(invoice, confirmed, [.. note.Lines.OrderBy(static l => l.Position)]);
    }

    /// <summary>Changes a draft (PRD CN10): the header fields by JSON Merge Patch, and the lines as a whole when they are given.</summary>
    public async Task UpdateAsync(Invoice note, CreditNotePatch change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(note);
        ArgumentNullException.ThrowIfNull(change);
        RequireDraft(note);
        var patch = change.Header;
        patch.ThrowIfInvalid();
        var invoice = await CorrectedAsync(note, cancellationToken).ConfigureAwait(false);
        var issue = patch.Has("issueDate") ? patch.Date("issueDate") ?? throw new EolentValidationException([ValidationItem.Required("/issueDate")]) : note.IssueDate;
        RequireNotBefore(issue, invoice);
        var taxPoint = patch.Has("taxPointDate") ? patch.Date("taxPointDate") ?? throw new EolentValidationException([ValidationItem.Required("/taxPointDate")]) : note.TaxPointDate;
        var reason = patch.Apply("reason", note.Reason);
        if (reason?.Length > CreateCreditNoteValidator.MaxReason)
        {
            throw new EolentValidationException([ValidationItem.Invalid("/reason")]);
        }

        var text = patch.Apply("note", note.Note);
        if (text?.Length > CreateCreditNoteValidator.MaxNote)
        {
            throw new EolentValidationException([ValidationItem.Invalid("/note")]);
        }

        // The new lines are checked before anything is changed, so that a refusal leaves the draft as it was.
        IReadOnlyList<InvoiceLine>? lines = null;
        if (change.Lines is { } asked)
        {
            if (asked.Any(static l => l is null || !new CreditNoteLineValidator().Validate(l).IsValid))
            {
                throw new EolentValidationException([ValidationItem.Invalid("/lines")]);
            }

            var confirmed = await _store.ListConfirmedCreditNotesAsync(invoice.Id, cancellationToken).ConfigureAwait(false);
            lines = Build(invoice, confirmed, asked);
            WriteTotals(lines, Calculated(invoice, confirmed, lines));
        }

        var now = _time.GetUtcNow();
        note.IssueDate = issue;
        note.DueDate = issue;
        note.TaxPointDate = taxPoint;
        note.Reason = Text(reason);
        note.Note = Text(text);
        if (lines is not null)
        {
            foreach (var old in note.Lines.ToList())
            {
                note.Lines.Remove(old);
                _store.RemoveLine(old);
            }

            AddLines(note, lines, now);
        }

        note.UpdatedAt = now;
        Publish(Updated, note);
        await _unit.CommitCheckedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a draft with its lines. A confirmed credit note is never deleted (PRD I5).</summary>
    public async Task DeleteDraftAsync(Invoice note, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(note);
        RequireDraft(note);
        _store.Remove(note);
        Publish(Deleted, note);
        await _unit.CommitCheckedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Confirms a draft (PRD CN7): computes the totals and VAT rows within the limits (CN5, CN6), takes the number of the seller's credit note series, takes the snapshot of the invoice without the bank account, and
    /// lowers the invoice's credited totals, all in one transaction. The caller has already checked the precondition of the version.
    /// </summary>
    public async Task ConfirmAsync(Invoice note, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(note);
        RequireDraft(note);
        if (note.Lines.Count == 0)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.CreditNote.NoLines", "/lines")]);
        }

        if (note.Reason is null)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.CreditNote.ReasonRequired", "/reason")]);
        }

        // The invoice is read before the confirmed credit notes and written with them: of two confirmations that both counted without the other, the second finds the invoice changed and is refused (CN5).
        var invoice = await CorrectedAsync(note, cancellationToken).ConfigureAwait(false);
        var confirmed = await _store.ListConfirmedCreditNotesAsync(invoice.Id, cancellationToken).ConfigureAwait(false);
        var lines = note.Lines.OrderBy(static l => l.Position).ToList();
        var calculation = Calculated(invoice, confirmed, lines);
        if (calculation.Totals.GrandTotal >= 0m)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.CreditNote.NothingCredited", "/lines")]);
        }

        var seller = await _sellers.GetAsync(note.SellerId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        var series = seller.ActiveCreditNoteSeries ?? throw new EolentValidationException([new ValidationItem("Invoicing.CreditNote.SellerHasNoCreditNoteSeries", "/sellerId")]);
        // The parties of the invoice as it named them; the rest is the credit note's own (PRD CN4, IS1).
        var parties = DocumentCopies.Read(invoice.Snapshot!);
        var snapshot = await _copies.CompleteAsync(note, new InvoiceSnapshot(parties.Seller, parties.Customer, null), invoice, seller.AccountingCurrency, cancellationToken).ConfigureAwait(false);

        WriteTotals(lines, calculation);
        foreach (var row in calculation.Totals.Rows)
        {
            var vat = new InvoiceVatRow
            {
                Id = _ids.NewId(),
                InvoiceId = note.Id,
                RatePercent = row.RatePercent,
                Discount = row.Discount,
                Base = row.Base,
                Vat = row.Vat,
                Total = row.Total,
                BaseAccounting = row.BaseAccounting,
                VatAccounting = row.VatAccounting,
                TotalAccounting = row.TotalAccounting,
            };
            note.VatRows.Add(vat);
            _store.AddVatRow(vat);
        }

        note.TotalLines = calculation.Totals.TotalLines;
        note.GrandTotal = calculation.Totals.GrandTotal;
        note.TotalLinesAccounting = calculation.Totals.TotalLinesAccounting;
        note.GrandTotalAccounting = calculation.Totals.GrandTotalAccounting;
        note.Snapshot = DocumentCopies.Write(snapshot);
        note.SnapshotSource = invoice.SnapshotSource;

        var year = note.IssueDate.Year;
        var key = NumberFormat.SequenceKey(seller.Id, series.Id, series.Format, year, DocumentTypes.CreditNote);
        await _sequences.EnsureAsync(key, series.FirstCounter, cancellationToken).ConfigureAwait(false);
        note.RequestNumber(key, series.Format, year);
        note.Status = InvoiceStatuses.Confirmed;
        note.ConfirmedAt = _time.GetUtcNow();
        note.UpdatedAt = note.ConfirmedAt.Value;

        invoice.CreditedTotal += note.GrandTotal.Value;
        invoice.CreditedTotalAccounting += note.GrandTotalAccounting.Value;
        invoice.UpdatedAt = note.ConfirmedAt.Value;

        _outbox.PublishAfterNumbering(
            Confirmed,
            () => new CreditNoteConfirmedData(note.Id, invoice.Id, invoice.DocumentNumber!, note.DocumentNumber!, note.SellerId, note.CustomerCompanyId, note.TaxPointDate, note.GrandTotal.Value, note.Currency, note.ConfirmedAt.Value.ToUniversalTime(), note.AccountingCurrency!, note.ConversionRate, note.GrandTotalAccounting.Value),
            note.Id.ToString());
        await _unit.CommitCheckedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A page of credit notes, newest first (PRD CN11).</summary>
    public async Task<InvoicePage> ListAsync(int limit, InvoicePosition? after, InvoiceFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var page = await _store.ListAsync(limit, after, filter with { DocumentType = DocumentTypes.CreditNote }, cancellationToken).ConfigureAwait(false);
        await NameCorrectedAsync(page.Items, cancellationToken).ConfigureAwait(false);
        return page;
    }

    /// <summary>How many credit notes match.</summary>
    public Task<int> CountAsync(InvoiceFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return _store.CountAsync(filter with { DocumentType = DocumentTypes.CreditNote }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<CreditNoteInfo?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var found = await GetManyAsync([id], cancellationToken).ConfigureAwait(false);
        return found.Count == 0 ? null : found[0];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CreditNoteInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ids.Count, ICreditNoteLookup.MaxItems);
        return await InfosAsync(await _store.GetConfirmedAsync(ids, DocumentTypes.CreditNote, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CreditNoteInfo>> SearchAsync(string documentNumber, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(documentNumber);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, ICreditNoteLookup.MaxItems);
        return await InfosAsync(await _store.SearchConfirmedAsync(documentNumber, limit, DocumentTypes.CreditNote, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CreditNoteInfo>> ListByTaxPointAsync(DateOnly firstDay, DateOnly lastDay, int limit, Guid? after, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, ICreditNoteLookup.MaxItems);
        if (lastDay < firstDay)
        {
            throw new ArgumentOutOfRangeException(nameof(lastDay), "The range ends before it starts.");
        }

        return await InfosAsync(await _store.ListConfirmedByTaxPointAsync(firstDay, lastDay, limit, after, DocumentTypes.CreditNote, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CreditNoteInfo>> ListByInvoiceAsync(Guid invoiceId, CancellationToken cancellationToken)
        => await InfosAsync(await _store.ListConfirmedCreditNotesAsync(invoiceId, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    private async Task<IReadOnlyList<CreditNoteInfo>> InfosAsync(IReadOnlyList<Invoice> notes, CancellationToken cancellationToken)
    {
        await NameCorrectedAsync(notes, cancellationToken).ConfigureAwait(false);
        return
        [
            .. notes.Select(static n => new CreditNoteInfo(
                n.Id,
                n.DocumentNumber!,
                n.SellerId,
                n.CustomerCompanyId,
                n.Currency,
                n.AccountingCurrency!,
                n.IssueDate,
                n.TaxPointDate,
                n.IsReverseCharge,
                n.ConversionRate,
                n.TotalLines ?? 0m,
                n.GrandTotal ?? 0m,
                n.TotalLinesAccounting ?? 0m,
                n.GrandTotalAccounting ?? 0m,
                [.. n.VatRows.OrderBy(static r => r.RatePercent).Select(static r => new InvoiceVatInfo(r.RatePercent, r.Base, r.Vat, r.Total, r.BaseAccounting, r.VatAccounting, r.TotalAccounting))],
                n.Snapshot ?? string.Empty,
                n.CorrectsInvoiceId!.Value,
                n.CorrectedDocumentNumber ?? string.Empty,
                n.Reason ?? string.Empty)),
        ];
    }

    // The number of the corrected invoice is shown with a credit note and stored only on the invoice.
    private async Task NameCorrectedAsync(IReadOnlyList<Invoice> notes, CancellationToken cancellationToken)
    {
        if (notes.Count == 0)
        {
            return;
        }

        var numbers = await _store.GetDocumentNumbersAsync([.. notes.Select(static n => n.CorrectsInvoiceId!.Value).Distinct()], cancellationToken).ConfigureAwait(false);
        foreach (var note in notes)
        {
            note.CorrectedDocumentNumber = numbers.GetValueOrDefault(note.CorrectsInvoiceId!.Value);
        }
    }

    private async Task<Invoice> CorrectedAsync(Invoice note, CancellationToken cancellationToken)
        => await _store.GetAsync(note.CorrectsInvoiceId!.Value, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    // An invoice from before the accounting currency was kept on it shows the seller's of today. A rate other than 1 on an invoice in that very currency says it was converted to another one, which is not known.
    private async Task<string> AccountingCurrencyAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        if (invoice.AccountingCurrency is { } known)
        {
            return known;
        }

        var seller = await _sellers.GetAsync(invoice.SellerId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        return invoice.Currency == seller.AccountingCurrency && invoice.ConversionRate != 1m
            ? throw EolentException.Of("Invoicing.CreditNote.AccountingCurrencyUnknown", 409)
            : seller.AccountingCurrency;
    }

    private static List<InvoiceLine> Build(Invoice invoice, IReadOnlyList<Invoice> confirmed, IReadOnlyList<CreditNoteLineRequest> asked)
    {
        var left = CreditNoteCalculator.LeftOfLines(invoice, confirmed);
        var lines = new List<InvoiceLine>(asked.Count);
        foreach (var line in asked)
        {
            if (line.InvoiceLineId is { } id)
            {
                var source = invoice.Lines.SingleOrDefault(l => l.Id == id) ?? throw Refused(nameof(CreditProblem.LineNotOnInvoice));
                var earlier = lines.Where(l => l.CorrectsLineId == id).Sum(static l => l.Quantity);
                var rest = left[id].Quantity + earlier;
                if (line.Quantity is null && rest == 0m)
                {
                    throw Refused(nameof(CreditProblem.LineExceeded));
                }

                lines.Add(CreditNoteCalculator.ByLine(source, line.Quantity ?? rest, lines.Count + 1));
            }
            else
            {
                if (!invoice.VatRows.Any(r => r.RatePercent == line.RatePercent))
                {
                    throw Refused("RateNotOnInvoice");
                }

                lines.Add(CreditNoteCalculator.ByRate(invoice, line.RatePercent!.Value, line.Narration!.Trim(), line.Amount!.Value, lines.Count + 1));
            }
        }

        return lines;
    }

    // The lines against what remains; refused when they break a limit.
    private static CreditCalculation Calculated(Invoice invoice, IReadOnlyList<Invoice> confirmed, IReadOnlyList<InvoiceLine> lines)
    {
        var calculation = CreditNoteCalculator.Calculate(invoice, confirmed, lines);
        if (calculation.Problem != CreditProblem.None)
        {
            throw Refused(calculation.Problem.ToString());
        }

        return calculation;
    }

    // What a draft keeps: the total of each line as it is computed now.
    private static void WriteTotals(IReadOnlyList<InvoiceLine> lines, CreditCalculation calculation)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            lines[i].LineTotal = calculation.LineTotals[i];
        }
    }

    private static EolentValidationException Refused(string problem) => new([new ValidationItem("Invoicing.CreditNote." + problem, "/lines")]);

    private void AddLines(Invoice note, IReadOnlyList<InvoiceLine> lines, DateTimeOffset now)
    {
        foreach (var line in lines)
        {
            // A rate of an invoice that was loaded without any line has no tax rate a line could name.
            if (line.TaxRateId == Guid.Empty)
            {
                throw Refused("RateNotOnInvoice");
            }

            line.Id = _ids.NewId();
            line.InvoiceId = note.Id;
            line.CreatedAt = now;
            note.Lines.Add(line);
            _store.AddLine(line);
        }
    }

    private static void RequireNotBefore(DateOnly issue, Invoice invoice)
    {
        if (issue < invoice.IssueDate)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.CreditNote.IssueDateBeforeInvoice", "/issueDate")]);
        }
    }

    private static void RequireDraft(Invoice note)
    {
        if (!note.IsDraft)
        {
            throw EolentException.Of("Invoicing.CreditNote.NotDraft", 409);
        }
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private void Publish(string type, Invoice note) => _outbox.Publish(type, new CreditNoteEventData(note.Id, note.CorrectsInvoiceId!.Value, note.SellerId), note.Id.ToString());
}
