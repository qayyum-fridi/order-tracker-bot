using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// The voice safety gate: a faithful rewrite runs; an unfaithful one asks again, or refuses when it would change money or an order.
[Collection("UnknownNumberWordLog")]
public class TurnDecisionTests
{
    /// <summary>The rewrite dropped the corrected price: the seller's own words are read, never "yes" to a step without it (the catalog price was saved).</summary>
    [Theory]
    [InlineData("بلال کا آرڈر لکھیں، ایک کھدر سوٹ بتیس سو۔ نہیں، سوری، پینتیس سو لکھیں، ڈلیوری ملا کے۔", "Bilal, 1 کھدر سوٹ, Faisalabad")]
    [InlineData("Bilal ka order likho, ek khaddar suit battees sau, nahi sorry paintees sau likho", "Bilal, 1 khaddar suit")]
    public void AnOrderWhoseAmountWasLost_IsReadFromTheSellersOwnWords(string transcript, string step)
    {
        var decision = ConversationEngine.DecideRewrite(transcript, new[] { step }, null);

        Assert.Equal(DecisionKind.Execute, decision.Kind);
        Assert.Equal(transcript, Assert.Single(decision.Steps));
    }

    [Fact]
    public void AmountWordTheEngineCannotRead_OnARiskyStepWithOneAmount_IsShownForATapNamingThatAmount()
    {
        var decision = ConversationEngine.DecideRewrite("Ayesha ko ekhatarr hazar ka order", new[] { "customer Ayesha price 71000" }, null);

        // The price step is risky and the word cannot be checked, so nothing runs by itself: the understood step is offered, the button names the amount.
        Assert.Equal(DecisionKind.Confirm, decision.Kind);
        Assert.Equal(new[] { "customer Ayesha price 71000" }, decision.Steps);
        Assert.Equal("✅ Rs.71000 karo", ConversationEngine.YesButtonLabel(decision.Steps));
    }

    [Theory]
    [InlineData("shayad Ayesha ko ekhatarr hazar ka order", "customer Ayesha price 71000")]      // a hedge: refused
    [InlineData("Ayesha ko ekhatarr hazar ka order", "customer Ayesha price 71000\nprice 2 = 500")]  // two steps / two amounts: refused
    [InlineData("Ayesha ko ekhatarr hazar ka order", "customer Ayesha price")]                  // no amount at all: refused
    public void AmountWordTheEngineCannotRead_OnARiskyNoteThatIsHedgedOrUnclear_IsStillRefused(string said, string step)
    {
        var decision = ConversationEngine.DecideRewrite(said, step.Split('\n'), null);

        Assert.Equal(DecisionKind.Reject, decision.Kind);
        Assert.Empty(decision.Steps);
        Assert.Contains("ekhatarr", decision.Message);
    }

    [Theory]
    [InlineData("ikhattar hazar", "")]
    [InlineData("mere paas hazar rupay hain", "")]
    [InlineData("ekhatarr hazar", "ekhatarr")]
    public void UnknownAmountWords_OnlyFlagsAnAmountWordTheEngineCannotRead(string text, string expected)
    {
        var words = SpokenNumbers.UnknownAmountWords(text);

        Assert.Equal(string.IsNullOrEmpty(expected) ? Array.Empty<string>() : new[] { expected }, words);
    }

    [Fact]
    public void FaithfulRewrite_Executes()
    {
        var decision = ConversationEngine.DecideRewrite("Panj hazaar ton ghatt rakhna", new[] { "price under 5000" }, null);

        Assert.Equal(DecisionKind.Execute, decision.Kind);
        Assert.Equal(new[] { "price under 5000" }, decision.Steps);
    }

    [Fact]
    public void UnfaithfulRewrite_ThatWouldChangePrice_IsShownForConfirmation_NeverRun()
    {
        var decision = ConversationEngine.DecideRewrite("Panj hazaar ton ghatt rakhna", new[] { "price 5000" }, null);

        // the exact command is proposed and waits for a tap; nothing runs by itself
        Assert.Equal(DecisionKind.Confirm, decision.Kind);
        Assert.Equal(new[] { "price 5000" }, decision.Steps);
    }

