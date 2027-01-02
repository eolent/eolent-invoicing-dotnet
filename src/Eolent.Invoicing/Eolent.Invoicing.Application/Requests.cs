using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Eolent.Invoicing.Domain;
using FluentValidation;

namespace Eolent.Invoicing.Application;

/// <summary>What a client sends to register a seller (PRD S1): the Parties company and the currencies; the rest has defaults.</summary>
/// <param name="CompanyId">The Parties company that sells.</param>
/// <param name="DefaultCurrency">The currency a new invoice starts with.</param>
/// <param name="AccountingCurrency">The accounting currency; the default currency when null.</param>
/// <param name="DefaultPaymentTermDays">The payment term a new invoice starts with; 0 when null.</param>
/// <param name="DefaultPrintLanguage">The print language a new invoice starts with.</param>
/// <param name="DefaultPaymentMethod">The payment method a new invoice starts with; <c>bankTransfer</c> when null.</param>
public sealed record CreateSeller(Guid? CompanyId, string? DefaultCurrency, string? AccountingCurrency = null, int? DefaultPaymentTermDays = null, string? DefaultPrintLanguage = null, string? DefaultPaymentMethod = null);

/// <summary>What a client sends to add a bank account to a seller (PRD S2).</summary>
/// <param name="Name">A name for the account.</param>
/// <param name="Iban">The IBAN.</param>
/// <param name="Swift">The SWIFT or BIC code.</param>
/// <param name="AccountNumber">The account number in the national form.</param>
/// <param name="IsDefault">Whether this becomes the default account; the first account is the default whatever is sent.</param>
public sealed record CreateBankAccount(string? Name, string? Iban, string? Swift, string? AccountNumber, bool IsDefault = false);

/// <summary>What a client sends to start a number series for a seller (PRD N1); it retires the series of the same document type that is active.</summary>
/// <param name="Format">The format, for example <c>{yyyy}{counter:0000}</c>.</param>
/// <param name="FirstCounter">The first counter of a sequence of the series.</param>
/// <param name="DocumentType">What the series numbers: <c>invoice</c> (when null) or <c>creditNote</c>.</param>
public sealed record CreateSeries(string? Format, long? FirstCounter, string? DocumentType = null);

/// <summary>What a client sends to create a tax rate (PRD T1).</summary>
/// <param name="Name">The name.</param>
/// <param name="RatePercent">The rate in percent, 0 to 100.</param>
/// <param name="ValidFrom">The first day it may be used.</param>
/// <param name="ValidTo">The last day it may be used.</param>
/// <param name="IsStandard">Whether this is the standard rate.</param>
public sealed record CreateTaxRate(string? Name, decimal? RatePercent, DateOnly? ValidFrom = null, DateOnly? ValidTo = null, bool IsStandard = false);

/// <summary>What a client sends to create a draft invoice (PRD I1). The totals and the document number are not the client's.</summary>
/// <param name="SellerId">The seller.</param>
/// <param name="CustomerCompanyId">The Parties company that is the customer.</param>
/// <param name="IssueDate">The issue date.</param>
/// <param name="Currency">The currency; the seller's default when null.</param>
/// <param name="TaxPointDate">The tax point date; the last day of the month before the issue date when null.</param>
/// <param name="DueDate">The due date; the issue date plus the payment term when null.</param>
/// <param name="PaymentTermDays">The payment term; the seller's default when null.</param>
/// <param name="PrintLanguage">The print language; the seller's default when null.</param>
/// <param name="IsReverseCharge">Whether the customer accounts for the VAT.</param>
/// <param name="BankAccountId">A bank account of the seller.</param>
/// <param name="Note">A note.</param>
/// <param name="ConversionRate">The rate to the accounting currency; required unless the currency is the accounting currency.</param>
/// <param name="PaymentMethod">How it is paid; the seller's default when null.</param>
/// <param name="PaidAtConfirmation">Paid in full, in personal contact, when it is confirmed; only with cash, card or QR payment.</param>
/// <param name="DiscountPercent">The document discount, 0 to 100 with up to two decimals (PRD DC2).</param>
public sealed record CreateInvoice(Guid? SellerId, Guid? CustomerCompanyId, DateOnly? IssueDate, string? Currency = null, DateOnly? TaxPointDate = null, DateOnly? DueDate = null, int? PaymentTermDays = null, string? PrintLanguage = null, bool IsReverseCharge = false, Guid? BankAccountId = null, string? Note = null, decimal? ConversionRate = null, string? PaymentMethod = null, bool PaidAtConfirmation = false, decimal? DiscountPercent = null)
{
    /// <summary>The lines of the new draft, saved with it in one unit of work (PRD I16); none when absent. They are read on their own, so that each refusal names its line.</summary>
    public IReadOnlyList<InvoiceLineBody>? Lines { get; init; }
}

