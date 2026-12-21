using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using Xunit;

namespace OrderTrackerBot.Tests;

// A ledger / cash-book page: each money-out row becomes one dated expense command behind one YES.
public class LedgerReaderTests
{
    // 2026-12-02 12:00 UTC = 2 December in Pakistan.
    private static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    private static AiLedgerEntry Row(string? date, decimal? amount, string? note, double? confidence = 0.9) =>
        new() { Date = date, Amount = amount, Note = note, Confidence = confidence };

    [Fact]
    public void Illegible_or_generic_notes_are_left_blank_not_saved_as_names()
    {
        var reading = new AiPictureReading { Entries = { Row("30/11", 80, "[غیر واضح]"), Row("30/11", 90, "آئٹم"), Row("30/11", 100, "آئل") } };

        var steps = ConversationEngine.BuildLedgerSteps(reading, Now).Select(s => s.Step).ToList();

        Assert.Equal(new[] { "expense 80 on 30/11/2026", "expense 90 on 30/11/2026", "expense 100 آئل on 30/11/2026" }, steps);
    }

    [Fact]
    public void One_guessed_word_repeated_across_unclear_lines_is_dropped_but_amounts_stay()
    {
        var reading = new AiPictureReading { Entries = { Row("30/11", 100, "پینٹ"), Row("30/11", 250, "پینٹ"), Row("30/11", 75, "پینٹ"), Row("30/11", 400, "پینٹ"), Row("30/11", 60, "chai") } };

        var steps = ConversationEngine.BuildLedgerSteps(reading, Now).Select(s => s.Step).ToList();

        Assert.Equal(new[] { "expense 100 on 30/11/2026", "expense 250 on 30/11/2026", "expense 75 on 30/11/2026", "expense 400 on 30/11/2026", "expense 60 chai on 30/11/2026" }, steps);
    }

    [Fact]
    public void Each_row_becomes_a_dated_expense_command_that_parses()
    {
        var reading = new AiPictureReading { Entries = { Row("30/11", 120, "chai"), Row("30/11/2026", 1250, null) } };

        var steps = ConversationEngine.BuildLedgerSteps(reading, Now);

        Assert.Equal(new[] { "expense 120 chai on 30/11/2026", "expense 1250 on 30/11/2026" }, steps.Select(s => s.Step));
        foreach (var (step, _) in steps)
        {
            var cmd = CommandParser.TryParse(step);
            Assert.Equal(CommandKind.Expense, cmd?.Kind);
            Assert.NotNull(cmd!.Text2);
        }
    }

    [Fact]
    public void Rows_without_an_amount_or_a_usable_date_are_left_out()
    {
        var reading = new AiPictureReading
        {
            Entries = { Row("31/02", 100, "b"), Row("5/12/2026", 100, "future"), Row("1/1/2020", 100, "old"), Row("30/11", null, "c"), Row("30/11", 0, "d"), Row("30/11", 50, "ok") }
        };

        var steps = ConversationEngine.BuildLedgerSteps(reading, Now);

        Assert.Equal(new[] { "expense 50 ok on 30/11/2026" }, steps.Select(s => s.Step));
    }

    [Fact]
    public void Low_confidence_rows_are_marked_doubtful_and_a_page_is_capped()
    {
        var reading = new AiPictureReading { Entries = { Row("30/11", 10, "x", 0.4) } };
        reading.Entries.AddRange(Enumerable.Range(1, 40).Select(i => Row("30/11", i, $"chai {i}")));

        var steps = ConversationEngine.BuildLedgerSteps(reading, Now);

        Assert.Equal(ConversationEngine.MaxLedgerSteps, steps.Count);
        Assert.True(steps[0].Doubtful);
        Assert.False(steps[1].Doubtful);
    }

    [Fact]
    public void Header_page_date_is_used_not_a_later_camera_timestamp()
    {
        // The reader reports the handwritten header date (30/11/26) and ignores the phone's "01 December 2026" stamp; blank row dates take the header.
        var reading = new AiPictureReading { PageDate = "30/11/26", Entries = { Row(null, 120, "chai"), Row("", 300, "kiraya") } };

        var steps = ConversationEngine.BuildLedgerSteps(reading, Now).Select(s => s.Step).ToList();

        Assert.Equal(new[] { "expense 120 chai on 30/11/2026", "expense 300 kiraya on 30/11/2026" }, steps);
    }

