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
    public void Names_phones_amounts_and_prepositions_are_kept(string said) =>
        Assert.Equal(said, InputNormalizationService.Normalize(said, InputModality.Voice).Text);

    [Fact]
    public void Typed_text_is_not_changed() =>
        Assert.Equal("ٹو لان سوٹ", InputNormalizationService.Normalize("ٹو لان سوٹ").Text);
}
