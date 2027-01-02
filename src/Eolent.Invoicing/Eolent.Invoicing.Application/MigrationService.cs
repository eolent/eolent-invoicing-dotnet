using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;
using Eolent.Parties.Contracts;

namespace Eolent.Invoicing.Application;

/// <summary>Lets only a host principal with <c>Invoicing.Migration.Resolve</c> use the migration side (PRD section 6).</summary>
public interface IInvoicingMigrationGuard
{
    /// <summary>Throws <c>403 Eolent.Forbidden</c> unless the caller may use the migration side.</summary>
    Task RequireAsync(CancellationToken cancellationToken);
}

/// <summary>The migration side of the module (PRD G1 to G5): old confirmed invoices and credit notes are loaded as they are, and the check lists where the stored figures differ from the rules of the module.</summary>
public sealed class MigrationService : IInvoicingMigration
{
    private readonly IInvoiceStore _invoices;
    private readonly ISellerStore _sellers;
    private readonly ITaxRateStore _rates;
    private readonly ICompanyLookup _companies;
    private readonly IInvoicingMigrationGuard _guard;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly DocumentCopies _copies;

    /// <summary>Creates the service.</summary>
    public MigrationService(IInvoiceStore invoices, ISellerStore sellers, ITaxRateStore rates, ICompanyLookup companies, IInvoicingMigrationGuard guard, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, DocumentCopies copies)
    {
        ArgumentNullException.ThrowIfNull(invoices);
        ArgumentNullException.ThrowIfNull(sellers);
        ArgumentNullException.ThrowIfNull(rates);
        ArgumentNullException.ThrowIfNull(companies);
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        _invoices = invoices;
        _sellers = sellers;
        _rates = rates;
        _companies = companies;
        _guard = guard;
        _unit = unit;
        _ids = ids;
        _time = time;
        ArgumentNullException.ThrowIfNull(copies);
        _copies = copies;
    }

