using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class SpokenNumbersTests
{
    [Theory]
    [InlineData("phone zero teen zero zero ek ek ek do do do do", "phone 03001112222")]
    [InlineData("zero teen zero zero ek ek ek do do do do", "zero teen zero zero ek ek ek do do do do")]   // no phone / number word: left alone
    [InlineData("Ali ka number zero teen sau double ek, teen teen teen char char", "Ali ka number 03001133344")]
    [InlineData("2 shirt, phone ek do teen", "2 shirt, phone ek do teen")]   // too short to be a phone
    public void StitchDictatedPhone_JoinsASpokenNumberNextToAPhoneWord(string said, string expected)
        => Assert.Equal(expected, SpokenNumbers.StitchDictatedPhone(said));

    private static long[] Words(string text) => SpokenNumbers.WordAmounts(text).OrderBy(x => x).ToArray();

    [Theory]
    [InlineData("number zero teen sau, chaar chaar chaar, paanch paanch, chay chay", "03004445566")]
    [InlineData("zero teen sau ek do teen chaar paanch chay", "0300123456")]
    [InlineData("order 5 sau", "500")]
    [InlineData("teen sau rupay", "300")]
    public void SpokenDigits_ReadsDigitSauAsDigitAndTwoZeros(string said, string expected)
        => Assert.Equal(expected, SpokenNumbers.SpokenDigits(said));

    [Theory]
    [InlineData("Ali Raza ko bhi list mein rakh lo, Saddar Karachi, zero teen do ek, paanch paanch paanch, saat saat, aath aath", "03215557788")]
    [InlineData("number zero teen sau, chaar chaar chaar, paanch paanch, chay chay", "03004445566")]
    [InlineData("zero teen double do ek triple paanch saat saat aath aath", "032215557788")]
    [InlineData("Ali ko do frock", null)]
    [InlineData("zero teen do ek", null)]
    public void DictatedPhone_ReadsTheSpokenNumber(string said, string? expected)
        => Assert.Equal(expected, SpokenNumbers.DictatedPhone(said));

    [Fact]
    public void ModelGarbledPhone_IsReplacedByTheDictatedOne()
    {
        const string said = "Ali Raza ko bhi list mein rakh lo, Saddar Karachi, zero teen do ek, paanch paanch paanch, saat saat, aath aath";
        var action = new OrderTrackerBot.Application.Ai.TurnAction
        {
            Action = OrderTrackerBot.Application.Ai.TurnAction.AddCustomer,
            Customer = new() { Name = "Ali Raza", Phone = "03122055378" }
        };
        ConversationEngine.RepairDictatedPhones(action, said);
        Assert.Equal("03215557788", action.Customer!.Phone);
        Assert.Empty(ConversationEngine.UnquotedDetails(action, said));
    }

    [Fact]
    public void DictatedPhoneWithSau_IsNotUnquoted()
    {
        const string said = "ek pakki gahak hai Sara Khan, number zero teen sau, chaar chaar chaar, paanch paanch, chay chay";
        var ok = new OrderTrackerBot.Application.Ai.TurnAction { Action = OrderTrackerBot.Application.Ai.TurnAction.AddCustomer, Customer = new() { Name = "Sara Khan", Phone = "03004445566" } };
        Assert.Empty(ConversationEngine.UnquotedDetails(ok, said));
    }

    [Theory]
    [InlineData("teen sau", 300)]
    [InlineData("paanch hazar", 5000)]
    [InlineData("do hazar paanch sau", 2500)]
    [InlineData("ek sau paanch", 105)]
    [InlineData("pandrah sau", 1500)]
    [InlineData("pachees sau", 2500)]
    [InlineData("dedh hazar", 1500)]
    [InlineData("dhai sau", 250)]
    [InlineData("sadhe teen hazar", 3500)]
    [InlineData("do lakh", 200000)]
    [InlineData("three thousand five hundred", 3500)]
    [InlineData("twenty five hundred", 2500)]
    [InlineData("تین سو", 300)]
    [InlineData("تین ہزار پانچ سو", 3500)]
    [InlineData("ڈھائی ہزار", 2500)]
    [InlineData("5 hazar", 5000)]
    [InlineData("dass hazaar", 10000)]
    [InlineData("atth sau", 800)]
    [InlineData("tinn hazaar", 3000)]
    [InlineData("satt sau", 700)]
    [InlineData("vee hazaar", 20000)]
    [InlineData("ikk hazaar", 1000)]
    [InlineData("sath hazar", 60000)]
    [InlineData("مجھے دیس سو روپے کی پڑی", 1000)] // the speech model writes "دس" with a ی: seen live in a 36-second product dictation
    public void WordAmounts_ReadsSpokenAmounts(string spoken, long expected) => Assert.Equal(new[] { expected }, Words(spoken));

    [Theory]
    [InlineData("order cancel kar do")]
    [InlineData("kar do")]
    [InlineData("sau")]               // a bare multiplier says nothing
    [InlineData("pehla wala")]
    [InlineData("mere paas char lawn suit hain")]
    public void WordAmounts_IgnoresEverydayWords(string text) => Assert.Empty(Words(text));

    [Fact]
    public void WordAmounts_TwoPlainNumbersInARow_AreNotAdded() => Assert.Equal(new long[] { 500 }, Words("kar do paanch sau"));

    [Theory]
    [InlineData("Tisre number wala mere hai", 3)]          // the seller's own words for choice 3 in a list
    [InlineData("tisra wala", 3)]
    [InlineData("تیسرے نمبر والا میرے ہے", 3)]
    [InlineData("dusre wala", 2)]
    [InlineData("chauthe wale", 4)]
    public void SmallCounts_OrdinalChoiceWords_AreRead(string text, int choice) =>
        Assert.Contains(choice, SpokenNumbers.SmallCounts(text));

    [Theory]
    [InlineData("tisre number wala mere hai", 3)]
    [InlineData("teen", 3)]
    [InlineData("3", 3)]
    [InlineData("pehla wala", 1)]
    [InlineData("تیسرے نمبر والا میرے ہے", 3)]
    [InlineData("order 12", null)]               // a number that is not a list pick
    [InlineData("teen piece chahiye", null)]     // a count of goods, not a pick
    [InlineData("tisre order cancel kar do", null)]
    [InlineData("", null)]
    public void ChoiceNumber_ReadsOnlyAPickFromAList(string text, int? expected) =>
        Assert.Equal(expected, SpokenNumbers.ChoiceNumber(text));

    [Theory]
    [InlineData("jis ki qeemat sau rupay hai")]
    [InlineData("qimat sau rupay")]
    [InlineData("اس کی قیمت سو روپے ہے")]
    public void UnknownAmountWords_PriceWordBeforeSau_IsNotAnUnknownNumber(string text) =>
        Assert.Empty(SpokenNumbers.UnknownAmountWords(text));

    [Theory]
    [InlineData("price 3500", 3500)]
    [InlineData("price 3,500 rupay", 3500)]
    [InlineData("price ٣٥٠٠", 3500)]
    public void DigitAmounts_ReadDigitsIncludingGroupedAndUrdu(string text, long expected) =>
        Assert.Equal(new[] { expected }, SpokenNumbers.DigitAmounts(text).ToArray());

    [Fact]
    public void DigitAmounts_IgnorePhoneLengthAndSmallNumbers() =>
        Assert.Empty(SpokenNumbers.DigitAmounts("03001234567 qty 12 order 99"));

    [Theory]
    [InlineData("order nau nau nau", 999)]
    [InlineData("order one zero five", 105)]
    [InlineData("order 1 0 5", 105)]
    public void DictatedDigitAmounts_ReadsIdsSpokenOneDigitAtATime(string spoken, long expected) =>
        Assert.Equal(new[] { expected }, SpokenNumbers.DictatedDigitAmounts(spoken).ToArray());

    // ---- the rewrite guard ----

    [Theory]
    [InlineData("mere paas 4 lawn suit 3500", "Lawn Suit - 3500", true)]                        // digits kept
    [InlineData("Lawn Suit teen hazar paanch sau", "Lawn Suit - 3500", true)]                   // words -> digits
    [InlineData("Lawn Suit teen hazar paanch sau", "Lawn Suit - 3000", false)]                  // amount changed
    [InlineData("Lawn Suit teen hazar paanch sau", "Lawn Suit - 300", false)]                   // amount changed
    [InlineData("shirt ki price teen sau kar do", "Shirt - 300", true)]
    [InlineData("shirt ki price teen sau kar do", "Shirt - 3000", false)]
    [InlineData("haan kar do", "yes", true)]
    [InlineData("haan kar do", "price 5000", false)]                                              // invented amount
    [InlineData("pehla wala", "1", true)]                                                         // small numbers may change
    [InlineData("tis hazar ka order", "order 3000", false)]                                       // wrong magnitude
    [InlineData("order 3500 ka", "Order 35", false)]                                              // digit run dropped
    [InlineData("order nau nau nau ki price pandrah sau lagao", "edit order 999\nprice 1 = 1500", true)] // id dictated digit by digit
    [InlineData("order nau nau nau ki price pandrah sau lagao", "edit order 9999\nprice 1 = 1500", false)]
    public void IsFaithfulRewrite_ChecksAmountsBothWays(string transcript, string rewrite, bool expected) =>
        Assert.Equal(expected, ConversationEngine.IsFaithfulRewrite(transcript, rewrite));

    [Fact]
    public void IsFaithfulRewrite_AllowsNumbersTheModelWasShown()
    {
        var known = new HashSet<long> { 105, 3500 };
        Assert.True(ConversationEngine.IsFaithfulRewrite("pichla order edit karo", "edit order 105", known));
        Assert.False(ConversationEngine.IsFaithfulRewrite("pichla order edit karo", "edit order 106", known));
        Assert.False(ConversationEngine.IsFaithfulRewrite("pichla order edit karo", "edit order 105"));
    }

    // ---- Pakistani seller phrasing (cases from a review round) ----

    private static string? Why(string transcript, string rewrite) => ConversationEngine.WhyUnfaithful(transcript, rewrite);

    [Fact]
    public void Case_FractionalScales_AndATakenBackAmount()
    {
        const string t = "bhai suno us ka bil sadhe teen hazar nahi dedh hazar banta tha tum ne galti se teen hazar panch sau likh diya hai use sahi kar do";
        Assert.Equal(new long[] { 1500, 3500 }, Words(t));
        Assert.Equal(new long[] { 3500 }, SpokenNumbers.RetractedAmounts(t).ToArray());
        Assert.Null(Why(t, "bill 1500"));                       // the corrected amount alone is faithful
        Assert.Null(Why(t, "bill 3500 aur 1500"));
        Assert.NotNull(Why(t, "bill 3500"));                    // dropping the amount the seller kept is not
    }

    [Fact]
    public void Case_EkDoTeen_IsThreeCounts_NotOneHundredTwentyThree()
    {
        const string t = "ek do teen piece bache hain bas black wale ke aur haan bill mein nau nau nau balance add kar dena purana";
        Assert.Empty(SpokenNumbers.DictatedDigitAmounts(t));
        Assert.NotNull(Why(t, "balance 123 add karo"));          // invented
        Assert.NotNull(Why(t, "balance 999 add karo"));          // no id word before "nau nau nau": ambiguous, so it fails safe
        Assert.Equal(new long[] { 123 }, SpokenNumbers.DictatedDigitAmounts("order ek do teen").ToArray()); // after an id word it is an id
    }

    [Fact]
    public void Case_HardSpellings_And_AGluedWordFailsSafe()
    {
        const string t = "unasi hazar ka maal bhej diya hai pacheess sau advanced aya tha baqi unhattar hazar pansau bacha hai";
        Assert.Equal(new long[] { 2500, 69000, 79000 }, Words(t));          // "pansau" (glued) is not read: 69,000 not 69,500
        Assert.Null(Why(t, "maal 79000 advance 2500 baqi 69000"));
        Assert.NotNull(Why(t, "maal 79000 advance 2500 baqi 69500"));      // rejected rather than guessed
    }

    [Fact]
    public void Case_OrderIdNextToAnAmount()
    {
        const string t = "order id ek sau panch ka total banta hai do hazar char sau paanch rupay chalis rupay delivery alag se hai";
        Assert.Equal(new long[] { 105, 2405 }, Words(t));
        Assert.Null(Why(t, "order 105 total 2405 delivery 40"));
    }

    [Fact]
    public void Case_MixedEnglishAndUrduMultipliers() =>
        Assert.Equal(new long[] { 5000, 340000 }, Words("five thousand ka advance aya hai aur baqi teen lakh forty thousand ka check check bounce ho gaya hai"));

    [Fact]
    public void Case_SpokenAccountNumber_IsNotAnAmount_AndIsMasked()
    {
        const string t = "bhai account number likho double zero triple nine zero ek char";
        Assert.Empty(SpokenNumbers.Amounts(t));
        var masked = SpokenNumbers.MaskSpokenDigits(t);
        Assert.Contains("<phone>", masked);
        Assert.DoesNotContain("double", masked);
        Assert.StartsWith("bhai account number likho", masked);
    }

    [Fact]
    public void Case_SelfCorrection_MayDropTheTakenBackAmount()
    {
        const string t = "shipped mark karo order number char sau das... nahi nahi char sau das nahi order char sau bees tha";
        Assert.Equal(new long[] { 410, 420 }, Words(t));
        Assert.Equal(new long[] { 410 }, SpokenNumbers.RetractedAmounts(t).ToArray());
        Assert.Null(Why(t, "mark shipped order 420"));
        Assert.NotNull(Why(t, "mark shipped order 410"));       // the final value was lost

        const string digits = "mark order 410 nahi 420 shipped";
        Assert.Null(Why(digits, "mark shipped order 420"));       // digit runs follow the same rule
    }

    [Fact]
    public void Case_CancelMatKarna_SorryOtherOrder_DropsTheTakenBackId()
    {
        const string t = "Bhai order 204 cancel mat karna... sorry order id 105 cancel kar do";
        Assert.Equal(new long[] { 204 }, SpokenNumbers.RetractedAmounts(t).ToArray());
        Assert.Null(Why(t, "cancel order 105"));
        Assert.NotNull(Why(t, "cancel order 204"));              // acting on the id the seller took back loses 105
    }

    [Fact]
    public void Mat_WithoutAReplacementAmount_RetractsNothing() =>
        Assert.Empty(SpokenNumbers.RetractedAmounts("order 204 cancel mat karna"));

    [Fact]
    public void NoReplacement_MeansNoRetraction() =>
        Assert.Empty(SpokenNumbers.RetractedAmounts("price 500 nahi chahiye order 12 ka total 5000"));

    [Fact]
    public void Case_BigAndSmallAmounts_NothingInvented()
    {
        const string t = "ek lakh bees hazar ka sofa hai us par do sau rupay discount de do bas";
        Assert.Equal(new long[] { 200, 120000 }, Words(t));
        Assert.Null(Why(t, "sofa 120000 discount 200"));
        Assert.NotNull(Why(t, "sofa 119800"));
    }

    [Theory]
    [InlineData("bhai unko bolo sath hazar bhejien pure saat hazar ka maal tha baqi ka sath bad mein dekhein ge", new long[] { 7000, 60000 })]
    [InlineData("uske sath hazar rupay dena", new long[0])]                // "with a thousand rupees", not 60,000
    [InlineData("tumhare ke sath hazar bhejna", new long[0])]
    [InlineData("baqi ka sath bad mein", new long[0])]
    public void Case_SathAsSixtyOrAsWith(string t, long[] expected) => Assert.Equal(expected, Words(t));

    [Fact]
    public void Case_UrduScriptWithDigits()
    {
        const string t = "میرا آرڈر نمبر 501 ہے اور اس کا بل تین ہزار نو سو نوے روپے بنتا ہے";
        Assert.Equal(new long[] { 501 }, SpokenNumbers.DigitAmounts(t).ToArray());
        Assert.Equal(new long[] { 3990 }, Words(t));
        Assert.Null(Why(t, "order 501 bill 3990"));
    }
}

