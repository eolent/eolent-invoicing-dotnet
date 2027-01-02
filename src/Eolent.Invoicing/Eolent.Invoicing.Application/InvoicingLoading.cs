using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Validation;
using Eolent.Parties.Contracts;

namespace Eolent.Invoicing.Application;

/// <summary>The total of loaded documents of one seller, year and currency.</summary>
public sealed record LoadedTotal(string SellerLegacyId, int Year, string Currency, decimal GrandTotal);

/// <summary>
/// The loading operations of the module (hub spec/load.md section 5): sellers, tax rates, units, products, invoices and credit notes of an old system are written as they are. A rule that the database does not enforce is marked instead of
/// refused; old figures are never recalculated. They run only inside a load.
/// </summary>
public sealed class InvoicingLoading
{
    /// <summary>The rules a seller may be loaded against.</summary>
    public static IReadOnlyList<string> SellerMarks { get; } = ["Invoicing.Seller.CompanyNotActive"];

    /// <summary>The rules an invoice or a credit note may be loaded against.</summary>
    public static IReadOnlyList<string> InvoiceMarks { get; } = ["Invoicing.Legacy.SnapshotOfToday", "Invoicing.Legacy.TotalsDiffer", "Invoicing.Legacy.CreditExceedsInvoice", "Invoicing.Legacy.PaymentUnknown", "Invoicing.Legacy.UnitPriceDiffers", "Invoicing.Legacy.InstalmentsDiffer", "Invoicing.Legacy.DueDateDiffers", "Invoicing.Legacy.CustomerErased"];

    /// <summary>The rules a product may be loaded against.</summary>
    public static IReadOnlyList<string> ProductMarks { get; } = ["Invoicing.Product.UnitNotActive"];

    private const int Page = 200;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { NumberHandling = JsonNumberHandling.AllowReadingFromString };

    private readonly bool _keepsPayments;
    private readonly ISellerStore _sellers;
    private readonly ITaxRateStore _rates;
    private readonly ICatalogStore _catalog;
    private readonly IInvoiceStore _invoices;
    private readonly ICompanyLookup _companies;
    private readonly MigrationService _migration;
    private readonly ISequenceAdmin _sequences;
    private readonly IIdGenerator _ids;
    private readonly IUnitOfWork _unit;
    private readonly TimeProvider _time;

    /// <summary>Creates the loading operations.</summary>
    public InvoicingLoading(
        ISellerStore sellers, ITaxRateStore rates, ICatalogStore catalog, IInvoiceStore invoices, ICompanyLookup companies, MigrationService migration, ISequenceAdmin sequences, IIdGenerator ids, IUnitOfWork unit, TimeProvider time, IModuleCatalog modules)
    {
        ArgumentNullException.ThrowIfNull(sellers);
        ArgumentNullException.ThrowIfNull(rates);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(invoices);
        ArgumentNullException.ThrowIfNull(companies);
        ArgumentNullException.ThrowIfNull(migration);
        ArgumentNullException.ThrowIfNull(sequences);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(modules);
        _keepsPayments = modules.Find("payments") is not null;
        _sellers = sellers;
        _rates = rates;
        _catalog = catalog;
        _invoices = invoices;
        _companies = companies;
        _migration = migration;
        _sequences = sequences;
        _ids = ids;
        _unit = unit;
        _time = time;
    }