    [Theory]
    [InlineData("mark 5 shipped mat karo")]
    [InlineData("cancel order 12 nahi sorry")]
    [InlineData("mark 5 shipped galat tha")]
    public void TypedRetractedRiskyCommand_IsRefused(string message)
    {
        // Only meaningful when the parser still reads it as the command; otherwise it never reaches execution and the gate has nothing to stop.
        if (CommandParser.TryParse(message) is null) return;

        Assert.Equal(DecisionKind.Reject, TurnGate.DecideTyped(message).Kind);
    }

    [Theory]
    [InlineData("mark 5 shipped")]
    [InlineData("cancel order 12")]
    [InlineData("orders today")]
    [InlineData("order 12 delivery nahi")]
    public void TypedPlainCommand_Executes(string message)
    {
        var decision = TurnGate.DecideTyped(message);

        Assert.Equal(DecisionKind.Execute, decision.Kind);
        Assert.Equal(new[] { message }, decision.Steps);
    }

    [Theory]
    [InlineData("shayad order 12 cancel kar dun", "cancel order 12")]
    [InlineData("hmm order 12 discount de do", "discount 12 10%")]
    [InlineData("agar ho sake to order 12 delivery 300", "order 12 delivery 300")]
    public void HedgedTranscript_BecomingARiskyStep_IsRefused(string transcript, string step)
    {
        var decision = ConversationEngine.DecideRewrite(transcript, new[] { step }, new HashSet<long> { 12, 300 });

        Assert.Equal(DecisionKind.Reject, decision.Kind);
        Assert.Empty(decision.Steps);
    }

    [Theory]
    [InlineData("ہاں لیکن کوانٹٹی دو کر دو", "yes")]
    [InlineData("ہاں، ٹھیک ہے... نہیں رکو", "yes")]
    public void UrduScriptReversal_AfterAYes_IsNotApproved(string transcript, string step)
    {
        Assert.False(ConversationEngine.IsFaithfulRewrite(transcript, step));
    }

    [Fact]
    public void UrduScriptComparatorDeliveryAndInclusion_AreNotDropped()
    {
        Assert.False(ConversationEngine.IsFaithfulRewrite("پانچ ہزار سے کم رکھنا", "price 5000"));
        Assert.False(ConversationEngine.IsFaithfulRewrite("آرڈر بارہ پر ڈیلیوری الگ ہے", "order 12 price 500"));
        Assert.False(ConversationEngine.IsFaithfulRewrite("ڈیلیوری شامل ہے", "order 12 price 500"));
    }

    [Fact]
    public void UrduScriptHedge_BecomingARiskyStep_IsRefused()
    {
        var decision = ConversationEngine.DecideRewrite("شاید آرڈر 12 کینسل کر دوں", new[] { "cancel order 12" }, new HashSet<long> { 12 });

        Assert.Equal(DecisionKind.Reject, decision.Kind);
    }

    [Theory]
    [InlineData(ConversationState.Idle, "stock Shirt 20", true)]
    [InlineData(ConversationState.Idle, "expense 500 petrol", true)]
    [InlineData(ConversationState.Idle, "delivery 250", false)]
    [InlineData(ConversationState.AwaitingOrderConfirmation, "haan", true)]
    [InlineData(ConversationState.AwaitingCancelConfirmation, "nahi", true)]
    [InlineData(ConversationState.Idle, "haan", false)]
    [InlineData(ConversationState.AwaitingOrderConfirmation, "haan lekin delivery 300", false)]
    [InlineData(ConversationState.Idle, "cancel 12", false)]
    [InlineData(ConversationState.Idle, "expense 500 petrol nahi", false)]
    [InlineData(ConversationState.Idle, "stock Shirt bees", false)]
    [InlineData(ConversationState.Idle, "shayad stock Shirt 20", false)]
    public void PlainSpokenCommands_SkipTheRewrite_OthersDoNot(ConversationState state, string transcript, bool skips)
    {
        Assert.Equal(skips, ConversationEngine.CanRunVoiceAsTyped(state, transcript));
    }