/// <summary>A line of a draft as it is sent with its invoice (PRD I16), whole: with <paramref name="Id"/> that line, without it a new one.</summary>
/// <param name="Id">A line of the invoice; absent for a new line.</param>
/// <param name="TaxRateId">The tax rate.</param>
/// <param name="Narration">What is sold, in words.</param>
/// <param name="Quantity">The quantity; 1 when absent.</param>
/// <param name="UnitPrice">The price of one unit.</param>
/// <param name="LineTotal">A typed total, used only when there is no unit price.</param>
/// <param name="ProductId">The product.</param>
/// <param name="DiscountPercent">The line discount, only on a line with a unit price.</param>
public sealed record InvoiceLineBody(Guid? Id, Guid? TaxRateId, string? Narration, decimal? Quantity = null, decimal? UnitPrice = null, decimal? LineTotal = null, Guid? ProductId = null, decimal? DiscountPercent = null);

/// <summary>What a client sends to add a line to a draft (PRD I2): a unit price, or a typed total.</summary>
/// <param name="TaxRateId">The tax rate.</param>
/// <param name="Narration">What is sold, in words.</param>
/// <param name="Quantity">The quantity; 1 when null.</param>
/// <param name="UnitPrice">The price of one unit.</param>
/// <param name="LineTotal">A typed total, used only when there is no unit price.</param>
/// <param name="ProductId">The product.</param>
/// <param name="DiscountPercent">The line discount, 0 to 100 with up to two decimals; only on a line with a unit price (PRD DC1).</param>
public sealed record CreateLine(Guid? TaxRateId, string? Narration, decimal? Quantity = null, decimal? UnitPrice = null, decimal? LineTotal = null, Guid? ProductId = null, decimal? DiscountPercent = null);

/// <summary>What a client sends to create a draft credit note for an invoice (PRD CN1). The totals and the number are not the client's.</summary>
/// <param name="TaxPointDate">The day the reason for the correction arose; required, never defaulted.</param>
/// <param name="Reason">Why the invoice is corrected; required to confirm.</param>
/// <param name="Note">A note.</param>
/// <param name="IssueDate">The issue date, not before the invoice's; today when null.</param>
/// <param name="Lines">What is credited; everything that remains when null or empty.</param>
public sealed record CreateCreditNote(DateOnly? TaxPointDate, string? Reason = null, string? Note = null, DateOnly? IssueDate = null, IReadOnlyList<CreditNoteLineRequest>? Lines = null);

/// <summary>
/// One line of a credit note as a client gives it (PRD CN3), in one of two forms. By line: <paramref name="InvoiceLineId"/> and, for a part, <paramref name="Quantity"/>. By rate: <paramref name="RatePercent"/>,
/// <paramref name="Narration"/> and <paramref name="Amount"/>.
/// </summary>
/// <param name="InvoiceLineId">The line of the invoice.</param>
/// <param name="Quantity">The quantity to credit, with the sign of the invoice line's quantity; the whole remaining quantity when null.</param>
/// <param name="RatePercent">A rate the invoice has a VAT row for.</param>
/// <param name="Narration">What is credited, in words.</param>
/// <param name="Amount">The amount without VAT, positive.</param>
public sealed record CreditNoteLineRequest(Guid? InvoiceLineId = null, decimal? Quantity = null, decimal? RatePercent = null, string? Narration = null, decimal? Amount = null);

