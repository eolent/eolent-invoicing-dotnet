using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Invoicing.Infrastructure;

/// <summary>The tables of the module (ERD section 3). The application's migrations create them from the combined model (modules ship no migrations).</summary>
public sealed class InvoicingModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<PrintLink>(link =>
        {
            link.ToTable("invoicing_print_link");
            link.HasKey(static l => l.Id);
            link.Property(static l => l.Id).ValueGeneratedNever();
            link.Property(static l => l.TokenHash).HasMaxLength(32).IsRequired();
            link.HasIndex(static l => l.TokenHash).IsUnique();
            link.HasIndex(static l => l.ExpiresAt);
        });

        modelBuilder.Entity<IssuedFile>(file =>
        {
            file.ToTable("invoicing_issued_file");
            file.HasKey(static f => new { f.TenantId, f.DocumentId });
            file.Property(static f => f.DocumentId).ValueGeneratedNever();
            file.Property(static f => f.Sha256).HasMaxLength(32).IsRequired();
            file.Property(static f => f.Origin).HasMaxLength(20).IsRequired();
            file.HasOne<Invoice>().WithOne().HasForeignKey<IssuedFile>(static f => new { f.TenantId, f.DocumentId }).HasPrincipalKey<Invoice>(static i => new { i.TenantId, i.Id }).OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<InvoiceSend>(send =>
        {
            send.ToTable("invoicing_invoice_send");
            send.HasKey(static s => s.Id);
            send.Property(static s => s.Id).ValueGeneratedNever();
            // InvoiceSendService.MaxRecipients (10) addresses of at most 254 characters (MailLimits.IsAddress), each on a line of its own: 2,551.
            send.Property(static s => s.Recipients).HasMaxLength(3000);
            send.Property(static s => s.ReplyTo).HasMaxLength(320);
            send.Property(static s => s.PdfSha256).HasMaxLength(32).IsRequired();
            send.Property(static s => s.Status).HasMaxLength(10).IsRequired();
            send.Property(static s => s.FailureReason).HasMaxLength(50);
            send.HasOne<Invoice>().WithMany().HasForeignKey(static s => new { s.TenantId, s.InvoiceId }).HasPrincipalKey(static i => new { i.TenantId, i.Id }).OnDelete(DeleteBehavior.NoAction);
            send.HasIndex(static s => new { s.TenantId, s.InvoiceId });
        });

        modelBuilder.Entity<Seller>(seller =>
        {
            seller.ToTable("invoicing_seller");
            seller.HasKey(static s => s.Id);
            seller.Property(static s => s.Id).ValueGeneratedNever();
            seller.Property(static s => s.DefaultCurrency).HasMaxLength(3).IsRequired();
            seller.Property(static s => s.AccountingCurrency).HasMaxLength(3).IsRequired();
            seller.Property(static s => s.DefaultPrintLanguage).HasMaxLength(10);
            seller.Property(static s => s.DefaultPaymentMethod).HasMaxLength(20).IsRequired().HasDefaultValue(PaymentMethods.BankTransfer);
            seller.Property(static s => s.Status).HasMaxLength(20).IsRequired();
            seller.Property(static s => s.LegacyId).HasMaxLength(100);
            seller.Ignore(static s => s.IsActive);
            seller.Ignore(static s => s.ActiveInvoiceSeries);
            seller.Ignore(static s => s.ActiveCreditNoteSeries);
            seller.HasAlternateKey(static s => new { s.TenantId, s.Id });
            seller.HasIndex(static s => new { s.TenantId, s.CompanyId }).IsUnique();
            seller.HasIndex(static s => new { s.TenantId, s.LegacyId }).IsUnique();
            seller.HasMany(static s => s.BankAccounts).WithOne().HasForeignKey(static a => new { a.TenantId, a.SellerId }).HasPrincipalKey(static s => new { s.TenantId, s.Id }).OnDelete(DeleteBehavior.NoAction);
            seller.HasMany(static s => s.Series).WithOne().HasForeignKey(static a => new { a.TenantId, a.SellerId }).HasPrincipalKey(static s => new { s.TenantId, s.Id }).OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<SellerBankAccount>(account =>
        {
            account.ToTable("invoicing_seller_bank_account");
            account.HasKey(static a => a.Id);
            account.Property(static a => a.Id).ValueGeneratedNever();
            account.Property(static a => a.Name).HasMaxLength(100).IsRequired();
            account.Property(static a => a.Iban).HasMaxLength(34);
            account.Property(static a => a.Swift).HasMaxLength(11);
            account.Property(static a => a.AccountNumber).HasMaxLength(50);
            account.HasAlternateKey(static a => new { a.TenantId, a.SellerId, a.Id });
            account.HasIndex(static a => new { a.TenantId, a.SellerId, a.DefaultMarker }).IsUnique();
            account.ToTable(static t => t.HasCheckConstraint("ck_invoicing_bank_account_number", "\"Iban\" IS NOT NULL OR \"AccountNumber\" IS NOT NULL"));
        });

        modelBuilder.Entity<NumberSeries>(series =>
        {
            series.ToTable("invoicing_number_series");
            series.HasKey(static s => s.Id);
            series.Property(static s => s.Id).ValueGeneratedNever();
            series.Property(static s => s.DocumentType).HasMaxLength(20).IsRequired();
            series.Property(static s => s.Format).HasMaxLength(NumberFormat.MaxLength).IsRequired();
            series.Property(static s => s.Status).HasMaxLength(20).IsRequired();
            series.Ignore(static s => s.IsActive);
            series.HasIndex(static s => new { s.TenantId, s.SellerId, s.DocumentType, s.ActiveMarker }).IsUnique();
            series.ToTable(static t => t.HasCheckConstraint("ck_invoicing_series_first_counter", "\"FirstCounter\" >= 1"));
        });

        modelBuilder.Entity<TaxRate>(rate =>
        {
            rate.ToTable("invoicing_tax_rate");
            rate.HasKey(static r => r.Id);
            rate.Property(static r => r.Id).ValueGeneratedNever();
            rate.Property(static r => r.Name).HasMaxLength(100).IsRequired();
            rate.Property(static r => r.RatePercent).HasPrecision(5, 2);
            rate.Property(static r => r.Status).HasMaxLength(20).IsRequired();
            rate.Property(static r => r.LegacyId).HasMaxLength(100);
            rate.Ignore(static r => r.IsActive);
            rate.HasAlternateKey(static r => new { r.TenantId, r.Id });
            rate.HasIndex(static r => new { r.TenantId, r.Name }).IsUnique();
            rate.HasIndex(static r => new { r.TenantId, r.LegacyId }).IsUnique();
            rate.ToTable(static t => t.HasCheckConstraint("ck_invoicing_tax_rate_range", "\"RatePercent\" >= 0 AND \"RatePercent\" <= 100"));
        });

        modelBuilder.Entity<Unit>(unit =>
        {
            unit.ToTable("invoicing_unit");
            unit.HasKey(static u => u.Id);
            unit.Property(static u => u.Id).ValueGeneratedNever();
            unit.Property(static u => u.Name).HasMaxLength(100).IsRequired();
            unit.Property(static u => u.Status).HasMaxLength(20).IsRequired();
            unit.Property(static u => u.LegacyId).HasMaxLength(100);
            unit.Ignore(static u => u.IsActive);
            unit.HasAlternateKey(static u => new { u.TenantId, u.Id });
            unit.HasIndex(static u => new { u.TenantId, u.Name }).IsUnique();
            unit.HasIndex(static u => new { u.TenantId, u.LegacyId }).IsUnique();
        });

        modelBuilder.Entity<Product>(product =>
        {
            product.ToTable("invoicing_product");
            product.HasKey(static p => p.Id);
            product.Property(static p => p.Id).ValueGeneratedNever();
            product.Property(static p => p.Name).HasMaxLength(255).IsRequired();
            product.Property(static p => p.Sku).HasMaxLength(100);
            product.Property(static p => p.Status).HasMaxLength(20).IsRequired();
            product.Property(static p => p.LegacyId).HasMaxLength(100);
            product.Ignore(static p => p.IsActive);
            product.HasAlternateKey(static p => new { p.TenantId, p.Id });
            product.HasOne<Unit>().WithMany().HasForeignKey(static p => new { p.TenantId, p.UnitId }).HasPrincipalKey(static u => new { u.TenantId, u.Id }).OnDelete(DeleteBehavior.NoAction);
            product.HasIndex(static p => new { p.TenantId, p.Sku }).IsUnique();
            product.HasIndex(static p => new { p.TenantId, p.Name });
            product.HasIndex(static p => new { p.TenantId, p.LegacyId }).IsUnique();
        });

        modelBuilder.Entity<CustomerGroup>(group =>
        {
            group.ToTable("invoicing_customer_group");
            group.HasKey(static g => g.Id);
            group.Property(static g => g.Id).ValueGeneratedNever();
            group.Property(static g => g.Name).HasMaxLength(255).IsRequired();
            group.Property(static g => g.Status).HasMaxLength(20).IsRequired();
            group.Property(static g => g.LegacyId).HasMaxLength(100);
            group.Ignore(static g => g.IsActive);
            group.HasAlternateKey(static g => new { g.TenantId, g.Id });
            group.HasIndex(static g => new { g.TenantId, g.Name }).IsUnique();
            group.HasIndex(static g => new { g.TenantId, g.LegacyId }).IsUnique();
        });

        modelBuilder.Entity<CustomerSetting>(settings =>
        {
            settings.ToTable("invoicing_customer_settings");
            settings.HasKey(static s => s.Id);
            settings.Property(static s => s.Id).ValueGeneratedNever();
            settings.Property(static s => s.InvoicingEmail).HasMaxLength(320);
            settings.Property(static s => s.CreditLimit).HasPrecision(14, 2);
            settings.Property(static s => s.CreditCurrency).HasMaxLength(3).IsFixedLength();
            settings.HasOne<CustomerGroup>().WithMany().HasForeignKey(static s => new { s.TenantId, s.CustomerGroupId }).HasPrincipalKey(static g => new { g.TenantId, g.Id }).OnDelete(DeleteBehavior.NoAction);
            settings.HasIndex(static s => new { s.TenantId, s.CustomerCompanyId }).IsUnique();
        });

        modelBuilder.Entity<PriceList>(list =>
        {
            list.ToTable("invoicing_price_list");
            list.HasKey(static l => l.Id);
            list.Property(static l => l.Id).ValueGeneratedNever();
            list.Property(static l => l.Name).HasMaxLength(255).IsRequired();
            list.Property(static l => l.Status).HasMaxLength(20).IsRequired();
            list.Property(static l => l.LegacyId).HasMaxLength(100);
            list.Ignore(static l => l.IsActive);
            list.HasAlternateKey(static l => new { l.TenantId, l.Id });
            list.HasOne<CustomerGroup>().WithMany().HasForeignKey(static l => new { l.TenantId, l.CustomerGroupId }).HasPrincipalKey(static g => new { g.TenantId, g.Id }).OnDelete(DeleteBehavior.NoAction);
            list.HasIndex(static l => new { l.TenantId, l.CustomerGroupId });
            list.HasIndex(static l => new { l.TenantId, l.LegacyId }).IsUnique();
            list.ToTable(static t => t.HasCheckConstraint("ck_invoicing_price_list_period", "\"ValidTo\" IS NULL OR \"ValidFrom\" IS NULL OR \"ValidTo\" >= \"ValidFrom\""));
        });

        modelBuilder.Entity<ProductPrice>(price =>
        {
            price.ToTable("invoicing_product_price");
            price.HasKey(static p => p.Id);
            price.Property(static p => p.Id).ValueGeneratedNever();
            price.Property(static p => p.Currency).HasMaxLength(3);
            price.Property(static p => p.CurrencyKey).HasMaxLength(3).IsRequired();
            price.Property(static p => p.UnitPrice).HasPrecision(14, 2);
            price.Property(static p => p.LegacyId).HasMaxLength(100);
            price.HasOne<PriceList>().WithMany().HasForeignKey(static p => new { p.TenantId, p.PriceListId }).HasPrincipalKey(static l => new { l.TenantId, l.Id }).OnDelete(DeleteBehavior.NoAction);
            price.HasOne<Product>().WithMany().HasForeignKey(static p => new { p.TenantId, p.ProductId }).HasPrincipalKey(static p => new { p.TenantId, p.Id }).OnDelete(DeleteBehavior.NoAction);
            price.HasIndex(static p => new { p.TenantId, p.PriceListId, p.ProductId, p.CurrencyKey }).IsUnique();
            price.HasIndex(static p => new { p.TenantId, p.ProductId });
            price.HasIndex(static p => new { p.TenantId, p.LegacyId }).IsUnique();
            price.ToTable(static t => t.HasCheckConstraint("ck_invoicing_product_price_not_negative", "\"UnitPrice\" >= 0"));
        });

        modelBuilder.Entity<Invoice>(invoice =>
        {
            invoice.ToTable("invoicing_invoice");
            invoice.HasKey(static i => i.Id);
            invoice.Property(static i => i.Id).ValueGeneratedNever();
            invoice.Property(static i => i.DocumentType).HasMaxLength(20).IsRequired();
            invoice.Property(static i => i.Currency).HasMaxLength(3).IsRequired();
            invoice.Property(static i => i.PrintLanguage).HasMaxLength(10);
            invoice.Property(static i => i.Note).HasMaxLength(2000);
            invoice.Property(static i => i.PaymentState).HasMaxLength(20);
            invoice.Property(static i => i.PaidAmount).HasPrecision(14, 2);
            invoice.Property(static i => i.PaymentMethod).HasMaxLength(20).IsRequired().HasDefaultValue(PaymentMethods.BankTransfer);
            invoice.Property(static i => i.PaidAtConfirmation).HasDefaultValue(false);
            invoice.Property(static i => i.ConversionRate).HasPrecision(18, 6);
            invoice.Property(static i => i.AccountingCurrency).HasMaxLength(3).IsFixedLength();
            invoice.Property(static i => i.Status).HasMaxLength(20).IsRequired();
            invoice.Property(static i => i.DocumentNumber).HasMaxLength(255);
            invoice.Property(static i => i.TotalLines).HasPrecision(14, 2);
            invoice.Property(static i => i.GrandTotal).HasPrecision(14, 2);
            invoice.Property(static i => i.TotalLinesAccounting).HasPrecision(14, 2);
            invoice.Property(static i => i.GrandTotalAccounting).HasPrecision(14, 2);
            invoice.Property(static i => i.SnapshotSource).HasMaxLength(20);
            invoice.Property(static i => i.LegacyId).HasMaxLength(100);
            invoice.Property(static i => i.SourceModule).HasMaxLength(100);
            invoice.Property(static i => i.SourceType).HasMaxLength(100);
            invoice.Property(static i => i.SourceId).HasMaxLength(100);
            invoice.Property(static i => i.SourceLabel).HasMaxLength(255);
            invoice.Property(static i => i.SourceKey).HasMaxLength(64).IsFixedLength();
            invoice.HasIndex(static i => new { i.TenantId, i.SourceKey }).IsUnique();
            invoice.Property(static i => i.DiscountPercent).HasPrecision(5, 2).HasDefaultValue(0m);
            invoice.Ignore(static i => i.IsDraft);
            invoice.Ignore(static i => i.IsCreditNote);
            invoice.Ignore(static i => i.Outstanding);
            invoice.Ignore(static i => i.IsUnpaid);
            invoice.Ignore(static i => i.CorrectedDocumentNumber);
            invoice.Property(static i => i.Reason).HasMaxLength(1000);
            invoice.Property(static i => i.CreditedTotal).HasPrecision(14, 2).HasDefaultValue(0m);
            invoice.Property(static i => i.CreditedTotalAccounting).HasPrecision(14, 2).HasDefaultValue(0m);
            invoice.Ignore(static i => i.NumberSequenceKey);
            invoice.HasAlternateKey(static i => new { i.TenantId, i.Id });
            invoice.HasOne<Seller>().WithMany().HasForeignKey(static i => new { i.TenantId, i.SellerId }).HasPrincipalKey(static s => new { s.TenantId, s.Id }).OnDelete(DeleteBehavior.NoAction);

            // The bank account must belong to the seller of the invoice: the key of the account includes the seller. A null account skips the check.
            invoice.HasOne<SellerBankAccount>().WithMany().HasForeignKey(static i => new { i.TenantId, i.SellerId, i.BankAccountId }).HasPrincipalKey(static a => new { a.TenantId, a.SellerId, a.Id }).OnDelete(DeleteBehavior.NoAction);
            invoice.HasMany(static i => i.Lines).WithOne().HasForeignKey(static l => new { l.TenantId, l.InvoiceId }).HasPrincipalKey(static i => new { i.TenantId, i.Id }).OnDelete(DeleteBehavior.Cascade);
            invoice.HasMany(static i => i.VatRows).WithOne().HasForeignKey(static r => new { r.TenantId, r.InvoiceId }).HasPrincipalKey(static i => new { i.TenantId, i.Id }).OnDelete(DeleteBehavior.Cascade);
            invoice.HasMany(static i => i.Instalments).WithOne().HasForeignKey(static r => new { r.TenantId, r.InvoiceId }).HasPrincipalKey(static i => new { i.TenantId, i.Id }).OnDelete(DeleteBehavior.Cascade);
            invoice.HasOne<Invoice>().WithMany().HasForeignKey(static i => new { i.TenantId, i.CorrectsInvoiceId }).HasPrincipalKey(static i => new { i.TenantId, i.Id }).OnDelete(DeleteBehavior.NoAction);
            invoice.HasIndex(static i => new { i.TenantId, i.CorrectsInvoiceId });
            invoice.HasIndex(static i => new { i.TenantId, i.SellerId, i.DocumentNumber }).IsUnique();
            invoice.HasIndex(static i => new { i.TenantId, i.SellerId, i.IssueDate });
            invoice.HasIndex(static i => new { i.TenantId, i.CustomerCompanyId });
            invoice.HasIndex(static i => new { i.TenantId, i.TaxPointDate });
            invoice.HasIndex(static i => new { i.TenantId, i.CreatedAt });
            invoice.HasIndex(static i => new { i.TenantId, i.DueDate }).HasFilter("\"Status\" = 'confirmed'");
            invoice.HasIndex(static i => new { i.TenantId, i.LegacyId }).IsUnique();
            invoice.ToTable(static t =>
            {
                t.HasCheckConstraint("ck_invoicing_invoice_rate", "\"ConversionRate\" > 0");
                t.HasCheckConstraint("ck_invoicing_invoice_credited_total", "\"CreditedTotal\" <= 0 AND \"CreditedTotalAccounting\" <= 0");
                t.HasCheckConstraint(
                    "ck_invoicing_invoice_document_type",
                    "(\"DocumentType\" = 'invoice' AND \"CorrectsInvoiceId\" IS NULL) OR (\"DocumentType\" = 'creditNote' AND \"CorrectsInvoiceId\" IS NOT NULL)");
                t.HasCheckConstraint(
                    "ck_invoicing_invoice_credit_note",
                    "\"DocumentType\" <> 'creditNote' OR \"Status\" <> 'confirmed' OR (\"Reason\" IS NOT NULL AND \"GrandTotal\" < 0)");
                t.HasCheckConstraint(
                    "ck_invoicing_invoice_status",
                    "(\"Status\" = 'draft' AND \"DocumentNumber\" IS NULL AND \"ConfirmedAt\" IS NULL AND \"GrandTotal\" IS NULL AND \"Snapshot\" IS NULL) OR "
                    + "(\"Status\" = 'confirmed' AND \"DocumentNumber\" IS NOT NULL AND \"ConfirmedAt\" IS NOT NULL AND \"TotalLines\" IS NOT NULL AND \"GrandTotal\" IS NOT NULL AND \"TotalLinesAccounting\" IS NOT NULL AND \"GrandTotalAccounting\" IS NOT NULL AND \"Snapshot\" IS NOT NULL)");
            });
        });

        modelBuilder.Entity<InvoiceLine>(line =>
        {
            line.Property(static l => l.AgreedPrice).HasDefaultValue(false);
            line.Property(static l => l.DiscountPercent).HasPrecision(5, 2).HasDefaultValue(0m);
            line.ToTable("invoicing_invoice_line");
            line.HasKey(static l => l.Id);
            line.Property(static l => l.Id).ValueGeneratedNever();
            line.Property(static l => l.Narration).HasMaxLength(1000).IsRequired();
            line.Property(static l => l.Quantity).HasPrecision(14, 4);
            line.Property(static l => l.UnitPrice).HasPrecision(14, 2);
            line.Property(static l => l.TaxRatePercent).HasPrecision(5, 2);
            line.Property(static l => l.LineTotal).HasPrecision(14, 2);
            line.HasOne<Product>().WithMany().HasForeignKey(static l => new { l.TenantId, l.ProductId }).HasPrincipalKey(static p => new { p.TenantId, p.Id }).OnDelete(DeleteBehavior.NoAction);
            line.HasOne<TaxRate>().WithMany().HasForeignKey(static l => new { l.TenantId, l.TaxRateId }).HasPrincipalKey(static r => new { r.TenantId, r.Id }).OnDelete(DeleteBehavior.NoAction);
            line.HasIndex(static l => new { l.TenantId, l.InvoiceId, l.Position }).IsUnique();
            line.HasAlternateKey(static l => new { l.TenantId, l.Id });
            line.HasOne<InvoiceLine>().WithMany().HasForeignKey(static l => new { l.TenantId, l.CorrectsLineId }).HasPrincipalKey(static l => new { l.TenantId, l.Id }).OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<InvoiceInstalment>(instalment =>
        {
            instalment.ToTable("invoicing_invoice_instalment");
            instalment.HasKey(static r => r.Id);
            instalment.Property(static r => r.Id).ValueGeneratedNever();
            instalment.Property(static r => r.Amount).HasPrecision(14, 2);
            instalment.HasIndex(static r => new { r.TenantId, r.InvoiceId, r.DueDate }).IsUnique();
            instalment.ToTable(static t => t.HasCheckConstraint("ck_invoicing_invoice_instalment_amount", "\"Amount\" > 0"));
        });

        modelBuilder.Entity<InvoiceVatRow>(row =>
        {
            row.Property(static r => r.Discount).HasPrecision(14, 2).HasDefaultValue(0m);
            row.ToTable("invoicing_invoice_vat_row");
            row.HasKey(static r => r.Id);
            row.Property(static r => r.Id).ValueGeneratedNever();
            row.Property(static r => r.RatePercent).HasPrecision(5, 2);
            row.Property(static r => r.Base).HasPrecision(14, 2);
            row.Property(static r => r.Vat).HasPrecision(14, 2);
            row.Property(static r => r.Total).HasPrecision(14, 2);
            row.Property(static r => r.BaseAccounting).HasPrecision(14, 2);
            row.Property(static r => r.VatAccounting).HasPrecision(14, 2);
            row.Property(static r => r.TotalAccounting).HasPrecision(14, 2);
            row.HasIndex(static r => new { r.TenantId, r.InvoiceId, r.RatePercent }).IsUnique();
        });
    }
}

/// <summary>Reads and adds invoices through the application's context: the tenant filter of the data layer decides what exists.</summary>
public sealed class EfInvoiceStore : IInvoiceStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfInvoiceStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    private IQueryable<Invoice> Full => _context.Set<Invoice>().Include(static i => i.Lines).Include(static i => i.VatRows).Include(static i => i.Instalments);

    /// <inheritdoc />
    public Task<Invoice?> GetAsync(Guid id, CancellationToken cancellationToken) => Full.SingleOrDefaultAsync(i => i.Id == id && i.DocumentType == DocumentTypes.Invoice, cancellationToken);

    /// <inheritdoc />
    public async Task<Invoice?> FindBySourceAsync(string sourceKey, CancellationToken cancellationToken)
    {
        // One added in this unit of work and not saved yet is in no query; one removed in it frees its source.
        var tracked = _context.ChangeTracker.Entries<Invoice>().FirstOrDefault(e => e.Entity.SourceKey == sourceKey && e.State != EntityState.Deleted);
        if (tracked is not null)
        {
            return tracked.Entity;
        }

        var found = await _context.Set<Invoice>().AsNoTracking().SingleOrDefaultAsync(i => i.SourceKey == sourceKey, cancellationToken).ConfigureAwait(false);
        return found is null || _context.ChangeTracker.Entries<Invoice>().Any(e => e.Entity.Id == found.Id && e.State == EntityState.Deleted) ? null : found;
    }

    /// <inheritdoc />
    public async Task<CreditFigures> GetCreditFiguresAsync(Guid customerCompanyId, string currency, CancellationToken cancellationToken)
    {
        var confirmed = _context.Set<Invoice>().Where(i => i.CustomerCompanyId == customerCompanyId && i.DocumentType == DocumentTypes.Invoice && i.Status == InvoiceStatuses.Confirmed);
        var inCurrency = confirmed.Where(i => i.Currency == currency);

        // The definitions of Invoice.IsUnpaid and Invoice.Outstanding, as the database can read them (PRD L2, CL3).
        var open = await inCurrency
            .Where(static i => (i.PaymentState == PaymentStates.Unpaid || i.PaymentState == PaymentStates.PartlyPaid) && i.GrandTotal + i.CreditedTotal - (i.PaidAmount ?? 0m) > 0m)
            .SumAsync(static i => i.GrandTotal + i.CreditedTotal - (i.PaidAmount ?? 0m), cancellationToken).ConfigureAwait(false);
        var unknown = await inCurrency.Where(static i => i.PaymentState == null).SumAsync(static i => i.GrandTotal + i.CreditedTotal, cancellationToken).ConfigureAwait(false);
        var other = await confirmed.AnyAsync(i => i.Currency != currency, cancellationToken).ConfigureAwait(false);
        return new CreditFigures(open ?? 0m, unknown ?? 0m, other);
    }

    /// <inheritdoc />
    public Task<Invoice?> GetCreditNoteAsync(Guid id, CancellationToken cancellationToken) => Full.SingleOrDefaultAsync(i => i.Id == id && i.DocumentType == DocumentTypes.CreditNote, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Invoice>> ListConfirmedCreditNotesAsync(Guid invoiceId, CancellationToken cancellationToken)
        => await Full.AsNoTracking().Where(i => i.CorrectsInvoiceId == invoiceId && i.Status == InvoiceStatuses.Confirmed).OrderBy(static i => i.ConfirmedAt).ThenBy(static i => i.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, string>> GetDocumentNumbersAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.ToList();
        return await _context.Set<Invoice>().AsNoTracking().Where(i => wanted.Contains(i.Id) && i.DocumentNumber != null).ToDictionaryAsync(static i => i.Id, static i => i.DocumentNumber!, cancellationToken).ConfigureAwait(false);
    }

    private IQueryable<Invoice> Confirmed(string documentType)
        => _context.Set<Invoice>().Include(static i => i.VatRows).Include(static i => i.Instalments).AsNoTracking().Where(i => i.Status == InvoiceStatuses.Confirmed && i.DocumentType == documentType);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Invoice>> GetConfirmedAsync(IReadOnlyCollection<Guid> ids, string documentType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.ToList();
        return await Confirmed(documentType).Where(i => wanted.Contains(i.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Invoice>> ListConfirmedWithoutAccountingCurrencyAsync(Guid sellerId, CancellationToken cancellationToken)
        => await _context.Set<Invoice>().Where(i => i.SellerId == sellerId && i.Status == InvoiceStatuses.Confirmed && i.AccountingCurrency == null).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Invoice>> SearchConfirmedAsync(string documentNumber, int limit, string documentType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(documentNumber);
        return await Confirmed(documentType)
            .Where(i => i.DocumentNumber!.Contains(documentNumber))
            .OrderBy(static i => i.DocumentNumber).ThenBy(static i => i.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Invoice>> ListConfirmedByTaxPointAsync(DateOnly firstDay, DateOnly lastDay, int limit, Guid? after, string documentType, CancellationToken cancellationToken)
    {
        var query = Confirmed(documentType).Where(i => i.TaxPointDate >= firstDay && i.TaxPointDate <= lastDay);
        if (after is { } last)
        {
            var anchor = await _context.Set<Invoice>().AsNoTracking().Where(i => i.Id == last).Select(static i => new { i.TaxPointDate, i.Id }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (anchor is not null)
            {
                var (day, id) = (anchor.TaxPointDate, anchor.Id);
                query = query.Where(i => i.TaxPointDate > day || (i.TaxPointDate == day && i.Id.CompareTo(id) > 0));
            }
        }

        return await query.OrderBy(static i => i.TaxPointDate).ThenBy(static i => i.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    private IQueryable<Invoice> Filtered(InvoiceFilter filter)
    {
        var documentType = filter.DocumentType;
        var query = _context.Set<Invoice>().AsNoTracking().Where(i => i.DocumentType == documentType);
        if (filter.CorrectsInvoiceId is { } corrected)
        {
            query = query.Where(i => i.CorrectsInvoiceId == corrected);
        }

        if (filter.TaxPointFrom is { } taxFrom)
        {
            query = query.Where(i => i.TaxPointDate >= taxFrom);
        }

        if (filter.TaxPointTo is { } taxTo)
        {
            query = query.Where(i => i.TaxPointDate <= taxTo);
        }

        if (filter.SellerId is { } seller)
        {
            query = query.Where(i => i.SellerId == seller);
        }

        if (filter.CustomerCompanyId is { } customer)
        {
            query = query.Where(i => i.CustomerCompanyId == customer);
        }

        if (filter.Status is { } status)
        {
            query = query.Where(i => i.Status == status);
        }

        if (filter.IssuedFrom is { } from)
        {
            query = query.Where(i => i.IssueDate >= from);
        }

        if (filter.IssuedTo is { } to)
        {
            query = query.Where(i => i.IssueDate <= to);
        }

        if (filter.DocumentNumber is { } number)
        {
            query = query.Where(i => i.DocumentNumber != null && i.DocumentNumber.Contains(number));
        }

        if (filter.PaymentStates.Count > 0 || filter.DueFrom is not null || filter.DueTo is not null || filter.Unpaid || filter.OverdueOn is not null)
        {
            query = query.Where(static i => i.Status == InvoiceStatuses.Confirmed);
        }

        if (filter.PaymentStates.Count > 0)
        {
            var states = filter.PaymentStates.Where(static s => s != PaymentStates.Unknown).ToList();
            var unknown = filter.PaymentStates.Contains(PaymentStates.Unknown);
            query = query.Where(i => (unknown && i.PaymentState == null) || (i.PaymentState != null && states.Contains(i.PaymentState)));
        }

        if (filter.DueFrom is { } dueFrom)
        {
            query = query.Where(i => i.DueDate >= dueFrom);
        }

        if (filter.DueTo is { } dueTo)
        {
            query = query.Where(i => i.DueDate <= dueTo);
        }

        // The definitions of Invoice.IsUnpaid and Invoice.IsOverdue, as the database can read them (PRD L3).
        if (filter.Unpaid || filter.OverdueOn is not null)
        {
            query = query.Where(static i => (i.PaymentState == PaymentStates.Unpaid || i.PaymentState == PaymentStates.PartlyPaid) && i.GrandTotal + i.CreditedTotal - (i.PaidAmount ?? 0m) > 0m);
        }

        if (filter.OverdueOn is { } day)
        {
            // Of an invoice in instalments, what is dated before the day must exceed what is paid (PRD IP4).
            query = query.Where(i => i.Instalments.Any() ? i.Instalments.Where(x => x.DueDate < day).Sum(x => x.Amount) > (i.PaidAmount ?? 0m) : i.DueDate < day);
        }

        return query;
    }

    /// <inheritdoc />
    public async Task<InvoicePage> ListAsync(int limit, InvoicePosition? after, InvoiceFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var items = Filtered(filter);
        if (after is not null)
        {
            var (at, id, due) = (after.CreatedAt, after.Id, after.DueDate);
            items = filter.Order switch
            {
                InvoiceOrder.DueDate => items.Where(i => i.DueDate > due || (i.DueDate == due && i.Id.CompareTo(id) > 0)),
                InvoiceOrder.DueDateDescending => items.Where(i => i.DueDate < due || (i.DueDate == due && i.Id.CompareTo(id) < 0)),
                _ => items.Where(i => i.CreatedAt < at || (i.CreatedAt == at && i.Id.CompareTo(id) < 0)),
            };
        }

        var ordered = filter.Order switch
        {
            InvoiceOrder.DueDate => items.OrderBy(static i => i.DueDate).ThenBy(static i => i.Id),
            InvoiceOrder.DueDateDescending => items.OrderByDescending(static i => i.DueDate).ThenByDescending(static i => i.Id),
            _ => items.OrderByDescending(static i => i.CreatedAt).ThenByDescending(static i => i.Id),
        };
        var rows = await ordered.Include(static i => i.Instalments).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new InvoicePage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(InvoiceFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return Filtered(filter).CountAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> ListAwaitingPaymentStateAsync(int limit, Guid? after, CancellationToken cancellationToken)
        => await _context.Set<Invoice>()
            .Where(i => i.DocumentType == DocumentTypes.Invoice && i.Status == InvoiceStatuses.Confirmed && i.PaymentState == null && i.PaymentStateVersion == 0 && (after == null || i.Id > after))
            .OrderBy(static i => i.Id).Take(limit).Select(static i => i.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<Guid?> FindByLegacyIdAsync(string legacyId, string documentType, CancellationToken cancellationToken)
        => await _context.Set<Invoice>().AsNoTracking().Where(i => i.LegacyId == legacyId && i.DocumentType == documentType).Select(static i => (Guid?)i.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<bool> DocumentNumberExistsAsync(Guid sellerId, string documentNumber, CancellationToken cancellationToken)
        => _context.Set<Invoice>().AnyAsync(i => i.SellerId == sellerId && i.DocumentNumber == documentNumber, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Invoice>> ListLegacyAsync(int limit, Guid? after, CancellationToken cancellationToken)
    {
        var query = Full.AsNoTracking().Where(i => i.LegacyNumber);
        if (after is { } last)
        {
            query = query.Where(i => i.Id.CompareTo(last) > 0);
        }

        return await query.OrderBy(static i => i.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Add(Invoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        _context.Set<Invoice>().Add(invoice);
    }

    /// <inheritdoc />
    public void Discard(Invoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        foreach (var entry in _context.ChangeTracker.Entries().Where(e => e.State == EntityState.Added && (e.Entity == invoice || e.Entity is InvoiceLine { } l && l.InvoiceId == invoice.Id || e.Entity is InvoiceVatRow { } r && r.InvoiceId == invoice.Id || e.Entity is InvoiceInstalment { } x && x.InvoiceId == invoice.Id)).ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    /// <inheritdoc />
    public void AddLine(InvoiceLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        _context.Set<InvoiceLine>().Add(line);
    }

    /// <inheritdoc />
    public void RemoveLine(InvoiceLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        _context.Set<InvoiceLine>().Remove(line);
    }

    /// <inheritdoc />
    public void AddInstalment(InvoiceInstalment instalment)
    {
        ArgumentNullException.ThrowIfNull(instalment);
        _context.Set<InvoiceInstalment>().Add(instalment);
    }

    /// <inheritdoc />
    public void RemoveInstalment(InvoiceInstalment instalment)
    {
        ArgumentNullException.ThrowIfNull(instalment);
        _context.Set<InvoiceInstalment>().Remove(instalment);
    }

    /// <inheritdoc />
    public void AddVatRow(InvoiceVatRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        _context.Set<InvoiceVatRow>().Add(row);
    }

    /// <inheritdoc />
    public void RemoveVatRow(InvoiceVatRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        _context.Set<InvoiceVatRow>().Remove(row);
    }

    /// <inheritdoc />
    public void Remove(Invoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        _context.Set<Invoice>().Remove(invoice);
    }
}

/// <summary>Reads and adds sellers through the application's context.</summary>
public sealed class EfSellerStore : ISellerStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfSellerStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    private IQueryable<Seller> Full => _context.Set<Seller>().Include(static s => s.BankAccounts).Include(static s => s.Series);

    /// <inheritdoc />
    public Task<Seller?> GetAsync(Guid id, CancellationToken cancellationToken) => Full.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<Guid?> FindByCompanyAsync(Guid companyId, CancellationToken cancellationToken)
        => await _context.Set<Seller>().AsNoTracking().Where(s => s.CompanyId == companyId).Select(static s => (Guid?)s.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Seller>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken)
        => await Full.AsNoTracking().Where(s => includeDeactivated || s.Status == MasterStatuses.Active).OrderBy(static s => s.CreatedAt).ThenBy(static s => s.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(Seller seller)
    {
        ArgumentNullException.ThrowIfNull(seller);
        _context.Set<Seller>().Add(seller);
    }

    /// <inheritdoc />
    public void AddBankAccount(SellerBankAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        _context.Set<SellerBankAccount>().Add(account);
    }

    /// <inheritdoc />
    public void RemoveBankAccount(SellerBankAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        _context.Set<SellerBankAccount>().Remove(account);
    }

    /// <inheritdoc />
    public void AddSeries(NumberSeries series)
    {
        ArgumentNullException.ThrowIfNull(series);
        _context.Set<NumberSeries>().Add(series);
    }

    /// <inheritdoc />
    public async Task WholeAsync(Func<Task> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);

        // Inside a transaction of the caller there is nothing to add, and the in-memory provider (tests) has none.
        if (_context.Database.CurrentTransaction is not null || _context.Database.ProviderName?.Contains("InMemory", StringComparison.Ordinal) == true)
        {
            await work().ConfigureAwait(false);
            return;
        }

        Exception? first = null;
        await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            // The work changes tracked entities and cannot be run a second time. A transient failure, which the strategy would repeat, is answered as one: nothing was saved, and the client may ask again.
            if (first is not null)
            {
                throw new EolentUnavailableException("The write failed and cannot be repeated within the same request.", first);
            }

            try
            {
                await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await work().ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                first = exception;
                throw;
            }
        }).ConfigureAwait(false);
    }
}

/// <summary>Reads and adds tax rates through the application's context.</summary>
public sealed class EfTaxRateStore : ITaxRateStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfTaxRateStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public Task<TaxRate?> GetAsync(Guid id, CancellationToken cancellationToken) => _context.Set<TaxRate>().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TaxRate>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.ToList();
        return await _context.Set<TaxRate>().AsNoTracking().Where(r => wanted.Contains(r.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<TaxRate?> FindByLegacyIdAsync(string legacyId, CancellationToken cancellationToken)
        => _context.Set<TaxRate>().SingleOrDefaultAsync(r => r.LegacyId == legacyId, cancellationToken);

    /// <inheritdoc />
    public async Task<Guid?> FindByNameAsync(string name, CancellationToken cancellationToken)
        => await _context.Set<TaxRate>().AsNoTracking().Where(r => r.Name == name).Select(static r => (Guid?)r.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TaxRate>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken)
        => await _context.Set<TaxRate>().AsNoTracking().Where(r => includeDeactivated || r.Status == MasterStatuses.Active).OrderBy(static r => r.RatePercent).ThenBy(static r => r.Name).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(TaxRate taxRate)
    {
        ArgumentNullException.ThrowIfNull(taxRate);
        _context.Set<TaxRate>().Add(taxRate);
    }
}

/// <summary>Reads and adds the catalog through the application's context.</summary>
public sealed class EfCatalogStore : ICatalogStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfCatalogStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public Task<Unit?> GetUnitAsync(Guid id, CancellationToken cancellationToken) => _context.Set<Unit>().SingleOrDefaultAsync(u => u.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Unit>> ListUnitsAsync(bool includeDeactivated, CancellationToken cancellationToken)
        => await _context.Set<Unit>().AsNoTracking().Where(u => includeDeactivated || u.Status == MasterStatuses.Active).OrderBy(static u => u.Name).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<Guid?> FindUnitByNameAsync(string name, CancellationToken cancellationToken)
        => await _context.Set<Unit>().AsNoTracking().Where(u => u.Name == name).Select(static u => (Guid?)u.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<int> CountActiveProductsOfUnitAsync(Guid unitId, CancellationToken cancellationToken)
        => _context.Set<Product>().CountAsync(p => p.UnitId == unitId && p.Status == MasterStatuses.Active, cancellationToken);

    /// <inheritdoc />
    public Task<Product?> GetProductAsync(Guid id, CancellationToken cancellationToken) => _context.Set<Product>().SingleOrDefaultAsync(p => p.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Product>> ListProductsAsync(bool includeDeactivated, string? text, int limit, CancellationToken cancellationToken)
    {
        var query = _context.Set<Product>().AsNoTracking().Where(p => includeDeactivated || p.Status == MasterStatuses.Active);
        if (!string.IsNullOrWhiteSpace(text))
        {
            var needle = text.Trim().ToLowerInvariant();
#pragma warning disable CA1304, CA1311, CA1862 // ToLower() is what EF translates to the database's lower(); the comparison overloads do not translate.
            query = query.Where(p => p.Name.ToLower().Contains(needle) || (p.Sku != null && p.Sku.ToLower().Contains(needle)));
#pragma warning restore CA1304, CA1311, CA1862
        }

        return await query.OrderBy(static p => p.Name).ThenBy(static p => p.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Guid?> FindProductByLegacyIdAsync(string legacyId, CancellationToken cancellationToken)
        => await _context.Set<Product>().AsNoTracking().Where(p => p.LegacyId == legacyId).Select(static p => (Guid?)p.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<Guid?> FindProductBySkuAsync(string sku, CancellationToken cancellationToken)
        => await _context.Set<Product>().AsNoTracking().Where(p => p.Sku == sku).Select(static p => (Guid?)p.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<(string Name, Guid Id)>> FindUnitsByNamesAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken)
    {
        // Lower case in the database, so that the match does not depend on its collation.
#pragma warning disable CA1304, CA1311, CA1862 // translated to LOWER()
        var found = await _context.Set<Unit>().AsNoTracking().Where(r => names.Contains(r.Name.ToLower())).Select(static r => new { r.Name, r.Id }).ToListAsync(cancellationToken).ConfigureAwait(false);
#pragma warning restore CA1304, CA1311, CA1862
        return [.. found.Select(static r => (r.Name, r.Id))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(string Sku, Guid Id)>> FindProductsBySkusAsync(IReadOnlyCollection<string> skus, CancellationToken cancellationToken)
    {
        // Lower case in the database, so that the match does not depend on its collation.
#pragma warning disable CA1304, CA1311, CA1862 // translated to LOWER()
        var found = await _context.Set<Product>().AsNoTracking().Where(r => r.Sku != null && skus.Contains(r.Sku!.ToLower())).Select(static r => new { r.Sku, r.Id }).ToListAsync(cancellationToken).ConfigureAwait(false);
#pragma warning restore CA1304, CA1311, CA1862
        return [.. found.Select(static r => (r.Sku!, r.Id))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(string Name, Guid Id)>> FindPriceListsByNamesAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken)
    {
        // Lower case in the database, so that the match does not depend on its collation.
#pragma warning disable CA1304, CA1311, CA1862 // translated to LOWER()
        var found = await _context.Set<PriceList>().AsNoTracking().Where(r => names.Contains(r.Name.ToLower())).Select(static r => new { r.Name, r.Id }).ToListAsync(cancellationToken).ConfigureAwait(false);
#pragma warning restore CA1304, CA1311, CA1862
        return [.. found.Select(static r => (r.Name, r.Id))];
    }

    /// <inheritdoc />
    public Task<CustomerGroup?> GetGroupAsync(Guid id, CancellationToken cancellationToken) => _context.Set<CustomerGroup>().SingleOrDefaultAsync(g => g.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CustomerGroup>> ListGroupsAsync(bool includeDeactivated, CancellationToken cancellationToken)
        => await _context.Set<CustomerGroup>().AsNoTracking().Where(g => includeDeactivated || g.Status == MasterStatuses.Active).OrderBy(static g => g.Name).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<Guid?> FindGroupByNameAsync(string name, CancellationToken cancellationToken)
        => await _context.Set<CustomerGroup>().AsNoTracking().Where(g => g.Name == name).Select(static g => (Guid?)g.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> GroupIsUsedAsync(Guid groupId, CancellationToken cancellationToken)
        => await _context.Set<CustomerSetting>().AnyAsync(s => s.CustomerGroupId == groupId, cancellationToken).ConfigureAwait(false)
            || await _context.Set<PriceList>().AnyAsync(l => l.CustomerGroupId == groupId, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<CustomerSetting?> GetSettingsAsync(Guid customerCompanyId, CancellationToken cancellationToken)
        => _context.Set<CustomerSetting>().SingleOrDefaultAsync(s => s.CustomerCompanyId == customerCompanyId, cancellationToken);

    /// <inheritdoc />
    public Task<PriceList?> GetPriceListAsync(Guid id, CancellationToken cancellationToken) => _context.Set<PriceList>().SingleOrDefaultAsync(l => l.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PriceList>> ListPriceListsAsync(bool includeDeactivated, CancellationToken cancellationToken)
        => await _context.Set<PriceList>().AsNoTracking().Where(l => includeDeactivated || l.Status == MasterStatuses.Active).OrderBy(static l => l.Name).ThenBy(static l => l.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<bool> PriceListHasPricesAsync(Guid priceListId, CancellationToken cancellationToken) => _context.Set<ProductPrice>().AnyAsync(p => p.PriceListId == priceListId, cancellationToken);

    /// <inheritdoc />
    public Task<ProductPrice?> GetPriceAsync(Guid id, CancellationToken cancellationToken) => _context.Set<ProductPrice>().SingleOrDefaultAsync(p => p.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProductPrice>> ListPricesAsync(Guid priceListId, CancellationToken cancellationToken)
        => await _context.Set<ProductPrice>().AsNoTracking().Where(p => p.PriceListId == priceListId).OrderBy(static p => p.ProductId).ThenBy(static p => p.CurrencyKey).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<Guid?> FindPriceAsync(Guid priceListId, Guid productId, string currencyKey, CancellationToken cancellationToken)
        => await _context.Set<ProductPrice>().AsNoTracking().Where(p => p.PriceListId == priceListId && p.ProductId == productId && p.CurrencyKey == currencyKey).Select(static p => (Guid?)p.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<(ProductPrice Price, PriceList List)>> ListPricesOfProductAsync(Guid productId, CancellationToken cancellationToken)
    {
        var rows = await (from price in _context.Set<ProductPrice>().AsNoTracking()
                          join list in _context.Set<PriceList>().AsNoTracking() on price.PriceListId equals list.Id
                          where price.ProductId == productId
                          select new { price, list }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(static r => (r.price, r.list))];
    }

    /// <inheritdoc />
    public void Add(Unit unit) => _context.Set<Unit>().Add(unit);

    /// <inheritdoc />
    public void Add(Product product) => _context.Set<Product>().Add(product);

    /// <inheritdoc />
    public void Add(CustomerGroup group) => _context.Set<CustomerGroup>().Add(group);

    /// <inheritdoc />
    public void Add(CustomerSetting settings) => _context.Set<CustomerSetting>().Add(settings);

    /// <inheritdoc />
    public void Add(PriceList list) => _context.Set<PriceList>().Add(list);

    /// <inheritdoc />
    public void Add(ProductPrice price) => _context.Set<ProductPrice>().Add(price);

    /// <inheritdoc />
    public void Remove(PriceList list) => _context.Set<PriceList>().Remove(list);

    /// <inheritdoc />
    public void Remove(ProductPrice price) => _context.Set<ProductPrice>().Remove(price);
}

/// <summary>Reads and writes the print links: a link is found by the hash of its secret without a tenant, and consumed by one conditional statement.</summary>
public sealed class EfPrintLinkStore : IPrintLinkStore
{
    private static readonly object InMemoryLock = new();
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfPrintLinkStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    private bool InMemory => _context.Database.ProviderName?.Contains("InMemory", StringComparison.Ordinal) == true;

    /// <inheritdoc />
    public void Add(PrintLink link)
    {
        ArgumentNullException.ThrowIfNull(link);
        _context.Set<PrintLink>().Add(link);
    }

    /// <inheritdoc />
    public async Task<PrintLink?> FindByHashAsync(byte[] tokenHash, CancellationToken cancellationToken)
        => await _context.Set<PrintLink>().AsNoTracking().FirstOrDefaultAsync(l => l.TokenHash == tokenHash, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> TryConsumeAsync(Guid id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (InMemory)
        {
            // The in-memory provider (tests) has no conditional update: the check and the set are one step under a lock.
            lock (InMemoryLock)
            {
                var link = _context.Set<PrintLink>().FirstOrDefault(l => l.Id == id);
                if (link is null || link.UsedAt is not null || link.ExpiresAt <= now)
                {
                    return false;
                }

                link.UsedAt = now;
                _context.SaveChanges();
                return true;
            }
        }

        // One statement: it sets UsedAt only where the link is unused and valid, and says how many rows it changed, so of two requests at once exactly one gets 1.
        var changed = await _context.Set<PrintLink>().Where(l => l.Id == id && l.UsedAt == null && l.ExpiresAt > now)
            .ExecuteUpdateAsync(set => set.SetProperty(static l => l.UsedAt, now), cancellationToken).ConfigureAwait(false);
        return changed == 1;
    }

    /// <inheritdoc />
    public async Task PurgeAsync(DateTimeOffset before, CancellationToken cancellationToken)
    {
        if (!InMemory)
        {
            await _context.Set<PrintLink>().Where(l => l.ExpiresAt < before).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Reads and writes the traces of sending.</summary>
public sealed class EfInvoiceSendStore : IInvoiceSendStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfInvoiceSendStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public void Add(InvoiceSend send) => _context.Set<InvoiceSend>().Add(send);

    /// <inheritdoc />
    public Task<InvoiceSend?> GetAsync(Guid id, CancellationToken cancellationToken) => _context.Set<InvoiceSend>().FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<SendPage> ListAsync(Guid? invoiceId, string? recipient, int limit, SendPosition? after, CancellationToken cancellationToken)
    {
        var items = _context.Set<InvoiceSend>().AsNoTracking();
        if (invoiceId is { } document)
        {
            items = items.Where(s => s.InvoiceId == document);
        }

        if (recipient is not null)
        {
            // Stored between line breaks, so only a whole address matches; both sides in lower case, so that the databases agree.
            var wanted = InvoiceSend.Join([recipient.ToLowerInvariant()]);
#pragma warning disable CA1304, CA1311, CA1862 // Translated to the lower function of the database.
            items = items.Where(s => s.Recipients != null && s.Recipients.ToLower().Contains(wanted));
#pragma warning restore CA1304, CA1311, CA1862
        }

        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(s => s.CreatedAt < at || (s.CreatedAt == at && s.Id.CompareTo(id) < 0));
        }

        var rows = await items.OrderByDescending(static s => s.CreatedAt).ThenByDescending(static s => s.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new SendPage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<InvoiceSend>> ListWithRecipientsAsync(Guid customerCompanyId, CancellationToken cancellationToken)
        => await _context.Set<InvoiceSend>()
            .Where(s => s.Recipients != null && _context.Set<Invoice>().Any(i => i.Id == s.InvoiceId && i.CustomerCompanyId == customerCompanyId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
}

/// <summary>The stored PDF files in the module's database (PRD IS3).</summary>
public sealed class EfIssuedFileStore : IIssuedFileStore
{
    // The literal cannot be in a value of the JSON, which writes a quote of a text as an escape.
    private const string VersionMember = "\"version\":";

    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfIssuedFileStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    private IQueryable<Invoice> Confirmed => _context.Set<Invoice>().Where(static i => i.Status == InvoiceStatuses.Confirmed);

    private IQueryable<Invoice> WithoutCopy => Confirmed.Where(static i => i.Snapshot != null && !i.Snapshot.Contains(VersionMember));

    private IQueryable<Invoice> WithoutFile => Confirmed.Where(i => !_context.Set<IssuedFile>().Any(f => f.DocumentId == i.Id));

    /// <inheritdoc />
    public Task<IssuedFile?> FindAsync(Guid documentId, CancellationToken cancellationToken) => _context.Set<IssuedFile>().AsNoTracking().FirstOrDefaultAsync(f => f.DocumentId == documentId, cancellationToken);

    /// <inheritdoc />
    public void Add(IssuedFile file) => _context.Set<IssuedFile>().Add(file);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Invoice>> ListWithoutCopyAsync(int limit, CancellationToken cancellationToken)
        => await WithoutCopy.Include(static i => i.Lines).OrderBy(static i => i.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> ListWithoutFileAsync(int limit, CancellationToken cancellationToken)
        => await WithoutFile.OrderBy(static i => i.Id).Select(static i => i.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<int> CountRemainingAsync(bool files, CancellationToken cancellationToken)
        => files
            ? Confirmed.CountAsync(i => (i.Snapshot != null && !i.Snapshot.Contains(VersionMember)) || !_context.Set<IssuedFile>().Any(f => f.DocumentId == i.Id), cancellationToken)
            : WithoutCopy.CountAsync(cancellationToken);

    /// <inheritdoc />
    public Task<Invoice?> GetDocumentAsync(Guid documentId, CancellationToken cancellationToken)
        => Confirmed.AsNoTracking().Include(static i => i.Lines).Include(static i => i.VatRows).Include(static i => i.Instalments).AsSplitQuery().FirstOrDefaultAsync(i => i.Id == documentId, cancellationToken);
}
