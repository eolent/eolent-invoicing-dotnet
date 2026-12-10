using System;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Invoicing.Contracts;

/// <summary>What is known about the payment of a confirmed invoice (PRD I15). Invoicing does not compute it.</summary>
public static class InvoicePaymentStates
{
    /// <summary>Nothing is paid.</summary>
    public const string Unpaid = "unpaid";

    /// <summary>A part is paid.</summary>
    public const string PartlyPaid = "partlyPaid";

    /// <summary>All is paid, or more than all.</summary>
    public const string Paid = "paid";
}

/// <summary>
/// The one write another module may do (PRD K3, hub ADR 0009 decision 7): the payment state of a confirmed invoice. The host grants it with <c>new InvoicingModule { AcceptsPaymentState = true }</c>.
/// </summary>
public interface IInvoicePaymentState
{
    /// <summary>
    /// Sets the payment state in the current tenant and publishes <c>invoicing.invoice.payment-state-changed</c>. An update whose version is not newer than the stored one changes nothing and returns false, so repeated and reordered calls are safe. Of two calls that run at the same time one may fail with a concurrency conflict: call again, as for any failed delivery.
    /// </summary>
    /// <param name="invoiceId">A confirmed invoice; a draft or an unknown id is not found.</param>
    /// <param name="state">One of <see cref="InvoicePaymentStates"/>.</param>
    /// <param name="paidAmount">The sum paid, in the invoice currency, with at most two decimals.</param>
    /// <param name="version">The caller's version of the state, 1 or more; only this orders updates.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="ArgumentException">The state is not one of the three, or the amount is negative or has more than two decimals.</exception>
    /// <exception cref="InvalidOperationException">The host has not granted the write.</exception>
    Task<bool> UpdateAsync(Guid invoiceId, string state, decimal paidAmount, long version, CancellationToken cancellationToken);
}

/// <summary>A seller as another module sees it (PRD K4).</summary>
/// <param name="Id">The identifier.</param>
/// <param name="AccountingCurrency">The accounting currency.</param>
/// <param name="IsActive">Whether the seller is active.</param>
public sealed record SellerInfo(Guid Id, string AccountingCurrency, bool IsActive);

/// <summary>The lookup of sellers other modules use (PRD K4).</summary>
public interface ISellerLookup
{
    /// <summary>One seller by id, or null when the current tenant has none.</summary>
    Task<SellerInfo?> GetAsync(Guid id, CancellationToken cancellationToken);
}
