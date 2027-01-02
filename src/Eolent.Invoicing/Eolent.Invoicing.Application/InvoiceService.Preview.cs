using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;

namespace Eolent.Invoicing.Application;

/// <summary>The computed values of a line that is not saved (PRD I17); null for what cannot be computed yet.</summary>
/// <param name="UnitPrice">The unit price a save would store: the price list's where one applies.</param>
/// <param name="TaxRatePercent">The rate of the line in percent.</param>
/// <param name="LineTotal">The total of the line.</param>
/// <param name="DiscountAmount">What the line discount takes off.</param>
public sealed record DraftPreviewLine(decimal? UnitPrice, decimal? TaxRatePercent, decimal? LineTotal, decimal? DiscountAmount);

/// <summary>A VAT row of a preview of unsaved input; the accounting amounts are null while the conversion rate is not known.</summary>
public sealed record DraftPreviewVatRow(decimal RatePercent, decimal Base, decimal Vat, decimal Total, decimal? BaseAccounting, decimal? VatAccounting, decimal? TotalAccounting, decimal Discount);

/// <summary>What a preview of unsaved input answers (PRD I17). The totals are of the lines that have a total and a rate; they are null while the document discount is not valid.</summary>
public sealed record DraftPreview(decimal? Subtotal, decimal? TotalLines, decimal? GrandTotal, decimal? TotalLinesAccounting, decimal? GrandTotalAccounting, IReadOnlyList<DraftPreviewVatRow> VatRows, IReadOnlyList<DraftPreviewLine> Lines);

/// <summary>The preview of what is on the screen, computed as a save would compute it (PRD I17).</summary>
public sealed partial class InvoiceService
{
    private static readonly string[] PreviewNames = ["sellerId", "customerCompanyId", "issueDate", "currency", "taxPointDate", "discountPercent", "conversionRate"];
    private static readonly string[] PreviewNumbers = ["discountPercent", "conversionRate"];

    /// <summary>
    /// The totals of a draft as typed, saved nowhere: <paramref name="body"/> is the body of a create, with the <c>id</c> of the invoice for a saved one. Unfinished input is not an error; what cannot be read is.
    /// </summary>
    public async Task<DraftPreview> PreviewDraftAsync(JsonElement body, int maxLines, CancellationToken cancellationToken)
    {
        var header = Patch.Read(body, PreviewNames, null, PreviewNumbers);
        header.ThrowIfInvalid();

        // An empty text is a field not yet filled in.
        string? Text(string name) => header.Get(name) is { Length: > 0 } value ? value : null;
        Guid? Id(string name) => Text(name) is null ? null : header.Id(name);
        DateOnly? Date(string name) => Text(name) is null ? null : header.Date(name);

        Invoice? saved = null;
        if (body.TryGetProperty("id", out var given) && given.ValueKind != JsonValueKind.Null)
        {
            var id = given.ValueKind == JsonValueKind.String && Guid.TryParse(given.GetString(), out var parsed) ? parsed : throw EolentException.NotFound();
            saved = await GetRequiredAsync(id, cancellationToken).ConfigureAwait(false);
        }

        var lines = ReadPreviewLines(body, saved, maxLines);
        var sellerId = saved?.SellerId ?? Id("sellerId");
        var seller = sellerId is { } s ? await _sellers.GetAsync(s, cancellationToken).ConfigureAwait(false) : null;
        var issue = Date("issueDate") ?? saved?.IssueDate ?? Today;
        var taxPoint = Date("taxPointDate") ?? saved?.TaxPointDate ?? InvoicingRules.LastDayOfPreviousMonth(issue);
        var currency = Text("currency") ?? saved?.Currency ?? seller?.DefaultCurrency ?? string.Empty;
        var customer = Id("customerCompanyId") ?? saved?.CustomerCompanyId;
        var discount = header.Has("discountPercent") ? header.Number("discountPercent") ?? 0m : saved?.DiscountPercent ?? 0m;
        var context = new Invoice { CustomerCompanyId = customer ?? Guid.Empty, Currency = currency, TaxPointDate = taxPoint };

        var computed = new List<DraftPreviewLine>(lines.Count);
        foreach (var line in lines)
        {
            computed.Add(await PreviewLineAsync(context, saved, line, customer is not null, cancellationToken).ConfigureAwait(false));
        }

        decimal? rate = null;
        if (seller is not null && currency == seller.AccountingCurrency)
        {
            rate = 1m;
        }
        else if (header.Has("conversionRate"))
        {
            rate = header.Number("conversionRate");
        }
        else if (saved is not null && saved.Currency == currency && saved.AccountingCurrency == seller?.AccountingCurrency)
        {
            rate = saved.ConversionRate;
        }

        if (rate is not > 0m || rate > AmountLimits.ConversionRate)
        {
            rate = null;
        }

        if (!InvoicingRules.IsDiscount(discount))
        {
            return new DraftPreview(null, null, null, null, null, [], computed);
        }

        var totals = InvoiceCalculator.Calculate(
            computed.Where(static l => l.LineTotal is not null && l.TaxRatePercent is not null).Select(static l => (l.LineTotal!.Value, l.TaxRatePercent!.Value)),
            rate ?? 1m,
            discount);
        return new DraftPreview(
            totals.TotalLines + totals.Rows.Sum(static r => r.Discount),
            totals.TotalLines,
            totals.GrandTotal,
            rate is null ? null : totals.TotalLinesAccounting,
            rate is null ? null : totals.GrandTotalAccounting,
            [.. totals.Rows.Select(r => new DraftPreviewVatRow(r.RatePercent, r.Base, r.Vat, r.Total, rate is null ? null : r.BaseAccounting, rate is null ? null : r.VatAccounting, rate is null ? null : r.TotalAccounting, r.Discount))],
            computed);
    }

