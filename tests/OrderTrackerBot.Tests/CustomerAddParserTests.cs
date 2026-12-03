using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

// "customer add Sara, Model Town, 0300…": a buyer saved before any order, read by plain rules (no AI).
public class CustomerAddParserTests
{
    [Theory]
    [InlineData("customer add Sara, Model Town, 03001234567", "Sara", "03001234567", "Model Town", null)]
    [InlineData("customer add Sara Khan, Model Town, Lahore", "Sara Khan", null, "Model Town", "Lahore")]
    [InlineData("add customer Sara", "Sara", null, null, null)]
    [InlineData("naya client hai Muhammad Ali, address Model Town Lahore, phone baad mein", "Muhammad Ali", null, "Model Town Lahore", null)]
    [InlineData("new client Bilal phone 0300-1234567 city Karachi", "Bilal", "0300-1234567", null, "Karachi")]
    [InlineData("nayi customer Ayesha, pata Gulberg, shehar Lahore", "Ayesha", null, "Gulberg", "Lahore")]
    [InlineData("نیا کلائنٹ محمد علی، پتہ ماڈل ٹاؤن لاہور", "محمد علی", null, "ماڈل ٹاؤن لاہور", null)]
    // Said aloud (the live voice notes): the sentence form, with "ایڈریس" for address and "ہے" after each value.
    [InlineData("میرا کسٹمر ہے جس کا نام محمد علی ہے۔ فون تو چلیں میں بعد میں بتاؤں گا، اس کا ایڈریس ہے ماڈل ٹاؤن لاہور۔", "محمد علی", null, "ماڈل ٹاؤن لاہور", null)]
    [InlineData("mera customer hai jiska naam Muhammad Ali hai, phone baad mein batata hoon, uska address Model Town Lahore hai", "Muhammad Ali", null, "Model Town Lahore", null)]
    [InlineData("ek naya client aaya hai, uska naam Bilal hai, city Karachi", "Bilal", null, null, "Karachi")]
    [InlineData("customer ka naam Sara", "Sara", null, null, null)]
    // The speech model wrote "صارفہ" for customer (the third live note), with a possessive and "ایک نیا" in front.
    [InlineData("میرے پاس ایک نیا صارفہ ہے جس کا نام محمد علی", "محمد علی", null, null, null)]
    [InlineData("mere paas ek naya client hai jiska naam Bilal hai, shehar Karachi", "Bilal", null, null, "Karachi")]
    [InlineData("نیا خریدار سارہ، پتہ گلبرگ", "سارہ", null, "گلبرگ", null)]
    // A labelled phone followed by more details after a comma (Urdu "،" or ","): the number is kept and the rest is the address.
    [InlineData("نیا گاہک عمران، نمبر 03211234567، صدر کراچی", "عمران", "03211234567", "صدر کراچی", null)]
    [InlineData("naya customer Nadia, phone 03121234567, Johar Town Lahore", "Nadia", "03121234567", "Johar Town Lahore", null)]
    [InlineData("customer add Sara, address Model Town, 03001234567", "Sara", "03001234567", "Model Town", null)]
    [InlineData("new client Bilal, city Karachi, 03001234567", "Bilal", "03001234567", null, "Karachi")]
    public void ReadsTheNameAndWhateverDetailsWereGiven(string text, string name, string? phone, string? address, string? city)
    {
        var parsed = CommandParser.TryParse(text);
        Assert.NotNull(parsed);
        Assert.Equal(CommandKind.CustomerAdd, parsed!.Kind);
        Assert.Equal(name, parsed.Text);
        Assert.Equal(phone, parsed.Text2);
        Assert.Equal(address, parsed.Text3);
        Assert.Equal(city, parsed.Text4);
    }

    [Theory]
    [InlineData("customer list")]
    [InlineData("customers")]
    [InlineData("new order")]
    [InlineData("naya order Sara 2 shirt")]
    [InlineData("new customer 123")]
    [InlineData("add customer order Sara")]
    [InlineData("new customer kya hai?")]
    // A how-to question is not a buyer to save: it saved a customer named "kaise banate" without asking.
    [InlineData("naya gahak kaise banate hain")]
    [InlineData("new customer kaise banaun")]
    [InlineData("customer add kaise karte hain")]
    [InlineData("naya customer kese banate hain")]
    [InlineData("نیا کسٹمر کیسے ایڈ کروں")]
    [InlineData("customer add")]
    [InlineData("naye customers kitne aaye")]
    [InlineData("new clients list")]
    [InlineData("customer ka naam kya hai?")]
    [InlineData("mera customer Sara ka phone 03001234567")]
    // Asking to add a customer, with no name yet: the verb must not be saved as the buyer's name ("add karna").
    [InlineData("naya customer add karna hai")]
    [InlineData("customer add karna hai")]
    [InlineData("naya client add karo")]
    [InlineData("new customer save karna hai")]
    public void OtherPhrases_AreNotACustomerAdd(string text) =>
        Assert.NotEqual(CommandKind.CustomerAdd, CommandParser.TryParse(text)?.Kind);

    [Theory]
    [InlineData("customer add kaise karte hain")]
    [InlineData("customer kaise add karte hain")]
    public void AHowToQuestionIsNotACustomerLookup(string text) =>
        Assert.NotEqual(CommandKind.CustomerDetail, CommandParser.TryParse(text)?.Kind);

    [Theory]
    [InlineData("mera dost hai jis ka naam Ali hai")]
    [InlineData("میرے پاس ایک دوست ہے جس کا نام علی")]
    public void ASpokenClauseIsNotARenameOfACustomer(string text) =>
        Assert.NotEqual(CommandKind.CustomerUpdate, CommandParser.TryParse(text)?.Kind);

    [Fact]
    public void CustomerCorrection_StaysACorrection() =>
        Assert.Equal(CommandKind.CustomerUpdate, CommandParser.TryParse("customer Sara phone 03001234567")!.Kind);
}