/// <summary>A change of a draft credit note (PRD CN10).</summary>
/// <param name="Header">The merge patch of the header fields.</param>
/// <param name="Lines">The lines that replace all lines; null leaves them.</param>
public sealed record CreditNotePatch(Patch Header, IReadOnlyList<CreditNoteLineRequest>? Lines);

/// <summary>One instalment as a client gives it (PRD IP1).</summary>
/// <param name="DueDate">The day it is due.</param>
/// <param name="Amount">The amount in the invoice currency, greater than zero.</param>
public sealed record InstalmentRequest(DateOnly? DueDate, decimal? Amount);

/// <summary>What invoicing keeps about paying of a customer (PRD CL1, CL2); null for none.</summary>
/// <param name="PaymentTermDays">The customer's payment term in days.</param>
/// <param name="CreditLimit">The credit limit.</param>
/// <param name="CreditCurrency">The currency of the limit; set together with it.</param>
public sealed record CustomerTerms(int? PaymentTermDays = null, decimal? CreditLimit = null, string? CreditCurrency = null);

/// <summary>Currency codes and the other small rules shared by the validators.</summary>
public static partial class InvoicingRules
{
    [GeneratedRegex("^[A-Z]{3}$")]
    private static partial Regex CurrencyCode();

    /// <summary>Whether the text is an ISO 4217 code in upper case.</summary>
    public static bool IsCurrency(string? code) => code is not null && CurrencyCode().IsMatch(code);

    /// <summary>Whether a discount is absent, or 0 to 100 percent with at most two decimals (PRD DC1, DC2).</summary>
    public static bool IsDiscount(decimal? percent) => percent is null || (percent >= 0m && percent <= 100m && decimal.Round(percent.Value, 2) == percent);

    /// <summary>The last day of the month before a date: the default tax point date (PRD I8).</summary>
    public static DateOnly LastDayOfPreviousMonth(DateOnly date) => new DateOnly(date.Year, date.Month, 1).AddDays(-1);
}

/// <summary>The rules of a new seller.</summary>
public sealed class CreateSellerValidator : AbstractValidator<CreateSeller>
{
    /// <summary>Creates the validator.</summary>
    public CreateSellerValidator()
    {
        RuleFor(static s => s.CompanyId).NotNull();
        RuleFor(static s => s.DefaultCurrency).Must(static c => InvoicingRules.IsCurrency(c)).WithMessage("currency is an ISO 4217 code in upper case");
        RuleFor(static s => s.AccountingCurrency).Must(static c => c is null || InvoicingRules.IsCurrency(c)).WithMessage("currency is an ISO 4217 code in upper case");
        RuleFor(static s => s.DefaultPaymentTermDays).InclusiveBetween(0, 3650).When(static s => s.DefaultPaymentTermDays is not null);
        RuleFor(static s => s.DefaultPrintLanguage).MaximumLength(10);
        RuleFor(static s => s.DefaultPaymentMethod).Must(static m => m is null || PaymentMethods.IsValid(m)).WithMessage("not a payment method");
    }
}

/// <summary>The rules of a new bank account.</summary>
public sealed class CreateBankAccountValidator : AbstractValidator<CreateBankAccount>
{
    /// <summary>Creates the validator.</summary>
    public CreateBankAccountValidator()
    {
        RuleFor(static a => a.Name).NotEmpty().MaximumLength(100);
        RuleFor(static a => a.Iban).MaximumLength(34);
        RuleFor(static a => a.Swift).MaximumLength(11);
        RuleFor(static a => a.AccountNumber).MaximumLength(50);
        RuleFor(static a => a).Must(static a => !string.IsNullOrWhiteSpace(a.Iban) || !string.IsNullOrWhiteSpace(a.AccountNumber)).OverridePropertyName("iban").WithMessage("an account has an IBAN or an account number");
    }
}

/// <summary>The rules of a new series.</summary>
public sealed class CreateSeriesValidator : AbstractValidator<CreateSeries>
{
    /// <summary>Creates the validator.</summary>
    public CreateSeriesValidator()
    {
        RuleFor(static s => s.Format).Must(static f => NumberFormat.IsValid(f)).WithMessage("the format has one {counter:N} and may have {yyyy}");
        RuleFor(static s => s.FirstCounter).NotNull().GreaterThanOrEqualTo(1);
        RuleFor(static s => s.DocumentType).Must(static t => t is null or DocumentTypes.Invoice or DocumentTypes.CreditNote).WithMessage("not a document type");
    }
}

