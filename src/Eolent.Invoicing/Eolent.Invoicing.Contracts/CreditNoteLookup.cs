using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Invoicing.Contracts;

/// <summary>
/// A confirmed credit note as another module sees it (PRD K5). Every amount is a signed difference: what reduces the corrected invoice is negative (CN8), so adding an invoice and its credit notes gives what remains.
/// The parties are those of the invoice's snapshot.
/// </summary>
/// <param name="Id">The identifier.</param>
/// <param name="DocumentNumber">The number of the credit note.</param>
/// <param name="SellerId">The seller.</param>
/// <param name="CustomerCompanyId">The Parties company that is the customer.</param>
/// <param name="Currency">The currency of the amounts.</param>
/// <param name="AccountingCurrency">The accounting currency of the corrected invoice.</param>
/// <param name="IssueDate">The issue date.</param>
/// <param name="TaxPointDate">The day the reason for the correction arose.</param>
/// <param name="IsReverseCharge">Whether the customer accounts for the VAT.</param>
/// <param name="ConversionRate">The rate to the accounting currency, that of the invoice.</param>
/// <param name="TotalLines">The sum of the lines.</param>
/// <param name="GrandTotal">The grand total, below zero.</param>
/// <param name="TotalLinesAccounting">The sum of the lines in the accounting currency.</param>
/// <param name="GrandTotalAccounting">The grand total in the accounting currency.</param>
/// <param name="VatRows">The VAT per rate.</param>
/// <param name="Snapshot">The seller and the customer as the corrected invoice named them, as JSON.</param>
/// <param name="CorrectedInvoiceId">The invoice it corrects.</param>
/// <param name="CorrectedDocumentNumber">The number of that invoice.</param>
/// <param name="Reason">Why the invoice was corrected; it may name a person.</param>
public sealed record CreditNoteInfo(
    Guid Id,
    string DocumentNumber,
    Guid SellerId,
    Guid CustomerCompanyId,
    string Currency,
    string AccountingCurrency,
    DateOnly IssueDate,
    DateOnly TaxPointDate,
    bool IsReverseCharge,
    decimal ConversionRate,
    decimal TotalLines,
    decimal GrandTotal,
    decimal TotalLinesAccounting,
    decimal GrandTotalAccounting,
    IReadOnlyList<InvoiceVatInfo> VatRows,
    string Snapshot,
    Guid CorrectedInvoiceId,
    string CorrectedDocumentNumber,
    string Reason);

/// <summary>The lookups other modules use for issued credit notes (ADR 0009, rule 2; PRD K5). A draft is never returned, and neither is an invoice.</summary>
public interface ICreditNoteLookup
{
    /// <summary>The most ids <see cref="GetManyAsync"/> accepts and the most items a call returns.</summary>
    public const int MaxItems = 200;

    /// <summary>One confirmed credit note by id, or null when the current tenant has none.</summary>
    Task<CreditNoteInfo?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The confirmed credit notes with these ids (at most <see cref="MaxItems"/>).</summary>
    Task<IReadOnlyList<CreditNoteInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The confirmed credit notes whose document number contains the text, at most <paramref name="limit"/> (1 to <see cref="MaxItems"/>).</summary>
    Task<IReadOnlyList<CreditNoteInfo>> SearchAsync(string documentNumber, int limit, CancellationToken cancellationToken);

    /// <summary>The confirmed credit notes whose tax point date is in the range, oldest first, at most <paramref name="limit"/> (1 to <see cref="MaxItems"/>), after the credit note <paramref name="after"/> when given.</summary>
    Task<IReadOnlyList<CreditNoteInfo>> ListByTaxPointAsync(DateOnly firstDay, DateOnly lastDay, int limit, Guid? after, CancellationToken cancellationToken);

    /// <summary>Every confirmed credit note of an invoice, the first confirmed first.</summary>
    Task<IReadOnlyList<CreditNoteInfo>> ListByInvoiceAsync(Guid invoiceId, CancellationToken cancellationToken);
}
