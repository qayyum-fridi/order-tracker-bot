using Microsoft.Extensions.Logging;
using System.Globalization;

namespace OrderTrackerBot.Application.Conversation;

// One reader for "the answer is an amount": digits, then the spoken-number grammar (SpokenNumbers.PriceAmount: Urdu script, Roman Urdu, English, the
// dedh / dhai / sadhe / sawa / paune idioms, any filler around it), then the AI for whatever the grammar does not understand. The AI's amount is only
// taken when the words it quotes are really in the message.
public partial class ConversationEngine
{
    private async Task<decimal?> ReadAmountAsync(string situation, string message, CancellationToken ct)
    {
        var text = message.Trim();
        var plain = text.Replace("Rs.", "", StringComparison.OrdinalIgnoreCase).Replace(",", "").Trim();
        if (decimal.TryParse(plain, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out var typed)) return typed;
        // A sign is not read by the word reader: "-500" is a typo, not 500.
        if (System.Text.RegularExpressions.Regex.IsMatch(text, @"(?:^|\s)[-−–]\s*\d")) return null;
        if (SpokenNumbers.PriceAmount(text) is { } spoken) return spoken;
        // A list or a second number is a sentence about something else: the AI is not asked to pick one amount out of it.
        if (System.Text.RegularExpressions.Regex.IsMatch(text, @",(?!\d{3}(?!\d))|\n|\d\D+\d")) return null;
        if (!_features.DynamicAnswers || text.Length == 0 || text.Contains('\n') || text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 12 || !text.Any(char.IsLetter)) return null;
        var reading = await _ai.ReadAmountWithQuoteAsync(situation, text, ct);
        if (reading is null || reading.Amount <= 0 || !QuoteIsInMessage(reading.Quote, text)) return null;
        _logger?.LogInformation("Amount read by the AI: {Amount}", reading.Amount);
        return reading.Amount;
    }
}
