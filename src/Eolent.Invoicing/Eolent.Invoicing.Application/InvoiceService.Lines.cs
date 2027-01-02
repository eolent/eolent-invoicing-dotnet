using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Validation;

namespace Eolent.Invoicing.Application;

/// <summary>A draft saved whole, its header with its lines (PRD I16). The rules of a line are those of the operations on one line.</summary>
public sealed partial class InvoiceService
{
    /// <summary>The most lines a whole save takes unless the application sets another limit.</summary>
    public const int DefaultMaxLines = 500;

    /// <summary>The highest limit an application can set.</summary>
    public const int HighestMaxLines = 2000;

    private static readonly string[] LineNames = ["narration", "quantity", "unitPrice", "lineTotal", "taxRateId", "productId", "discountPercent"];
    private static readonly string[] LineNumbers = ["quantity", "unitPrice", "lineTotal", "discountPercent"];

    // One line of the request after its shape was checked.
    private sealed record SentLine(int Index, InvoiceLine? Kept, Patch Values, CreateLine Request);

    /// <summary>Creates a draft with its lines in one unit of work (PRD I16): all or nothing, every refusal at once.</summary>
    public async Task<Invoice> CreateWithLinesAsync(CreateInvoice request, IReadOnlyList<JsonElement> lines, int maxLines, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(lines);
        var problems = new List<ValidationItem>();
        var sent = ReadLines(null, lines, maxLines, problems);
        Invoice? invoice = null;
        try
        {
            invoice = await BuildDraftAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (EolentValidationException error)
        {
            problems.AddRange(error.Items);
        }

        Refuse(problems);
        _store.Add(invoice!);
        await SetLinesAsync(invoice!, sent, invoice!.TaxPointDate, invoice.Currency, cancellationToken).ConfigureAwait(false);
        Publish(Created, invoice);
        await _unit.CommitCheckedAsync(cancellationToken).ConfigureAwait(false);
        return invoice;
    }

    /// <summary>
    /// Changes the header of a draft and replaces its lines in one unit of work (PRD I16): a line with an id is that line, one without is new, one left out is deleted, and the order of the list is the order of the lines.
    /// The caller has already checked the precondition of the version.
    /// </summary>
    public async Task UpdateWithLinesAsync(Invoice invoice, Patch patch, IReadOnlyList<JsonElement> lines, int maxLines, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        ArgumentNullException.ThrowIfNull(patch);
        ArgumentNullException.ThrowIfNull(lines);
        RequireDraft(invoice);
        var problems = new List<ValidationItem>();
        var sent = ReadLines(invoice, lines, maxLines, problems);
        var (taxPoint, currency) = (invoice.TaxPointDate, invoice.Currency);
        try
        {
            await ChangeHeaderAsync(invoice, patch, true, cancellationToken).ConfigureAwait(false);
        }
        catch (EolentValidationException error)
        {
            problems.AddRange(error.Items);
        }

        Refuse(problems);
        await SetLinesAsync(invoice, sent, taxPoint, currency, cancellationToken).ConfigureAwait(false);
        await TouchAsync(invoice, cancellationToken).ConfigureAwait(false);
    }

    private static void Refuse(List<ValidationItem> problems)
    {
        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }
    }

    private static IEnumerable<ValidationItem> Under(int index, IEnumerable<ValidationItem> items)
    {
        var linePointer = FormattableString.Invariant($"/lines/{index}");
        return items.Select(i => new ValidationItem(i.Code, linePointer + i.BodyPath, i.Parameter, i.Arguments));
    }

