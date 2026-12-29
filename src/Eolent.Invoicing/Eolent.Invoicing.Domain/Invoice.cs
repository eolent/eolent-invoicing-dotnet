using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Tenants;

namespace Eolent.Invoicing.Domain;

/// <summary>
/// A sales invoice (PRD I1 to I11) or, with <see cref="DocumentType"/> <c>creditNote</c>, the credit note that corrects one (CN1 to CN12, ADR 0042): one stored document, whose amounts on a credit note are negative differences. A draft can be changed; confirming it takes the document number, writes the totals, the VAT rows and the snapshot of the parties, and freezes it. Tenant-scoped, versioned, and numbered by the
/// platform's sequence service inside the transaction that saves it.
/// </summary>
public sealed class Invoice : ITenantScoped, IVersioned, IRequiresNumber
{
    private string? _pendingFormat;
    private int _pendingYear;

    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>See <see cref="DocumentTypes"/>.</summary>
    public string DocumentType { get; set; } = DocumentTypes.Invoice;

    /// <summary>The invoice a credit note corrects; not null exactly for a credit note (PRD CN1).</summary>
    public Guid? CorrectsInvoiceId { get; set; }

    /// <summary>Why a credit note was issued; required to confirm it (PRD CN7). It may name a person, so the audit log holds no value of it.</summary>
    [AuditIgnore]
    public string? Reason { get; set; }

    /// <summary>Of an invoice: the sum of the grand totals of its confirmed credit notes, zero or negative (PRD CN9).</summary>
    public decimal CreditedTotal { get; set; }

    /// <summary>The same in the accounting currency.</summary>
    public decimal CreditedTotalAccounting { get; set; }

    /// <summary>Of a credit note: the number of the invoice it corrects. Not stored; the use cases fill it where it is shown.</summary>
    public string? CorrectedDocumentNumber { get; set; }

    /// <summary>The seller.</summary>
    public Guid SellerId { get; set; }

    /// <summary>The Parties company that is the customer. No foreign key (ADR 0009).</summary>
    public Guid CustomerCompanyId { get; set; }

    /// <summary>The currency of the amounts, ISO 4217.</summary>
    public string Currency { get; set; } = string.Empty;

    /// <summary>The issue date.</summary>
    public DateOnly IssueDate { get; set; }

    /// <summary>The tax point date: the day the VAT belongs to, and the day a price list is valid on.</summary>
    public DateOnly TaxPointDate { get; set; }

    /// <summary>The due date.</summary>
    public DateOnly DueDate { get; set; }

    /// <summary>The payment term in days.</summary>
    public int PaymentTermDays { get; set; }

    /// <summary>The language of the printed invoice.</summary>
    public string? PrintLanguage { get; set; }

    /// <summary>Whether the VAT is charged by the customer (reverse charge).</summary>
    public bool IsReverseCharge { get; set; }

    /// <summary>The bank account of the seller the invoice is paid to, or null.</summary>
    public Guid? BankAccountId { get; set; }

    /// <summary>How the invoice is paid, see <see cref="PaymentMethods"/> (PRD I13).</summary>
    public string PaymentMethod { get; set; } = PaymentMethods.BankTransfer;

    /// <summary>Whether the invoice is paid in full, in personal contact, at the moment it is confirmed (PRD I14).</summary>
    public bool PaidAtConfirmation { get; set; }

    /// <summary>What is known about the payment, set only by another module (PRD I15); null until one sets it.</summary>
    public string? PaymentState { get; set; }

    /// <summary>The sum paid, in the invoice currency.</summary>
    public decimal? PaidAmount { get; set; }

    /// <summary>The version of the payment state; only it orders updates.</summary>
    public long? PaymentStateVersion { get; set; }

    /// <summary>When the last update of the payment state was applied.</summary>
    public DateTimeOffset? PaymentStateAsOf { get; set; }

    /// <summary>
    /// What is still to be paid (PRD L2): the grand total plus the credited total, which is zero or negative, less the paid amount, never below zero. Null without a payment state, of a draft and of a credit note: nothing is known.
    /// </summary>
    public decimal? Outstanding => IsDraft || IsCreditNote || PaymentState is null ? null : Math.Max(0m, (GrandTotal ?? 0m) + CreditedTotal - (PaidAmount ?? 0m));

    /// <summary>Whether the invoice is unpaid (PRD L3): its state says so and something is outstanding.</summary>
    public bool IsUnpaid => PaymentState is PaymentStates.Unpaid or PaymentStates.PartlyPaid && Outstanding > 0m;

    /// <summary>Whether the invoice is overdue on <paramref name="day"/> (PRD L3): unpaid, and its due date is before that day. On the due date it is not yet overdue.</summary>
    public bool IsOverdue(DateOnly day) => IsUnpaid && (Instalments.Count == 0 ? DueDate < day : AmountDue(day) > 0m);