    /// <inheritdoc />
    public async Task<Guid?> ResolveInvoiceAsync(string legacyId, CancellationToken cancellationToken)
    {
        await _guard.RequireAsync(cancellationToken).ConfigureAwait(false);
        return await _invoices.FindByLegacyIdAsync(Check(legacyId), DocumentTypes.Invoice, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Guid?> ResolveCreditNoteAsync(string legacyId, CancellationToken cancellationToken)
    {
        await _guard.RequireAsync(cancellationToken).ConfigureAwait(false);
        return await _invoices.FindByLegacyIdAsync(Check(legacyId), DocumentTypes.CreditNote, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> ListAwaitingPaymentStateAsync(int limit, Guid? after, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await _guard.RequireAsync(cancellationToken).ConfigureAwait(false);
        return await _invoices.ListAwaitingPaymentStateAsync(limit, after, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Guid> ImportCreditNoteAsync(LegacyCreditNote creditNote, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(creditNote);
        await _guard.RequireAsync(cancellationToken).ConfigureAwait(false);
        var legacyId = Check(creditNote.LegacyId);
        if (await _invoices.FindByLegacyIdAsync(legacyId, DocumentTypes.CreditNote, cancellationToken).ConfigureAwait(false) is { } loaded)
        {
            return loaded;
        }

        await RequireFreeLegacyIdAsync(legacyId, DocumentTypes.Invoice, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(creditNote.DocumentNumber) || creditNote.DocumentNumber.Length > 255 || string.IsNullOrWhiteSpace(creditNote.Reason) || creditNote.Reason.Length > CreateCreditNoteValidator.MaxReason || creditNote.GrandTotal >= 0m || creditNote.GrandTotalAccounting > 0m
            || !Fits([creditNote.TotalLines, creditNote.GrandTotal, creditNote.TotalLinesAccounting, creditNote.GrandTotalAccounting], creditNote.Lines, creditNote.VatRows)
            || !Discounts(creditNote.DiscountPercent, creditNote.Lines))
        {
            throw new EolentValidationException([ValidationItem.Invalid("/creditNote")]);
        }

        var invoice = await _invoices.FindByLegacyIdAsync(Check(creditNote.InvoiceLegacyId), DocumentTypes.Invoice, cancellationToken).ConfigureAwait(false) is { } invoiceId
            ? await _invoices.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false)
            : null;
        if (invoice is null)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Legacy.InvoiceNotLoaded", "/invoiceLegacyId")]);
        }

        if (await _invoices.DocumentNumberExistsAsync(invoice.SellerId, creditNote.DocumentNumber, cancellationToken).ConfigureAwait(false))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Legacy.NumberExists", "/documentNumber")]);
        }

        // The invoice keeps what all its credit notes took off, so that sum has to fit too.
        if (!AmountLimits.Holds(invoice.CreditedTotal + creditNote.GrandTotal) || !AmountLimits.Holds(invoice.CreditedTotalAccounting + creditNote.GrandTotalAccounting))
        {
            throw new EolentValidationException([ValidationItem.Invalid("/creditNote")]);
        }

        await RequireRatesAsync(creditNote.Lines, cancellationToken).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        var copy = DocumentCopies.Read(invoice.Snapshot!);
        var snapshot = new InvoiceSnapshot(copy.Seller, copy.Customer, null);
        snapshot = snapshot with
        {
            Seller = creditNote.PrintedSeller is { } printedSeller ? Printed(snapshot.Seller.CompanyId, printedSeller) : Numbered(snapshot.Seller, creditNote.SellerTaxNumber),
            Customer = creditNote.PrintedCustomer is { } printedCustomer ? Printed(snapshot.Customer.CompanyId, printedCustomer) : Numbered(snapshot.Customer, creditNote.CustomerTaxNumber),
        };
        var note = new Invoice
        {
            Id = _ids.NewId(),
            DocumentType = DocumentTypes.CreditNote,
            CorrectsInvoiceId = invoice.Id,
            SellerId = invoice.SellerId,
            CustomerCompanyId = invoice.CustomerCompanyId,
            Currency = invoice.Currency,
            IssueDate = creditNote.IssueDate,
            TaxPointDate = creditNote.TaxPointDate,
            DueDate = creditNote.IssueDate,
            PrintLanguage = invoice.PrintLanguage,
            IsReverseCharge = invoice.IsReverseCharge,
            PaymentMethod = invoice.PaymentMethod,
            ConversionRate = invoice.ConversionRate,
            AccountingCurrency = invoice.AccountingCurrency ?? (await _sellers.GetAsync(invoice.SellerId, cancellationToken).ConfigureAwait(false))!.AccountingCurrency,
            Reason = creditNote.Reason.Trim(),
            DiscountPercent = creditNote.DiscountPercent,
            Note = creditNote.Note,
            Status = InvoiceStatuses.Confirmed,
            DocumentNumber = creditNote.DocumentNumber,
            ConfirmedAt = now,
            TotalLines = creditNote.TotalLines,
            GrandTotal = creditNote.GrandTotal,
            TotalLinesAccounting = creditNote.TotalLinesAccounting,
            GrandTotalAccounting = creditNote.GrandTotalAccounting,
            LegacyNumber = true,
            LegacyId = legacyId,
            SnapshotSource = invoice.SnapshotSource,
            Snapshot = DocumentCopies.Write(snapshot),
            CreatedAt = now,
            UpdatedAt = now,
        };
        _invoices.Add(note);
        AddStored(note, creditNote.Lines, creditNote.VatRows, now);
        note.Snapshot = DocumentCopies.Write(await _copies.CompleteAsync(note, snapshot, invoice, note.AccountingCurrency, cancellationToken).ConfigureAwait(false));

        invoice.CreditedTotal += creditNote.GrandTotal;
        invoice.CreditedTotalAccounting += creditNote.GrandTotalAccounting;
        invoice.UpdatedAt = now;

        // The credit note and the invoice's credited total are saved together or not at all.
        return await CommitLoadAsync(note, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Guid> ImportInvoiceAsync(LegacyInvoice invoice, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        await _guard.RequireAsync(cancellationToken).ConfigureAwait(false);
        var legacyId = Check(invoice.LegacyId);
        if (await _invoices.FindByLegacyIdAsync(legacyId, DocumentTypes.Invoice, cancellationToken).ConfigureAwait(false) is { } loaded)
        {
            return loaded;
        }

        await RequireFreeLegacyIdAsync(legacyId, DocumentTypes.CreditNote, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(invoice.DocumentNumber) || invoice.DocumentNumber.Length > 255 || !InvoicingRules.IsCurrency(invoice.Currency) || invoice.ConversionRate <= 0m || invoice.ConversionRate > AmountLimits.ConversionRate
            || !Fits([invoice.TotalLines, invoice.GrandTotal, invoice.TotalLinesAccounting, invoice.GrandTotalAccounting], invoice.Lines, invoice.VatRows)
            || !Discounts(invoice.DiscountPercent, invoice.Lines)
            || !invoice.Instalments.All(static i => AmountLimits.Holds(i.Amount)))
        {
            throw new EolentValidationException([ValidationItem.Invalid("/invoice")]);
        }

        var seller = await _sellers.GetAsync(invoice.SellerId, cancellationToken).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem("Invoicing.Legacy.SellerNotLoaded", "/sellerId")]);
        var customer = await _companies.GetAsync(invoice.CustomerCompanyId, cancellationToken).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem("Invoicing.Legacy.CustomerNotLoaded", "/customerCompanyId")]);
        var sellerParty = await _companies.GetAsync(seller.CompanyId, cancellationToken).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem("Invoicing.Legacy.SellerNotLoaded", "/sellerId")]);
        if (await _invoices.DocumentNumberExistsAsync(seller.Id, invoice.DocumentNumber, cancellationToken).ConfigureAwait(false))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Legacy.NumberExists", "/documentNumber")]);
        }

        await RequireRatesAsync(invoice.Lines, cancellationToken).ConfigureAwait(false);
        var instalments = invoice.Instalments.Select(static i => new LegacyInstalment(i.DueDate, Money(i.Amount))).ToList();
        if (instalments.Any(static i => i.Amount <= 0m) || instalments.DistinctBy(static i => i.DueDate).Count() != instalments.Count)
        {
            throw new EolentValidationException([ValidationItem.Invalid("/instalments")]);
        }

        var now = _time.GetUtcNow();
        var loadedInvoice = new Invoice
        {
            Id = _ids.NewId(),
            SellerId = seller.Id,
            CustomerCompanyId = customer.Id,
            Currency = invoice.Currency,
            IssueDate = invoice.IssueDate,
            TaxPointDate = invoice.TaxPointDate,
            DueDate = invoice.DueDate,
            PaymentTermDays = invoice.PaymentTermDays,
            PrintLanguage = invoice.PrintLanguage,
            IsReverseCharge = invoice.IsReverseCharge,
            ConversionRate = invoice.ConversionRate,
            AccountingCurrency = seller.AccountingCurrency,
            Status = InvoiceStatuses.Confirmed,
            DocumentNumber = invoice.DocumentNumber,
            ConfirmedAt = now,
            TotalLines = invoice.TotalLines,
            GrandTotal = invoice.GrandTotal,
            TotalLinesAccounting = invoice.TotalLinesAccounting,
            GrandTotalAccounting = invoice.GrandTotalAccounting,
            LegacyNumber = true,
            LegacyId = legacyId,
            SnapshotSource = SnapshotSources.Migration,
            Snapshot = DocumentCopies.Write(new InvoiceSnapshot(Party(sellerParty, invoice.PrintedSeller, invoice.SellerTaxNumber), Party(customer, invoice.PrintedCustomer, invoice.CustomerTaxNumber), Bank(invoice.PrintedBank))),
            PaymentMethod = invoice.PaymentMethod ?? PaymentMethods.BankTransfer,
            Note = invoice.Note,
            DiscountPercent = invoice.DiscountPercent,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _invoices.Add(loadedInvoice);
        AddStored(loadedInvoice, invoice.Lines, invoice.VatRows, now);
        loadedInvoice.Snapshot = DocumentCopies.Write(await _copies.CompleteAsync(loadedInvoice, DocumentCopies.Read(loadedInvoice.Snapshot!), null, seller.AccountingCurrency, cancellationToken).ConfigureAwait(false));
        foreach (var instalment in instalments)
        {
            var added = new InvoiceInstalment { Id = _ids.NewId(), InvoiceId = loadedInvoice.Id, DueDate = instalment.DueDate, Amount = instalment.Amount };
            loadedInvoice.Instalments.Add(added);
            _invoices.AddInstalment(added);
        }
        return await CommitLoadAsync(loadedInvoice, cancellationToken).ConfigureAwait(false);
    }

    private async Task RequireFreeLegacyIdAsync(string legacyId, string otherType, CancellationToken cancellationToken)
    {
        if (await _invoices.FindByLegacyIdAsync(legacyId, otherType, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Legacy.IdUsed", "/legacyId")]);
        }
    }

    private async Task RequireRatesAsync(IReadOnlyList<LegacyLine> lines, CancellationToken cancellationToken)
    {
        foreach (var rateId in lines.Select(static l => l.TaxRateId).Distinct())
        {
            if (await _rates.GetAsync(rateId, cancellationToken).ConfigureAwait(false) is null)
            {
                throw new EolentValidationException([new ValidationItem("Invoicing.Legacy.TaxRateNotLoaded", "/taxRateId")]);
            }
        }
    }

    // The lines and VAT rows exactly as the old system stored them (PRD G3).
    private void AddStored(Invoice document, IReadOnlyList<LegacyLine> lines, IReadOnlyList<LegacyVatRow> rows, DateTimeOffset now)
    {
        foreach (var line in lines)
        {
            var added = new InvoiceLine
            {
                Id = _ids.NewId(),
                InvoiceId = document.Id,
                Position = line.Position,
                Narration = string.IsNullOrWhiteSpace(line.Narration) ? "-" : line.Narration.Trim(),
                Quantity = line.Quantity,
                UnitPrice = line.UnitPrice is { } price ? Money(price) : null,
                ProductId = line.ProductId,
                DiscountPercent = line.DiscountPercent,
                TaxRateId = line.TaxRateId,
                TaxRatePercent = line.TaxRatePercent,
                LineTotal = line.LineTotal,
                CreatedAt = now,
            };
            document.Lines.Add(added);
            _invoices.AddLine(added);
        }

        // The discount of a rate is what its lines are above its stored base, so that the subtotal less the discount is the base the old system kept.
        var discounted = new HashSet<decimal>();
        foreach (var row in rows)
        {
            var discount = document.DiscountPercent != 0m && discounted.Add(row.RatePercent) ? lines.Where(l => l.TaxRatePercent == row.RatePercent).Sum(static l => l.LineTotal) - row.Base : 0m;
            var added = new InvoiceVatRow
            {
                Id = _ids.NewId(),
                InvoiceId = document.Id,
                RatePercent = row.RatePercent,
                Discount = discount,
                Base = row.Base,
                Vat = row.Vat,
                Total = row.Base + row.Vat,
                BaseAccounting = row.BaseAccounting,
                VatAccounting = row.VatAccounting,
                TotalAccounting = row.BaseAccounting + row.VatAccounting,
            };
            document.VatRows.Add(added);
            _invoices.AddVatRow(added);
        }
    }

    private async Task<Guid> CommitLoadAsync(Invoice document, CancellationToken cancellationToken)
    {
        try
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // Two loads of the same old document at the same time: the unique index on the legacy id let one commit win. The loser forgets its document (the next load in the same unit of work must not insert it
            // again) and answers with the winner's, the loading being idempotent; a violation of another index (the document number) finds no document with this legacy id and goes on as it was.
            _invoices.Discard(document);
            if (await _invoices.FindByLegacyIdAsync(document.LegacyId!, document.DocumentType, cancellationToken).ConfigureAwait(false) is { } winner && winner != document.Id)
            {
                return winner;
            }

            throw;
        }
        catch (Exception)
        {
            _invoices.Discard(document);
            throw;
        }

        return document.Id;
    }

    /// <inheritdoc />
    public async Task<MigrationDifferencePage> FindDifferencesAsync(int limit, Guid? after, CancellationToken cancellationToken)
    {
        await _guard.RequireAsync(cancellationToken).ConfigureAwait(false);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, IInvoiceLookup.MaxItems);
        var differences = new List<MigrationDifference>();
        var scanned = await _invoices.ListLegacyAsync(limit, after, cancellationToken).ConfigureAwait(false);
        foreach (var document in scanned)
        {
            differences.AddRange(Differences(document));
            if (document.IsCreditNote)
            {
                continue;
            }

            differences.AddRange(Negative(document));
            if (document.CreditedTotal != 0m)
            {
                differences.AddRange(OverCredited(document, await _invoices.ListConfirmedCreditNotesAsync(document.Id, cancellationToken).ConfigureAwait(false)));
            }
        }

        return new MigrationDifferencePage(differences, scanned.Count >= limit ? scanned[^1].Id : null);
    }

    /// <summary>The differences between the stored figures of an invoice and the recomputation by the rules of PRD I3, larger than one smallest unit (PRD G3).</summary>
    public static IReadOnlyList<MigrationDifference> Differences(Invoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        var totals = invoice.Calculate();
        var found = new List<MigrationDifference>();
        void Compare(string field, decimal? stored, decimal recomputed)
        {
            if (stored is not { } value || Math.Abs(value - recomputed) > 0.01m)
            {
                found.Add(new MigrationDifference(invoice.Id, invoice.DocumentNumber ?? string.Empty, field, stored ?? 0m, recomputed));
            }
        }

        Compare("totalLines", invoice.TotalLines, totals.TotalLines);
        Compare("grandTotal", invoice.GrandTotal, totals.GrandTotal);
        foreach (var row in totals.Rows)
        {
            var stored = invoice.VatRows.FirstOrDefault(r => r.RatePercent == row.RatePercent);
            Compare("vat:" + Percent(row.RatePercent), stored?.Vat ?? 0m, row.Vat);
        }

        // A stored row of a rate the recomputation does not produce (a stray or wrong row in the old data) is a difference too: the recomputed VAT of that rate is nothing.
        foreach (var stray in invoice.VatRows.Where(r => totals.Rows.All(t => t.RatePercent != r.RatePercent)))
        {
            Compare("vat:" + Percent(stray.RatePercent), stray.Vat, 0m);
        }

        return found;
    }

    // An invoice from before PRD I3b: it charges less than nothing in all or at a rate.
    private static IEnumerable<MigrationDifference> Negative(Invoice invoice)
    {
        var number = invoice.DocumentNumber ?? string.Empty;
        if (invoice.GrandTotal < 0m)
        {
            yield return new MigrationDifference(invoice.Id, number, "negativeTotal", invoice.GrandTotal.Value, 0m);
        }

        foreach (var row in invoice.VatRows.Where(static r => r.Base < 0m || r.Vat < 0m).OrderBy(static r => r.RatePercent))
        {
            yield return new MigrationDifference(invoice.Id, number, "negativeVat:" + Percent(row.RatePercent), row.Vat < 0m ? row.Vat : row.Base, 0m);
        }
    }

    // The limit of PRD CN5: what remains of each VAT row stays between nothing and the row, in base and VAT and in both currencies.
    private static IEnumerable<MigrationDifference> OverCredited(Invoice invoice, IReadOnlyCollection<Invoice> creditNotes)
    {
        foreach (var group in creditNotes.SelectMany(static n => n.VatRows).GroupBy(static r => r.RatePercent).OrderBy(static g => g.Key))
        {
            var row = invoice.VatRows.FirstOrDefault(r => r.RatePercent == group.Key);
            foreach (var (invoiced, credited) in new[]
            {
                (row?.Base ?? 0m, group.Sum(static r => r.Base)),
                (row?.Vat ?? 0m, group.Sum(static r => r.Vat)),
                (row?.BaseAccounting ?? 0m, group.Sum(static r => r.BaseAccounting)),
                (row?.VatAccounting ?? 0m, group.Sum(static r => r.VatAccounting)),
            })
            {
                var left = invoiced + credited;
                if (left < Math.Min(0m, invoiced) || left > Math.Max(0m, invoiced))
                {
                    // One entry per rate: the first figure that is over says where to look.
                    yield return new MigrationDifference(invoice.Id, invoice.DocumentNumber ?? string.Empty, "creditLimit:" + Percent(group.Key), credited, -invoiced);
                    break;
                }
            }
        }
    }

    // Stored amounts have two decimals (PRD G3); rounded here so that what is compared is what is stored.
    private static decimal Money(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);

    // Whether every figure of an old document fits where it is stored.
    private static bool Fits(decimal[] totals, IReadOnlyList<LegacyLine> lines, IReadOnlyList<LegacyVatRow> rows)
        => totals.All(AmountLimits.Holds)
            && lines.All(static l => Math.Abs(l.Quantity) <= AmountLimits.Quantity && AmountLimits.Holds(l.LineTotal) && (l.UnitPrice is not { } price || AmountLimits.Holds(price)) && Math.Abs(l.TaxRatePercent) <= AmountLimits.RatePercent)
            && rows.All(static r => Math.Abs(r.RatePercent) <= AmountLimits.RatePercent
                && AmountLimits.Holds(r.Base) && AmountLimits.Holds(r.Vat) && AmountLimits.Holds(r.Base + r.Vat)
                && AmountLimits.Holds(r.BaseAccounting) && AmountLimits.Holds(r.VatAccounting) && AmountLimits.Holds(r.BaseAccounting + r.VatAccounting));

    // The rules of the module for a discount (PRD DC1, DC2); a line with a typed total has none.
    private static bool Discounts(decimal document, IReadOnlyList<LegacyLine> lines)
        => InvoicingRules.IsDiscount(document) && lines.All(static l => InvoicingRules.IsDiscount(l.DiscountPercent) && (l.DiscountPercent == 0m || l.UnitPrice is not null));

    private static string Percent(decimal rate) => rate.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    private static string Check(string legacyId)
        => string.IsNullOrWhiteSpace(legacyId) || legacyId.Length > 100 ? throw new EolentValidationException([ValidationItem.Invalid("/legacyId")]) : legacyId;

    // The company of today when the old system printed nothing, with the tax number the old system held; an erased company gets nothing of the old data back.
    private static PartySnapshot Party(CompanyInfo company, LegacyParty? printed, string? taxNumber)
        => printed is null
            ? Numbered(new(company.Id, company.Name, company.RegistrationNumber, company.TaxNumber, company.Country, company.Email, company.PrimaryAddress), company.IsErased ? null : taxNumber)
            : Printed(company.Id, printed);

    private static PartySnapshot Numbered(PartySnapshot party, string? taxNumber)
        => string.IsNullOrWhiteSpace(taxNumber) ? party : party with { TaxNumber = taxNumber.Trim() };

    // The payment account the old system printed; one is never taken from the records of today (PRD IS5).
    private static BankSnapshot? Bank(LegacyBank? bank) => bank is null ? null : new BankSnapshot(bank.Name ?? string.Empty, bank.Iban, bank.Swift, bank.AccountNumber);

    // What the old system printed, and nothing of today.
    private static PartySnapshot Printed(Guid companyId, LegacyParty party)
    {
        var address = party.AddressLine1 is null && party.City is null && party.PostalCode is null
            ? null
            : new AddressInfo(Guid.Empty, "registeredOffice", party.AddressLine1 ?? string.Empty, party.AddressLine2, party.City ?? string.Empty, party.PostalCode, party.Region, party.Country ?? string.Empty, true);
        return new PartySnapshot(companyId, party.Name, party.RegistrationNumber, party.TaxNumber, party.Country, party.Email, address);
    }
}
