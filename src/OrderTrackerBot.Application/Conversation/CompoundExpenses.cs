using System.Globalization;
using System.Text.RegularExpressions;
using OrderTrackerBot.Application.Ai;

namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// Several costs in one sentence ("Aaj 450 petrol aur 1200 packing bags ka kharcha hua"), read by code. Used only to check the model's reading of such a
/// sentence: when the model missed, merged or changed one of the costs, these are taken instead. Every cost still waits for the seller's YES.
/// </summary>
internal static class CompoundExpenses
{
    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.Compiled;
    private const string Left = @"(?<![\p{L}\p{M}\p{N}])", Right = @"(?![\p{L}\p{M}\p{N}])";

    private static readonly Regex SpendingWord = new(Left + @"(?:kharch(?:a|e|ay)?|expenses?|spent|lage|lag\s+gaye|خرچ|خرچہ|خرچے|لگے|لگ\s+گئے)" + Right, Opts);

    // A question, a monthly cost, or money of a buyer / worker is not a list of costs just paid.
    private static readonly Regex OtherMeaning = new(Left + @"(?:kitn[aei]|kya|dikha\w*|how\s+much|show|monthly|every\s+month|mahin[ae]|mahana|order|advance|udhaar|salary|tankhwah|کتن[اےی]|کیا\s+ہے|دکھا\w*|مہینے|ماہانہ|آرڈر|ایڈوانس|ادھار|تنخواہ)" + Right + "|[?؟]", Opts);

    private static readonly Regex Between = new(@"\s*[,،;+&\n]\s*|\s+(?:aur|or|and|phir|plus|اور|پھر)\s+", Opts);
    private static readonly Regex GroupComma = new(@"(?<=\d),(?=\d{3}(?!\d))", RegexOptions.Compiled);
    private static readonly Regex Money = new(Left + @"(?:rs\.?\s*)?(?<n>\d{2,6})(?:\s*/-)?" + Right, Opts);

    // Words around a cost that are not its name. Only stripped from the ends, so "bijli ka bill" stays whole.
    private static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
    {
        "aaj", "kal", "ka", "ki", "ke", "ko", "pe", "par", "mein", "me", "kharcha", "kharch", "kharche", "kharchay", "hua", "hue", "hui", "huay", "tha", "thay", "the", "hai", "hain",
        "rs", "rupay", "rupees", "rupee", "rupaye", "lage", "lag", "gaye", "gaya", "gayi", "diya", "diye", "di", "kiya", "kiye", "likh", "likho", "likhein", "note", "kar", "karo", "karein", "do", "dein", "lo",
        "bhi", "today", "yesterday", "i", "we", "spent", "expense", "expenses", "paid", "on", "for", "was", "were", "of", "add", "record", "please",
        "آج", "کل", "کا", "کی", "کے", "کو", "پر", "پہ", "میں", "خرچہ", "خرچ", "خرچے", "ہوا", "ہوئے", "ہوئی", "تھا", "تھے", "ہے", "ہیں", "روپے", "روپیہ", "لگے", "لگ", "گئے", "گیا", "دیا", "دیے", "دئیے",
        "کیا", "کیے", "لکھ", "لکھو", "لکھیں", "نوٹ", "کر", "کریں", "دو", "دیں", "لو", "بھی",
    };

    /// <summary>The costs in the order said; empty unless the whole sentence is clearly two or more costs, each with its own name and amount.</summary>
    public static IReadOnlyList<(string Note, decimal Amount)> Read(string message)
    {
        if (!SpendingWord.IsMatch(message) || OtherMeaning.IsMatch(message)) return Array.Empty<(string, decimal)>();
        var text = GroupComma.Replace(CommandParser.NormalizeDigits(message.Trim()), "").Trim('.', '!', '۔', ' ');
        var costs = new List<(string Note, decimal Amount)>();
        foreach (var part in Between.Split(text).Where(p => p.Trim().Length > 0))
        {
            // "..., likh dein" at the end names nothing and has no amount: it is not a cost.
            var rest = part;
            decimal amount;
            var figures = Money.Matches(part);
            if (figures.Count == 1 && SpokenNumbers.OnlyWordAmount(part) is null)
            {
                amount = decimal.Parse(figures[0].Groups["n"].Value, CultureInfo.InvariantCulture);
                rest = part.Remove(figures[0].Index, figures[0].Length);
            }
            else if (figures.Count == 0 && SpokenNumbers.OnlyWordAmount(part) is { } spoken)
            {
                amount = spoken.Value;
                rest = spoken.Around;
            }
            else if (figures.Count == 0 && Name(part).Length == 0) continue;
            else return Array.Empty<(string, decimal)>();

            var note = Name(rest);
            if (amount <= 0 || note.Count(char.IsLetter) < 2 || note.Any(char.IsDigit)) return Array.Empty<(string, decimal)>();
            costs.Add((note, amount));
        }
        return costs.Count >= 2 ? costs : Array.Empty<(string, decimal)>();
    }

    private static string Name(string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim('.', ':', '-', '–', '۔', '"', '(', ')')).Where(w => w.Length > 0).ToList();
        while (words.Count > 0 && Filler.Contains(words[0])) words.RemoveAt(0);
        while (words.Count > 0 && Filler.Contains(words[^1])) words.RemoveAt(words.Count - 1);
        return string.Join(" ", words);
    }

    /// <summary>The model's reading when it holds exactly the costs said, or is about something else; otherwise one record_expense per cost.</summary>
    public static TurnAction? Check(TurnAction? read, string message)
    {
        if (read is not null && read.Also.Prepend(read).Any(a => !Misreadings.Contains(a.Action))) return read;
        var said = Read(message);
        if (said.Count == 0) return read;
        var kept = read is null ? new List<TurnAction>() : read.Also.Prepend(read).ToList();
        if (kept.Count == said.Count && kept.All(a => a.Action == TurnAction.RecordExpense && !string.IsNullOrWhiteSpace(a.Value))
            && kept.Select(a => a.Amount ?? 0).OrderBy(v => v).SequenceEqual(said.Select(s => s.Amount).OrderBy(v => v))) return read;
        var actions = said.Select(s => new TurnAction { Action = TurnAction.RecordExpense, Value = s.Note, Amount = s.Amount, Score = 10 }).ToList();
        actions[0].Also.AddRange(actions.Skip(1));
        return actions[0];
    }

    // What a missed list of costs comes back as. Any other action (an order, a payment, a monthly cost) is the model's own reading and stays.
    private static readonly HashSet<string> Misreadings = new(StringComparer.Ordinal)
    {
        TurnAction.RecordExpense, TurnAction.Clarify, TurnAction.HelpOrChat, TurnAction.OutOfScope, TurnAction.AddProduct, TurnAction.ShowSummary,
    };
}
