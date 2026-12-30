using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Invoicing.Contracts;

/// <summary>Where an invoice came from (PRD O1, O5): a record of another module.</summary>
/// <param name="Module">The name of the calling module, at most 100 characters.</param>
/// <param name="Type">The kind of the record, for example <c>order</c>, at most 100 characters.</param>
/// <param name="Id">The identifier of the record in that module, at most 100 characters.</param>
/// <param name="Label">What a user reads, for example the order number, at most 255 characters. It must not name a person.</param>
public sealed record InvoiceSource(string Module, string Type, string Id, string? Label = null);

/// <summary>One line of a draft another module asks for (PRD O1): a unit price, or a typed total.</summary>
/// <param name="Narration">What is sold, in words.</param>
/// <param name="Quantity">The quantity, not zero, up to four decimals.</param>
/// <param name="TaxRateId">The tax rate.</param>
/// <param name="UnitPrice">The price of one unit.</param>
/// <param name="LineTotal">A typed total, used only when there is no unit price.</param>
/// <param name="ProductId">The product.</param>
/// <param name="AgreedPrice">The unit price is agreed in the source (PRD O4): it is required, the price lists do not replace it, and it is kept until a user changes it.</param>
/// <param name="DiscountPercent">The line discount, 0 to 100 with up to two decimals; only on a line with a unit price (PRD DC1, DC6).</param>
public sealed record SourcedInvoiceLine(string Narration, decimal Quantity, Guid TaxRateId, decimal? UnitPrice = null, decimal? LineTotal = null, Guid? ProductId = null, bool AgreedPrice = false, decimal? DiscountPercent = null);

/// <summary>A draft invoice another module asks for (PRD O1). What is left out is defaulted as for a draft made in Invoicing.</summary>
/// <param name="Source">Where it comes from.</param>
/// <param name="SellerId">The seller.</param>
/// <param name="CustomerCompanyId">The Parties company that is the customer.</param>
/// <param name="Lines">At least one line.</param>
public sealed record SourcedInvoiceRequest(InvoiceSource Source, Guid SellerId, Guid CustomerCompanyId, IReadOnlyList<SourcedInvoiceLine> Lines)
{
    /// <summary>The currency; the seller's default when null.</summary>
    public string? Currency { get; init; }

    /// <summary>The rate to the accounting currency; required in another currency than the seller's accounting currency.</summary>
    public decimal? ConversionRate { get; init; }

    /// <summary>The issue date; today in UTC when null.</summary>
    public DateOnly? IssueDate { get; init; }

    /// <summary>The tax point date; the last day of the month before the issue date when null.</summary>
    public DateOnly? TaxPointDate { get; init; }

    /// <summary>The due date; the issue date plus the term when null.</summary>
    public DateOnly? DueDate { get; init; }

    /// <summary>The payment term in days.</summary>
    public int? PaymentTermDays { get; init; }

    /// <summary>How the invoice is paid.</summary>
    public string? PaymentMethod { get; init; }

    /// <summary>Whether the customer accounts for the VAT.</summary>
    public bool IsReverseCharge { get; init; }

    /// <summary>A bank account of the seller.</summary>
    public Guid? BankAccountId { get; init; }

    /// <summary>A note.</summary>
    public string? Note { get; init; }
}

/// <summary>The invoice of a source.</summary>
/// <param name="Id">The identifier.</param>
/// <param name="Status"><c>draft</c> or <c>confirmed</c>.</param>
/// <param name="DocumentNumber">The number; null for a draft.</param>
public sealed record SourcedInvoice(Guid Id, string Status, string? DocumentNumber);

/// <summary>
/// The draft invoice another module asks for in its own unit of work (PRD O1 to O6, hub ADR 0009 decision 8). The host grants the creation with <c>new InvoicingModule { AcceptsSourcedInvoices = true }</c>, and the
/// calling module checks its own permission for the current principal first. There is no HTTP operation.
/// </summary>
public interface ISourcedInvoices
{
    /// <summary>
    /// Creates a draft for a source in the current tenant, or returns the invoice the source already has, changing and publishing nothing whatever the other values are. It never commits: the caller's commit saves
    /// the draft, its event and the audit entries together with the caller's own changes, or nothing. Of two calls at once one commit fails with the unit of work's uniqueness violation; its repeat finds the winner's invoice.
    /// A refusal by a rule of Invoicing is the validation error of the same rule over HTTP: the caller must not commit then.
    /// </summary>
    /// <exception cref="InvalidOperationException">The host has not granted the write.</exception>
    Task<SourcedInvoice> CreateDraftAsync(SourcedInvoiceRequest request, CancellationToken cancellationToken);

    /// <summary>The invoice of a source in the current tenant, a draft included, or null.</summary>
    Task<SourcedInvoice?> FindBySourceAsync(string sourceModule, string sourceType, string sourceId, CancellationToken cancellationToken);
}