    /// <summary>The instalments the invoice is paid in (PRD IP1); empty for an invoice paid at once.</summary>
    public List<InvoiceInstalment> Instalments { get; } = [];

    // What is to be paid on the instalments up to and including each date: what is credited takes away from the latest ones first (PRD IP3).
    private IEnumerable<(DateOnly DueDate, decimal Before, decimal Cumulative)> Schedule()
    {
        var charged = Math.Max(0m, (GrandTotal ?? 0m) + CreditedTotal);
        var sum = 0m;
        foreach (var instalment in Instalments.OrderBy(static i => i.DueDate))
        {
            var before = Math.Min(sum, charged);
            sum += instalment.Amount;
            yield return (instalment.DueDate, before, Math.Min(sum, charged));
        }
    }

    /// <summary>
    /// What is due on <paramref name="day"/> (PRD IP4): the instalments dated before it, after what is credited, less what is paid, never below zero. Null without instalments, without a payment state and for a draft.
    /// </summary>
    public decimal? AmountDue(DateOnly day)
        => Outstanding is null || Instalments.Count == 0 ? null : Math.Max(0m, Schedule().Where(s => s.DueDate < day).Select(static s => s.Cumulative).LastOrDefault() - (PaidAmount ?? 0m));

    /// <summary>The first date on or after <paramref name="day"/> on which an instalment is not yet covered by what is paid (PRD IP4); null when there is none or <see cref="AmountDue"/> is null.</summary>
    public DateOnly? NextDueDate(DateOnly day)
        => Outstanding is null ? null : Schedule().Where(s => s.DueDate >= day && s.Cumulative > Math.Max(s.Before, PaidAmount ?? 0m)).Select(static s => (DateOnly?)s.DueDate).FirstOrDefault();

    /// <summary>The module an invoice was created for (PRD O5); null for one made in Invoicing. Set together with the type and the id.</summary>
    public string? SourceModule { get; set; }

    /// <summary>The kind of the source record.</summary>
    public string? SourceType { get; set; }

    /// <summary>The identifier of the source record.</summary>
    public string? SourceId { get; set; }

    /// <summary>What a user reads of the source. It must not name a person; the audit log holds no value of it.</summary>
    [AuditIgnore]
    public string? SourceLabel { get; set; }

    /// <summary>A hash of module, type and id, unique in a tenant (PRD O2); exact whatever the collation of the database.</summary>
    public string? SourceKey { get; set; }

    /// <summary>The document discount in percent (PRD DC2), 0 to 100.</summary>
    public decimal DiscountPercent { get; set; }

    /// <summary>A free note.</summary>
    public string? Note { get; set; }

    /// <summary>What one unit of the invoice currency is worth in the accounting currency; 1 when they are the same.</summary>
    public decimal ConversionRate { get; set; } = 1m;

    /// <summary>
    /// The seller's accounting currency when the conversion rate was set (PRD I1): what <see cref="ConversionRate"/> converts to. Null in a duplicate whose rate must be set again, and in rows older than this
    /// property, which take the seller's.
    /// </summary>
    public string? AccountingCurrency { get; set; }

    /// <summary>See <see cref="InvoiceStatuses"/>.</summary>
    public string Status { get; set; } = InvoiceStatuses.Draft;

    /// <summary>The document number, null for a draft (N2).</summary>
    public string? DocumentNumber { get; set; }

    /// <summary>When the invoice was confirmed.</summary>
    public DateTimeOffset? ConfirmedAt { get; set; }

    /// <summary>The sum of the line totals; null for a draft.</summary>
    public decimal? TotalLines { get; set; }

    /// <summary>The grand total; null for a draft.</summary>
    public decimal? GrandTotal { get; set; }

    /// <summary>The sum of the line totals in the accounting currency; null for a draft.</summary>
    public decimal? TotalLinesAccounting { get; set; }

    /// <summary>The grand total in the accounting currency; null for a draft.</summary>
    public decimal? GrandTotalAccounting { get; set; }

    /// <summary>The seller and the customer as they were when the invoice was confirmed, as JSON (PRD I4).</summary>
    [AuditIgnore]
    public string? Snapshot { get; set; }

    /// <summary>See <see cref="SnapshotSources"/>.</summary>
    public string? SnapshotSource { get; set; }

    /// <summary>True for an invoice loaded with its old number (N4): the number did not come from the series.</summary>
    public bool LegacyNumber { get; set; }

