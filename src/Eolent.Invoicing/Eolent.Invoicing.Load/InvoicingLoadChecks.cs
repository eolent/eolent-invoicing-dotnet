using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Load;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.Load;

/// <summary>Where the old system holds its invoices or credit notes.</summary>
/// <param name="Table">The table (or view).</param>
/// <param name="KeyColumn">Its key.</param>
/// <param name="SellerColumn">The column that holds the key of the seller.</param>
/// <param name="SellerPrefix">What a legacy identifier of a seller begins with, <c>source:entry:</c>, as the mapping names the entry of the sellers.</param>
/// <param name="IssueDateColumn">The issue date.</param>
/// <param name="CurrencyColumn">The currency code.</param>
/// <param name="TotalColumn">The total with VAT, with the sign the module holds: negative on a credit note.</param>
public sealed record InvoicingSourceTable(string Table, string KeyColumn, string SellerColumn, string SellerPrefix, string IssueDateColumn, string CurrencyColumn, string TotalColumn);

/// <summary>The checks of a load of invoices: what the old tables total, and what was loaded, by seller, year of issue and currency.</summary>
public static class InvoicingLoadChecks
{
    /// <summary>Adds the check of the invoices. A row of the old table that was not loaded shows as a difference.</summary>
    public static IServiceCollection AddInvoiceSumCheck(this IServiceCollection services, InvoicingSourceTable source)
        => Add(services, "Invoicing.Invoices.GrandTotal", DocumentTypes.Invoice, source);

    /// <summary>Adds the check of the credit notes.</summary>
    public static IServiceCollection AddCreditNoteSumCheck(this IServiceCollection services, InvoicingSourceTable source)
        => Add(services, "Invoicing.CreditNotes.GrandTotal", DocumentTypes.CreditNote, source);

    private static IServiceCollection Add(IServiceCollection services, string id, string documentType, InvoicingSourceTable source)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(source);
        return services.AddEolentLoadCheck(id, async (provider, snapshot, cancellationToken) =>
        {
            var sums = new Dictionary<string, (decimal Source, decimal Target)>(StringComparer.Ordinal);
            var read = new LoadRead
            {
                From = source.Table,
                Columns = [.. new[] { source.KeyColumn, source.SellerColumn, source.IssueDateColumn, source.CurrencyColumn, source.TotalColumn }.Select(static c => new LoadColumn(null, c))],
                KeyLength = 1,
                IsSecret = static _ => false,
            };
            await foreach (var row in snapshot.ReadAsync(read, cancellationToken).ConfigureAwait(false))
            {
                var group = Group(source.SellerPrefix + Text(row[1]), Year(row[2]), Text(row[3]));
                var sum = sums.GetValueOrDefault(group);
                var amount = row[4] is null or LoadBadValue ? 0m : Convert.ToDecimal(row[4], CultureInfo.InvariantCulture);
                sums[group] = (sum.Source + amount, sum.Target);
            }

            foreach (var total in await provider.GetRequiredService<InvoicingLoading>().TotalsAsync(documentType, cancellationToken).ConfigureAwait(false))
            {
                var group = Group(total.SellerLegacyId, total.Year.ToString(CultureInfo.InvariantCulture), total.Currency);
                var sum = sums.GetValueOrDefault(group);
                sums[group] = (sum.Source, sum.Target + total.GrandTotal);
            }

            return [.. sums.OrderBy(static s => s.Key, StringComparer.Ordinal).Select(static s => new LoadCheckSum(s.Key, s.Value.Source, s.Value.Target))];
        });
    }

    private static string Group(string seller, string year, string currency) => $"{seller} {year} {currency}";

    private static string Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;

    // A date comes as a date or as ISO text, both of which begin with the year.
    private static string Year(object? value) => value switch
    {
        DateTime date => date.Year.ToString(CultureInfo.InvariantCulture),
        DateTimeOffset date => date.Year.ToString(CultureInfo.InvariantCulture),
        DateOnly date => date.Year.ToString(CultureInfo.InvariantCulture),
        _ => Text(value) is { Length: >= 4 } text ? text[..4] : Text(value),
    };
}
