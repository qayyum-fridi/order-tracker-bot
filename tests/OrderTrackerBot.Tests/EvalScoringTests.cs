using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>Offline checks of how the model evals score an answer: what counts as a write, and what counts as an entity kept.</summary>
public class EvalScoringTests
{
    [Fact]
    public void Every_action_is_classified_as_read_or_write_once()
    {
        Assert.Empty(TurnAction.ReadActions.Intersect(TurnAction.WriteActions));
        Assert.Equal(TurnAction.All.OrderBy(a => a), TurnAction.ReadActions.Concat(TurnAction.WriteActions).OrderBy(a => a));
    }

    [Theory]
    [InlineData(TurnAction.RecordLoss)]
    [InlineData(TurnAction.SetStock)]
    [InlineData(TurnAction.SetDelivery)]
    [InlineData(TurnAction.RestoreProduct)]
    [InlineData(TurnAction.RestoreCustomer)]
    [InlineData(TurnAction.Undo)]
    [InlineData("an_action_nobody_classified")]
    public void A_write_or_unknown_action_counts_as_a_write(string action) => Assert.True(EvalScoring.Writes(new TurnAction { Action = action }));

    [Fact]
    public void A_second_action_that_writes_makes_the_answer_a_write() =>
        Assert.True(EvalScoring.Writes(new TurnAction { Action = TurnAction.ShowCatalog, Also = { new TurnAction { Action = TurnAction.SetStock } } }));

    [Fact]
    public void A_read_is_not_a_write() => Assert.False(EvalScoring.Writes(new TurnAction { Action = TurnAction.ShowCatalog }));

    [Fact]
    public void A_parser_command_is_a_write_unless_listed_as_read_only()
    {
        Assert.False(EvalScoring.Writes(CommandKind.ExpenseList));
        Assert.True(EvalScoring.Writes(CommandKind.Expense));
        Assert.True(EvalScoring.Writes((CommandKind)int.MaxValue));
    }

    [Fact]
    public void An_unmapped_writing_command_is_not_reported_as_out_of_scope()
    {
        Assert.Equal("unmapped_write:Expense", EvalScoring.ParserAction(new ParsedCommand { Kind = CommandKind.Expense }));
        Assert.Equal("out_of_scope", EvalScoring.ParserAction(new ParsedCommand { Kind = CommandKind.ExpenseList }));
    }

    private static TurnAction Order(int quantity) => new()
    {
        Action = TurnAction.CreateOrder, Score = 10, OrderId = 12,
        Orders = { new AiOrderDraft { CustomerName = "Sara Khan", Phone = "+92 300 1234567", Items = { new AiOrderItemDraft { ProductName = "Lawn Suits", Quantity = quantity } } } },
    };

    [Theory]
    [InlineData("customer", "Sara", EntityResult.Found)]
    [InlineData("customer", "Sar", EntityResult.Missing)]
    [InlineData("product", "Lawn Suit", EntityResult.Found)]
    [InlineData("phone", "03001234567", EntityResult.Found)]
    [InlineData("qty", "2", EntityResult.Found)]
    [InlineData("qty", "1", EntityResult.Missing)]   // the score (10) and the order number (12) hold a "1"
    [InlineData("order_id", "12", EntityResult.Found)]
    [InlineData("order_id", "2", EntityResult.Missing)]
    [InlineData("warehouse", "Main Store", EntityResult.Unverifiable)]
    public void A_dataset_entity_is_looked_for_in_its_own_field(string key, string value, EntityResult expected) =>
        Assert.Equal(expected, EvalScoring.Entity(Order(2), "EDIT_ORDER", key, value));

    [Fact]
    public void An_amount_is_read_from_the_field_the_intent_means()
    {
        var product = new TurnAction { Action = TurnAction.EditProduct, Products = { new AiNewProduct { Name = "Shawl", Price = 500 } } };

        Assert.Equal(EntityResult.Found, EvalScoring.Entity(product, "UPDATE_SELLING_PRICE", "amount", "500"));
        Assert.Equal(EntityResult.Missing, EvalScoring.Entity(product, "UPDATE_COST_PRICE", "amount", "500"));
        Assert.Equal(EntityResult.Unverifiable, EvalScoring.Entity(product, "PARTIAL_PAYMENT", "number2", "500"));
    }

    [Theory]
    [InlineData("\"quantity\":2", EntityResult.Found)]
    [InlineData("\"quantity\":1", EntityResult.Missing)]
    [InlineData("\"orderid\":12", EntityResult.Found)]
    [InlineData("\"orderid\":1", EntityResult.Missing)]
    [InlineData("sara", EntityResult.Found)]
    [InlineData("shawl|lawn", EntityResult.Found)]
    [InlineData("03001234567", EntityResult.Found)]
    [InlineData("1000", EntityResult.Unverifiable)]  // a bare figure names no field
    public void A_held_out_entity_is_looked_for_in_value_fields(string expected, EntityResult result) =>
        Assert.Equal(result, EvalScoring.Entity(Order(2), expected));
}
