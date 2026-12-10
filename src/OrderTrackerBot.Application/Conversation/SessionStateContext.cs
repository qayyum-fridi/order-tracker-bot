using System.Globalization;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// What the bot is waiting for right now, as data: the state, the field it expects (and whether the seller may skip it), the draft being built
/// and a waiting tap job. One record feeds the voice interpreter's situation text and the model-first turn call, so a spoken or typed answer
/// is read against the same facts ("skip" at the phone step, "change quantity to 2" with a draft open).
/// </summary>
public sealed record SessionStateContext(
    ConversationState State,
    string? ExpectedField,
    bool Skippable,
    string? DraftCustomer,
    IReadOnlyList<string> DraftItems,
    bool HasDraft,
    bool DraftPhoneGiven,
    bool DraftPhoneLater,
    string? TapJob)
{
    public static SessionStateContext From(ConversationState state, SessionContextData ctx)
    {
        var field = state == ConversationState.AwaitingOrderMissingFields ? ctx.PendingMissingField : null;
        var order = ctx.PendingOrder;
        return new SessionStateContext(
            state, field, field == "Phone",
            order?.CustomerName,
            order?.Items.Select(i => $"{i.Quantity}x {i.ProductName} @{i.UnitPrice.ToString("0.##", CultureInfo.InvariantCulture)}").ToList() ?? new List<string>(),
            order is not null,
            !string.IsNullOrWhiteSpace(order?.Phone),
            order?.PhoneLater == true,
            state == ConversationState.Idle ? ctx.TapJob : null);
    }

    /// <summary>English text for the model; empty when there is nothing mid-flow to say.</summary>
    public string Render()
    {
        var parts = new List<string>();
        switch (ExpectedField)
        {
            case "Phone":
                parts.Add("The bot is waiting for the buyer's phone number. It is optional: \"skip\" saves the order without it " +
                          "(\"skip\", \"skip it\", \"chor do\", \"baad mein\", \"baad mein bata dunga\", \"phone nahi hai\", \"نمبر نہیں ہے\", Urdu \"اس کو سکپ کر دے\" all mean the step \"skip\"). " +
                          "Never answer \"no\" or \"cancel\" unless the seller clearly said cancel.");
                break;
            case "CustomerName":
                parts.Add("The bot is waiting for the buyer's name; it cannot be skipped. Never answer \"no\" or \"cancel\" unless the seller clearly said cancel.");
                break;
        }
        switch (TapJob)
        {
            case "wage":
                parts.Add("The bot just asked who was paid and how much: a spoken answer is a worker name and an amount, written as \"Ali 1500\". Write number words as digits " +
                          "(\"Ali پندرہ سو\" = \"Ali 1500\", \"Ali dhai hazar\" = \"Ali 2500\"); never ask for clarification when a name and an amount were said.");
                break;
            case "expense":
                parts.Add("The bot just asked for an expense: a spoken answer is a short note and an amount, written as \"kiraya 3000\". Write number words as digits.");
                break;
            case { } job when job.StartsWith("wage:", StringComparison.Ordinal) || job.StartsWith("expense:", StringComparison.Ordinal)
                              || job.StartsWith("restock:", StringComparison.Ordinal) || job.StartsWith("price:", StringComparison.Ordinal):
                parts.Add("The bot just asked for one number: a spoken answer is only that number, written as digits (\"پندرہ سو\" = \"1500\").");
                break;
        }
        if (HasDraft)
        {
            var phone = DraftPhoneGiven ? "given" : DraftPhoneLater ? "to be added later" : "not given";
            parts.Add($"Order draft: customer {(string.IsNullOrWhiteSpace(DraftCustomer) ? "not given" : DraftCustomer)}; " +
                      $"items: {(DraftItems.Count == 0 ? "none yet" : string.Join(", ", DraftItems))}; phone: {phone}.");
        }
        if (ExpectedField is "Phone" or "CustomerName")
            parts.Add("The seller may instead change the draft or ask for something else. When unsure what is meant, ask one short clarifying question: never cancel or delete on a doubt.");
        return string.Join(" ", parts);
    }
}
