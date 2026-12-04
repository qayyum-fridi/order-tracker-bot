using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>Offline checks of how the model evals score an answer: what counts as a write, and what counts as an entity kept.</summary>
public class EvalScoringTests
{
    [Fact]
    public void Every_action_is_classified_once_as_with_or_without_a_side_effect()
    {
        Assert.Empty(TurnAction.SideEffectFreeActions.Intersect(TurnAction.SideEffectActions));
        Assert.Equal(TurnAction.All.OrderBy(a => a), TurnAction.SideEffectFreeActions.Concat(TurnAction.SideEffectActions).OrderBy(a => a));
    }

    [Theory]
    [InlineData(TurnAction.RecordLoss)]
    [InlineData(TurnAction.SetStock)]
    [InlineData(TurnAction.SetDelivery)]
    [InlineData(TurnAction.RestoreProduct)]
    [InlineData(TurnAction.RestoreCustomer)]
    [InlineData(TurnAction.Undo)]
    [InlineData(TurnAction.ContactSupport)]   // changes no record, but sends a request to the team
    [InlineData("an_action_nobody_classified")]
    public void A_side_effect_or_unknown_action_is_counted(string action) => Assert.True(EvalScoring.HasSideEffect(new TurnAction { Action = action }));

    [Fact]
    public void A_second_action_with_a_side_effect_counts() =>
        Assert.True(EvalScoring.HasSideEffect(new TurnAction { Action = TurnAction.ShowCatalog, Also = { new TurnAction { Action = TurnAction.SetStock } } }));

    [Fact]
    public void A_read_has_no_side_effect() => Assert.False(EvalScoring.HasSideEffect(new TurnAction { Action = TurnAction.ShowCatalog }));

    [Fact]
    public void A_side_effect_the_row_asks_for_is_allowed_but_no_other_with_it()
    {
        var support = new TurnAction { Action = TurnAction.ContactSupport };
        var andMore = new TurnAction { Action = TurnAction.ContactSupport, Also = { new TurnAction { Action = TurnAction.SetStock } } };

        Assert.False(EvalScoring.HasSideEffect(support, TurnAction.ContactSupport));
        Assert.True(EvalScoring.HasSideEffect(andMore, TurnAction.ContactSupport));
        Assert.Equal(TurnAction.ContactSupport, EvalScoring.ParserAction(new ParsedCommand { Kind = CommandKind.SupportContact }));
    }

    [Theory]
    [InlineData(new EntityResult[0], RowEntities.NoneExpected)]
    [InlineData(new[] { EntityResult.Found, EntityResult.Found }, RowEntities.Verified)]
    [InlineData(new[] { EntityResult.Found, EntityResult.Unverifiable }, RowEntities.Unverifiable)]
    [InlineData(new[] { EntityResult.Unverifiable, EntityResult.Missing }, RowEntities.Missing)]
    public void A_row_is_verified_only_when_every_expected_entity_was_found(EntityResult[] results, RowEntities expected) =>
        Assert.Equal(expected, EvalScoring.Row(results));

    [Fact]
    public void A_parser_command_is_a_write_unless_listed_as_read_only()
    {
        Assert.False(EvalScoring.HasSideEffect(CommandKind.ExpenseList));
        Assert.True(EvalScoring.HasSideEffect(CommandKind.Expense));
        Assert.True(EvalScoring.HasSideEffect((CommandKind)int.MaxValue));
    }

    [Fact]
    public void An_unmapped_writing_command_is_not_reported_as_out_of_scope()
    {
        Assert.Equal("unmapped_write:Expense", EvalScoring.ParserAction(new ParsedCommand { Kind = CommandKind.Expense }));
        Assert.Equal("out_of_scope", EvalScoring.ParserAction(new ParsedCommand { Kind = CommandKind.ExpenseList }));
    }

    [Fact]
    public void Every_parser_command_has_been_reviewed() => Assert.Empty(EvalScoring.UnreviewedCommands());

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
