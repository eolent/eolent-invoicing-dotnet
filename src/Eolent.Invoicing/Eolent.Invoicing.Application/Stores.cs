using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Domain;

namespace Eolent.Invoicing.Application;

/// <summary>The position after which the next page starts: the last item of the previous page.</summary>
/// <param name="CreatedAt">When the last item was created.</param>
/// <param name="Id">Its identifier, which breaks ties.</param>
public sealed record InvoicePosition(DateTimeOffset CreatedAt, Guid Id)
{
    /// <summary>The due date of the last item, when the list is sorted by it.</summary>
    public DateOnly DueDate { get; init; }
}

/// <summary>What a customer's confirmed invoices add up to (PRD CL3).</summary>
/// <param name="Open">What is outstanding on unpaid and partly paid invoices in the currency.</param>
/// <param name="Unknown">Grand total plus credited total of invoices in the currency with no payment state.</param>
/// <param name="OtherCurrencies">Whether there are confirmed invoices in other currencies.</param>
public sealed record CreditFigures(decimal Open, decimal Unknown, bool OtherCurrencies);

/// <summary>The order of an invoice list.</summary>
public enum InvoiceOrder
{
    /// <summary>Newest first.</summary>
    Newest,

    /// <summary>By the due date, the earliest first.</summary>
    DueDate,

    /// <summary>By the due date, the latest first.</summary>
    DueDateDescending,
}

/// <summary>A page of invoices.</summary>
/// <param name="Items">The items of the page.</param>
/// <param name="HasMore">Whether more items follow.</param>
public sealed record InvoicePage(IReadOnlyList<Invoice> Items, bool HasMore);

/// <summary>What an invoice list is narrowed to.</summary>
/// <param name="SellerId">Only this seller.</param>
/// <param name="CustomerCompanyId">Only this customer.</param>
/// <param name="Status">Only <c>draft</c> or <c>confirmed</c>.</param>
/// <param name="IssuedFrom">Issued on or after.</param>
/// <param name="IssuedTo">Issued on or before.</param>
/// <param name="DocumentNumber">The document number contains this text.</param>
public sealed record InvoiceFilter(Guid? SellerId, Guid? CustomerCompanyId, string? Status, DateOnly? IssuedFrom, DateOnly? IssuedTo, string? DocumentNumber)
{
    /// <summary>Which documents: invoices, or credit notes. A list is never of both.</summary>
    public string DocumentType { get; init; } = DocumentTypes.Invoice;

    /// <summary>Only the credit notes of this invoice.</summary>
    public Guid? CorrectsInvoiceId { get; init; }

    /// <summary>With a tax point date on or after.</summary>
    public DateOnly? TaxPointFrom { get; init; }

    /// <summary>With a tax point date on or before.</summary>
    public DateOnly? TaxPointTo { get; init; }

    /// <summary>Only confirmed invoices with one of these payment states; <c>unknown</c> is one without a state (PRD L1). Empty for any.</summary>
    public IReadOnlyList<string> PaymentStates { get; init; } = [];

    /// <summary>Only confirmed invoices due on or after.</summary>
    public DateOnly? DueFrom { get; init; }

    /// <summary>Only confirmed invoices due on or before.</summary>
    public DateOnly? DueTo { get; init; }

    /// <summary>Only unpaid invoices (PRD L3).</summary>
    public bool Unpaid { get; init; }

    /// <summary>Only invoices that are overdue on this day (PRD L3).</summary>
    public DateOnly? OverdueOn { get; init; }

    /// <summary>The order of the list.</summary>
    public InvoiceOrder Order { get; init; }
}

/// <summary>The persistence the invoice use cases need.</summary>
public interface IInvoiceStore
{
    /// <summary>One tracked invoice with its lines and VAT rows, or null. A credit note is not found by it.</summary>
    Task<Invoice?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The invoice of a source key, also one added in this unit of work and not saved yet; null when there is none.</summary>
    Task<Invoice?> FindBySourceAsync(string sourceKey, CancellationToken cancellationToken);

    /// <summary>What a customer's confirmed invoices add up to in a currency (PRD CL3).</summary>
    Task<CreditFigures> GetCreditFiguresAsync(Guid customerCompanyId, string currency, CancellationToken cancellationToken);

    /// <summary>One tracked credit note with its lines and VAT rows, or null. An invoice is not found by it.</summary>
    Task<Invoice?> GetCreditNoteAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The confirmed credit notes of an invoice, with their lines and VAT rows, not tracked.</summary>
    Task<IReadOnlyList<Invoice>> ListConfirmedCreditNotesAsync(Guid invoiceId, CancellationToken cancellationToken);

    /// <summary>The document numbers of the documents with these ids, for those that have one.</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetDocumentNumbersAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The confirmed documents of a type with these ids, with their VAT rows, not tracked.</summary>
    Task<IReadOnlyList<Invoice>> GetConfirmedAsync(IReadOnlyCollection<Guid> ids, string documentType, CancellationToken cancellationToken);

    /// <summary>The confirmed documents of a type whose document number contains the text, with their VAT rows, not tracked.</summary>
    Task<IReadOnlyList<Invoice>> SearchConfirmedAsync(string documentNumber, int limit, string documentType, CancellationToken cancellationToken);

    /// <summary>The confirmed documents of a type with a tax point date in the range, oldest first (then by id), after the document <paramref name="after"/>, with their VAT rows, not tracked.</summary>
    Task<IReadOnlyList<Invoice>> ListConfirmedByTaxPointAsync(DateOnly firstDay, DateOnly lastDay, int limit, Guid? after, string documentType, CancellationToken cancellationToken);

