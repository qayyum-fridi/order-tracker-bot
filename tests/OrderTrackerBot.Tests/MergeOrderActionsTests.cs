using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class MergeOrderActionsTests
{
    [Fact]
    public void HelpFiller_after_a_real_action_is_dropped()
    {
        var first = new TurnAction { Action = TurnAction.ShowCatalog };
        first.Also.Add(new TurnAction { Action = TurnAction.HelpOrChat });
        var actions = ConversationEngine.MergeOrderActions(first);
        Assert.Single(actions);
        Assert.Equal(TurnAction.ShowCatalog, actions[0].Action);
    }

    [Fact]
    public void HelpFiller_first_then_real_action_leaves_the_real_one()
    {
        var real = new TurnAction { Action = TurnAction.ShowCatalog };
        var first = new TurnAction { Action = TurnAction.HelpOrChat };
        first.Also.Add(real);
        Assert.Same(real, Assert.Single(ConversationEngine.MergeOrderActions(first)));
    }

    [Fact]
    public void Lone_help_is_kept() =>
        Assert.Single(ConversationEngine.MergeOrderActions(new TurnAction { Action = TurnAction.HelpOrChat }));

    [Fact]
    public void Duplicate_add_stock_with_the_same_count_is_folded_into_the_new_product()
    {
        var first = new TurnAction { Action = TurnAction.AddProduct };
        first.Products.Add(new AiNewProduct { Name = "khaddar shawl", Price = 2200, Cost = 1500, Stock = 12 });
        var stock = new TurnAction { Action = TurnAction.AddStock };
        stock.Products.Add(new AiNewProduct { Name = "khaddar shawl", Stock = 12 });
        first.Also.Add(stock);
        var actions = ConversationEngine.MergeOrderActions(first);
        var only = Assert.Single(actions);
        Assert.Equal(TurnAction.AddProduct, only.Action);
        Assert.Equal(12, only.Products[0].Stock);
    }

    [Fact]
    public void Add_stock_with_a_different_count_is_not_folded()
    {
        var first = new TurnAction { Action = TurnAction.AddProduct };
        first.Products.Add(new AiNewProduct { Name = "shawl", Price = 2200, Stock = 12 });
        var stock = new TurnAction { Action = TurnAction.AddStock };
        stock.Products.Add(new AiNewProduct { Name = "shawl", Stock = 5 });
        first.Also.Add(stock);
        Assert.Equal(2, ConversationEngine.MergeOrderActions(first).Count);
    }

    [Fact]
    public void The_same_new_product_read_twice_is_one_product()
    {
        var first = NewProduct(2200, 1500, null);
        first.Also.Add(NewProduct(2200, null, 12));
        var only = Assert.Single(ConversationEngine.MergeOrderActions(first));
        var product = Assert.Single(only.Products);
        Assert.Equal((2200m, 1500m, 12), (product.Price, product.Cost, product.Stock));
    }

    // Two previews would overwrite each other's pending product, so one YES saved only the last.
    [Fact]
    public void Several_new_products_share_one_action()
    {
        var first = NewProduct(2200, null, null);
        first.Also.Add(Named("lawn suit"));
        var only = Assert.Single(ConversationEngine.MergeOrderActions(first));
        Assert.Equal(new[] { "khaddar shawl", "lawn suit" }, only.Products.Select(p => p.Name));
    }

    [Fact]
    public void The_same_name_at_a_different_price_is_not_merged()
    {
        var first = NewProduct(2200, null, null);
        first.Also.Add(NewProduct(2500, null, null));
        Assert.Equal(2, Assert.Single(ConversationEngine.MergeOrderActions(first)).Products.Count);
    }

    // Seen live: the model invented a cost of 300 for "khareed abhi yaad nahi", and the unsaid figure stopped the whole product.
    [Theory]
    [InlineData("dupatta sarhay chay sau, tees adad, khareed abhi yaad nahi", 650, 300)]
    [InlineData("dupatta sarhay chay sau, tees adad, cost pata nahi", 300, 650)]
    public void A_cost_the_seller_does_not_know_is_not_taken_from_the_model(string message, int price, int cost)
    {
        var a = NewProduct(price, cost, 30);
        ConversationEngine.DropUnknownCost(a, message);
        ConversationEngine.RepairSpokenPrices(a, message);
        Assert.Equal(650, a.Products[0].Price);
        Assert.Null(a.Products[0].Cost);
        Assert.Empty(ConversationEngine.UnquotedAmounts(a, message));
    }

    [Theory]
    [InlineData("shawl bais sau, cost pandrah sau, supplier ka naam yaad nahi")]
    [InlineData("shawl bais sau, cost pandrah sau")]
    public void A_stated_cost_is_kept(string message)
    {
        var a = NewProduct(2200, 1500, null);
        ConversationEngine.DropUnknownCost(a, message);
        Assert.Equal(1500, a.Products[0].Cost);
    }

    [Fact]
    public void A_count_after_a_comma_is_not_added_to_the_price()
    {
        const string said = "dupatta sarhay chay sau, tees adad, khareed abhi yaad nahi";
        Assert.Equal(new long[] { 650 }, SpokenNumbers.Amounts(said));
        Assert.Contains(30, SpokenNumbers.SmallCounts(said));
    }

    [Theory]
    [InlineData("nau sau pachaas", 950)]
    [InlineData("paintis sau rupay", 3500)]
    [InlineData("تین ہزار روپے", 3000)]
    public void A_message_that_is_only_a_spoken_amount_is_read(string text, long amount) => Assert.Equal(amount, SpokenNumbers.LoneAmount(text));

    [Theory]
    [InlineData("nau sau pachaas ka order")]
    [InlineData("chappal nau sau")]
    [InlineData("nau sau, hazar nahi")]
    [InlineData("paanch sau chay sau")]
    public void A_sentence_is_not_a_lone_amount(string text) => Assert.Null(SpokenNumbers.LoneAmount(text));

    private static TurnAction NewProduct(decimal? price, decimal? cost, int? stock)
    {
        var a = new TurnAction { Action = TurnAction.AddProduct };
        a.Products.Add(new AiNewProduct { Name = "khaddar shawl", Price = price, Cost = cost, Stock = stock });
        return a;
    }

    [Fact]
    public void Misread_price_is_replaced_by_the_one_left_over_amount()
    {
        var a = NewProduct(250, 1500, 12);
        ConversationEngine.RepairSpokenPrices(a, "acha pehli cheez likho, khaddar shawl hai, pandrah sau mein parti hai aur bais sau mein nikalta hoon, barah piece paray hain");
        Assert.Equal(2200, a.Products[0].Price);
        Assert.Equal(1500, a.Products[0].Cost);
    }

    [Fact]
    public void Price_that_was_said_is_left_alone()
    {
        var a = NewProduct(2200, 1500, 12);
        ConversationEngine.RepairSpokenPrices(a, "shawl pandrah sau mein parti hai aur bais sau mein nikalta hoon, barah piece");
        Assert.Equal(2200, a.Products[0].Price);
    }

    [Fact]
    public void Two_leftovers_are_split_by_the_words_after_each()
    {
        var a = NewProduct(500, null, 20);
        ConversationEngine.RepairSpokenPrices(a, "lawn suit bhi daal do, bees jorray aaye hain, chabbees sau ka ek para, saintees sau nahi, paintees sau mein bechna hai");
        Assert.Equal(3500, a.Products[0].Price);
        Assert.Equal(2600, a.Products[0].Cost);
    }

    [Fact]
    public void A_refusal_after_the_price_does_not_take_the_price_with_it()
    {
        var a = NewProduct(500, null, 20);
        ConversationEngine.RepairSpokenPrices(a, "lawn suit, chabbees sau ka ek para, paintees sau mein bechna hai, saintees sau nahi");
        Assert.Equal(3500, a.Products[0].Price);
        Assert.Equal(2600, a.Products[0].Cost);
    }

    [Fact]
    public void Two_refused_amounts_do_not_leave_the_other_one_as_the_price()
    {
        var a = NewProduct(500, null, 20);
        ConversationEngine.RepairSpokenPrices(a, "lawn suit, chabbees sau, 3500 ya 3700 nahi");
        Assert.Equal(500, a.Products[0].Price);
        Assert.Null(a.Products[0].Cost);
    }

    [Theory]
    [InlineData("paintees sau, saintees sau nahi", new long[] { 3700 })]
    [InlineData("3500 3700 nahi", new long[] { 3700 })]
    [InlineData("3500 aur 3700 nahi", new long[] { 3500, 3700 })]
    [InlineData("500 ya 600 nahi chahiye", new long[] { 500, 600 })]
    [InlineData("paanch hazaar mat karna", new long[] { 5000 })]
    public void A_refusal_belongs_to_the_nearest_amount_unless_amounts_are_joined(string text, long[] refused) =>
        Assert.Equal(refused, SpokenNumbers.NegatedAmounts(text).OrderBy(v => v).ToArray());

    [Theory]
    [InlineData("paintees sau, saintees sau", new long[] { 3500, 3700 })]
    [InlineData("paanch sau sadhe teen sau", new long[] { 350, 500 })]
    [InlineData("do hazar paanch sau", new long[] { 2500 })]
    [InlineData("ek lakh do sau", new long[] { 100200 })]
    public void Amounts_said_back_to_back_stay_separate(string text, long[] amounts) =>
        Assert.Equal(amounts, SpokenNumbers.WordAmounts(text).OrderBy(v => v).ToArray());

    [Fact]
    public void Two_leftovers_without_clear_cue_words_are_not_guessed()
    {
        var a = NewProduct(500, null, 20);
        ConversationEngine.RepairSpokenPrices(a, "lawn suit daal do, chabbees sau aur paintees sau, bees jorray aaye hain");
        Assert.Equal(500, a.Products[0].Price);
        Assert.Null(a.Products[0].Cost);
    }

    [Fact]
    public void Clarify_first_then_a_real_action_leaves_the_real_one()
    {
        var real = new TurnAction { Action = TurnAction.AddProduct };
        real.Products.Add(new AiNewProduct { Name = "shawl", Price = 2200 });
        var first = new TurnAction { Action = TurnAction.Clarify, Question = "Kya aap is product ka stock ya pack ki baat kar rahe hain?" };
        first.Also.Add(real);
        Assert.Same(real, Assert.Single(ConversationEngine.MergeOrderActions(first)));
    }

    [Fact]
    public void Clarify_after_a_real_action_is_dropped()
    {
        var first = new TurnAction { Action = TurnAction.AddProduct };
        first.Products.Add(new AiNewProduct { Name = "shawl", Price = 2200 });
        first.Also.Add(new TurnAction { Action = TurnAction.Clarify, Question = "stock?" });
        Assert.Equal(TurnAction.AddProduct, Assert.Single(ConversationEngine.MergeOrderActions(first)).Action);
    }

    [Fact]
    public void Lone_clarify_is_kept() =>
        Assert.Single(ConversationEngine.MergeOrderActions(new TurnAction { Action = TurnAction.Clarify, Question = "Kis customer ka number?" }));

    [Fact]
    public void Held_question_shows_price_and_cost_for_a_new_product()
    {
        var a = new TurnAction { Action = TurnAction.AddProduct };
        a.Products.Add(new AiNewProduct { Name = "Lawn Suit", Price = 3500, Cost = 2600, Stock = 20 });
        Assert.Contains("Lawn Suit x 20, Price Rs.3,500, Cost Rs.2,600", ConversationEngine.HeldLabelForTests(a));
    }

    private static TurnAction Named(string name)
    {
        var a = new TurnAction { Action = TurnAction.AddProduct };
        a.Products.Add(new AiNewProduct { Name = name, Price = 3500 });
        return a;
    }

    [Fact]
    public void Words_copied_from_the_bots_example_are_dropped_from_the_name()
    {
        var a = Named("3 Piece Lawn Suit");
        ConversationEngine.RepairNamesCopiedFromChat(a, "lawn suit bhi daal do, bees jorray aaye hain",
            new[] { "Bot: 3 Piece Lawn Suit - 3500", "Owner: lawn suit bhi daal do" });
        Assert.Equal("Lawn Suit", a.Products[0].Name);
    }

    [Fact]
    public void A_name_the_seller_said_is_kept_whole()
    {
        var a = Named("3 Piece Lawn Suit");
        ConversationEngine.RepairNamesCopiedFromChat(a, "3 piece lawn suit daal do", new[] { "Bot: 3 Piece Lawn Suit - 3500" });
        Assert.Equal("3 Piece Lawn Suit", a.Products[0].Name);
    }

    [Fact]
    public void A_name_the_bot_never_said_is_not_touched()
    {
        var a = Named("Khaddar Shawl");
        ConversationEngine.RepairNamesCopiedFromChat(a, "khaddar shaal hai", new[] { "Bot: 3 Piece Lawn Suit - 3500" });
        Assert.Equal("Khaddar Shawl", a.Products[0].Name);
    }

    [Theory]
    [InlineData("kurta hai gents ka", "gents kurta")]
    [InlineData("urta hai gents ka", "gents urta")]
    [InlineData("Lawn Suit", "Lawn Suit")]
    [InlineData("Khaddar Shawl", "Khaddar Shawl")]
    [InlineData("dupatta hai", "dupatta")]
    public void Spoken_product_names_are_tidied(string said, string expected) =>
        Assert.Equal(expected, ConversationEngine.TidyProductName(said));
}