    /// <summary>The identifier in the old system (G1). Internal.</summary>
    [AuditIgnore]
    public string? LegacyId { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token; the data layer sets it on every change.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>The lines.</summary>
    public List<InvoiceLine> Lines { get; } = [];

    /// <summary>The VAT rows of a confirmed invoice.</summary>
    public List<InvoiceVatRow> VatRows { get; } = [];

    /// <inheritdoc />
    public string? NumberSequenceKey { get; private set; }

    /// <summary>Whether the invoice can still be changed.</summary>
    public bool IsDraft => Status == InvoiceStatuses.Draft;

    /// <summary>Whether this document is a credit note.</summary>
    public bool IsCreditNote => DocumentType == DocumentTypes.CreditNote;

    /// <summary>Computes the totals of the lines as they are now (PRD I3, I7).</summary>
    public InvoiceTotals Calculate() => InvoiceCalculator.Calculate(Lines.Select(static l => (l.LineTotal, l.TaxRatePercent)), ConversionRate, DiscountPercent);

    /// <summary>
    /// Asks the sequence service for the next number of the seller's series; the data layer takes it inside the transaction of the save and calls <see cref="AssignNumber"/>.
    /// </summary>
    public void RequestNumber(string sequenceKey, string format, int year)
    {
        NumberSequenceKey = sequenceKey;
        _pendingFormat = format;
        _pendingYear = year;
    }

    /// <inheritdoc />
    public void AssignNumber(long counter)
    {
        DocumentNumber = NumberFormat.Render(_pendingFormat ?? throw new InvalidOperationException("No number was requested."), _pendingYear, counter);
        NumberSequenceKey = null;
        _pendingFormat = null;
    }
}

/// <summary>A line of an invoice (PRD I2). The line total is quantity times the unit price rounded; a line may instead carry a typed total and no unit price (the way the old data has it).</summary>
public sealed class InvoiceLine : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The invoice.</summary>
    public Guid InvoiceId { get; set; }

    /// <summary>The place of the line, from 1; unique per invoice.</summary>
    public int Position { get; set; }

    /// <summary>On a credit note, the line of the corrected invoice this line credits; null on an invoice and on a line credited by rate (PRD CN3).</summary>
    public Guid? CorrectsLineId { get; set; }

    /// <summary>The product, or null.</summary>
    public Guid? ProductId { get; set; }

    /// <summary>What is sold, in words.</summary>
    public string Narration { get; set; } = string.Empty;

    /// <summary>The quantity, up to four decimals.</summary>
    public decimal Quantity { get; set; } = 1m;

    /// <summary>The price of one unit, or null when the total was typed.</summary>
    public decimal? UnitPrice { get; set; }

    /// <summary>The tax rate.</summary>
    public Guid TaxRateId { get; set; }

    /// <summary>The rate in percent at the time the line was written: a later change of the tax rate does not change the line.</summary>
    public decimal TaxRatePercent { get; set; }

    /// <summary>The line discount in percent (PRD DC1), 0 to 100; 0 for a line without a unit price.</summary>
    public decimal DiscountPercent { get; set; }

    /// <summary>Whether the unit price is agreed in the source of the invoice (PRD O4): price lists do not replace it, until a user changes it.</summary>
    public bool AgreedPrice { get; set; }

    /// <summary>The line total in the invoice currency.</summary>
    public decimal LineTotal { get; set; }

    /// <summary>When the line was added.</summary>
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>One instalment of an invoice (PRD IP1): an amount and the day it is due. Unique per invoice and day.</summary>
public sealed class InvoiceInstalment : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The invoice.</summary>
    public Guid InvoiceId { get; set; }

    /// <summary>The day it is due.</summary>
    public DateOnly DueDate { get; set; }

    /// <summary>The amount in the invoice currency, greater than zero.</summary>
    public decimal Amount { get; set; }
}

/// <summary>One row of the VAT summary of a confirmed invoice (PRD I3): one per rate.</summary>
public sealed class InvoiceVatRow : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The invoice.</summary>
    public Guid InvoiceId { get; set; }

    /// <summary>The rate in percent.</summary>
    public decimal RatePercent { get; set; }

    /// <summary>The document discount of the rate (PRD DC2): <see cref="Base"/> plus this is the sum of the line totals. Negative on a credit note.</summary>
    public decimal Discount { get; set; }

    /// <summary>The base.</summary>
    public decimal Base { get; set; }

    /// <summary>The VAT.</summary>
    public decimal Vat { get; set; }

    /// <summary>Base plus VAT.</summary>
    public decimal Total { get; set; }

    /// <summary>The base in the accounting currency.</summary>
    public decimal BaseAccounting { get; set; }

    /// <summary>The VAT in the accounting currency.</summary>
    public decimal VatAccounting { get; set; }

    /// <summary>Base plus VAT in the accounting currency.</summary>
    public decimal TotalAccounting { get; set; }
}