    /// <summary>The tracked confirmed invoices of the seller that have no accounting currency of their own.</summary>
    Task<IReadOnlyList<Invoice>> ListConfirmedWithoutAccountingCurrencyAsync(Guid sellerId, CancellationToken cancellationToken);

    /// <summary>A page of invoices in the order of the filter, without lines.</summary>
    Task<InvoicePage> ListAsync(int limit, InvoicePosition? after, InvoiceFilter filter, CancellationToken cancellationToken);

    /// <summary>How many invoices match.</summary>
    Task<int> CountAsync(InvoiceFilter filter, CancellationToken cancellationToken);

    /// <summary>The id of the document of this type loaded from the old system with this legacy identifier, or null.</summary>
    Task<Guid?> FindByLegacyIdAsync(string legacyId, string documentType, CancellationToken cancellationToken);

    /// <summary>The confirmed invoices that wait for their first payment state (<see cref="Invoice.PaymentStateVersion"/> 0 and no state), by id.</summary>
    Task<IReadOnlyList<Guid>> ListAwaitingPaymentStateAsync(int limit, Guid? after, CancellationToken cancellationToken);

    /// <summary>Whether the seller has an invoice with this document number (PRD N3).</summary>
    Task<bool> DocumentNumberExistsAsync(Guid sellerId, string documentNumber, CancellationToken cancellationToken);

    /// <summary>The invoices and credit notes loaded from the old system, by id, after the document <paramref name="after"/>, with their lines and VAT rows, not tracked.</summary>
    Task<IReadOnlyList<Invoice>> ListLegacyAsync(int limit, Guid? after, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new invoice.</summary>
    void Add(Invoice invoice);

    /// <summary>Forgets a new invoice that was not saved, with its lines and VAT rows, so that a later commit of the same unit of work does not try to save it again.</summary>
    void Discard(Invoice invoice);

    /// <summary>Starts tracking a new line.</summary>
    void AddLine(InvoiceLine line);

    /// <summary>Stops a line from existing.</summary>
    void RemoveLine(InvoiceLine line);

    /// <summary>Starts tracking a new instalment.</summary>
    void AddInstalment(InvoiceInstalment instalment);

    /// <summary>Removes an instalment.</summary>
    void RemoveInstalment(InvoiceInstalment instalment);

    /// <summary>Starts tracking a new VAT row.</summary>
    void AddVatRow(InvoiceVatRow row);

    /// <summary>Stops a VAT row from existing.</summary>
    void RemoveVatRow(InvoiceVatRow row);

    /// <summary>Stops a draft and its lines from existing.</summary>
    void Remove(Invoice invoice);
}

/// <summary>The persistence the seller use cases need.</summary>
public interface ISellerStore
{
    /// <summary>One tracked seller with its bank accounts and series, or null.</summary>
    Task<Seller?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The seller registered for this Parties company, or null.</summary>
    Task<Guid?> FindByCompanyAsync(Guid companyId, CancellationToken cancellationToken);

    /// <summary>The sellers of the tenant, with bank accounts and series, not tracked.</summary>
    Task<IReadOnlyList<Seller>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new seller.</summary>
    void Add(Seller seller);

    /// <summary>Starts tracking a new bank account.</summary>
    void AddBankAccount(SellerBankAccount account);

    /// <summary>Stops a bank account from existing.</summary>
    void RemoveBankAccount(SellerBankAccount account);

    /// <summary>Starts tracking a new series.</summary>
    void AddSeries(NumberSeries series);

    /// <summary>
    /// Runs work that commits more than once in one database transaction, so that it is saved whole or not at all (PRD S3). For writes where the first must be in the database before the second, because a unique index is checked at each statement.
    /// </summary>
    Task WholeAsync(Func<Task> work, CancellationToken cancellationToken);
}

/// <summary>The persistence the tax rate use cases need.</summary>
public interface ITaxRateStore
{
    /// <summary>One tracked tax rate, or null.</summary>
    Task<TaxRate?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The tax rates with these ids, not tracked.</summary>
    Task<IReadOnlyList<TaxRate>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The id of the tax rate with this name, or null.</summary>
    Task<Guid?> FindByNameAsync(string name, CancellationToken cancellationToken);

    /// <summary>The tax rates by name; the deactivated ones only with <paramref name="includeDeactivated"/>.</summary>
    Task<IReadOnlyList<TaxRate>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new tax rate.</summary>
    void Add(TaxRate taxRate);

    /// <summary>One tracked tax rate by the identifier it had in an old system, or null.</summary>
    Task<TaxRate?> FindByLegacyIdAsync(string legacyId, CancellationToken cancellationToken);
}

/// <summary>The persistence of the stored PDF files (PRD IS3).</summary>
public interface IIssuedFileStore
{
    /// <summary>The stored file of a document, or null.</summary>
    Task<IssuedFile?> FindAsync(Guid documentId, CancellationToken cancellationToken);

    /// <summary>Adds the file of a document.</summary>
    void Add(IssuedFile file);

    /// <summary>Confirmed invoices and credit notes whose copy is older than PRD IS1, tracked and with their lines.</summary>
    Task<IReadOnlyList<Invoice>> ListWithoutCopyAsync(int limit, CancellationToken cancellationToken);

    /// <summary>The ids of confirmed invoices and credit notes without a stored file.</summary>
    Task<IReadOnlyList<Guid>> ListWithoutFileAsync(int limit, CancellationToken cancellationToken);

    /// <summary>How many confirmed invoices and credit notes still lack their copy, or, with <paramref name="files"/>, a stored file.</summary>
    Task<int> CountRemainingAsync(bool files, CancellationToken cancellationToken);

    /// <summary>A confirmed invoice or credit note with everything its print reads, or null.</summary>
    Task<Invoice?> GetDocumentAsync(Guid documentId, CancellationToken cancellationToken);
}