    [Theory]
    [InlineData("Shirt", "Shirt")]
    [InlineData("  Lawn Suit  ", "Lawn Suit")]
    [InlineData("Embroidered Chiffon Lawn Suit Three Piece Special", "Embroidered Chiffon Lawn Suit Three")]
    [InlineData("Supercalifragilisticexpialidocious-and-more-letters-here", "Supercalifragilisticexpialidocious-and-m")]
    public void LongKeywordNames_AreCutAtAWord_NotDropped(string name, string expected)
    {
        Assert.Equal(expected, OrderTrackerBot.Infrastructure.Ai.OpenAiAudioTranscriber.FitKeyword(name));
    }

    [Theory]
    [InlineData("ikhatar hazar", 71000)]            // one letter off "ikhattar"
    [InlineData("pachhatar hazar", 75000)]          // one letter off "pachhattar"
    public void MisspeltNumberWordNextToAMultiplier_IsReadWhenOneLetterOff(string text, long expected)
    {
        Assert.Contains(expected, SpokenNumbers.WordAmounts(text));
    }

    [Theory]
    [InlineData("saath hazar", true)]               // 60 thousand
    [InlineData("kuch saathi hazar", false)]        // everyday word, never corrected into a number
    public void FuzzyMatch_NeverTurnsAnEverydayOrAmbiguousWordIntoANumber(string text, bool readsAnAmount)
    {
        Assert.Equal(readsAnAmount, SpokenNumbers.WordAmounts(text).Count > 0);
    }

    [Fact]
    public void AmountWordTheEngineCannotRead_OnAHarmlessStep_IsShownForOneTap_InsteadOfAskingAgain()
    {
        var decision = ConversationEngine.DecideRewrite("kharcha packaging ka ekhatarr hazar", new[] { "expense 71000 packaging" }, null);

        // An expense is not risky: the understood command is offered for a tap (the button names the amount) and nothing has run yet.
        Assert.Equal(DecisionKind.Confirm, decision.Kind);
        Assert.Equal(new[] { "expense 71000 packaging" }, decision.Steps);
    }

    [Fact]
    public void AmountWordTheEngineCannotRead_WhenTheRewriteHasNoAmount_IsStillAskedAgain()
    {
        var decision = ConversationEngine.DecideRewrite("kharcha packaging ka ekhatarr hazar", new[] { "expense packaging" }, null);

        Assert.Equal(DecisionKind.Clarify, decision.Kind);
        Assert.Empty(decision.Steps);
    }

    [Fact]
    public void RefusedUnknownNumberWord_IsCounted_WordOnly()
    {
        UnknownNumberWordLog.Clear();

        ConversationEngine.DecideRewrite("Ayesha ko ekhatarr hazar ka order", new[] { "customer Ayesha price 71000" }, null);

        Assert.Contains(UnknownNumberWordLog.Snapshot(), x => x.Word == "ekhatarr" && x.Count >= 1);
    }

    [Fact]
    public void SavedNameThatWasNotSaidAsWritten_IsReportedWithWhatWasHeard()
    {
        var notes = ConversationEngine.NameMatches("hussain ka order cancel kar do", new[] { "cancel order 12 Hassan" }, new[] { "Hassan", "Sara" });

        Assert.Equal(new[] { ("hussain", "Hassan") }, notes);
    }

    [Theory]
    [InlineData("hassan ka order cancel kar do")]      // said exactly: nothing to report
    [InlineData("zainab ka order cancel kar do")]      // nothing close to Hassan was said
    [InlineData("حسن کا آرڈر کینسل کر دو")]              // Urdu script: a saved Latin name differs every time
    public void NameNote_IsQuiet_WhenTheNameWasSaidOrNothingIsClose(string transcript)
    {
        Assert.Empty(ConversationEngine.NameMatches(transcript, new[] { "cancel order 12 Hassan" }, new[] { "Hassan" }));
    }

