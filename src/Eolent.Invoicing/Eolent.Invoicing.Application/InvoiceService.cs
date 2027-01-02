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
using Eolent.Parties.Contracts;

namespace Eolent.Invoicing.Application;

/// <summary>What the confirmed event carries (PRD K2): identifiers, the number, the totals and how it is paid. No names and no addresses: the snapshot holds those.</summary>
/// <param name="InvoiceId">The invoice.</param>
/// <param name="SellerId">The seller.</param>
/// <param name="CustomerCompanyId">The customer.</param>
/// <param name="DocumentNumber">The document number.</param>
/// <param name="GrandTotal">The grand total in the invoice currency.</param>
/// <param name="Currency">The invoice currency.</param>
/// <param name="ConfirmedAt">When it was confirmed, in UTC.</param>
/// <param name="AccountingCurrency">The seller's accounting currency.</param>
/// <param name="ConversionRate">The rate to the accounting currency.</param>
/// <param name="AccountingGrandTotal">The grand total in the accounting currency.</param>
/// <param name="PaymentMethod">How it is paid.</param>
/// <param name="PaidAtConfirmation">Whether it was paid in contact at confirmation.</param>
public sealed record InvoiceConfirmedData(Guid InvoiceId, Guid SellerId, Guid CustomerCompanyId, string DocumentNumber, decimal GrandTotal, string Currency, DateTimeOffset ConfirmedAt, string AccountingCurrency, decimal ConversionRate, decimal AccountingGrandTotal, string PaymentMethod, bool PaidAtConfirmation);

/// <summary>What the other invoice events carry: the identifiers.</summary>
/// <param name="InvoiceId">The invoice.</param>
/// <param name="SellerId">The seller.</param>
public sealed record InvoiceEventData(Guid InvoiceId, Guid SellerId);

/// <summary>A party of an invoice as it was when the invoice was confirmed (PRD I4).</summary>
/// <param name="CompanyId">The Parties company.</param>
/// <param name="Name">The name.</param>
/// <param name="RegistrationNumber">The registration number.</param>
/// <param name="TaxNumber">The tax number.</param>
/// <param name="Country">The country.</param>
/// <param name="Email">The e-mail address.</param>
/// <param name="Address">The primary address.</param>
public sealed record PartySnapshot(Guid CompanyId, string Name, string? RegistrationNumber, string? TaxNumber, string? Country, string? Email, AddressInfo? Address);

/// <summary>The bank account an invoice is paid to, as it was at confirmation.</summary>
/// <param name="Name">The name of the account.</param>
/// <param name="Iban">The IBAN.</param>
/// <param name="Swift">The SWIFT or BIC code.</param>
/// <param name="AccountNumber">The account number.</param>
public sealed record BankSnapshot(string Name, string? Iban, string? Swift, string? AccountNumber);

/// <summary>The seller, the customer and the bank account of an invoice as they were at confirmation.</summary>
/// <param name="Seller">The seller.</param>
/// <param name="Customer">The customer.</param>
/// <param name="Bank">The bank account, or null.</param>
/// <param name="Version">The version of the copy; null for one made before documents kept everything they show (PRD IS1).</param>
/// <param name="Language">The language the document is printed in.</param>
/// <param name="Layout">The layout version of the print.</param>
/// <param name="CurrencyDecimals">The decimals of the currency.</param>
/// <param name="AccountingCurrency">The accounting currency.</param>
/// <param name="CorrectedDocumentNumber">The number of the corrected invoice, of a credit note.</param>
/// <param name="Lines">What the product, unit and tax rate of each line were called.</param>
/// <param name="CompletedLater">Whether the upgrade added what the copy lacked, from the records of that day (PRD IS4).</param>
/// <param name="Labels">The words of the page in <paramref name="Language"/>, by key (PRD IS1); a list carries none.</param>
public sealed record InvoiceSnapshot(
    PartySnapshot Seller, PartySnapshot Customer, BankSnapshot? Bank, int? Version = null, string? Language = null, string? Layout = null, int? CurrencyDecimals = null, string? AccountingCurrency = null,
    string? CorrectedDocumentNumber = null, IReadOnlyList<LineSnapshot>? Lines = null, bool CompletedLater = false,
    IReadOnlyDictionary<string, string>? Labels = null);

/// <summary>A customer's credit position (PRD CL3).</summary>
/// <param name="CustomerCompanyId">The customer.</param>
/// <param name="CreditLimit">The limit; null when the customer has none, and then the amounts are null too.</param>
/// <param name="Currency">The currency of the limit and of the amounts.</param>
/// <param name="OpenAmount">What is outstanding on unpaid and partly paid invoices of all sellers.</param>
/// <param name="UnknownAmount">The confirmed invoices with no payment state, grand total plus credited total.</param>
/// <param name="OtherCurrencies">Whether there are invoices in other currencies, which are not counted.</param>
/// <param name="Exceeded">Whether the open amount, plus the draft asked about, is above the limit.</param>
public sealed record CreditPosition(Guid CustomerCompanyId, decimal? CreditLimit, string? Currency, decimal? OpenAmount, decimal? UnknownAmount, bool OtherCurrencies, bool Exceeded);

/// <summary>The use cases of invoices (PRD I1 to I10) and the lookup other modules use (K1).</summary>
public sealed partial class InvoiceService : IInvoiceLookup
{
    /// <summary>The event type of a new draft.</summary>
    public const string Created = "invoicing.invoice.created";

    /// <summary>The event type of a changed draft.</summary>
    public const string Updated = "invoicing.invoice.updated";

    /// <summary>The event type of a confirmed invoice.</summary>
    public const string Confirmed = "invoicing.invoice.confirmed";

    /// <summary>The event type of a deleted draft.</summary>
    public const string Deleted = "invoicing.invoice.deleted";

    private readonly IInvoiceStore _store;
    private readonly ISellerStore _sellers;
    private readonly ITaxRateStore _rates;
    private readonly ICompanyLookup _companies;
    private readonly ISequenceAdmin _sequences;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IOutbox _outbox;
    private readonly DocumentCopies _copies;
    private readonly CatalogService _catalog;

