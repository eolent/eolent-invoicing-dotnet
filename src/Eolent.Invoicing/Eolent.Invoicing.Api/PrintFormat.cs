using System;
using System.Globalization;

namespace Eolent.Invoicing.Api;

/// <summary>How the printed page and the PDF write numbers and dates.</summary>
internal static class PrintFormat
{
    internal static string Money(decimal amount) => amount.ToString("N2", CultureInfo.InvariantCulture).Replace(',', ' ');

    internal static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static string Percent(decimal percent) => percent.ToString("0.##", CultureInfo.InvariantCulture);

    internal static string Quantity(decimal quantity) => quantity.ToString("0.####", CultureInfo.InvariantCulture);

    internal static string Rate(decimal rate) => rate.ToString("0.######", CultureInfo.InvariantCulture);
}
