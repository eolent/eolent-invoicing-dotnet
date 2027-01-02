using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Invoicing.Contracts;

/// <summary>One line of an invoice of the old system (PRD G2): the typed total is the stored one, with the quantity and the rate it had.</summary>
/// <param name="Position">The place of the line, from 1.</param>
/// <param name="Narration">What was sold.</param>
/// <param name="Quantity">The quantity.</param>
/// <param name="LineTotal">The stored total of the line.</param>
/// <param name="TaxRateId">The tax rate in this module (a loaded one).</param>
/// <param name="TaxRatePercent">The rate in percent the line was taxed at.</param>
public sealed record LegacyLine(int Position, string Narration, decimal Quantity, decimal LineTotal, Guid TaxRateId, decimal TaxRatePercent)
{
    /// <summary>The price of one unit, kept to two decimals; the line total stays the stored one, whether or not the price gives it. Null for a line that had a total only.</summary>
    public decimal? UnitPrice { get; init; }

    /// <summary>The product in this module (a loaded one), or null.</summary>
    public Guid? ProductId { get; init; }

    /// <summary>The line discount in percent (PRD DC1): 0 to 100 with at most two decimals, only on a line with a unit price. The line total stays the stored one.</summary>
    public decimal DiscountPercent { get; init; }
}

/// <summary>One instalment of an invoice of the old system (PRD IP1).</summary>
/// <param name="DueDate">The day it is due; unique within the invoice.</param>
/// <param name="Amount">The amount in the invoice currency, greater than zero.</param>
public sealed record LegacyInstalment(DateOnly DueDate, decimal Amount);

/// <summary>One row of the VAT summary the old system stored (PRD G3): kept as it is.</summary>
/// <param name="RatePercent">The rate.</param>
/// <param name="Base">The stored base.</param>
/// <param name="Vat">The stored VAT.</param>
/// <param name="BaseAccounting">The stored base in the accounting currency.</param>
/// <param name="VatAccounting">The stored VAT in the accounting currency.</param>
public sealed record LegacyVatRow(decimal RatePercent, decimal Base, decimal Vat, decimal BaseAccounting, decimal VatAccounting);

/// <summary>A party of an old document as it was printed on it.</summary>
/// <param name="Name">The name.</param>
/// <param name="RegistrationNumber">The registration number.</param>
/// <param name="TaxNumber">The tax number.</param>
/// <param name="Country">The country code.</param>
/// <param name="Email">The e-mail address.</param>
/// <param name="AddressLine1">The first line of the address; an old system that holds the address as one text puts it here.</param>
/// <param name="AddressLine2">The second line.</param>
/// <param name="City">The city.</param>
/// <param name="PostalCode">The postal code.</param>
/// <param name="Region">The region.</param>
public sealed record LegacyParty(
    string Name, string? RegistrationNumber, string? TaxNumber, string? Country, string? Email, string? AddressLine1, string? AddressLine2, string? City, string? PostalCode, string? Region);

/// <summary>The payment account the old system printed on an invoice (PRD IS5).</summary>
/// <param name="Name">The name of the account or of the bank.</param>
/// <param name="Iban">The IBAN.</param>
/// <param name="Swift">The SWIFT or BIC code.</param>
/// <param name="AccountNumber">The number in the national form.</param>
public sealed record LegacyBank(string? Name, string? Iban, string? Swift, string? AccountNumber);