    // The lines of the body; without the property the lines of the saved invoice, which a save would leave.
    // On purpose (PRD I17) the preview does not report the refusals of a save, such as a product or a rate that is missing or inactive. An id that is not a line of the invoice, or that comes twice, is not unfinished input: it is refused as the save refuses it.
    // The name of the property is matched as a create matches it.
    private static List<(Guid? Id, Patch Values)> ReadPreviewLines(JsonElement body, Invoice? saved, int maxLines)
    {
        var found = body.EnumerateObject().Where(static p => p.Name.Equals("lines", StringComparison.OrdinalIgnoreCase)).Select(static p => (JsonElement?)p.Value).LastOrDefault();
        if (found is not { } given)
        {
            var stored = saved?.Lines.OrderBy(static l => l.Position).ToList() ?? [];
            return [.. stored.Select(static l => ((Guid?)l.Id, Patch.Read(
                JsonSerializer.SerializeToElement(new { quantity = l.Quantity, unitPrice = l.UnitPrice, lineTotal = l.UnitPrice is null ? l.LineTotal : (decimal?)null, taxRateId = l.TaxRateId, productId = l.ProductId, discountPercent = l.DiscountPercent }),
                LineNames, null, LineNumbers)))];
        }

        if (given.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        if (given.ValueKind != JsonValueKind.Array)
        {
            throw new EolentValidationException([ValidationItem.Invalid("/lines")]);
        }

        List<JsonElement> sent = [.. given.EnumerateArray()];
        RequireCount(sent, maxLines);
        var problems = new List<ValidationItem>();
        var lines = new List<(Guid? Id, Patch Values)>(sent.Count);
        var known = saved?.Lines.Select(static l => l.Id).ToHashSet() ?? [];
        var ids = new List<(Guid Id, int Index)>();
        for (var index = 0; index < sent.Count; index++)
        {
            var linePointer = FormattableString.Invariant($"/lines/{index}");
            if (sent[index].ValueKind != JsonValueKind.Object)
            {
                problems.Add(ValidationItem.Invalid(linePointer));
                continue;
            }

            Guid? id = null;
            if (sent[index].TryGetProperty("id", out var text) && text.ValueKind != JsonValueKind.Null)
            {
                id = text.ValueKind == JsonValueKind.String && Guid.TryParse(text.GetString(), out var parsed) ? parsed : null;
                if (id is not { } sentId || !known.Contains(sentId))
                {
                    problems.Add(new ValidationItem("Eolent.Validation.UnknownValue", linePointer + "/id"));
                }

                if (id is { } counted)
                {
                    ids.Add((counted, index));
                }
            }

            var values = Patch.Read(sent[index], LineNames, null, LineNumbers);
            problems.AddRange(Under(index, values.Problems));
            try
            {
                foreach (var name in LineNumbers)
                {
                    _ = values.Number(name);
                }

                _ = values.Get("taxRateId") is { Length: > 0 } ? values.Id("taxRateId") : null;
                _ = values.Get("productId") is { Length: > 0 } ? values.Id("productId") : null;
            }
            catch (EolentValidationException error)
            {
                problems.AddRange(Under(index, error.Items));
            }

            lines.Add((id, values));
        }

        foreach (var same in ids.GroupBy(static i => i.Id).Where(static g => g.Count() > 1).SelectMany(static g => g))
        {
            var samePointer = FormattableString.Invariant($"/lines/{same.Index}/id");
            problems.Add(new ValidationItem("Eolent.Validation.Duplicate", samePointer));
        }

        Refuse(problems);
        return lines;
    }

    // One line priced as a save prices it (ChangeLineAsync and BuildLineAsync): the price list first, then the price sent, then a typed total.
    private async Task<DraftPreviewLine> PreviewLineAsync(Invoice context, Invoice? saved, (Guid? Id, Patch Values) line, bool hasCustomer, CancellationToken cancellationToken)
    {
        var values = line.Values;
        var kept = saved?.Lines.SingleOrDefault(l => l.Id == line.Id);
        Guid? Id(string name) => values.Get(name) is { Length: > 0 } ? values.Id(name) : null;
        var product = Id("productId");
        var unitPrice = values.Number("unitPrice");
        var typed = values.Number("lineTotal");
        var quantity = values.Number("quantity") ?? 1m;
        var discount = values.Number("discountPercent") ?? 0m;

        decimal? percent = null;
        if (Id("taxRateId") is { } rateId)
        {
            percent = kept is not null && rateId == kept.TaxRateId && context.TaxPointDate == saved!.TaxPointDate
                ? kept.TaxRatePercent
                : (await _rates.GetAsync(rateId, cancellationToken).ConfigureAwait(false))?.RatePercent;
        }

        var agreed = kept is { AgreedPrice: true } && unitPrice == kept.UnitPrice && unitPrice is not null && product == kept.ProductId;
        if (!agreed && hasCustomer && InvoicingRules.IsCurrency(context.Currency))
        {
            unitPrice = (await PriceAsync(context, product, false, cancellationToken).ConfigureAwait(false))?.UnitPrice ?? unitPrice;
        }

        var valid = quantity != 0m && Math.Abs(quantity) <= AmountLimits.Quantity && decimal.Round(quantity, 4) == quantity && InvoicingRules.IsDiscount(discount);
        decimal? total = null;
        if (valid && unitPrice is { } price)
        {
            if (AmountLimits.Holds(price) && decimal.Round(price, 2) == price)
            {
                total = InvoiceCalculator.LineTotal(quantity, price, discount);
            }
        }
        else if (valid && discount == 0m && typed is { } given && decimal.Round(given, 2) == given)
        {
            total = given;
        }

        if (total is { } amount && !AmountLimits.Holds(amount))
        {
            total = null;
        }

        var takenOff = total is null ? (decimal?)null : unitPrice is { } unit ? InvoiceCalculator.LineTotal(quantity, unit) - total : 0m;
        return new DraftPreviewLine(unitPrice, percent, total, takenOff);
    }
}
