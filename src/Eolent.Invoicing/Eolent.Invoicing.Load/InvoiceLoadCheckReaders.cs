using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Load;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.Load;

// How `load check` reads back what an invoice does not hold in a property of the same name (hub spec/load.md section 12.2): what it prints of the parties and of the bank account, and its lines, VAT rows and instalments.
internal static class InvoiceLoadCheckReaders
{
    public static Dictionary<string, Func<object, object?>> Stored()
    {
        var stored = new Dictionary<string, Func<object, object?>>(StringComparer.Ordinal);
        Party(stored, "seller", static copy => copy.Seller);
        Party(stored, "customer", static copy => copy.Customer);
        stored["bankName"] = static record => Copy(record)?.Bank?.Name;
        stored["bankIban"] = static record => Copy(record)?.Bank?.Iban;
        stored["bankSwift"] = static record => Copy(record)?.Bank?.Swift;
        stored["bankAccountNumber"] = static record => Copy(record)?.Bank?.AccountNumber;
        return stored;
    }

    public static IReadOnlyList<LoadPart> Parts() =>
    [
        Part("lines", ["quantity", "lineTotal"], static invoice => invoice.Lines.Select(static line => Item(("quantity", line.Quantity), ("lineTotal", line.LineTotal)))),
        Part("vatRows", ["base", "vat"], static invoice => invoice.VatRows.Select(static row => Item(("base", row.Base), ("vat", row.Vat)))),
        Part("instalments", ["amount"], static invoice => invoice.Instalments.Select(static instalment => Item(("amount", instalment.Amount)))),
    ];

    private static void Party(Dictionary<string, Func<object, object?>> stored, string prefix, Func<InvoiceSnapshot, PartySnapshot> party)
    {
        void Add(string name, Func<PartySnapshot, string?> read) => stored[prefix + name] = record => Copy(record) is { } copy ? read(party(copy)) : null;

        Add("Name", static p => p.Name);
        Add("RegistrationNumber", static p => p.RegistrationNumber);
        Add("TaxNumber", static p => p.TaxNumber);
        Add("Country", static p => p.Country);
        Add("Email", static p => p.Email);
        Add("AddressLine1", static p => p.Address?.Line1);
        Add("AddressLine2", static p => p.Address?.Line2);
        Add("City", static p => p.Address?.City);
        Add("PostalCode", static p => p.Address?.PostalCode);
    }

    private static InvoiceSnapshot? Copy(object record) => ((Invoice)record).Snapshot is { } text ? DocumentCopies.Read(text) : null;

    private static Dictionary<string, decimal?> Item(params (string Name, decimal Value)[] values) => values.ToDictionary(static v => v.Name, static v => (decimal?)v.Value, StringComparer.Ordinal);

    private static LoadPart Part(string field, IReadOnlyList<string> numbers, Func<Invoice, IEnumerable<IReadOnlyDictionary<string, decimal?>>> items)
        => new(field, numbers, async (services, ids, cancellationToken) =>
        {
            var invoices = services.GetRequiredService<IInvoiceStore>();
            var found = new Dictionary<Guid, IReadOnlyList<IReadOnlyDictionary<string, decimal?>>>();
            foreach (var id in ids)
            {
                var invoice = await invoices.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? await invoices.GetCreditNoteAsync(id, cancellationToken).ConfigureAwait(false);
                found[id] = invoice is null ? [] : [.. items(invoice)];
            }

            return found;
        });
}