/// <summary>A confirmed invoice of the old system, to be loaded as it is (PRD G2 to G4): its number, its stored totals and VAT rows are kept; nothing is recomputed.</summary>
/// <param name="LegacyId">The identifier in the old system, prefixed with the system.</param>
/// <param name="SellerId">The seller in this module (a loaded one).</param>
/// <param name="CustomerCompanyId">The Parties company that is the customer (a loaded one).</param>
/// <param name="DocumentNumber">The old document number, as text.</param>
/// <param name="Currency">The currency.</param>
/// <param name="IssueDate">The issue date.</param>
/// <param name="TaxPointDate">The tax point date.</param>
/// <param name="DueDate">The due date.</param>
/// <param name="PaymentTermDays">The payment term.</param>
/// <param name="ConversionRate">The rate to the accounting currency the seller has when the invoice is loaded, which the invoice keeps. Invoices with rates to another one are loaded while the seller has that one.</param>
/// <param name="IsReverseCharge">Whether the customer accounted for the VAT.</param>
/// <param name="PrintLanguage">The print language.</param>
/// <param name="TotalLines">The stored total of the lines.</param>
/// <param name="GrandTotal">The stored grand total.</param>
/// <param name="TotalLinesAccounting">The stored total of the lines in the accounting currency.</param>
/// <param name="GrandTotalAccounting">The stored grand total in the accounting currency.</param>
/// <param name="Lines">The lines.</param>
/// <param name="VatRows">The stored VAT rows.</param>
public sealed record LegacyInvoice(
    string LegacyId,
    Guid SellerId,
    Guid CustomerCompanyId,
    string DocumentNumber,
    string Currency,
    DateOnly IssueDate,
    DateOnly TaxPointDate,
    DateOnly DueDate,
    int PaymentTermDays,
    decimal ConversionRate,
    bool IsReverseCharge,
    string? PrintLanguage,
    decimal TotalLines,
    decimal GrandTotal,
    decimal TotalLinesAccounting,
    decimal GrandTotalAccounting,
    IReadOnlyList<LegacyLine> Lines,
    IReadOnlyList<LegacyVatRow> VatRows)
{
    /// <summary>The seller as the old system printed it on this document, shown exactly; null takes the company of today.</summary>
    public LegacyParty? PrintedSeller { get; init; }

    /// <summary>The customer as the old system printed it, shown exactly; null takes the company of today.</summary>
    public LegacyParty? PrintedCustomer { get; init; }

    /// <summary>The payment account the old system printed; null prints none.</summary>
    public LegacyBank? PrintedBank { get; init; }

    /// <summary>The seller's tax number the old system held, used in the document's copy when no printed seller is given; the rest of that copy is the company of today.</summary>
    public string? SellerTaxNumber { get; init; }

    /// <summary>The customer's tax number the old system held, used in the document's copy when no printed customer is given, for a number the party record does not carry (a repeat of another party's).</summary>
    public string? CustomerTaxNumber { get; init; }

    /// <summary>The note of the document.</summary>
    public string? Note { get; init; }

    /// <summary>The document discount in percent (PRD DC2): 0 to 100 with at most two decimals. The stored VAT rows are kept as they are, with the discount of each rate taken as the lines of the rate less its base.</summary>
    public decimal DiscountPercent { get; init; }

    /// <summary>The payment method; a bank transfer when null.</summary>
    public string? PaymentMethod { get; init; }

    /// <summary>The instalments the invoice is paid in (PRD IP1), kept as they are; empty for an invoice paid at once.</summary>
    public IReadOnlyList<LegacyInstalment> Instalments { get; init; } = [];
}

/// <summary>
/// A confirmed credit note of the old system, loaded after its invoice (PRD G5). Every quantity, total and VAT figure is <b>already a signed difference</b> (CN8): what reduces the invoice is negative; a source with other
/// signs is converted by the migration run. The seller, the customer, the currency, the conversion rate and the snapshot are the invoice's.
/// </summary>
/// <param name="LegacyId">The identifier in the old system, prefixed with the system; never that of an invoice.</param>
/// <param name="InvoiceLegacyId">The legacy identifier of the corrected invoice, which is loaded already.</param>
/// <param name="DocumentNumber">The old document number, as text.</param>
/// <param name="Reason">Why the invoice was corrected.</param>
/// <param name="IssueDate">The issue date.</param>
/// <param name="TaxPointDate">The day the reason for the correction arose.</param>
/// <param name="TotalLines">The stored total of the lines.</param>
/// <param name="GrandTotal">The stored grand total, below zero.</param>
/// <param name="TotalLinesAccounting">The stored total of the lines in the accounting currency.</param>
/// <param name="GrandTotalAccounting">The stored grand total in the accounting currency.</param>
/// <param name="Lines">The lines.</param>
/// <param name="VatRows">The stored VAT rows.</param>
public sealed record LegacyCreditNote(
    string LegacyId,
    string InvoiceLegacyId,
    string DocumentNumber,
    string Reason,
    DateOnly IssueDate,
    DateOnly TaxPointDate,
    decimal TotalLines,
    decimal GrandTotal,
    decimal TotalLinesAccounting,
    decimal GrandTotalAccounting,
    IReadOnlyList<LegacyLine> Lines,
    IReadOnlyList<LegacyVatRow> VatRows)
{
    /// <summary>The seller as the old system printed it on this document, shown exactly; null takes the company of today.</summary>
    public LegacyParty? PrintedSeller { get; init; }

    /// <summary>The customer as the old system printed it, shown exactly; null takes the company of today.</summary>
    public LegacyParty? PrintedCustomer { get; init; }

    /// <summary>The seller's tax number the old system held, used in the document's copy when no printed seller is given; the rest of that copy is the company of today.</summary>
    public string? SellerTaxNumber { get; init; }

    /// <summary>The customer's tax number the old system held, used in the document's copy when no printed customer is given, for a number the party record does not carry (a repeat of another party's).</summary>
    public string? CustomerTaxNumber { get; init; }

    /// <summary>The note of the document.</summary>
    public string? Note { get; init; }

    /// <summary>The document discount in percent (PRD DC2): 0 to 100 with at most two decimals. The stored VAT rows are kept as they are, with the discount of each rate taken as the lines of the rate less its base.</summary>
    public decimal DiscountPercent { get; init; }
}