public class ParserOverlapTests
{
    [Theory]
    [InlineData("bill kitna hua order id 501 ka?", 501)]
    [InlineData("bill kitna hua order 12", 12)]
    [InlineData("order #7 ka bill kya banta hai", 7)]
    public void BillQuestion_WithAnOrderNumber_ShowsThatOrder_NotAReceipt(string text, int number)
    {
        var parsed = CommandParser.TryParse(text)!;
        Assert.Equal(CommandKind.OrderDetail, parsed.Kind);
        Assert.Equal(number, parsed.Number);
    }

    [Theory]
    [InlineData("bill kitna hua order id panch sau ek ka?")]   // the number is spoken in words: left to the AI, never a receipt for "kitna hua…"
    [InlineData("total bill kya hai")]
    public void BillQuestion_WithoutADigitOrderNumber_IsNotAReceipt(string text) =>
        Assert.NotEqual(CommandKind.Receipt, CommandParser.TryParse(text)?.Kind);

    [Theory]
    [InlineData("bill 12", 12, null)]
    [InlineData("receipt", null, null)]
    [InlineData("receipt 12", 12, null)]
    [InlineData("Ayesha ki receipt", null, "Ayesha")]
    [InlineData("bill Ayesha", null, "Ayesha")]
    public void ReceiptRequests_AreUnchanged(string text, int? number, string? name)
    {
        var parsed = CommandParser.TryParse(text)!;
        Assert.Equal(CommandKind.Receipt, parsed.Kind);
        Assert.Equal(number, parsed.Number);
        Assert.Equal(name, parsed.Text);
    }