    /// <summary>Loads a seller with its number series and its bank account.</summary>
    public async Task<Guid> CreateSellerAsync(LoadSeller request, string legacyId, Action<string, string?> mark, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(mark);
        CheckLoad(legacyId);
        var id = _ids.NewId();
        var create = new CreateSeller(request.CompanyId, request.DefaultCurrency, request.AccountingCurrency, request.DefaultPaymentTermDays, request.DefaultPrintLanguage, request.DefaultPaymentMethod);
        new CreateSellerValidator().Validate(create).ThrowIfInvalid();
        var company = await _companies.GetAsync(create.CompanyId!.Value, cancellationToken).ConfigureAwait(false) ?? throw Refused("Invoicing.Seller.CompanyNotFound", "companyId");
        if (await _sellers.FindByCompanyAsync(company.Id, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw Refused("Invoicing.Seller.AlreadyRegistered", "companyId");
        }

        var now = _time.GetUtcNow();
        var created = request.CreatedAt?.ToUniversalTime() ?? now;
        var seller = new Seller
        {
            Id = id,
            CompanyId = company.Id,
            DefaultCurrency = create.DefaultCurrency!,
            AccountingCurrency = create.AccountingCurrency ?? create.DefaultCurrency!,
            DefaultPaymentTermDays = create.DefaultPaymentTermDays ?? 0,
            DefaultPrintLanguage = create.DefaultPrintLanguage,
            DefaultPaymentMethod = create.DefaultPaymentMethod ?? PaymentMethods.BankTransfer,
            Status = request.Deactivated ? MasterStatuses.Deactivated : MasterStatuses.Active,
            LegacyId = legacyId,
            CreatedAt = created,
            UpdatedAt = now,
        };
        _sellers.Add(seller);
        AddSeries(seller, request.InvoiceNumberFormat, DocumentTypes.Invoice, "invoiceNumberFormat", created);
        AddSeries(seller, request.CreditNoteNumberFormat, DocumentTypes.CreditNote, "creditNoteNumberFormat", created);
        if (request.BankAccountName is not null || request.Iban is not null || request.AccountNumber is not null || request.Swift is not null)
        {
            var bank = new CreateBankAccount(request.BankAccountName ?? request.Iban ?? request.AccountNumber ?? request.Swift, request.Iban, request.Swift, request.AccountNumber, true);
            new CreateBankAccountValidator().Validate(bank).ThrowIfInvalid();
            var account = new SellerBankAccount
            {
                Id = _ids.NewId(),
                SellerId = seller.Id,
                Name = bank.Name!.Trim(),
                Iban = string.IsNullOrWhiteSpace(bank.Iban) ? null : bank.Iban.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant(),
                Swift = string.IsNullOrWhiteSpace(bank.Swift) ? null : bank.Swift.Trim().ToUpperInvariant(),
                AccountNumber = string.IsNullOrWhiteSpace(bank.AccountNumber) ? null : bank.AccountNumber.Trim(),
                CreatedAt = created,
            };
            account.SetDefault(true);
            seller.BankAccounts.Add(account);
            _sellers.AddBankAccount(account);
        }

        if (company.Status != "active")
        {
            mark("Invoicing.Seller.CompanyNotActive", "companyId");
        }

        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return id;
    }

    /// <summary>Loads a tax rate.</summary>
    public async Task<Guid> CreateTaxRateAsync(LoadTaxRate request, string legacyId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        CheckLoad(legacyId);
        var id = _ids.NewId();
        var draft = TaxRateDraft.From(new CreateTaxRate(request.Name, request.RatePercent, request.ValidFrom, request.ValidTo, request.IsStandard));
        new TaxRateDraftValidator().Validate(draft).ThrowIfInvalid();
        var now = _time.GetUtcNow();
        var rate = new TaxRate { Id = id, LegacyId = legacyId, CreatedAt = request.CreatedAt?.ToUniversalTime() ?? now, UpdatedAt = now };
        draft.ApplyTo(rate);
        rate.Status = request.Deactivated ? MasterStatuses.Deactivated : MasterStatuses.Active;
        if (await _rates.FindByNameAsync(rate.Name, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw Refused("Invoicing.TaxRate.NameExists", "name");
        }

        _rates.Add(rate);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return id;
    }

    /// <summary>Loads a unit of measurement.</summary>
    public async Task<Guid> CreateUnitAsync(LoadUnit request, string legacyId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        CheckLoad(legacyId);
        var name = Text(request.Name, 100, "name") ?? throw Refused("Eolent.Validation.Required", "name");
        if (await _catalog.FindUnitByNameAsync(name, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw Refused("Invoicing.Unit.NameExists", "name");
        }

        var now = _time.GetUtcNow();
        var unit = new Unit
        {
            Id = _ids.NewId(),
            Name = name,
            Status = request.Deactivated ? MasterStatuses.Deactivated : MasterStatuses.Active,
            LegacyId = legacyId,
            CreatedAt = request.CreatedAt?.ToUniversalTime() ?? now,
            UpdatedAt = now,
        };
        _catalog.Add(unit);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return unit.Id;
    }

    /// <summary>Loads a product.</summary>
    public async Task<Guid> CreateProductAsync(LoadProduct request, string legacyId, Action<string, string?> mark, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(mark);
        CheckLoad(legacyId);
        var name = Text(request.Name, 255, "name") ?? throw Refused("Eolent.Validation.Required", "name");
        var sku = Text(request.Sku, 100, "sku");
        var unitId = request.UnitId ?? throw Refused("Eolent.Validation.Required", "unitId");
        var unit = await _catalog.GetUnitAsync(unitId, cancellationToken).ConfigureAwait(false) ?? throw Refused("Invoicing.Legacy.UnitNotLoaded", "unitId");
        if (sku is not null && await _catalog.FindProductBySkuAsync(sku, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw Refused("Invoicing.Product.SkuExists", "sku");
        }

        var now = _time.GetUtcNow();
        var product = new Product
        {
            Id = _ids.NewId(),
            Name = name,
            Sku = sku,
            UnitId = unit.Id,
            Status = request.Deactivated ? MasterStatuses.Deactivated : MasterStatuses.Active,
            LegacyId = legacyId,
            CreatedAt = request.CreatedAt?.ToUniversalTime() ?? now,
            UpdatedAt = now,
        };
        _catalog.Add(product);
        if (product.IsActive && !unit.IsActive)
        {
            mark("Invoicing.Product.UnitNotActive", "unitId");
        }

        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return product.Id;
    }

    /// <summary>Loads a confirmed invoice or credit note.</summary>
    public async Task<Guid> CreateDocumentAsync(LoadInvoice request, string legacyId, bool loadsPayments, Action<string, string?> mark, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(mark);
        CheckLoad(legacyId);
        if (await _invoices.FindByLegacyIdAsync(legacyId, DocumentTypes.Invoice, cancellationToken).ConfigureAwait(false) is not null
            || await _invoices.FindByLegacyIdAsync(legacyId, DocumentTypes.CreditNote, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw Refused("Invoicing.Legacy.IdUsed", "legacyId");
        }

        var creditNote = request.DocumentType switch
        {
            null or "" or DocumentTypes.Invoice => false,
            DocumentTypes.CreditNote => true,
            _ => throw Refused("Eolent.Validation.Invalid", "documentType"),
        };
        var issued = request.IssueDate ?? throw Refused("Eolent.Validation.Required", "issueDate");
        var total = request.GrandTotal ?? throw Refused("Eolent.Validation.Required", "grandTotal");
        var totalLines = request.TotalLines ?? throw Refused("Eolent.Validation.Required", "totalLines");
        var seller = PrintedParty(request.SellerName, request.SellerRegistrationNumber, request.SellerTaxNumber, request.SellerCountry, request.SellerEmail,
            request.SellerAddressLine1, request.SellerAddressLine2, request.SellerCity, request.SellerPostalCode, "sellerName");
        var customer = PrintedParty(request.CustomerName, request.CustomerRegistrationNumber, request.CustomerTaxNumber, request.CustomerCountry, request.CustomerEmail,
            request.CustomerAddressLine1, request.CustomerAddressLine2, request.CustomerCity, request.CustomerPostalCode, "customerName");
        var method = string.IsNullOrWhiteSpace(request.PaymentMethod) ? null : request.PaymentMethod;
        if (method is not null && !PaymentMethods.IsValid(method))
        {
            throw Refused("Eolent.Validation.Invalid", "paymentMethod");
        }

        // A credit note has no instalments (PRD IP3).
        var instalments = string.IsNullOrWhiteSpace(request.Instalments) ? []
            : creditNote ? throw Refused("Eolent.Validation.Invalid", "instalments")
            : Instalments(request.Instalments);

        Guid id;
        Invoice? corrected = null;
        if (creditNote)
        {
            corrected = request.CorrectsInvoiceId is { } invoiceId ? await _invoices.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false) : null;
            if (corrected?.LegacyId is null)
            {
                throw Refused("Invoicing.Legacy.InvoiceNotLoaded", "correctsInvoiceId");
            }

            var accounting = Accounting(request, corrected.ConversionRate == 1m, totalLines, total);
            var lines = await LinesAsync(request.Lines, cancellationToken).ConfigureAwait(false);
            var rows = Rows(request.VatRows, corrected.ConversionRate == 1m);
            var note = new LegacyCreditNote(legacyId, corrected.LegacyId, request.DocumentNumber ?? string.Empty, request.Reason ?? string.Empty, issued, request.TaxPointDate ?? issued,
                totalLines, total, accounting.Lines, accounting.Total, lines, rows)
            {
                PrintedSeller = seller,
                PrintedCustomer = customer,
                SellerTaxNumber = request.SellerTaxNumber,
                CustomerTaxNumber = request.CustomerTaxNumber,
                Note = request.Note,
                DiscountPercent = request.DiscountPercent ?? 0m,
            };
            id = await _migration.ImportCreditNoteAsync(note, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var sellerId = request.SellerId ?? throw Refused("Eolent.Validation.Required", "sellerId");
            var customerId = request.CustomerCompanyId ?? throw Refused("Eolent.Validation.Required", "customerCompanyId");
            var owner = await _sellers.GetAsync(sellerId, cancellationToken).ConfigureAwait(false) ?? throw Refused("Invoicing.Legacy.SellerNotLoaded", "sellerId");
            var currency = request.Currency ?? owner.DefaultCurrency;
            var home = string.Equals(currency, owner.AccountingCurrency, StringComparison.Ordinal);
            var conversion = request.ConversionRate ?? (home ? 1m : throw Refused("Eolent.Validation.Required", "conversionRate"));
            var accounting = Accounting(request, home, totalLines, total);
            var due = instalments.Count > 0 ? instalments.Max(static i => i.DueDate) : request.DueDate ?? issued.AddDays(request.PaymentTermDays ?? 0);
            var lines = await LinesAsync(request.Lines, cancellationToken).ConfigureAwait(false);
            var rows = Rows(request.VatRows, home);
            var invoice = new LegacyInvoice(
                legacyId, sellerId, customerId, request.DocumentNumber ?? string.Empty, currency, issued, request.TaxPointDate ?? issued, due,
                request.PaymentTermDays ?? (request.DueDate is { } given ? Math.Max(0, given.DayNumber - issued.DayNumber) : 0), conversion, request.IsReverseCharge, request.PrintLanguage,
                totalLines, total, accounting.Lines, accounting.Total, lines, rows)
            {
                PrintedSeller = seller,
                PrintedCustomer = customer,
                PrintedBank = new[] { request.BankName, request.BankIban, request.BankSwift, request.BankAccountNumber }.All(string.IsNullOrWhiteSpace) ? null : new LegacyBank(request.BankName, request.BankIban, request.BankSwift, request.BankAccountNumber),
                SellerTaxNumber = request.SellerTaxNumber,
                CustomerTaxNumber = request.CustomerTaxNumber,
                PaymentMethod = method ?? owner.DefaultPaymentMethod,
                Note = request.Note,
                DiscountPercent = request.DiscountPercent ?? 0m,
                Instalments = instalments,
            };
            id = await _migration.ImportInvoiceAsync(invoice, cancellationToken).ConfigureAwait(false);
        }

        var document = (creditNote
            ? await _invoices.GetCreditNoteAsync(id, cancellationToken).ConfigureAwait(false)
            : await _invoices.GetAsync(id, cancellationToken).ConfigureAwait(false)) ?? throw EolentException.NotFound();
        if (!creditNote && seller is null)
        {
            mark("Invoicing.Legacy.SnapshotOfToday", "sellerName");
        }

        if (!creditNote && customer is null)
        {
            mark("Invoicing.Legacy.SnapshotOfToday", "customerName");
        }

        foreach (var difference in MigrationService.Differences(document))
        {
            mark("Invoicing.Legacy.TotalsDiffer", difference.Field);
        }

        if (document.Lines.Any(static l => l.UnitPrice is { } price && InvoiceCalculator.LineTotal(l.Quantity, price, l.DiscountPercent) != l.LineTotal))
        {
            mark("Invoicing.Legacy.UnitPriceDiffers", "lines");
        }

        // What confirming would refuse (PRD IP1, IP2).
        if (instalments.Count > 0
            && (instalments.Count is < InvoiceService.MinInstalments or > InvoiceService.MaxInstalments
                || document.Instalments.Sum(static i => i.Amount) != Math.Round(total, 2, MidpointRounding.AwayFromZero)
                || instalments.Any(i => i.DueDate < issued)))
        {
            mark("Invoicing.Legacy.InstalmentsDiffer", "instalments");
        }

        // The invoice takes the last instalment's date as its due date; an old document that said another date is marked.
        if (instalments.Count > 0 && request.DueDate is { } oldDue && oldDue != document.DueDate)
        {
            mark("Invoicing.Legacy.DueDateDiffers", "dueDate");
        }

        if (corrected is not null && -corrected.CreditedTotal > corrected.GrandTotal)
        {
            mark("Invoicing.Legacy.CreditExceedsInvoice", "grandTotal");
        }

        // What an invoice still owes is only known where the old system says what was paid. There Payments tells it at the end of the load that loads its payments; until then, and elsewhere, the state stays unknown, and
        // the load says so. Such an invoice waits, so that a later load of the payments settles it; one the old system says nothing about never does.
        if (!creditNote && _keepsPayments)
        {
            if (request.PaymentsKnown != false)
            {
                document.PaymentStateVersion = 0;
                await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!(request.PaymentsKnown ?? loadsPayments))
            {
                mark("Invoicing.Legacy.PaymentUnknown", "paymentState");
            }
        }

        await RaiseSeriesOfAsync(document.SellerId, [(document.DocumentType, document.IssueDate.Year, [document.DocumentNumber ?? string.Empty])], cancellationToken).ConfigureAwait(false);
        return id;
    }

    /// <summary>
    /// Raises the number series of every seller above the highest loaded number that its format gives, per year where the format has one (PRD N4). A series is never lowered, so running it again changes nothing.
    /// </summary>
    public async Task RaiseSeriesAsync(CancellationToken cancellationToken)
    {
        LoadScopeRequired();
        var numbers = new Dictionary<(Guid Seller, string Type, int Year), List<string>>();
        foreach (var document in await LoadedAsync(cancellationToken).ConfigureAwait(false))
        {
            var key = (document.SellerId, document.DocumentType, document.IssueDate.Year);
            if (!numbers.TryGetValue(key, out var list))
            {
                numbers[key] = list = [];
            }

            list.Add(document.DocumentNumber ?? string.Empty);
        }

        foreach (var sellerId in numbers.Keys.Select(static k => k.Seller).Distinct().ToList())
        {
            await RaiseSeriesOfAsync(sellerId, numbers.Where(n => n.Key.Seller == sellerId).Select(static n => (n.Key.Type, n.Key.Year, (IEnumerable<string>)n.Value)), cancellationToken).ConfigureAwait(false);
        }

        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // Raises the series of one seller above these numbers. Each loaded document raises its own, so that nobody gets a number that a loaded document holds, also when a load stops half way.
    private async Task RaiseSeriesOfAsync(Guid sellerId, IEnumerable<(string Type, int Year, IEnumerable<string> Numbers)> loaded, CancellationToken cancellationToken)
    {
        var seller = await _sellers.GetAsync(sellerId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        var numbers = loaded.ToList();
        foreach (var series in seller.Series)
        {
            var yearly = NumberFormat.RestartsEveryYear(series.Format);
            foreach (var group in numbers.Where(n => n.Type == series.DocumentType).GroupBy(n => yearly ? n.Year : 0, static n => n.Numbers).OrderBy(static g => g.Key))
            {
                var year = yearly ? group.Key : 1;
                var next = LegacyNumbers.FirstFreeCounter(series.Format, year, group.SelectMany(static v => v));
                if (next <= series.FirstCounter)
                {
                    continue;
                }

                await _sequences.RaiseAsync(NumberFormat.SequenceKey(sellerId, series.Id, series.Format, year, series.DocumentType), next - 1, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The totals of the loaded invoices, or credit notes, by seller, year of issue and currency; what the check of a load compares with the old tables.</summary>
    public async Task<IReadOnlyList<LoadedTotal>> TotalsAsync(string documentType, CancellationToken cancellationToken)
    {
        var sellers = new Dictionary<Guid, string>();
        var totals = new Dictionary<(string Seller, int Year, string Currency), decimal>();
        foreach (var document in await LoadedAsync(cancellationToken).ConfigureAwait(false))
        {
            if (document.DocumentType != documentType)
            {
                continue;
            }

            if (!sellers.TryGetValue(document.SellerId, out var legacy))
            {
                sellers[document.SellerId] = legacy = (await _sellers.GetAsync(document.SellerId, cancellationToken).ConfigureAwait(false))?.LegacyId ?? document.SellerId.ToString();
            }

            var key = (legacy, document.IssueDate.Year, document.Currency);
            totals[key] = totals.GetValueOrDefault(key) + (document.GrandTotal ?? 0m);
        }

        return [.. totals.Select(static t => new LoadedTotal(t.Key.Seller, t.Key.Year, t.Key.Currency, t.Value))];
    }

    private async Task<List<Invoice>> LoadedAsync(CancellationToken cancellationToken)
    {
        var all = new List<Invoice>();
        Guid? after = null;
        while (true)
        {
            var page = await _invoices.ListLegacyAsync(Page, after, cancellationToken).ConfigureAwait(false);
            all.AddRange(page);
            if (page.Count < Page)
            {
                return all;
            }

            after = page[^1].Id;
        }
    }

    private static EolentValidationException Refused(string code, string field) => new([new ValidationItem(code, "/" + field)]);

    private static void LoadScopeRequired()
    {
        if (!LoadScope.IsActive)
        {
            throw new InvalidOperationException("A loading operation runs only inside a load (hub spec/load.md section 2).");
        }
    }

    private static void CheckLoad(string legacyId)
    {
        LoadScopeRequired();
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyId);
        if (legacyId.Length > 100)
        {
            throw Refused("Eolent.Validation.TooLong", "legacyId");
        }
    }

    private static LegacyParty? PrintedParty(
        string? name, string? registrationNumber, string? taxNumber, string? country, string? email, string? line1, string? line2, string? city, string? postalCode, string nameField)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            // Parts of a printed party without its name would be lost in silence. A tax number alone is used in the copy of the party of today.
            return new[] { registrationNumber, country, email, line1, line2, city, postalCode }.All(string.IsNullOrWhiteSpace) ? null : throw Refused("Eolent.Validation.Required", nameField);
        }

        return new LegacyParty(name, registrationNumber, taxNumber, country, email, line1, line2, city, postalCode, null);
    }

    // The amounts in the accounting currency are the same when the currency is; otherwise the old system has to give them.
    private static (decimal Lines, decimal Total) Accounting(LoadInvoice request, bool home, decimal totalLines, decimal total)
        => (request.TotalLinesAccounting ?? (home ? totalLines : throw Refused("Eolent.Validation.Required", "totalLinesAccounting")),
            request.GrandTotalAccounting ?? (home ? total : throw Refused("Eolent.Validation.Required", "grandTotalAccounting")));

    private sealed record Line(int? Position, string? Narration, decimal? Quantity, decimal? LineTotal, string? TaxRate, decimal? TaxRatePercent, string? Product, decimal? UnitPrice, decimal? DiscountPercent);

    private sealed record Instalment(DateOnly? DueDate, decimal? Amount);

    private sealed record Row(decimal? RatePercent, decimal? Base, decimal? Vat, decimal? BaseAccounting, decimal? VatAccounting);

    private static List<T> Parse<T>(string? json, string field)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw Refused("Eolent.Validation.Required", field);
        }

        try
        {
            var items = JsonSerializer.Deserialize<List<T>>(json, Json);
            return items is null || items.Any(static i => i is null) ? throw Refused("Eolent.Validation.Invalid", field) : items;
        }
        catch (JsonException)
        {
            throw Refused("Eolent.Validation.Invalid", field);
        }
    }

    private async Task<List<LegacyLine>> LinesAsync(string? json, CancellationToken cancellationToken)
    {
        var lines = new List<LegacyLine>();
        var rates = new Dictionary<string, TaxRate>(StringComparer.Ordinal);
        var products = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var line in Parse<Line>(json, "lines"))
        {
            if (line.TaxRate is null || line.LineTotal is not { } total)
            {
                throw Refused("Eolent.Validation.Required", "lines");
            }

            if (line.Narration?.Length > 500)
            {
                throw Refused("Eolent.Validation.TooLong", "lines");
            }

            if (!rates.TryGetValue(line.TaxRate, out var rate))
            {
                rates[line.TaxRate] = rate = await _rates.FindByLegacyIdAsync(line.TaxRate, cancellationToken).ConfigureAwait(false) ?? throw Refused("Invoicing.Legacy.TaxRateNotLoaded", "lines");
            }

            Guid? productId = null;
            if (!string.IsNullOrWhiteSpace(line.Product))
            {
                if (!products.TryGetValue(line.Product, out var found))
                {
                    products[line.Product] = found = await _catalog.FindProductByLegacyIdAsync(line.Product, cancellationToken).ConfigureAwait(false) ?? throw Refused("Invoicing.Legacy.ProductNotLoaded", "lines");
                }

                productId = found;
            }

            lines.Add(new LegacyLine(line.Position ?? lines.Count + 1, line.Narration ?? string.Empty, line.Quantity ?? 1m, total, rate.Id, line.TaxRatePercent ?? rate.RatePercent)
            {
                UnitPrice = line.UnitPrice,
                ProductId = productId,
                DiscountPercent = line.DiscountPercent ?? 0m,
            });
        }

        return lines;
    }

    private static List<LegacyInstalment> Instalments(string json)
        => [.. Parse<Instalment>(json, "instalments").Select(static i => i is { DueDate: { } day, Amount: { } amount } ? new LegacyInstalment(day, amount) : throw Refused("Eolent.Validation.Required", "instalments"))];

    // A text as it is stored: trimmed, null when blank; too long for its column refuses the row.
    private static string? Text(string? value, int max, string field)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > max ? throw Refused("Eolent.Validation.TooLong", field) : text;
    }

    private static List<LegacyVatRow> Rows(string? json, bool home)
        => [.. Parse<Row>(json, "vatRows").Select(row => row is { RatePercent: { } percent, Base: { } @base, Vat: { } vat }
            ? new LegacyVatRow(percent, @base, vat,
                row.BaseAccounting ?? (home ? @base : throw Refused("Eolent.Validation.Required", "vatRows")),
                row.VatAccounting ?? (home ? vat : throw Refused("Eolent.Validation.Required", "vatRows")))
            : throw Refused("Eolent.Validation.Required", "vatRows"))];

    private void AddSeries(Seller seller, string? format, string documentType, string field, DateTimeOffset created)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return;
        }

        if (!NumberFormat.IsValid(format))
        {
            throw Refused("Eolent.Validation.Invalid", field);
        }

        if (seller.Series.Any(s => s.Format == format))
        {
            throw Refused("Invoicing.Series.FormatUsed", field);
        }

        var series = new NumberSeries { Id = _ids.NewId(), SellerId = seller.Id, DocumentType = documentType, Format = format, FirstCounter = 1, CreatedAt = created };
        seller.Series.Add(series);
        _sellers.AddSeries(series);
    }
}
