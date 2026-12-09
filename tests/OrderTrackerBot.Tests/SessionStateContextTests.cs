using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

public class SessionStateContextTests
{
    private static SessionContextData Draft(string? field, string? phone = null, bool later = false) => new()
    {
        PendingMissingField = field,
        PendingOrder = new PendingOrderData
        {
            CustomerName = "Ayesha", Phone = phone, PhoneLater = later,
            Items = { new PendingOrderItemData { ProductName = "Polo Shirt", Quantity = 2, UnitPrice = 500 } }
        }
    };

    [Fact]
    public void PhoneStep_IsSkippable_AndShowsTheDraft()
    {
        var state = SessionStateContext.From(ConversationState.AwaitingOrderMissingFields, Draft("Phone"));
        Assert.Equal("Phone", state.ExpectedField);
        Assert.True(state.Skippable);
        var text = state.Render();
        Assert.Contains("\"skip\"", text);
        Assert.Contains("2x Polo Shirt @500", text);
        Assert.Contains("customer Ayesha", text);
        Assert.Contains("phone: not given", text);
        Assert.Contains("never cancel or delete on a doubt", text);
    }

    [Fact]
    public void NameStep_IsNotSkippable()
    {
        var state = SessionStateContext.From(ConversationState.AwaitingOrderMissingFields, Draft("CustomerName"));
        Assert.False(state.Skippable);
        Assert.Contains("cannot be skipped", state.Render());
    }

    [Theory]
    [InlineData("03001234567", false, "phone: given")]
    [InlineData(null, true, "phone: to be added later")]
    public void DraftPhone_IsReported(string? phone, bool later, string expected) =>
        Assert.Contains(expected, SessionStateContext.From(ConversationState.AwaitingOrderConfirmation, Draft(null, phone, later)).Render());

    [Fact]
    public void Idle_WithNothingOpen_IsEmpty() =>
        Assert.Equal("", SessionStateContext.From(ConversationState.Idle, new SessionContextData()).Render());

    [Theory]
    [InlineData("wage", "Ali 1500")]
    [InlineData("expense", "kiraya 3000")]
    [InlineData("restock:12", "only that number")]
    public void TapJob_SaysWhatNumberIsExpected(string job, string fragment) =>
        Assert.Contains(fragment, SessionStateContext.From(ConversationState.Idle, new SessionContextData { TapJob = job }).Render());

    [Fact]
    public void PhoneStep_IsOnlyReportedInThatState()
    {
        var state = SessionStateContext.From(ConversationState.Idle, Draft("Phone"));
        Assert.Null(state.ExpectedField);
    }
}
