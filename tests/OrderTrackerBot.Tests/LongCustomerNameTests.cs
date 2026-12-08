using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Domain.Entities;
using Xunit;

namespace OrderTrackerBot.Tests;

// SQL Server rejects a name longer than the indexed column, in lookups as well as saves. Sqlite does not, so the cut itself is tested.
public class LongCustomerNameTests
{
    private static readonly string Long = new('x', 600);

    [Fact]
    public void EveryAiReadCustomerName_IsCutToTheLimit()
    {
        Assert.Equal(Customer.MaxNameLength, new TurnAction { Action = TurnAction.ShowOrder, CustomerName = Long }.CustomerName!.Length);
        Assert.Equal(Customer.MaxNameLength, new AiOrderDraft { CustomerName = Long }.CustomerName!.Length);
        Assert.Equal(Customer.MaxNameLength, new AiNewCustomer { Name = Long }.Name.Length);
        Assert.Equal(Customer.MaxNameLength, new AiCustomerFeedback { CustomerName = Long, Text = "t" }.CustomerName.Length);
    }

    [Fact]
    public void SavedCustomerName_IsCut_AndShortOrMissingNamesAreUntouched()
    {
        Assert.Equal(Customer.MaxNameLength, new Customer { Name = Long }.Name.Length);
        Assert.Equal("Sara", new Customer { Name = "Sara" }.Name);
        Assert.Null(new AiOrderDraft().CustomerName);
    }

    [Fact]
    public void Cut_NeverSplitsAnEmoji()
    {
        var name = new Customer { Name = new string('x', Customer.MaxNameLength - 1) + "😀" }.Name;
        Assert.Equal(new string('x', Customer.MaxNameLength - 1), name);
    }
}