/// <summary>The rules of a tax rate (PRD T1).</summary>
public sealed class TaxRateDraftValidator : AbstractValidator<TaxRateDraft>
{
    /// <summary>Creates the validator.</summary>
    public TaxRateDraftValidator()
    {
        RuleFor(static t => t.Name).NotEmpty().MaximumLength(100);
        RuleFor(static t => t.RatePercent).NotNull().InclusiveBetween(0m, 100m);
        RuleFor(static t => t.RatePercent).Must(static r => r is null || decimal.Round(r.Value, 2) == r.Value).WithMessage("a rate has at most two decimals");
        RuleFor(static t => t).Must(static t => t.ValidTo is null || t.ValidFrom is null || t.ValidTo >= t.ValidFrom).OverridePropertyName("validTo").WithMessage("validTo is before validFrom");
    }
}

/// <summary>The values of a tax rate before and after a change.</summary>
public sealed class TaxRateDraft
{
    /// <summary>The name.</summary>
    public string? Name { get; set; }

    /// <summary>The rate.</summary>
    public decimal? RatePercent { get; set; }

    /// <summary>The first day.</summary>
    public DateOnly? ValidFrom { get; set; }

    /// <summary>The last day.</summary>
    public DateOnly? ValidTo { get; set; }

    /// <summary>Whether this is the standard rate.</summary>
    public bool IsStandard { get; set; }

    /// <summary>The draft of a creation request.</summary>
    public static TaxRateDraft From(CreateTaxRate request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new TaxRateDraft { Name = request.Name, RatePercent = request.RatePercent, ValidFrom = request.ValidFrom, ValidTo = request.ValidTo, IsStandard = request.IsStandard };
    }

    /// <summary>The draft of a stored tax rate with a patch applied.</summary>
    public static TaxRateDraft From(TaxRate rate, Patch patch)
    {
        ArgumentNullException.ThrowIfNull(rate);
        ArgumentNullException.ThrowIfNull(patch);
        return new TaxRateDraft
        {
            Name = patch.Apply("name", rate.Name),
            RatePercent = patch.Has("ratePercent") ? patch.Number("ratePercent") : rate.RatePercent,
            ValidFrom = patch.Has("validFrom") ? patch.Date("validFrom") : rate.ValidFrom,
            ValidTo = patch.Has("validTo") ? patch.Date("validTo") : rate.ValidTo,
            IsStandard = patch.Has("isStandard") ? patch.Get("isStandard") == "true" : rate.IsStandard,
        };
    }

    /// <summary>The names a tax rate patch may carry.</summary>
    public static IReadOnlyList<string> PatchNames { get; } = ["name", "ratePercent", "validFrom", "validTo", "isStandard"];

    /// <summary>The names in a patch that are true or false.</summary>
    public static IReadOnlyList<string> PatchBooleans { get; } = ["isStandard"];

    /// <summary>Writes the values into a tax rate.</summary>
    public void ApplyTo(TaxRate rate)
    {
        ArgumentNullException.ThrowIfNull(rate);
        rate.Name = Name!.Trim();
        rate.RatePercent = RatePercent!.Value;
        rate.ValidFrom = ValidFrom;
        rate.ValidTo = ValidTo;
        rate.IsStandard = IsStandard;
    }
}

