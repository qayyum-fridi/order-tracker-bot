using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class StatusBatchParseTests
{
    [Fact]
    public void MarkTwo_JoinedByAur_ParsesAsTwoStatusCommands()
    {
        var batch = CommandParser.TryParseStatusBatch("mark 99 shipped aur mark 12 shipped");

        Assert.NotNull(batch);
        Assert.Equal(new[] { 99, 12 }, batch!.Select(c => c.Number!.Value));
        Assert.All(batch, c => Assert.Equal("shipped", c.Text));
    }

    [Theory]
    [InlineData("mark 1 delivered, mark 2 shipped")]
    [InlineData("mark #1 delivered & mark #2 shipped")]
    [InlineData("mark 1 delivered and mark 2 shipped")]
    public void Separators_AcceptedBetweenStatusParts(string message)
    {
        Assert.Equal(2, CommandParser.TryParseStatusBatch(message)!.Count);
    }

    [Fact]
    public void APartThatIsNotAStatusCommand_RejectsTheWholeBatch()
    {
        Assert.Null(CommandParser.TryParseStatusBatch("mark 1 shipped aur Ali ka order"));
    }

    [Fact]
    public void ASingleCommand_IsNotABatch()
    {
        Assert.Null(CommandParser.TryParseStatusBatch("mark 99 shipped"));
    }

    [Theory]
    [InlineData("Sara ke sab orders delivered", "Sara", "delivered")]
    [InlineData("Ali ke tamam orders shipped kar do", "Ali", "shipped")]
    [InlineData("Ali ke saare orders delivered karo", "Ali", "delivered")]
    public void CustomerWideStatus_ParsesNameAndStatus(string message, string customer, string status)
    {
        var parsed = CommandParser.TryParseCustomerBulkStatus(message);

        Assert.NotNull(parsed);
        Assert.Equal((customer, status), parsed!.Value);
    }

    [Fact]
    public void CustomerWideStatus_IgnoresOrdinaryOrderQueries()
    {
        Assert.Null(CommandParser.TryParseCustomerBulkStatus("Ali ka order"));
        Assert.Null(CommandParser.TryParseCustomerBulkStatus("orders today"));
    }
}