    private static byte[] OggOpus(double seconds)
    {
        var data = new byte[3000];
        System.Text.Encoding.ASCII.GetBytes("OggS").CopyTo(data, 0);
        BitConverter.GetBytes((long)(seconds * 48000)).CopyTo(data, 6);
        return data;
    }

    [Theory]
    [InlineData(60, false)]
    [InlineData(90, false)]
    [InlineData(91, true)]
    [InlineData(300, true)]
    public void VoiceLimit_IsNinetySeconds_ReadFromTheOggFile(double seconds, bool tooLong)
    {
        Assert.Equal(tooLong, ConversationEngine.VoiceTooLong(OggOpus(seconds)));
    }

    [Fact]
    public void VoiceLimit_DoesNotTrustAHeaderThatClaimsAShortNoteOnAHugeFile()
    {
        var forged = OggOpus(5);
        Array.Resize(ref forged, ConversationEngine.MaxVoiceHardBytes + 1);
        System.Text.Encoding.ASCII.GetBytes("OggS").CopyTo(forged, 0);
        BitConverter.GetBytes((long)(5 * 48000)).CopyTo(forged, 6);

        Assert.True(ConversationEngine.VoiceTooLong(forged));
    }

    [Fact]
    public void VoiceLimit_FallsBackToSize_WhenTheLengthCannotBeRead()
    {
        Assert.False(ConversationEngine.VoiceTooLong(new byte[ConversationEngine.MaxVoiceBytes]));
        Assert.True(ConversationEngine.VoiceTooLong(new byte[ConversationEngine.MaxVoiceBytes + 1]));
    }

    [Theory]
    [InlineData(ConversationState.AwaitingOrderConfirmation, "haan kar do", "yes")]
    [InlineData(ConversationState.AwaitingOrderConfirmation, "Theek hai.", "yes")]
    [InlineData(ConversationState.AwaitingCancelConfirmation, "ٹھیک ہے", "yes")]
    [InlineData(ConversationState.AwaitingCancelConfirmation, "mat karo", "no")]
    [InlineData(ConversationState.AwaitingResetConfirmation, "رہنے دو", "no")]
    [InlineData(ConversationState.AwaitingOrderConfirmation, "haan lekin delivery 300", "")]   // another word: the rewrite decides
    [InlineData(ConversationState.AwaitingOrderConfirmation, "theek hai ruko", "")]
    [InlineData(ConversationState.Idle, "haan kar do", "")]                                      // nothing is waiting on a yes
    [InlineData(ConversationState.AwaitingOrderConfirmation, "حصے سیو کر دو", "yes")]            // Whisper's "اسے سیو کر دو"
    [InlineData(ConversationState.AwaitingOrderConfirmation, "اسے محفوظ کر دو.", "yes")]
    public void EverydayYesNoPhrases_AreReadLocally_OnlyWhileAYesNoWaits(ConversationState state, string transcript, string expected)
    {
        var found = ConversationEngine.TryLocalYesNo(state, transcript, out var step);

        Assert.Equal(expected.Length > 0, found);
        Assert.Equal(expected, step);
    }

    [Fact]
    public void IdleGuidance_NeverSendsASetUpSellerBackToStart()
    {
        var ready = new OrderTrackerBot.Domain.Entities.Seller { WhatsAppPhoneNumber = "923001234567", OnboardingComplete = true };
        var fresh = new OrderTrackerBot.Domain.Entities.Seller { WhatsAppPhoneNumber = "923001234567", OnboardingComplete = false };

        Assert.DoesNotContain("\"start\"", ConversationEngine.GuidanceFor(ConversationState.Idle, new SessionContextData(), ready));
        Assert.Contains("\"start\"", ConversationEngine.GuidanceFor(ConversationState.Idle, new SessionContextData(), fresh));
        Assert.Contains("save", ConversationEngine.GuidanceFor(ConversationState.Idle, new SessionContextData { PendingProductJson = "[]" }, ready));
    }