    private static void RequireCount(IReadOnlyList<JsonElement> lines, int maxLines)
    {
        if (lines.Count > Math.Clamp(maxLines, 1, HighestMaxLines))
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.OutOfRange", "/lines")]);
        }
    }

    // The shape of every line: the types, the rules of a line that need no look at other records, and the identifiers.
    private static List<SentLine> ReadLines(Invoice? invoice, IReadOnlyList<JsonElement> lines, int maxLines, List<ValidationItem> problems)
    {
        RequireCount(lines, maxLines);
        var byId = invoice?.Lines.ToDictionary(static l => l.Id) ?? [];
        var ids = new List<(Guid Id, int Index)>();
        var sent = new List<SentLine>();
        var validator = new CreateLineValidator();
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            var linePointer = FormattableString.Invariant($"/lines/{index}");
            if (line.ValueKind != JsonValueKind.Object)
            {
                problems.Add(ValidationItem.Invalid(linePointer));
                continue;
            }

            InvoiceLine? kept = null;
            if (line.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null)
            {
                var isId = id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out _);
                var lineId = isId ? id.GetGuid() : Guid.Empty;
                if (isId)
                {
                    ids.Add((lineId, index));
                }

                if (!isId || !byId.TryGetValue(lineId, out kept))
                {
                    problems.Add(new ValidationItem("Eolent.Validation.UnknownValue", linePointer + "/id"));
                }
            }

            var values = Patch.Read(line, LineNames, null, LineNumbers);
            if (values.Problems.Count > 0)
            {
                problems.AddRange(Under(index, values.Problems));
                continue;
            }

            try
            {
                var request = new CreateLine(values.Id("taxRateId"), values.Get("narration"), values.Number("quantity"), values.Number("unitPrice"), values.Number("lineTotal"), values.Id("productId"), values.Number("discountPercent"));
                validator.Validate(request).ThrowIfInvalid();
                sent.Add(new SentLine(index, kept, values.Whole(LineNames), request));
            }
            catch (EolentValidationException error)
            {
                problems.AddRange(Under(index, error.Items));
            }
        }

        foreach (var same in ids.GroupBy(static i => i.Id).Where(static g => g.Count() > 1).SelectMany(static g => g))
        {
            var samePointer = FormattableString.Invariant($"/lines/{same.Index}/id");
            problems.Add(new ValidationItem("Eolent.Validation.Duplicate", samePointer));
        }

        return sent;
    }

    // The lines of the draft become the sent ones, under the header as it is now; taxPointBefore and currencyBefore are those the stored lines were written under.
    private async Task SetLinesAsync(Invoice invoice, List<SentLine> sent, DateOnly taxPointBefore, string currencyBefore, CancellationToken cancellationToken)
    {
        var before = invoice.Lines.Select(static l => l.Position).ToList();
        var staying = sent.Where(static s => s.Kept is not null).Select(static s => s.Kept!.Id).ToHashSet();
        foreach (var gone in invoice.Lines.Where(l => !staying.Contains(l.Id)).ToList())
        {
            invoice.Lines.Remove(gone);
            _store.RemoveLine(gone);
        }

        var problems = new List<ValidationItem>();
        var ordered = new List<InvoiceLine>(sent.Count);
        var added = new List<InvoiceLine>();
        foreach (var line in sent)
        {
            try
            {
                if (line.Kept is { } kept)
                {
                    await ChangeSentLineAsync(invoice, kept, line, taxPointBefore, currencyBefore, cancellationToken).ConfigureAwait(false);
                    ordered.Add(kept);
                }
                else
                {
                    var built = await BuildLineAsync(invoice, line.Request, false, cancellationToken).ConfigureAwait(false);
                    ordered.Add(built);
                    added.Add(built);
                }
            }
            catch (EolentValidationException error)
            {
                problems.AddRange(Under(line.Index, error.Items));
            }
        }

        Refuse(problems);
        Order(ordered, added, before);
        foreach (var line in added)
        {
            invoice.Lines.Add(line);
            _store.AddLine(line);
        }
    }

    private async Task ChangeSentLineAsync(Invoice invoice, InvoiceLine line, SentLine sent, DateOnly taxPointBefore, string currencyBefore, CancellationToken cancellationToken)
    {
        var values = sent.Values;
        var request = sent.Request;

        // A rate that stays is not asked for again (it may have been deactivated since), unless the tax point date it has to hold on moved.
        if (request.TaxRateId == line.TaxRateId && invoice.TaxPointDate == taxPointBefore)
        {
            values = values.Without("taxRateId");
        }

        // A price of the old currency says nothing in the new one: an agreed price, and one a price list gave, must be given anew.
        if (invoice.Currency != currencyBefore && request.UnitPrice is not null && request.UnitPrice == line.UnitPrice && request.ProductId == line.ProductId
            && (line.AgreedPrice || (await PriceAsync(invoice, request.ProductId, false, cancellationToken).ConfigureAwait(false) is null
                && await ActivePriceAsync(invoice.CustomerCompanyId, line.ProductId, taxPointBefore, currencyBefore, cancellationToken).ConfigureAwait(false) is { } old
                && old.UnitPrice == line.UnitPrice)))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Line.PriceRequired", "/unitPrice")]);
        }

        // A line is sent whole: without a quantity it has that of a new line.
        if (request.Quantity is null)
        {
            values = values.With("quantity", "1");
        }

        // Neither a price nor a total: the price list gives the price, as it does for a new line.
        if (request.UnitPrice is null && request.LineTotal is null)
        {
            var listed = await PriceAsync(invoice, request.ProductId, request.ProductId != line.ProductId, cancellationToken).ConfigureAwait(false)
                ?? throw new EolentValidationException([new ValidationItem("Invoicing.Line.PriceRequired", "/unitPrice")]);
            values = values.With("unitPrice", listed.UnitPrice.ToString(CultureInfo.InvariantCulture));
        }

        await ChangeLineAsync(invoice, line, values, cancellationToken).ConfigureAwait(false);
    }

    // Positions are unique in an invoice. When the kept lines stay in their order and new ones come last, nothing moves; otherwise every line gets a position no stored line has, so that no two rows collide while they are written.
    private static void Order(List<InvoiceLine> ordered, List<InvoiceLine> added, List<int> before)
    {
        var kept = ordered.Count - added.Count;
        var head = ordered.Take(kept).ToList();
        var last = before.Count == 0 ? 0 : before.Max();
        if (!head.Any(added.Contains) && head.Zip(head.Skip(1)).All(static p => p.First.Position < p.Second.Position))
        {
            foreach (var line in ordered.Skip(kept))
            {
                line.Position = ++last;
            }

            return;
        }

        var position = before.Count == 0 || before.Min() > ordered.Count ? 0 : last;
        foreach (var line in ordered)
        {
            line.Position = ++position;
        }
    }
}