    /// <summary>Creates the service.</summary>
    public InvoiceService(IInvoiceStore store, ISellerStore sellers, ITaxRateStore rates, ICompanyLookup companies, ISequenceAdmin sequences, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, IOutbox outbox, CatalogService catalog, DocumentCopies copies)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(sellers);
        ArgumentNullException.ThrowIfNull(rates);
        ArgumentNullException.ThrowIfNull(companies);
        ArgumentNullException.ThrowIfNull(sequences);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(catalog);
        _catalog = catalog;
        _store = store;
        _sellers = sellers;
        _rates = rates;
        _companies = companies;
        _sequences = sequences;
        _unit = unit;
        _ids = ids;
        _time = time;
        _outbox = outbox;
        ArgumentNullException.ThrowIfNull(copies);
        _copies = copies;
    }

    private DateOnly Today => DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);

    /// <summary>Creates a draft (PRD I1).</summary>
    public async Task<Invoice> CreateAsync(CreateInvoice request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var invoice = await BuildDraftAsync(request, cancellationToken).ConfigureAwait(false);
        _store.Add(invoice);
        Publish(Created, invoice);
        await _unit.CommitCheckedAsync(cancellationToken).ConfigureAwait(false);
        return invoice;
    }

    // A new draft by the rules of a creation, not yet tracked by the store.
    internal async Task<Invoice> BuildDraftAsync(CreateInvoice request, CancellationToken cancellationToken)
    {
        new CreateInvoiceValidator().Validate(request).ThrowIfInvalid();
        var (seller, _) = await RequireSellerAsync(request.SellerId!.Value, cancellationToken).ConfigureAwait(false);
        await RequireCustomerAsync(request.CustomerCompanyId!.Value, cancellationToken).ConfigureAwait(false);
        var issue = request.IssueDate!.Value;
        // The customer's own term comes before the seller's (PRD CL1).
        var term = request.PaymentTermDays ?? (await _catalog.GetSettingsAsync(request.CustomerCompanyId.Value, cancellationToken).ConfigureAwait(false))?.PaymentTermDays ?? seller.DefaultPaymentTermDays;
        var now = _time.GetUtcNow();
        var invoice = new Invoice
        {
            Id = _ids.NewId(),
            SellerId = seller.Id,
            CustomerCompanyId = request.CustomerCompanyId.Value,
            Currency = request.Currency ?? seller.DefaultCurrency,
            IssueDate = issue,
            TaxPointDate = request.TaxPointDate ?? InvoicingRules.LastDayOfPreviousMonth(issue),
            DueDate = request.DueDate ?? issue.AddDays(term),
            PaymentTermDays = term,
            PrintLanguage = request.PrintLanguage ?? seller.DefaultPrintLanguage,
            IsReverseCharge = request.IsReverseCharge,
            Note = PartyNote(request.Note),
            DiscountPercent = request.DiscountPercent ?? 0m,
            PaymentMethod = request.PaymentMethod ?? seller.DefaultPaymentMethod,
            PaidAtConfirmation = request.PaidAtConfirmation,
            CreatedAt = now,
            UpdatedAt = now,
        };
        RequirePayableAtConfirmation(invoice.PaymentMethod, invoice.PaidAtConfirmation);
        invoice.ConversionRate = Rate(invoice.Currency, seller, request.ConversionRate);
        invoice.AccountingCurrency = seller.AccountingCurrency;
        invoice.BankAccountId = CheckBankAccount(seller, request.BankAccountId);
        return invoice;
    }

    /// <summary>One invoice with its lines and VAT rows; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<Invoice> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await _store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>
    /// Changes a draft with a JSON Merge Patch (PRD I1, I5). The seller cannot change: delete the draft and create another. A confirmed invoice answers with a conflict.
    /// </summary>
    public async Task UpdateAsync(Invoice invoice, Patch patch, CancellationToken cancellationToken)
    {
        await ChangeHeaderAsync(invoice, patch, false, cancellationToken).ConfigureAwait(false);
        await TouchAsync(invoice, cancellationToken).ConfigureAwait(false);
    }

    // The header part of a change of a draft, saved by the caller. With replacingLines the lines are about to be replaced as a whole (PRD I16), so the stored ones are not priced or checked under the new header.
    private async Task ChangeHeaderAsync(Invoice invoice, Patch patch, bool replacingLines, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        ArgumentNullException.ThrowIfNull(patch);
        RequireDraft(invoice);
        patch.ThrowIfInvalid();
        var seller = await _sellers.GetAsync(invoice.SellerId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        var customer = patch.Has("customerCompanyId") ? patch.Id("customerCompanyId") ?? throw new EolentValidationException([ValidationItem.Required("/customerCompanyId")]) : invoice.CustomerCompanyId;
        if (customer != invoice.CustomerCompanyId)
        {
            await RequireCustomerAsync(customer, cancellationToken).ConfigureAwait(false);
        }

        var currency = patch.Apply("currency", invoice.Currency)!;
        if (!InvoicingRules.IsCurrency(currency))
        {
            throw new EolentValidationException([ValidationItem.Invalid("/currency")]);
        }

        var issue = patch.Has("issueDate") ? patch.Date("issueDate") ?? throw new EolentValidationException([ValidationItem.Required("/issueDate")]) : invoice.IssueDate;
        var taxPoint = patch.Has("taxPointDate") ? patch.Date("taxPointDate") ?? throw new EolentValidationException([ValidationItem.Required("/taxPointDate")]) : invoice.TaxPointDate;
        var due = patch.Has("dueDate") ? patch.Date("dueDate") ?? throw new EolentValidationException([ValidationItem.Required("/dueDate")]) : invoice.DueDate;
        if (invoice.Instalments.Count > 0)
        {
            if (due != invoice.DueDate)
            {
                throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.DueDateFromInstalments", "/dueDate")]);
            }

            if (invoice.Instalments.Min(static i => i.DueDate) < issue)
            {
                throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.InstalmentBeforeIssueDate", "/issueDate")]);
            }
        }

        var term = patch.Has("paymentTermDays") ? patch.WholeNumber("paymentTermDays") : invoice.PaymentTermDays;
        if (term is null or < 0 or > 3650)
        {
            throw new EolentValidationException([ValidationItem.Invalid("/paymentTermDays")]);
        }

        var language = patch.Apply("printLanguage", invoice.PrintLanguage);
        if (language?.Length > 10)
        {
            throw new EolentValidationException([ValidationItem.Invalid("/printLanguage")]);
        }

        var note = patch.Apply("note", invoice.Note);
        if (note?.Length > 2000)
        {
            throw new EolentValidationException([ValidationItem.Invalid("/note")]);
        }

        var method = patch.Apply("paymentMethod", invoice.PaymentMethod);
        if (!PaymentMethods.IsValid(method))
        {
            throw new EolentValidationException([ValidationItem.Invalid("/paymentMethod")]);
        }

        var paidAtConfirmation = patch.Has("paidAtConfirmation") ? patch.Get("paidAtConfirmation") == "true" : invoice.PaidAtConfirmation;
        RequirePayableAtConfirmation(method!, paidAtConfirmation);
        var bank = patch.Has("bankAccountId") ? CheckBankAccount(seller, patch.Id("bankAccountId")) : invoice.BankAccountId;
        var discount = patch.Has("discountPercent") ? patch.Number("discountPercent") ?? 0m : invoice.DiscountPercent;
        if (!InvoicingRules.IsDiscount(discount))
        {
            throw new EolentValidationException([ValidationItem.Invalid("/discountPercent")]);
        }

        var rateIsSet = patch.Has("conversionRate") || currency != invoice.Currency;
        var rate = rateIsSet ? Rate(currency, seller, patch.Has("conversionRate") ? patch.Number("conversionRate") : null) : invoice.ConversionRate;
        if (!replacingLines && (patch.Has("taxPointDate") || patch.Has("issueDate")))
        {
            await CheckRatesValidOnAsync(invoice, taxPoint, cancellationToken).ConfigureAwait(false);
        }

        // The prices are resolved under the new header before anything is changed, because this can refuse the whole change (PRD P4).
        var prices = !replacingLines && (customer != invoice.CustomerCompanyId || currency != invoice.Currency || taxPoint != invoice.TaxPointDate)
            ? await RepriceAsync(invoice, customer, taxPoint, currency, cancellationToken).ConfigureAwait(false)
            : [];

        invoice.CustomerCompanyId = customer;
        invoice.Currency = currency;
        invoice.IssueDate = issue;
        invoice.TaxPointDate = taxPoint;
        invoice.DueDate = due;
        invoice.PaymentTermDays = term.Value;
        invoice.PrintLanguage = string.IsNullOrWhiteSpace(language) ? null : language;
        invoice.IsReverseCharge = patch.Has("isReverseCharge") ? patch.Get("isReverseCharge") == "true" : invoice.IsReverseCharge;
        invoice.BankAccountId = bank;
        invoice.PaymentMethod = method!;
        invoice.PaidAtConfirmation = paidAtConfirmation;
        invoice.Note = PartyNote(note);
        invoice.DiscountPercent = discount;
        invoice.ConversionRate = rate;
        invoice.AccountingCurrency = rateIsSet ? seller.AccountingCurrency : invoice.AccountingCurrency;
        foreach (var (line, unitPrice) in prices)
        {
            Price(line, unitPrice);
        }
    }

    /// <summary>The fewest and the most instalments of an invoice (PRD IP1).</summary>
    public const int MinInstalments = 2;

    /// <summary>The most instalments of an invoice.</summary>
    public const int MaxInstalments = 60;

    /// <summary>
    /// Sets the instalments of a draft as a whole (PRD IP1); an empty list removes them. While it has them its due date is the last of them. Their sum is checked at confirmation (IP2), not here.
    /// </summary>
    public async Task SetInstalmentsAsync(Invoice invoice, IReadOnlyList<InstalmentRequest> instalments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        ArgumentNullException.ThrowIfNull(instalments);
        RequireDraft(invoice);
        CheckInstalments(invoice.IssueDate, instalments);

        // A row of a day that stays is kept and takes the new amount.
        var byDay = invoice.Instalments.ToDictionary(static i => i.DueDate);
        foreach (var gone in invoice.Instalments.Where(i => instalments.All(r => r.DueDate != i.DueDate)).ToList())
        {
            invoice.Instalments.Remove(gone);
            _store.RemoveInstalment(gone);
        }

        foreach (var request in instalments)
        {
            if (byDay.TryGetValue(request.DueDate!.Value, out var kept))
            {
                kept.Amount = request.Amount!.Value;
                continue;
            }

            var added = new InvoiceInstalment { Id = _ids.NewId(), InvoiceId = invoice.Id, DueDate = request.DueDate.Value, Amount = request.Amount!.Value };
            invoice.Instalments.Add(added);
            _store.AddInstalment(added);
        }

        invoice.DueDate = instalments.Count > 0 ? instalments[^1].DueDate!.Value : invoice.IssueDate.AddDays(invoice.PaymentTermDays);
        await TouchAsync(invoice, cancellationToken).ConfigureAwait(false);
    }

    private static void CheckInstalments(DateOnly issue, IReadOnlyList<InstalmentRequest> instalments)
    {
        if (instalments.Count == 0)
        {
            return;
        }

        if (instalments.Count is < MinInstalments or > MaxInstalments)
        {
            throw new EolentValidationException([ValidationItem.Invalid("/instalments")]);
        }

        DateOnly? previous = null;
        for (var index = 0; index < instalments.Count; index++)
        {
            var rowPointer = FormattableString.Invariant($"/instalments/{index}");
            if (instalments[index] is not { DueDate: { } day, Amount: { } amount })
            {
                throw new EolentValidationException([ValidationItem.Required(rowPointer + (instalments[index]?.DueDate is null ? "/dueDate" : "/amount"))]);
            }

            if (amount <= 0m || amount > AmountLimits.Amount || decimal.Round(amount, 2) != amount)
            {
                throw new EolentValidationException([ValidationItem.Invalid(rowPointer + "/amount")]);
            }

            // The days rise, and none is before the issue date.
            if (day < issue || day <= previous)
            {
                throw new EolentValidationException([ValidationItem.Invalid(rowPointer + "/dueDate")]);
            }

            previous = day;
        }
    }

    /// <summary>Deletes a draft with its lines. A confirmed invoice is never deleted (PRD I5).</summary>
    public async Task DeleteDraftAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        RequireDraft(invoice);
        _store.Remove(invoice);
        Publish(Deleted, invoice);
        await _unit.CommitCheckedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds a line to a draft (PRD I2).</summary>
    public async Task<InvoiceLine> AddLineAsync(Invoice invoice, CreateLine request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        ArgumentNullException.ThrowIfNull(request);
        RequireDraft(invoice);
        var line = await BuildLineAsync(invoice, request, false, cancellationToken).ConfigureAwait(false);
        invoice.Lines.Add(line);
        _store.AddLine(line);
        await TouchAsync(invoice, cancellationToken).ConfigureAwait(false);
        return line;
    }

    // A new line of a draft by the rules of an added line. With agreed, the unit price is the caller's and no price list is asked for it.
    internal async Task<InvoiceLine> BuildLineAsync(Invoice invoice, CreateLine request, bool agreed, CancellationToken cancellationToken)
    {
        new CreateLineValidator().Validate(request).ThrowIfInvalid();
        var rate = await RequireRateAsync(request.TaxRateId!.Value, invoice.TaxPointDate, cancellationToken).ConfigureAwait(false);
        var price = await PriceAsync(invoice, request.ProductId, true, cancellationToken).ConfigureAwait(false);
        if (agreed)
        {
            price = null;
        }

        if (price is null && request.UnitPrice is null && (agreed || request.LineTotal is null))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Line.PriceRequired", "/unitPrice")]);
        }

        var line = new InvoiceLine
        {
            Id = _ids.NewId(),
            InvoiceId = invoice.Id,
            Position = invoice.Lines.Count == 0 ? 1 : invoice.Lines.Max(static l => l.Position) + 1,
            ProductId = request.ProductId,
            Narration = request.Narration!.Trim(),
            Quantity = request.Quantity ?? 1m,
            UnitPrice = price?.UnitPrice ?? request.UnitPrice,
            TaxRateId = rate.Id,
            TaxRatePercent = rate.RatePercent,
            AgreedPrice = agreed,
            DiscountPercent = request.DiscountPercent ?? 0m,
            CreatedAt = _time.GetUtcNow(),
        };
        RequireDiscountable(line.UnitPrice, line.DiscountPercent);
        line.LineTotal = line.UnitPrice is { } unitPrice ? LineAmount(line.Quantity, unitPrice, line.DiscountPercent) : request.LineTotal!.Value;
        return line;
    }

    /// <summary>Changes a line of a draft with a JSON Merge Patch: the narration, the quantity, the unit price, a typed total, the tax rate (PRD I2).</summary>
    public async Task UpdateLineAsync(Invoice invoice, Guid lineId, Patch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        ArgumentNullException.ThrowIfNull(patch);
        RequireDraft(invoice);
        var line = invoice.Lines.SingleOrDefault(l => l.Id == lineId) ?? throw EolentException.NotFound();
        await ChangeLineAsync(invoice, line, patch, cancellationToken).ConfigureAwait(false);
        await TouchAsync(invoice, cancellationToken).ConfigureAwait(false);
    }

    // The change of one line by the rules of PRD I2, DC1, P4 and O4, saved by the caller. Nothing of the line is changed when it is refused.
    private async Task ChangeLineAsync(Invoice invoice, InvoiceLine line, Patch patch, CancellationToken cancellationToken)
    {
        patch.ThrowIfInvalid();
        var narration = patch.Apply("narration", line.Narration);
        var quantity = patch.Has("quantity") ? patch.Number("quantity") : line.Quantity;
        var unitPrice = patch.Has("unitPrice") ? patch.Number("unitPrice") : line.UnitPrice;
        var typedTotal = patch.Has("lineTotal") ? patch.Number("lineTotal") : null;
        var rateId = patch.Has("taxRateId") ? patch.Id("taxRateId") ?? throw new EolentValidationException([ValidationItem.Required("/taxRateId")]) : line.TaxRateId;
        var product = patch.Has("productId") ? patch.Id("productId") : line.ProductId;
        if (string.IsNullOrWhiteSpace(narration) || narration.Length > 1000)
        {
            throw new EolentValidationException([ValidationItem.Invalid("/narration")]);
        }

        if (quantity is null || quantity == 0m || Math.Abs(quantity.Value) > AmountLimits.Quantity || decimal.Round(quantity.Value, 4) != quantity)
        {
            throw new EolentValidationException([ValidationItem.Invalid("/quantity")]);
        }

        if (unitPrice is { } p && (!AmountLimits.Holds(p) || decimal.Round(p, 2) != p))
        {
            throw new EolentValidationException([ValidationItem.Invalid("/unitPrice")]);
        }

        if (typedTotal is { } t && (!AmountLimits.Holds(t) || decimal.Round(t, 2) != t))
        {
            throw new EolentValidationException([ValidationItem.Invalid("/lineTotal")]);
        }

        var lineDiscount = patch.Has("discountPercent") ? patch.Number("discountPercent") ?? 0m : line.DiscountPercent;
        if (!InvoicingRules.IsDiscount(lineDiscount))
        {
            throw new EolentValidationException([ValidationItem.Invalid("/discountPercent")]);
        }

        // A line whose total is typed has no discount: a typed total takes an earlier one away, and a discount asked for with it is refused (PRD DC1).
        var totalOnly = typedTotal is not null ? !patch.Has("unitPrice") || unitPrice is null : unitPrice is null;
        if (totalOnly)
        {
            if (patch.Has("discountPercent"))
            {
                RequireDiscountable(null, lineDiscount);
            }

            lineDiscount = 0m;
        }

        // Clearing the price needs a total to take its place (checked before anything is changed, so a refusal leaves the line as it was).
        if (patch.Has("unitPrice") && unitPrice is null && typedTotal is null && line.UnitPrice is not null)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Line.TotalRequired", "/lineTotal")]);
        }

        var rate = rateId == line.TaxRateId && !patch.Has("taxRateId") ? null : await RequireRateAsync(rateId, invoice.TaxPointDate, cancellationToken).ConfigureAwait(false);
        var previousProduct = line.ProductId;
        // A user who changes the price of a line with an agreed price gives up the agreement (PRD O4); another quantity keeps it.
        var replacedByTotal = typedTotal is not null && (!patch.Has("unitPrice") || unitPrice is null);
        var agreed = line.AgreedPrice && !replacedByTotal && unitPrice == line.UnitPrice && product == previousProduct;
        // Before anything is changed: the product of the quantity and the price may be too large though neither is.
        if (!replacedByTotal && unitPrice is { } typed)
        {
            _ = LineAmount(quantity.Value, typed, lineDiscount);
        }

        // A price of a price list wins over what the client sent (PRD P4): the client cannot override it.
        var listed = agreed ? null : await PriceAsync(invoice, product, patch.Has("productId") && product != previousProduct, cancellationToken).ConfigureAwait(false);
        if (listed is not null)
        {
            _ = LineAmount(quantity.Value, listed.UnitPrice, lineDiscount);
        }

        line.AgreedPrice = agreed;
        line.DiscountPercent = lineDiscount;
        line.Narration = narration.Trim();
        line.Quantity = quantity.Value;
        line.ProductId = product;
        if (rate is not null)
        {
            line.TaxRateId = rate.Id;
            line.TaxRatePercent = rate.RatePercent;
        }

        // A typed total replaces the price when the patch gives no price or clears it: the line has no unit price any more.
        if (replacedByTotal)
        {
            line.UnitPrice = null;
            line.LineTotal = typedTotal!.Value;
        }
        else
        {
            line.UnitPrice = unitPrice;
            if (unitPrice is { } price)
            {
                line.LineTotal = LineAmount(line.Quantity, price, line.DiscountPercent);
            }
        }

        if (listed is not null)
        {
            Price(line, listed.UnitPrice);
        }
    }

    /// <summary>Removes a line of a draft.</summary>
    public async Task RemoveLineAsync(Invoice invoice, Guid lineId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        RequireDraft(invoice);
        var line = invoice.Lines.SingleOrDefault(l => l.Id == lineId) ?? throw EolentException.NotFound();
        invoice.Lines.Remove(line);
        _store.RemoveLine(line);
        await TouchAsync(invoice, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The totals of the invoice as its lines are now, without saving anything or taking a number (PRD I7).</summary>
    public static InvoiceTotals Preview(Invoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        return invoice.Calculate();
    }

    /// <summary>
    /// Confirms a draft (PRD I3, I4): computes the totals and the VAT rows, takes the snapshot of the parties, takes the document number inside the transaction of the save, and freezes the invoice.
    /// The caller has already checked the precondition of the version.
    /// </summary>
    public async Task ConfirmAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        RequireDraft(invoice);
        if (invoice.Lines.Count == 0)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.NoLines", "/lines")]);
        }

        RequirePayableAtConfirmation(invoice.PaymentMethod, invoice.PaidAtConfirmation);
        var (seller, sellerParty) = await RequireSellerAsync(invoice.SellerId, cancellationToken).ConfigureAwait(false);
        var series = seller.ActiveInvoiceSeries!;
        var customer = await RequireCustomerAsync(invoice.CustomerCompanyId, cancellationToken).ConfigureAwait(false);
        await CheckLinesForConfirmationAsync(invoice, cancellationToken).ConfigureAwait(false);

        // A rate set for another accounting currency than the seller's of today says nothing, unless the invoice is in today's (PRD I1).
        if (invoice.AccountingCurrency != seller.AccountingCurrency)
        {
            if (invoice.Currency != seller.AccountingCurrency)
            {
                throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.ConversionRateRequired", "/conversionRate")]);
            }

            invoice.ConversionRate = 1m;
            invoice.AccountingCurrency = seller.AccountingCurrency;
        }

        var bank = invoice.BankAccountId is { } bankId ? seller.BankAccounts.SingleOrDefault(a => a.Id == bankId) : null;
        var totals = invoice.Calculate();

        // No invoice charges less than nothing (PRD I3b): no rate may sum below zero, so the grand total cannot either. Something already invoiced is given back with a credit note.
        // The sum of the lines of a rate counts as well as its base: a discount of 100 percent would hide a negative one (DC3).
        if (totals.Rows.Any(static r => r.Base < 0m || r.Base + r.Discount < 0m))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.NegativeRate", "/lines")]);
        }

        // Each total is stored on its own and can be too large though no line is.
        if (!AmountLimits.Holds(totals))
        {
            throw new EolentValidationException([ValidationItem.Invalid("/lines")]);
        }

        // An invoice in instalments asks for all of its total, on the days of the schedule and not on delivery (PRD IP2).
        if (invoice.Instalments.Count > 0)
        {
            if (invoice.PaidAtConfirmation || invoice.PaymentMethod == PaymentMethods.CashOnDelivery)
            {
                throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.InstalmentsNotAllowed", "/instalments")]);
            }

            if (invoice.Instalments.Sum(static i => i.Amount) != totals.GrandTotal)
            {
                throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.InstalmentsDoNotAddUp", "/instalments")]);
            }
        }

        foreach (var old in invoice.VatRows.ToList())
        {
            invoice.VatRows.Remove(old);
            _store.RemoveVatRow(old);
        }

        foreach (var row in totals.Rows)
        {
            var vat = new InvoiceVatRow
            {
                Id = _ids.NewId(),
                InvoiceId = invoice.Id,
                RatePercent = row.RatePercent,
                Discount = row.Discount,
                Base = row.Base,
                Vat = row.Vat,
                Total = row.Total,
                BaseAccounting = row.BaseAccounting,
                VatAccounting = row.VatAccounting,
                TotalAccounting = row.TotalAccounting,
            };
            invoice.VatRows.Add(vat);
            _store.AddVatRow(vat);
        }

        invoice.TotalLines = totals.TotalLines;
        invoice.GrandTotal = totals.GrandTotal;
        invoice.TotalLinesAccounting = totals.TotalLinesAccounting;
        invoice.GrandTotalAccounting = totals.GrandTotalAccounting;
        invoice.Snapshot = DocumentCopies.Write(await _copies.CompleteAsync(
            invoice,
            new InvoiceSnapshot(Party(sellerParty), Party(customer), bank is null ? null : new BankSnapshot(bank.Name, bank.Iban, bank.Swift, bank.AccountNumber)),
            null,
            seller.AccountingCurrency,
            cancellationToken).ConfigureAwait(false));
        invoice.SnapshotSource = SnapshotSources.Confirmation;

        // The sequence of the series (one per year when the format has {yyyy}) is created when it is first needed, in this unit of work; the data layer takes the number inside the save.
        var year = invoice.IssueDate.Year;
        var key = NumberFormat.SequenceKey(seller.Id, series.Id, series.Format, year);
        await _sequences.EnsureAsync(key, series.FirstCounter, cancellationToken).ConfigureAwait(false);
        invoice.RequestNumber(key, series.Format, year);
        invoice.Status = InvoiceStatuses.Confirmed;
        invoice.ConfirmedAt = _time.GetUtcNow();
        invoice.UpdatedAt = invoice.ConfirmedAt.Value;

        // The event carries the document number (PRD K2), which exists only once the data layer has taken it inside the save: the event is built then and saved in the same transaction as the invoice, so
        // there is no moment in which the invoice is confirmed and the event lost.
        _outbox.PublishAfterNumbering(Confirmed, () => new InvoiceConfirmedData(invoice.Id, invoice.SellerId, invoice.CustomerCompanyId, invoice.DocumentNumber!, invoice.GrandTotal.Value, invoice.Currency, invoice.ConfirmedAt.Value.ToUniversalTime(), invoice.AccountingCurrency, invoice.ConversionRate, invoice.GrandTotalAccounting.Value, invoice.PaymentMethod, invoice.PaidAtConfirmation), invoice.Id.ToString());
        await _unit.CommitCheckedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Copies an invoice, confirmed or not, into a new draft (PRD I6): the header with today's dates and the lines, no number.</summary>
    public async Task<Invoice> DuplicateAsync(Invoice source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var (seller, _) = await RequireSellerAsync(source.SellerId, cancellationToken).ConfigureAwait(false);
        await RequireCustomerAsync(source.CustomerCompanyId, cancellationToken).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        var today = Today;
        var copy = new Invoice
        {
            Id = _ids.NewId(),
            SellerId = source.SellerId,
            CustomerCompanyId = source.CustomerCompanyId,
            Currency = source.Currency,
            IssueDate = today,
            TaxPointDate = InvoicingRules.LastDayOfPreviousMonth(today),
            DueDate = today.AddDays(source.PaymentTermDays),
            PaymentTermDays = source.PaymentTermDays,
            PrintLanguage = source.PrintLanguage,
            IsReverseCharge = source.IsReverseCharge,
            BankAccountId = source.BankAccountId is { } bank && seller.BankAccounts.Any(a => a.Id == bank) ? bank : null,
            Note = source.Note,
            DiscountPercent = source.DiscountPercent,
            PaymentMethod = source.PaymentMethod,
            PaidAtConfirmation = source.PaidAtConfirmation,
            ConversionRate = source.ConversionRate,
            CreatedAt = now,
            UpdatedAt = now,
        };
        // The rate of the original holds only for its own day (PRD I6): otherwise the accounting currency stays empty and confirming asks for the rate.
        if (copy.Currency == seller.AccountingCurrency)
        {
            copy.ConversionRate = 1m;
            copy.AccountingCurrency = seller.AccountingCurrency;
        }
        else if (copy.TaxPointDate == source.TaxPointDate)
        {
            // A confirmed invoice without one is older than the property and shows the seller's, which has not changed since: a change stamps it.
            copy.AccountingCurrency = source.AccountingCurrency ?? (source.IsDraft ? null : seller.AccountingCurrency);
        }

        _store.Add(copy);
        foreach (var line in source.Lines.OrderBy(static l => l.Position))
        {
            var added = new InvoiceLine
            {
                Id = _ids.NewId(),
                InvoiceId = copy.Id,
                Position = line.Position,
                ProductId = line.ProductId,
                Narration = line.Narration,
                Quantity = line.Quantity,
                UnitPrice = line.UnitPrice,
                DiscountPercent = line.DiscountPercent,
                TaxRateId = line.TaxRateId,
                TaxRatePercent = line.TaxRatePercent,
                LineTotal = line.LineTotal,
                CreatedAt = now,
            };
            if (await ActivePriceAsync(copy.CustomerCompanyId, added.ProductId, copy.TaxPointDate, copy.Currency, cancellationToken).ConfigureAwait(false) is { } price)
            {
                Price(added, price.UnitPrice);
            }

            copy.Lines.Add(added);
            _store.AddLine(added);
        }

        // The amounts as they are, the days moved as far as the issue date moved (PRD IP2).
        var moved = copy.IssueDate.DayNumber - source.IssueDate.DayNumber;
        foreach (var instalment in source.Instalments.OrderBy(static i => i.DueDate))
        {
            var added = new InvoiceInstalment { Id = _ids.NewId(), InvoiceId = copy.Id, DueDate = instalment.DueDate.AddDays(moved), Amount = instalment.Amount };
            copy.Instalments.Add(added);
            _store.AddInstalment(added);
            copy.DueDate = added.DueDate;
        }

        Publish(Created, copy);
        await _unit.CommitCheckedAsync(cancellationToken).ConfigureAwait(false);
        return copy;
    }

    /// <summary>
    /// A customer's credit position (PRD CL3): a warning, never a refusal (CL2). <paramref name="draftId"/> names a draft of the customer whose total is added when it is in the currency of the limit. An unknown
    /// company, and an invoice that is not the customer's, are not found.
    /// </summary>
    public async Task<CreditPosition> GetCreditPositionAsync(Guid customerCompanyId, Guid? draftId, CancellationToken cancellationToken)
    {
        if (await _companies.GetAsync(customerCompanyId, cancellationToken).ConfigureAwait(false) is null)
        {
            throw EolentException.NotFound();
        }

        Invoice? draft = null;
        if (draftId is { } id)
        {
            draft = await _store.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (draft?.CustomerCompanyId != customerCompanyId)
            {
                throw EolentException.NotFound();
            }
        }

        var settings = await _catalog.GetSettingsAsync(customerCompanyId, cancellationToken).ConfigureAwait(false);
        if (settings is not { CreditLimit: { } limit, CreditCurrency: { } currency })
        {
            return new CreditPosition(customerCompanyId, null, null, null, null, false, false);
        }

        var figures = await _store.GetCreditFiguresAsync(customerCompanyId, currency, cancellationToken).ConfigureAwait(false);
        var adds = draft is { IsDraft: true } && draft.Currency == currency ? draft.Calculate().GrandTotal : 0m;
        return new CreditPosition(customerCompanyId, limit, currency, figures.Open, figures.Unknown, figures.OtherCurrencies, figures.Open + adds > limit);
    }

    /// <summary>A page of invoices (PRD I10).</summary>
    public Task<InvoicePage> ListAsync(int limit, InvoicePosition? after, InvoiceFilter filter, CancellationToken cancellationToken) => _store.ListAsync(limit, after, filter, cancellationToken);

    /// <summary>How many invoices match.</summary>
    public Task<int> CountAsync(InvoiceFilter filter, CancellationToken cancellationToken) => _store.CountAsync(filter, cancellationToken);

    /// <inheritdoc />
    public async Task<InvoiceInfo?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var found = await GetManyAsync([id], cancellationToken).ConfigureAwait(false);
        return found.Count == 0 ? null : found[0];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<InvoiceInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ids.Count, IInvoiceLookup.MaxItems);
        return await InfosAsync(await _store.GetConfirmedAsync(ids, DocumentTypes.Invoice, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<InvoiceInfo>> SearchAsync(string documentNumber, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(documentNumber);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, IInvoiceLookup.MaxItems);
        return await InfosAsync(await _store.SearchConfirmedAsync(documentNumber, limit, DocumentTypes.Invoice, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<InvoiceInfo>> ListByTaxPointAsync(DateOnly firstDay, DateOnly lastDay, int limit, Guid? after, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, IInvoiceLookup.MaxItems);
        if (lastDay < firstDay)
        {
            throw new ArgumentOutOfRangeException(nameof(lastDay), "The range ends before it starts.");
        }

        return await InfosAsync(await _store.ListConfirmedByTaxPointAsync(firstDay, lastDay, limit, after, DocumentTypes.Invoice, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<InvoiceInfo>> InfosAsync(IReadOnlyList<Invoice> invoices, CancellationToken cancellationToken)
    {
        var accounting = new Dictionary<Guid, string>();
        foreach (var sellerId in invoices.Select(static i => i.SellerId).Distinct())
        {
            accounting[sellerId] = (await _sellers.GetAsync(sellerId, cancellationToken).ConfigureAwait(false))?.AccountingCurrency ?? string.Empty;
        }

        return
        [
            .. invoices.Select(i => new InvoiceInfo(
                i.Id,
                i.DocumentNumber!,
                i.SellerId,
                i.CustomerCompanyId,
                i.Currency,
                i.AccountingCurrency ?? accounting[i.SellerId],
                i.IssueDate,
                i.TaxPointDate,
                i.DueDate,
                i.IsReverseCharge,
                i.ConversionRate,
                i.TotalLines ?? 0m,
                i.GrandTotal ?? 0m,
                i.TotalLinesAccounting ?? 0m,
                i.GrandTotalAccounting ?? 0m,
                [.. i.VatRows.OrderBy(static r => r.RatePercent).Select(static r => new InvoiceVatInfo(r.RatePercent, r.Base, r.Vat, r.Total, r.BaseAccounting, r.VatAccounting, r.TotalAccounting))],
                i.Snapshot ?? string.Empty, i.PaymentMethod, i.PaidAtConfirmation)
            {
                CreditedTotal = i.CreditedTotal,
                CreditedTotalAccounting = i.CreditedTotalAccounting,
                Instalments = [.. i.Instalments.OrderBy(static r => r.DueDate).Select(static r => new InvoiceInstalmentInfo(r.DueDate, r.Amount))],
                Source = i.SourceModule is null ? null : new InvoiceSource(i.SourceModule, i.SourceType!, i.SourceId!, i.SourceLabel),
            }),
        ];
    }

    // The price list price of an active product for the invoice's customer on its tax point date (PRD P4); null when the line has no product or no price applies.
    // A product that is deactivated or missing cannot be chosen for a line (<paramref name="chosen"/>); a line that already has one keeps working: it is re-priced only while the product is active.
    internal async Task<ResolvedPrice?> PriceAsync(Invoice invoice, Guid? productId, bool chosen, CancellationToken cancellationToken)
    {
        if (productId is not { } id)
        {
            return null;
        }

        var product = await _catalog.FindProductAsync(id, cancellationToken).ConfigureAwait(false);
        if (product is { IsActive: true })
        {
            return await _catalog.ResolveAsync(invoice.CustomerCompanyId, id, invoice.TaxPointDate, invoice.Currency, cancellationToken).ConfigureAwait(false);
        }

        return chosen
            ? throw new EolentValidationException([new ValidationItem(product is null ? "Invoicing.Line.ProductNotFound" : "Invoicing.Line.ProductNotActive", "/productId")])
            : null;
    }

    // The price that applies under a header to a line's product while the product is active; null otherwise.
    private async Task<ResolvedPrice?> ActivePriceAsync(Guid customer, Guid? productId, DateOnly day, string currency, CancellationToken cancellationToken)
        => productId is { } id && await _catalog.FindProductAsync(id, cancellationToken).ConfigureAwait(false) is { IsActive: true }
            ? await _catalog.ResolveAsync(customer, id, day, currency, cancellationToken).ConfigureAwait(false)
            : null;

    // The new unit price of every line a price applies to under the new header (PRD P4). A line without one keeps its price, but a change of the currency is refused when the price came from a price list.
    private async Task<List<(InvoiceLine Line, decimal UnitPrice)>> RepriceAsync(Invoice invoice, Guid customer, DateOnly day, string currency, CancellationToken cancellationToken)
    {
        // An agreed price is in the currency it was agreed in.
        if (currency != invoice.Currency && invoice.Lines.Any(static l => l.AgreedPrice))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Line.PriceRequired", "/currency")]);
        }

        var prices = new List<(InvoiceLine Line, decimal UnitPrice)>();
        foreach (var line in invoice.Lines.Where(static l => !l.AgreedPrice))
        {
            if (await ActivePriceAsync(customer, line.ProductId, day, currency, cancellationToken).ConfigureAwait(false) is { } price)
            {
                // The caller changed the header, not a line.
                _ = LineAmount(line.Quantity, price.UnitPrice, line.DiscountPercent, headerChanged: true);
                prices.Add((line, price.UnitPrice));
            }
            else if (currency != invoice.Currency
                && await ActivePriceAsync(invoice.CustomerCompanyId, line.ProductId, invoice.TaxPointDate, invoice.Currency, cancellationToken).ConfigureAwait(false) is { } old
                && old.UnitPrice == line.UnitPrice)
            {
                throw new EolentValidationException([new ValidationItem("Invoicing.Line.PriceRequired", "/currency")]);
            }
        }

        return prices;
    }

    private static void Price(InvoiceLine line, decimal unitPrice)
    {
        line.UnitPrice = unitPrice;
        line.LineTotal = LineAmount(line.Quantity, unitPrice, line.DiscountPercent);
    }

    private static decimal LineAmount(decimal quantity, decimal unitPrice, decimal discountPercent, bool headerChanged = false)
    {
        var total = InvoiceCalculator.LineTotal(quantity, unitPrice, discountPercent);
        return AmountLimits.Holds(total) ? total : throw new EolentValidationException([headerChanged ? ValidationItem.Invalid("/lines") : ValidationItem.Invalid("/lineTotal")]);
    }

    private static void RequireDiscountable(decimal? unitPrice, decimal discountPercent)
    {
        if (unitPrice is null && discountPercent != 0m)
        {
            throw new EolentValidationException([ValidationItem.Invalid("/discountPercent")]);
        }
    }

    // Every tax rate is valid on the tax point date (PRD I3; a deactivated one was chosen while it was active), and every price is the one that applies now (P4).
    private async Task CheckLinesForConfirmationAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        foreach (var id in invoice.Lines.Select(static l => l.TaxRateId).Distinct())
        {
            if (await _rates.GetAsync(id, cancellationToken).ConfigureAwait(false) is not { } rate || !IsValidOn(rate, invoice.TaxPointDate))
            {
                throw new EolentValidationException([new ValidationItem("Invoicing.Line.TaxRateNotValid", "/lines")]);
            }
        }

        foreach (var line in invoice.Lines.Where(static l => !l.AgreedPrice))
        {
            if (await ActivePriceAsync(invoice.CustomerCompanyId, line.ProductId, invoice.TaxPointDate, invoice.Currency, cancellationToken).ConfigureAwait(false) is { } price && price.UnitPrice != line.UnitPrice)
            {
                throw new EolentValidationException([new ValidationItem("Invoicing.Line.PriceChanged", "/lines")]);
            }
        }
    }

    private static bool IsValidOn(TaxRate rate, DateOnly day) => !(rate.ValidFrom is { } from && day < from) && !(rate.ValidTo is { } to && day > to);

    private static PartySnapshot Party(CompanyInfo company) => new(company.Id, company.Name, company.RegistrationNumber, company.TaxNumber, company.Country, company.Email, company.PrimaryAddress);

    private static string? PartyNote(string? note) => string.IsNullOrWhiteSpace(note) ? null : note.Trim();

    private static void RequirePayableAtConfirmation(string method, bool paidAtConfirmation)
    {
        if (paidAtConfirmation && !PaymentMethods.CanBePaidAtConfirmation(method))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.NotPayableAtConfirmation", "/paidAtConfirmation")]);
        }
    }

    private static void RequireDraft(Invoice invoice)
    {
        if (!invoice.IsDraft)
        {
            throw EolentException.Of("Invoicing.Invoice.NotDraft", 409);
        }
    }

    private async Task<(Seller Seller, CompanyInfo Company)> RequireSellerAsync(Guid id, CancellationToken cancellationToken)
    {
        var seller = await _sellers.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (seller is null || !seller.IsActive)
        {
            throw new EolentValidationException([new ValidationItem(seller is null ? "Invoicing.Invoice.SellerNotFound" : "Invoicing.Invoice.SellerNotActive", "/sellerId")]);
        }

        var company = await _companies.GetAsync(seller.CompanyId, cancellationToken).ConfigureAwait(false);
        if (company is null || company.Status != "active" || company.IsErased)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.SellerNotActive", "/sellerId")]);
        }

        if (seller.ActiveInvoiceSeries is null)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.SellerHasNoSeries", "/sellerId")]);
        }

        return (seller, company);
    }

    private async Task<CompanyInfo> RequireCustomerAsync(Guid id, CancellationToken cancellationToken)
    {
        var customer = await _companies.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (customer is null || customer.Status != "active")
        {
            throw new EolentValidationException([new ValidationItem(customer is null ? "Invoicing.Invoice.CustomerNotFound" : "Invoicing.Invoice.CustomerNotActive", "/customerCompanyId")]);
        }

        return customer;
    }

    private async Task<TaxRate> RequireRateAsync(Guid id, DateOnly taxPointDate, CancellationToken cancellationToken)
    {
        var rate = await _rates.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (rate is null || !rate.IsActive)
        {
            throw new EolentValidationException([new ValidationItem(rate is null ? "Invoicing.Line.TaxRateNotFound" : "Invoicing.Line.TaxRateNotActive", "/taxRateId")]);
        }

        if (!IsValidOn(rate, taxPointDate))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Line.TaxRateNotValid", "/taxRateId")]);
        }

        return rate;
    }

    // A change of the tax point date must keep every line's rate valid on the new day.
    private async Task CheckRatesValidOnAsync(Invoice invoice, DateOnly day, CancellationToken cancellationToken)
    {
        foreach (var id in invoice.Lines.Select(static l => l.TaxRateId).Distinct())
        {
            await RequireRateAsync(id, day, cancellationToken).ConfigureAwait(false);
        }
    }

    private static decimal Rate(string currency, Seller seller, decimal? given)
    {
        if (currency == seller.AccountingCurrency)
        {
            return 1m;
        }

        if (given > AmountLimits.ConversionRate)
        {
            throw new EolentValidationException([ValidationItem.Invalid("/conversionRate")]);
        }

        if (given is not > 0m || decimal.Round(given.Value, 6) != given)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.ConversionRateRequired", "/conversionRate")]);
        }

        return given.Value;
    }

    private static Guid? CheckBankAccount(Seller seller, Guid? id)
    {
        if (id is { } account && seller.BankAccounts.All(a => a.Id != account))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Invoice.BankAccountNotOfSeller", "/bankAccountId")]);
        }

        return id;
    }

    private async Task TouchAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        invoice.UpdatedAt = _time.GetUtcNow();
        Publish(Updated, invoice);
        await _unit.CommitCheckedAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Publish(string type, Invoice invoice) => _outbox.Publish(type, new InvoiceEventData(invoice.Id, invoice.SellerId), invoice.Id.ToString());
}
