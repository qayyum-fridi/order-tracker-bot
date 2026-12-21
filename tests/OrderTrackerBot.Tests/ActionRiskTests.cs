using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class ActionRiskTests
{
    [Theory]
    [InlineData("ek nahi do shirt")]
    [InlineData("Ali nahi Usman")]
    [InlineData("do lawn suit aur ek shirt... nahi ek nahi do shirt")]
    public void ASelfCorrection_IsNotANegatedAction(string said) => Assert.False(ActionRisk.SaysNo(said));

    [Theory]
    [InlineData("frock 5 aur nahi aayi")]
    [InlineData("add mat karna")]
    [InlineData("order cancel karo nahi chahiye")]
    [InlineData("2 shirt nahi chahiye")]
    [InlineData("1200 nahi 1500")]   // a corrected price still asks for YES with the repaired figure
    [InlineData("saintees sau nahi, paintees sau")]
    public void ANegatedAction_StillAsksFirst(string said) => Assert.True(ActionRisk.SaysNo(said));

    [Fact]
    public void SelfCorrections_NameWhatWasTakenBackAndWhatReplacedIt()
    {
        var pairs = ActionRisk.SelfCorrections("ek nahi do shirt");

        Assert.Equal(new[] { ("ek", "do shirt") }, pairs);
    }

    [Theory]
    [InlineData("price 1 = 5000")]
    [InlineData("price 5000")]
    [InlineData("cancel order 12")]
    [InlineData("order 12 delivery 300")]
    [InlineData("payout 11700 TCS orders 1 2 3")]
    [InlineData("drawer open 5000")]
    [InlineData("create discount: EID10 10%")]
    public void MoneyOrStateSteps_AreRisky(string step) => Assert.True(ActionRisk.IsRiskyStep(step));

    // Voice status / payment / customer-detail steps always wait for YES (a misheard order number must not change the wrong order).
    [Theory]
    [InlineData("mark 3 shipped")]
    [InlineData("mark 3 paid")]
    [InlineData("order 12 advance 500")]
    public void VoiceStatusAndPaymentSteps_AreRisky(string step) => Assert.True(ActionRisk.IsRiskyStep(step));

    [Theory]
    [InlineData("walkin Shirt 2")]
    public void OtherBasicSteps_AreNotRisky(string step) => Assert.False(ActionRisk.IsRiskyStep(step));

    [Theory]
    [InlineData("quantity 3")]
    [InlineData("orders today")]
    [InlineData("done")]
    public void HarmlessSteps_AreNotRisky(string step) => Assert.False(ActionRisk.IsRiskyStep(step));
}