/// <summary>
/// Something of the loaded documents to look at (PRD G3, G5): a stored figure that differs from the recomputation by the rules of PRD I3 by more than one smallest unit, an invoice whose credit notes exceed CN5, or an
/// invoice with a negative total or VAT row (I3b).
/// </summary>
/// <param name="InvoiceId">The invoice or credit note.</param>
/// <param name="DocumentNumber">Its document number.</param>
/// <param name="Field">
/// What differs: <c>totalLines</c>, <c>grandTotal</c>, or <c>vat:&lt;rate&gt;</c> (a rate with no stored row has a stored VAT of nothing). <c>creditLimit:&lt;rate&gt;</c>: the credit notes of the invoice took <c>Stored</c>
/// of a rate whose row allows <c>Recomputed</c> (base, or VAT). <c>negativeTotal</c> and <c>negativeVat:&lt;rate&gt;</c>: the invoice has the negative figure <c>Stored</c>.
/// </param>
/// <param name="Stored">The stored figure.</param>
/// <param name="Recomputed">The recomputed figure.</param>
public sealed record MigrationDifference(Guid InvoiceId, string DocumentNumber, string Field, decimal Stored, decimal Recomputed);

/// <summary>One page of the check: the differences of the invoices scanned, and where the next page starts.</summary>
/// <param name="Items">The differences found in this page (an invoice without any is not listed, so the list can be empty while more pages follow).</param>
/// <param name="NextAfter">The last invoice scanned when the page was full: pass it as <c>after</c> to continue; null when the scan reached the end.</param>
public sealed record MigrationDifferencePage(IReadOnlyList<MigrationDifference> Items, Guid? NextAfter);

/// <summary>
/// The migration-only side of the module (PRD G1 to G5). Every call needs the host permission <c>Invoicing.Migration.Resolve</c>, which no tenant role can hold. It is not reachable over HTTP.
/// </summary>
public interface IInvoicingMigration
{
    /// <summary>Loads a confirmed invoice of the old system; loading it again (the same legacy identifier) answers the invoice that was loaded and changes nothing.</summary>
    Task<Guid> ImportInvoiceAsync(LegacyInvoice invoice, CancellationToken cancellationToken);

    /// <summary>The loaded invoice that has this legacy identifier, or null.</summary>
    Task<Guid?> ResolveInvoiceAsync(string legacyId, CancellationToken cancellationToken);

    /// <summary>
    /// Loads a confirmed credit note of the old system after its invoice and adds it to the invoice's credited totals, whether or not it is within the limit of CN5 (the check lists those that are not). Loading it again
    /// (the same legacy identifier) answers the credit note that was loaded and changes nothing. One whose invoice is not loaded is refused.
    /// </summary>
    Task<Guid> ImportCreditNoteAsync(LegacyCreditNote creditNote, CancellationToken cancellationToken);

    /// <summary>The loaded credit note that has this legacy identifier, or null.</summary>
    Task<Guid?> ResolveCreditNoteAsync(string legacyId, CancellationToken cancellationToken);

    /// <summary>
    /// The differences of the loaded invoices whose stored figures differ from the recomputation by more than one smallest unit: <paramref name="limit"/> invoices are scanned from <paramref name="after"/>.
    /// The page names where to continue (<see cref="MigrationDifferencePage.NextAfter"/>), so a page without differences is not the end.
    /// </summary>
    Task<MigrationDifferencePage> FindDifferencesAsync(int limit, Guid? after, CancellationToken cancellationToken);

    /// <summary>
    /// The loaded invoices, by id, that no payment state was written for yet and that the old system does not say it knows no payments of, ordered by id. A module that keeps payments asks it at the end of a load and tells each of them that it is
    /// unpaid, as it does for an invoice confirmed in the application. An invoice loaded before the payments of its old system waits here until they are loaded. One the old system says it knows no payments of is never among them.
    /// </summary>
    Task<IReadOnlyList<Guid>> ListAwaitingPaymentStateAsync(int limit, Guid? after, CancellationToken cancellationToken);
}
