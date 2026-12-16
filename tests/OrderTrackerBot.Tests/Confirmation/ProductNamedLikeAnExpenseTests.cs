using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests.Confirmation;

// "Name - price" is how a product is typed. Some expense words (chai, pani, gas, petrol) are also things a shop sells.
public class ProductNamedLikeAnExpenseTests : IDisposable
{
    private readonly ConfirmationHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Theory]
    [InlineData("Chai - 150")]
    [InlineData("chai-150")]
    [InlineData("Chai patti - 300")]
    [InlineData("Pani - 60")]
    [InlineData("Gas - 2500")]
    [InlineData("Petrol - Rs.280")]
    public void A_sellable_name_with_a_dash_and_a_price_is_a_product(string message) =>
        Assert.Equal(CommandKind.AddProduct, CommandParser.TryParse(message)?.Kind);

    [Theory]
    [InlineData("chai 150")]
    [InlineData("petrol 1000")]
    [InlineData("chai - 150 diya")]
    [InlineData("kiraya - 15000")]
    [InlineData("bijli - 8000")]
    [InlineData("pani ka bill - 500")]
    [InlineData("expense 150 chai")]
    public void Spending_is_still_an_expense(string message) =>
        Assert.Equal(CommandKind.Expense, CommandParser.TryParse(message)?.Kind);

    [Fact]
    public async Task Typed_chai_is_shown_as_a_product_and_saved_on_yes()
    {
        await _h.OnboardAsync();

        await _h.SendAsync("Chai - 150");
        Assert.NotNull((await _h.SessionAsync()).Ctx.PendingProductJson);

        await _h.SendAsync("yes");

        using var db = _h.NewDb();
        Assert.Equal(150m, (await db.Products.SingleAsync(p => p.Name == "Chai")).Price);
        Assert.Equal(0, await db.Expenses.CountAsync());
    }
}