    [Theory]
    [InlineData("Purana data")]
    [InlineData("Purana data system se data aana hai excel file bhej raha hoon")]
    [InlineData("Purana data system se yahan lekar aana hai")]
    [InlineData("old system se data laana hai")]
    public void ImportHelp_IsTriggeredBySentencesThatStartLikeIt(string text) =>
        Assert.Equal(CommandKind.ImportHelp, CommandParser.TryParse(text)?.Kind);

    [Theory]
    [InlineData("purana data delete karo")]
    [InlineData("purana data ka total kitna hai")]
    [InlineData("purana data hata do system se")]
    public void ImportHelp_IsNotTriggeredWithoutAnImportIntent_OrWithADestructiveWord(string text) =>
        Assert.NotEqual(CommandKind.ImportHelp, CommandParser.TryParse(text)?.Kind);

    [Theory]
    [InlineData("Yeh main ne number 5 bola tha", 5)]
    [InlineData("number paanch bola tha", 5)]
    [InlineData("nambar 3", 3)]
    [InlineData("نمبر پانچ", 5)]
    [InlineData("میں نے نمبر دو بولا تھا", 2)]
    [InlineData("pehla wala", 1)]
    // Live voice note at the shop-type list: the speech model wrote the English word "one" in Urdu script and added "select" and "ji".
    [InlineData("جی نمبر ون والا سلیکٹ کرتے", 1)]
    [InlineData("جی نمبر ٹو والا سلیکٹ کریں", 2)]
    [InlineData("number three select karte hain", 3)]
    [InlineData("ji number one wala select kar do", 1)]
    [InlineData("نمبر سیون سلیکٹ کر دو", 7)]
    [InlineData("option two please", 2)]
    public void ChoiceNumber_ReadsANumberSaidWithItsFillerWords(string spoken, int expected) =>
        Assert.Equal(expected, SpokenNumbers.ChoiceNumber(spoken));

    [Theory]
    [InlineData("2 shirt")]
    [InlineData("Ayesha ka order")]
    [InlineData("number 5 aur 6")]
    [InlineData("ji kar do")]
    [InlineData("نمبر ون اور ٹو")]
    public void ChoiceNumber_IsNullWhenTheWordsAreNotOnlyAChoice(string spoken) =>
        Assert.Null(SpokenNumbers.ChoiceNumber(spoken));
}