    [Fact]
    public void Ledger_list_shows_name_hint_only_when_a_row_has_no_name()
    {
        var named = ConversationEngine.BuildLedgerSteps(new AiPictureReading { PageDate = "30/11/26", Entries = { Row(null, 120, "chai") } }, Now).Select(s => s.Step).ToList();
        var unnamed = ConversationEngine.BuildLedgerSteps(new AiPictureReading { PageDate = "30/11/26", Entries = { Row(null, 120, "chai"), Row(null, 50, "[غیر واضح]") } }, Now).Select(s => s.Step).ToList();

        var (namedText, _) = ConversationEngine.LedgerListText(named, new HashSet<string>(), Now);
        var (unnamedText, _) = ConversationEngine.LedgerListText(unnamed, new HashSet<string>(), Now);

        Assert.DoesNotContain(MessageTemplates.Get("photo.ledger.nameshint"), namedText);
        Assert.Contains(MessageTemplates.Get("photo.ledger.nameshint"), unnamedText);
        Assert.EndsWith(MessageTemplates.Get("photo.ledger.nameshint"), unnamedText);
    }

    [Fact]
    public void Page_over_the_batch_cap_is_flagged_as_truncated()
    {
        var full = new AiPictureReading { Entries = { } };
        full.Entries.AddRange(Enumerable.Range(1, ConversationEngine.MaxLedgerSteps + 5).Select(i => Row("30/11", i, $"chai {i}")));
        var rows = ConversationEngine.BuildLedgerSteps(full, Now);

        Assert.True(ConversationEngine.LedgerPageTruncated(full, rows.Count));
        Assert.False(ConversationEngine.LedgerPageTruncated(new AiPictureReading { Entries = { Row("30/11", 1, "a") } }, 1));
    }

    [Fact]
    public void A_full_page_list_fits_one_interactive_body()
    {
        var reading = new AiPictureReading();
        reading.Entries.AddRange(Enumerable.Range(1, 40).Select(i => Row("30/11", 1000 + i, "packaging")));
        var shown = "\n" + string.Join("\n", ConversationEngine.BuildLedgerSteps(reading, Now).Select(s => $"• {s.Step}"));

        var body = MessageTemplates.Get("media.002", MessageTemplates.Get("voice-confirm.021", "ledger", shown))
                   + "\n\n" + MessageTemplates.Get("photo.006") + "\n" + MessageTemplates.Get("photo.007");

        Assert.True(body.Length <= 1024, $"body is {body.Length} characters");
    }

    [Theory]
    [InlineData("28/11", 2026, 11, 28)]
    [InlineData("28-11-25", 2025, 11, 28)]
    [InlineData("2/12", 2026, 12, 2)]
    [InlineData("3/12", 2025, 12, 3)]       // no year and still ahead of today: last year
    [InlineData("28/2/2026", 2026, 2, 28)]
    public void Resolves_day_first_dates_in_pakistan_time(string typed, int year, int month, int day)
    {
        Assert.True(ExpenseDates.TryResolve(typed, Now, out var date));
        Assert.Equal(new DateTime(year, month, day), date);
    }

    [Theory]
    [InlineData("31/4")]
    [InlineData("0/5")]
    [InlineData("12/13")]
    [InlineData("5/12/2026")]               // tomorrow
    [InlineData("1/1/2025")]                // over 400 days back
    [InlineData("yesterday")]
    [InlineData(null)]
    public void Rejects_impossible_future_or_old_dates(string? typed) =>
        Assert.False(ExpenseDates.TryResolve(typed, Now, out _));

    [Fact]
    public void Late_evening_utc_is_already_tomorrow_in_pakistan()
    {
        var lateUtc = new DateTime(2026, 12, 2, 20, 0, 0, DateTimeKind.Utc);   // 3 Dec, 01:00 PKT
        Assert.True(ExpenseDates.TryResolve("3/12", lateUtc, out var date));
        Assert.Equal(new DateTime(2026, 12, 3), date);
    }

    [Theory]
    [InlineData("expense 500 chai on 28/11", "chai", "28/11")]
    [InlineData("expense 500 on 28/11/2026", "", "28/11/2026")]
    [InlineData("kharcha 1,200 rent on 1-12", "rent", "1-12")]
    public void Expense_command_takes_an_optional_date(string message, string note, string date)
    {
        var cmd = CommandParser.TryParse(message);

        Assert.Equal(CommandKind.Expense, cmd?.Kind);
        Assert.Equal(note, cmd!.Text);
        Assert.Equal(date, cmd.Text2);
    }

    [Fact]
    public void Expense_command_without_a_date_is_unchanged()
    {
        var cmd = CommandParser.TryParse("expense 500 packaging");

        Assert.Equal(CommandKind.Expense, cmd?.Kind);
        Assert.Equal("packaging", cmd!.Text);
        Assert.Null(cmd.Text2);
    }

    [Theory]
    [InlineData("ledger")]
    [InlineData("yeh register hai")]
    [InlineData("roznamcha")]
    [InlineData("روزنامچہ")]
    public void Ledger_words_label_a_picture(string reply)
    {
        Assert.True(PictureLabels.TryParseReply(reply, out var kind));
        Assert.Equal(PictureLabels.Ledger, kind);
    }
}
