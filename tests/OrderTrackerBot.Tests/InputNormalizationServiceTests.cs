using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class InputNormalizationServiceTests
{
    [Theory]
    [InlineData("Rs. 5,000/-", "5000")]
    [InlineData("Rs 1,250", "1250")]
    [InlineData("₨ 300/-", "300")]
    [InlineData("1,23 rupay", "1,23 rupay")]
    [InlineData("order 12 ka 2,500 ka bill", "order 12 ka 2500 ka bill")]
    public void Currency_and_grouped_amounts_become_plain_digits(string raw, string expected) =>
        Assert.Equal(expected, InputNormalizationService.Normalize(raw).Text);

    [Theory]
    [InlineData("umm mark 3 shipped", "mark 3 shipped")]
    [InlineData("hmm, Ali ka order 2 uh", "Ali ka order 2")]
    public void Voice_fillers_are_removed_from_transcripts(string raw, string expected) =>
        Assert.Equal(expected, InputNormalizationService.Normalize(raw, InputModality.Voice).Text);

    [Fact]
    public void Typed_text_keeps_fillers_because_they_are_seller_words() =>
        Assert.Equal("umm mark 3 shipped", InputNormalizationService.Normalize("umm mark 3 shipped").Text);

    [Fact]
    public void Filler_inside_a_word_is_never_removed() =>
        Assert.Equal("humara order 4", InputNormalizationService.Normalize("humara order 4", InputModality.Voice).Text);

    [Fact]
    public void Original_text_is_kept_unchanged_next_to_normalized_text()
    {
        var result = InputNormalizationService.Normalize("Rs. 5,000/-", InputModality.Voice);

        Assert.Equal("Rs. 5,000/-", result.Original);
        Assert.Equal("5000", result.Text);
        Assert.Equal(InputModality.Voice, result.Modality);
    }

    [Fact]
    public void Language_is_urdu_for_urdu_script_and_roman_otherwise()
    {
        Assert.Equal("ur", InputNormalizationService.Normalize("آرڈر 5 شپ کریں").Language);
        Assert.Equal("roman", InputNormalizationService.Normalize("mark 5 shipped").Language);
    }

    [Fact]
    public void Missing_input_normalizes_to_empty_text() =>
        Assert.Equal(string.Empty, InputNormalizationService.Normalize(null).Text);

    [Theory]
    [InlineData("یار، ثنا کا آرڈر لکھ لو۔ ٹو لان سوٹ، پرائس چار ہزار ایچ", "یار، ثنا کا آرڈر لکھ لو۔ 2 لان سوٹ، پرائس چار ہزار ایچ")]
    [InlineData("ثنا کا آرڈر، ٹو لان سوٹ اور تھری شرٹ", "ثنا کا آرڈر، 2 لان سوٹ اور 3 شرٹ")]
    [InlineData("ثنا کا آرڈر لکھیں ٹو لان سوٹ", "ثنا کا آرڈر لکھیں 2 لان سوٹ")]
    [InlineData("ٹو لان سوٹ ثنا کو", "2 لان سوٹ ثنا کو")]
    [InlineData("ثنا کا آرڈر لکھ لو۔ فور لان سوٹ، پرائس چار ہزار", "ثنا کا آرڈر لکھ لو۔ 4 لان سوٹ، پرائس چار ہزار")]
    [InlineData("ثنا کا آرڈر، ایٹ بلیک لان سوٹ اور فور شرٹس", "ثنا کا آرڈر، 8 بلیک لان سوٹ اور 4 شرٹس")]
    [InlineData("ثنا کو ٹو لان سوٹ بھیجنے ہیں", "ثنا کو 2 لان سوٹ بھیجنے ہیں")]
    [InlineData("علی کو ایٹ کلو چینی", "علی کو 8 کلو چینی")]
    public void An_english_count_in_urdu_letters_is_a_number_in_a_voice_note(string said, string text) =>
        Assert.Equal(text, InputNormalizationService.Normalize(said, InputModality.Voice).Text);

    [Theory]
    [InlineData("ثنا کا آرڈر، تھری پیس سوٹ")]
    [InlineData("ثنا کا آرڈر، ٹو ایکس ایل شرٹ")]
    [InlineData("نمبر لکھیں، زیرو تھری ٹو ون فور")]
    [InlineData("پرائس، ٹو تھاؤزنڈ روپے")]
    [InlineData("آرڈر ٹو علی")]
    [InlineData("فور علی، ایٹ گلبرگ لاہور")]
    [InlineData("ٹوٹل بتائیں، ٹوکری")]
    [InlineData("پرائس فور لان سوٹ چار ہزار")]
    [InlineData("ایڈریس، ایٹ گلبرگ لاہور")]
    [InlineData("ٹوئنٹی فور لان سوٹ")]
    [InlineData("فور علی لان سوٹ")]
    [InlineData("ثنا کو فور پیس سوٹ")]
    public void Names_phones_amounts_and_prepositions_are_kept(string said) =>
        Assert.Equal(said, InputNormalizationService.Normalize(said, InputModality.Voice).Text);

    /// <summary>Typed or spoken, the count is a digit the quantity parser reads and the item keeps its own name.</summary>
    [Theory]
    [InlineData("ٹو لان سوٹ", 2, "لان سوٹ")]
    [InlineData("ٹو سوٹ", 2, "سوٹ")]
    [InlineData("فور لان سوٹ", 4, "لان سوٹ")]
    [InlineData("فور کھدر سوٹ", 4, "کھدر سوٹ")]
    [InlineData("فائیو شرٹس", 5, "شرٹس")]
    [InlineData("فائو شرٹس", 5, "شرٹس")]
    [InlineData("سکس کرتے", 6, "کرتے")]
    [InlineData("سیون دوپٹے", 7, "دوپٹے")]
    [InlineData("ایٹ کھدر سوٹ", 8, "کھدر سوٹ")]
    [InlineData("ایٹ پیس", 8, "پیس")]
    [InlineData("نائن بیگز", 9, "بیگز")]
    [InlineData("ٹین لان سوٹ", 10, "لان سوٹ")]
    [InlineData("ون لان سوٹ", 1, "لان سوٹ")]
    [InlineData("ٹو تھری پیس سوٹ", 2, "تھری پیس سوٹ")]
    public void A_transliterated_count_before_an_item_is_its_quantity(string said, int quantity, string item)
    {
        foreach (var modality in new[] { InputModality.Text, InputModality.Voice })
        {
            var text = InputNormalizationService.Normalize(said, modality).Text;
            Assert.Equal($"{quantity} {item}", text);
            Assert.Equal(quantity, ProductQuantityParser.Parse(text).OrderedQuantity);
        }
    }

    [Theory]
    [InlineData("ایک تھری پیس سوٹ")]
    [InlineData("1 ٹو پیس سوٹ")]
    [InlineData("تھری پیس سوٹ")]
    [InlineData("ٹو پیس سوٹ")]
    public void The_piece_count_of_a_suit_is_never_the_quantity(string said)
    {
        var text = InputNormalizationService.Normalize(said, InputModality.Voice).Text;
        Assert.Equal(said, text);
        Assert.True(ProductQuantityParser.Parse(text).OrderedQuantity is null or 1);
        Assert.True(SpokenNumbers.SmallCounts(text).All(n => n == 1));
    }

    [Theory]
    [InlineData("ایک", 1)]
    [InlineData("دو", 2)]
    [InlineData("تین", 3)]
    [InlineData("چار", 4)]
    [InlineData("پانچ", 5)]
    [InlineData("چھ", 6)]
    [InlineData("سات", 7)]
    [InlineData("آٹھ", 8)]
    [InlineData("نو", 9)]
    [InlineData("دس", 10)]
    public void Urdu_number_words_keep_their_text_and_are_read_as_counts(string word, int count)
    {
        var text = InputNormalizationService.Normalize(word + " لان سوٹ", InputModality.Voice).Text;
        Assert.Equal(word + " لان سوٹ", text);
        Assert.Equal(count, Assert.Single(SpokenNumbers.SmallCounts(text)));
    }

    /// <summary>Even if the model still answers 1, the digit in the text no longer matches the draft, so the bot asks instead of saving.</summary>
    [Fact]
    public void A_wrong_quantity_from_the_model_is_noticed()
    {
        var text = InputNormalizationService.Normalize("ثنا کو ٹو لان سوٹ بھیجنے ہیں", InputModality.Voice).Text;
        Assert.Equal(2, ProductQuantityParser.UnmatchedQuantity(text, new[] { 1 }, Array.Empty<decimal>()));
    }
}
