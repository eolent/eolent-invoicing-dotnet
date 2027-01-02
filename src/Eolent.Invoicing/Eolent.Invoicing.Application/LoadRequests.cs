using System;

namespace Eolent.Invoicing.Application;

/// <summary>A seller of the old system, with its two number formats and one bank account.</summary>
public sealed record LoadSeller(
    Guid? CompanyId, string? DefaultCurrency, string? AccountingCurrency = null, int? DefaultPaymentTermDays = null, string? DefaultPrintLanguage = null, string? DefaultPaymentMethod = null,
    string? InvoiceNumberFormat = null, string? CreditNoteNumberFormat = null, string? BankAccountName = null, string? Iban = null, string? AccountNumber = null, string? Swift = null,
    bool Deactivated = false, DateTimeOffset? CreatedAt = null);

/// <summary>A tax rate of the old system.</summary>
public sealed record LoadTaxRate(string? Name, decimal? RatePercent, DateOnly? ValidFrom = null, DateOnly? ValidTo = null, bool IsStandard = false, bool Deactivated = false, DateTimeOffset? CreatedAt = null);

/// <summary>A unit of measurement of the old system.</summary>
public sealed record LoadUnit(string? Name, bool Deactivated = false, DateTimeOffset? CreatedAt = null);

/// <summary>A product of the old system; its unit is a loaded one.</summary>
public sealed record LoadProduct(string? Name, Guid? UnitId, string? Sku = null, bool Deactivated = false, DateTimeOffset? CreatedAt = null);

/// <summary>
/// A confirmed invoice or credit note of the old system, with the figures it holds; nothing is recalculated. <see cref="Lines"/> and <see cref="VatRows"/> are JSON arrays in text, as one query of the old database gives
/// them (<c>json_agg</c>, <c>FOR JSON</c>). A line has <c>position</c>, <c>narration</c>, <c>quantity</c>, <c>lineTotal</c>, <c>taxRate</c> (the legacy identifier of a loaded tax rate, <c>source:entry:key</c>) and may have
/// <c>taxRatePercent</c>, <c>product</c> (the legacy identifier of a loaded product), <c>unitPrice</c> and, with a unit price, <c>discountPercent</c> (the price is kept to two decimals; where quantity times price less the discount does not give
/// <c>lineTotal</c>, the total stays and the document is marked). <see cref="Instalments"/>, of an invoice only, is such an array too, each with <c>dueDate</c> and <c>amount</c>; a VAT row has <c>ratePercent</c>, <c>base</c>, <c>vat</c> and may have <c>baseAccounting</c> and <c>vatAccounting</c>. <see cref="DiscountPercent"/> is the discount of the whole document; the stored figures are checked by the rule of the module with it. The <c>Seller…</c> and <c>Customer…</c> fields are the party as the old
/// system printed it: with a name they are shown exactly, without one the party of today is taken and the document is marked. A tax number given without a name (<c>SellerTaxNumber</c>, <c>CustomerTaxNumber</c>) goes into that copy of the party of today, also when the party record has none or another, as for a number that repeats another party's. The <c>Bank…</c> fields are the payment account it printed; without them the document prints none. <see cref="PaymentsKnown"/> says whether the old system says what was paid of this invoice;
/// without it the mapping says so by having payments or not. An invoice that nothing is known of has no payment state and is marked; it is never taken for unpaid.
/// </summary>
public sealed record LoadInvoice(
    string? DocumentNumber, DateOnly? IssueDate, decimal? TotalLines, decimal? GrandTotal, string? Lines, string? VatRows,
    Guid? SellerId = null, Guid? CustomerCompanyId = null, string? Currency = null, string? DocumentType = null, Guid? CorrectsInvoiceId = null, string? Reason = null,
    DateOnly? TaxPointDate = null, DateOnly? DueDate = null, int? PaymentTermDays = null, string? PrintLanguage = null, bool IsReverseCharge = false, decimal? ConversionRate = null,
    decimal? TotalLinesAccounting = null, decimal? GrandTotalAccounting = null, string? PaymentMethod = null, string? Note = null, bool? PaymentsKnown = null,
    string? SellerName = null, string? SellerRegistrationNumber = null, string? SellerTaxNumber = null, string? SellerCountry = null, string? SellerEmail = null,
    string? SellerAddressLine1 = null, string? SellerAddressLine2 = null, string? SellerCity = null, string? SellerPostalCode = null,
    string? CustomerName = null, string? CustomerRegistrationNumber = null, string? CustomerTaxNumber = null, string? CustomerCountry = null, string? CustomerEmail = null,
    string? CustomerAddressLine1 = null, string? CustomerAddressLine2 = null, string? CustomerCity = null, string? CustomerPostalCode = null, string? Instalments = null, decimal? DiscountPercent = null,
    string? BankName = null, string? BankIban = null, string? BankSwift = null, string? BankAccountNumber = null);
