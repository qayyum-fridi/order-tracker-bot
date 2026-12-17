using System.Globalization;
using System.Text.RegularExpressions;
using OrderTrackerBot.Application.Time;

namespace OrderTrackerBot.Application.Conversation;

/// <summary>The day written on an expense ("28/11", "28/11/2026"), as Pakistan time. Day first, as written in ledgers.</summary>
public static class ExpenseDates
{
    /// <summary>An expense may be dated up to this far back.</summary>
    public const int MaxDaysBack = 400;

    private static readonly Regex Shape = new(@"^(?<d>\d{1,2})[/\-.](?<m>\d{1,2})(?:[/\-.](?<y>\d{2,4}))?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Resolves <paramref name="typed"/> to a local calendar date. No year means this year, or last year when that would be in the future. False for an impossible, future or too old date.</summary>
    public static bool TryResolve(string? typed, DateTime utcNow, out DateTime localDate)
    {
        localDate = default;
        if (typed is null || Shape.Match(AsciiDigits(typed.Trim())) is not { Success: true } m) return false;
        var today = SellerClock.LocalToday(null, utcNow);
        var day = int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
        var month = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
        int year;
        if (m.Groups["y"].Success)
        {
            year = int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);
            if (year < 100) year += 2000;
        }
        else
        {
            year = today.Year;
            if (IsValid(year, month, day) && new DateTime(year, month, day) > today) year--;
        }
        if (!IsValid(year, month, day)) return false;
        var date = new DateTime(year, month, day);
        if (date > today || (today - date).TotalDays > MaxDaysBack) return false;
        localDate = date;
        return true;
    }

    // \d also matches Urdu and Arabic-Indic digits (a handwritten page's header date), which int.Parse refuses.
    private static string AsciiDigits(string text) =>
        string.Concat(text.Select(c => char.IsDigit(c) ? (char)('0' + (int)char.GetNumericValue(c)) : c));

    private static bool IsValid(int year, int month, int day) =>
        year is >= 2000 and <= 2100 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month);

    /// <summary>The instant stored for an expense of that day: noon Pakistan time, so it stays inside the day in any report window.</summary>
    public static DateTime NoonUtc(DateTime localDate) => SellerClock.LocalToUtc(null, localDate.Date.AddHours(12));
}
