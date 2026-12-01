using System.Globalization;
using System.Text.RegularExpressions;

namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// Pulls the ordered quantity out of an order line ("3 Polo Shirt", "qty 3", "x3", "3 pcs", "3 packs") and keeps it apart from garment
/// measurements ("2.5m") and listing identity (size, colour, pack). A line with no quantity gives null, never a default of one. A line with
/// two different quantities, or a quantity outside 1..<see cref="MaxQuantity"/>, sets <see cref="Result.NeedsClarification"/> and nothing is
/// written. Pure: no database, no engine state.
/// </summary>
internal static class ProductQuantityParser
{
    public const int MaxQuantity = 999;

    /// <summary>A garment or fabric length as written: value and normalized unit ("m", "cm", "ft", "in", "yd").</summary>
    public sealed record Measurement(decimal Value, string Unit);

    public sealed record Result(int? OrderedQuantity, Measurement? Measurement, bool NeedsClarification);

    private static readonly RegexOptions Opts = RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex MeasurementRx = new(
        @"(?<![\p{L}\d.])(?<v>\d+(?:\.\d+)?)\s*(?<u>metres?|meters?|mtrs?|m|cm|feet|ft|inches|inch|yards?|yd)(?![\p{L}\d])", Opts);

    // A number is a quantity only when no digit or decimal point touches it: "2.5 pcs" and "2XL" never yield a quantity.
    private static readonly Regex[] QuantityRx =
    {
        new(@"(?<![\p{L}\d.,])(?:qty|quantity|x|×)\s*[:.]?\s*(?<n>\d+)(?![\d.,])", Opts),
        new(@"(?<![\p{L}\d.,])(?<n>\d+)\s*(?:x|×|pcs?|pieces?|packs?|nos?)(?![\p{L}\d])", Opts),
        // A bare number anywhere in the line: "3 Polo Shirt", "Order 3 Polo Shirt". Numeric sizes ("Jeans 32") read as quantities too; the caller must
        // drop a number that equals a listing's size before it writes.
        new(@"(?<![\p{L}\d.,])(?<n>\d+)(?![\d.,])(?![\p{L}\d])", Opts),
    };

    /// <param name="ignored">Numbers that are a listing's size or pack count in this line, so never a quantity.</param>
    public static Result Parse(string? text, IEnumerable<int>? ignored = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return new Result(null, null, false);

        Measurement? measurement = null;
        var rest = MeasurementRx.Replace(text, m =>
        {
            measurement ??= new Measurement(
                decimal.Parse(m.Groups["v"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture),
                NormalizeUnit(m.Groups["u"].Value));
            return " ";
        });

        var found = new HashSet<int>();
        foreach (var rx in QuantityRx)
            foreach (Match m in rx.Matches(rest))
                if (int.TryParse(m.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                    found.Add(n);
        if (ignored is not null) found.ExceptWith(ignored);

        if (found.Count == 0) return new Result(null, measurement, false);
        if (found.Count > 1) return new Result(null, measurement, true);

        var qty = found.Single();
        return qty is >= 1 and <= MaxQuantity
            ? new Result(qty, measurement, false)
            : new Result(null, measurement, true);
    }

    /// <summary>
    /// The quantity the line states when no drafted item carries it, else null. Only an unambiguous parse counts, and a number equal to a stated
    /// unit price is never a quantity. Known limit: an unpriced "Polo 500" reads as quantity 500. The caller then only asks; it writes nothing.
    /// </summary>
    public static int? UnmatchedQuantity(string? text, IEnumerable<int> draftQuantities, IEnumerable<decimal> statedPrices, IEnumerable<int>? ignored = null)
    {
        var drafts = draftQuantities.ToHashSet();
        if (drafts.Count == 0) return null;
        if (Parse(text, ignored).OrderedQuantity is not { } qty) return null;
        if (drafts.Contains(qty)) return null;
        return statedPrices.Any(p => p == qty) ? null : qty;
    }

    private static string NormalizeUnit(string unit) => unit.ToLowerInvariant() switch
    {
        "m" or "mtr" or "mtrs" or "meter" or "meters" or "metre" or "metres" => "m",
        "cm" => "cm",
        "ft" or "feet" => "ft",
        "inch" or "inches" => "in",
        _ => "yd"
    };
}