    // Live 10:09 PM: a long sentence about the open card ended in "سیو کرو" and got no answer.
    [Theory]
    [InlineData("یہ پروڈکٹ جو بھی ابھی میرے سامنے کھلا ہے اس کو سیو کرو۔", "yes")]
    [InlineData("is product ko save kar do", "yes")]
    [InlineData("اسے سیو نہیں کرنا", null)]
    [InlineData("save mat karo", null)]
    [InlineData("اس کو سیو کرو قیمت 3000", null)]
    [InlineData("kuch aur likho", null)]
    public void SpokenProductAnswer_ReadsALongSaveSentence_ButNotARefusalOrAFigure(string transcript, string? expected) =>
        Assert.Equal(expected, ConversationEngine.SpokenProductAnswer(transcript));

    [Theory]
    [InlineData("حصے سیو کر دو.", "yes")]
    [InlineData("اسے سیو کر دو", "yes")]
    [InlineData("سیو کریں", "yes")]
    [InlineData("اسے محفوظ کر دو", "yes")]
    [InlineData("ہاں", "yes")]
    public void SpokenProductAnswer_ReadsUrduSaveWords_WithoutTheModel(string transcript, string expected) =>
        Assert.Equal(expected, ConversationEngine.SpokenProductAnswer(transcript));

    [Theory]
    [InlineData("ik hazaar", 1000)]
    [InlineData("panj sou", 500)]
    [InlineData("paanj hajaar", 5000)]
    [InlineData("bis hajaar", 20000)]
    [InlineData("dus sou", 1000)]
    [InlineData("baarah hazzar", 12000)]
    [InlineData("teen lakkh", 300000)]
    [InlineData("chhey sou", 600)]
    public void MoreSpokenNumberSpellings_AreRead(string text, long expected)
    {
        Assert.Contains(expected, SpokenNumbers.WordAmounts(text));
    }

    [Fact]
    public void ConfidentTranscript_BecomingARiskyStep_StillExecutes()
    {
        var decision = ConversationEngine.DecideRewrite("order 12 cancel kar do", new[] { "cancel order 12" }, new HashSet<long> { 12 });

        Assert.Equal(DecisionKind.Execute, decision.Kind);
    }

    [Fact]
    public void HarmlessRewrite_WithAnAmountMissing_WaitsForYes_AndNamesTheAmount()
    {
        var decision = ConversationEngine.DecideRewrite("Lawn Suit teen hazaar paanch sau", new[] { "Lawn Suit - 3000" }, null);

        Assert.Equal(DecisionKind.Confirm, decision.Kind);
        Assert.Equal(new[] { "Lawn Suit - 3000" }, decision.Steps);
        Assert.Contains("3500", decision.Message);
    }

    [Fact]
    public void RiskyRewrite_WithAnAmountMissing_IsShownForConfirmation_AndNamesTheAmount()
    {
        var decision = ConversationEngine.DecideRewrite("order 12 ka price teen hazaar paanch sau", new[] { "price 1 = 3000" }, new HashSet<long> { 12 });

        Assert.Equal(DecisionKind.Confirm, decision.Kind);
        Assert.Equal(new[] { "price 1 = 3000" }, decision.Steps);
        Assert.Contains("3500", decision.Message);
    }

    [Fact]
    public void UnfaithfulRewrite_ThatIsHarmless_AsksAgain()
    {
        var decision = ConversationEngine.DecideRewrite("teen nahi, do piece", new[] { "quantity 3" }, null);

        Assert.Equal(DecisionKind.Clarify, decision.Kind);
        Assert.Empty(decision.Steps);
        Assert.False(string.IsNullOrWhiteSpace(decision.Message));
    }
}