/// <summary>The rules of a draft invoice (PRD I1).</summary>
public sealed class CreateInvoiceValidator : AbstractValidator<CreateInvoice>
{
    /// <summary>Creates the validator.</summary>
    public CreateInvoiceValidator()
    {
        RuleFor(static i => i.SellerId).NotNull();
        RuleFor(static i => i.CustomerCompanyId).NotNull();
        RuleFor(static i => i.IssueDate).NotNull();
        RuleFor(static i => i.Currency).Must(static c => c is null || InvoicingRules.IsCurrency(c)).WithMessage("currency is an ISO 4217 code in upper case");
        RuleFor(static i => i.PaymentTermDays).InclusiveBetween(0, 3650).When(static i => i.PaymentTermDays is not null);
        RuleFor(static i => i.PrintLanguage).MaximumLength(10);
        RuleFor(static i => i.Note).MaximumLength(2000);
        RuleFor(static i => i.DiscountPercent).Must(InvoicingRules.IsDiscount).WithMessage("a discount is 0 to 100 percent with at most two decimals");
        RuleFor(static i => i.PaymentMethod).Must(static m => m is null || PaymentMethods.IsValid(m)).WithMessage("not a payment method");
        RuleFor(static i => i.ConversionRate).Must(static r => r is null || (r > 0m && r <= AmountLimits.ConversionRate && decimal.Round(r.Value, 6) == r.Value)).WithMessage("the rate is positive with up to six decimals and at most 12 digits before them");
    }
}

/// <summary>The rules of a line (PRD I2).</summary>
public sealed class CreateLineValidator : AbstractValidator<CreateLine>
{
    /// <summary>Creates the validator.</summary>
    public CreateLineValidator()
    {
        RuleFor(static l => l.TaxRateId).NotNull();
        RuleFor(static l => l.Narration).NotEmpty().MaximumLength(1000);
        RuleFor(static l => l.Quantity).Must(static q => q is null || (decimal.Round(q.Value, 4) == q.Value && q.Value != 0m && Math.Abs(q.Value) <= AmountLimits.Quantity)).WithMessage("a quantity is not zero and has up to ten digits and four decimals");
        RuleFor(static l => l.UnitPrice).Must(static p => p is null || (decimal.Round(p.Value, 2) == p.Value && AmountLimits.Holds(p.Value))).WithMessage("a price has at most twelve digits and two decimals");
        RuleFor(static l => l.DiscountPercent).Must(InvoicingRules.IsDiscount).WithMessage("a discount is 0 to 100 percent with at most two decimals");
        RuleFor(static l => l.LineTotal).Must(static p => p is null || (decimal.Round(p.Value, 2) == p.Value && AmountLimits.Holds(p.Value))).WithMessage("a total has at most twelve digits and two decimals");
    }
}

/// <summary>The rules of a new credit note (PRD CN1, CN7).</summary>
public sealed class CreateCreditNoteValidator : AbstractValidator<CreateCreditNote>
{
    /// <summary>The longest reason.</summary>
    public const int MaxReason = 1000;

    /// <summary>The longest note.</summary>
    public const int MaxNote = 2000;

    /// <summary>Creates the validator.</summary>
    public CreateCreditNoteValidator()
    {
        RuleFor(static c => c.TaxPointDate).NotNull();
        RuleFor(static c => c.Reason).MaximumLength(MaxReason);
        RuleFor(static c => c.Note).MaximumLength(MaxNote);
        RuleForEach(static c => c.Lines).NotNull().SetValidator(new CreditNoteLineValidator());
    }
}

/// <summary>The rules of a credit note line (PRD CN3): by line or by rate, never both.</summary>
public sealed class CreditNoteLineValidator : AbstractValidator<CreditNoteLineRequest>
{
    /// <summary>Creates the validator.</summary>
    public CreditNoteLineValidator()
    {
        When(static l => l.InvoiceLineId is not null, () =>
        {
            RuleFor(static l => l.Quantity).Must(static q => q is null || (decimal.Round(q.Value, 4) == q.Value && q.Value != 0m && Math.Abs(q.Value) <= AmountLimits.Quantity)).WithMessage("a quantity is not zero and has up to ten digits and four decimals");
            RuleFor(static l => l.RatePercent).Null();
            RuleFor(static l => l.Narration).Null();
            RuleFor(static l => l.Amount).Null();
        }).Otherwise(() =>
        {
            RuleFor(static l => l.Quantity).Null();
            RuleFor(static l => l.RatePercent).NotNull();
            RuleFor(static l => l.Narration).NotEmpty().MaximumLength(1000);
            RuleFor(static l => l.Amount).NotNull().Must(static a => a is null || (a.Value > 0m && a.Value <= AmountLimits.Amount && decimal.Round(a.Value, 2) == a.Value)).WithMessage("an amount is positive with at most twelve digits and two decimals");
        });
    }
}
