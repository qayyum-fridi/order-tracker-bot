using System.Reflection;
using OrderTrackerBot.Infrastructure.Ai;
using Xunit;

namespace OrderTrackerBot.Tests;

public class WhisperPromptTests
{
    [Fact]
    public void Prompt_without_names_carries_the_commerce_terms_in_roman_and_urdu_script()
    {
        var prompt = OpenAiAudioTranscriber.BuildPrompt("Pakistani seller order bot.", null);

        Assert.Contains("udhaar (ادھار)", prompt);
        Assert.Contains("baqi (باقی)", prompt);
        Assert.Contains("advance", prompt);
        Assert.Contains("delivery", prompt);
    }

    [Fact]
    public void Seller_names_follow_the_terms_and_stay_within_the_prompt_limit()
    {
        var names = Enumerable.Range(1, 200).Select(i => $"Customer Number {i}").ToList();

        var prompt = OpenAiAudioTranscriber.BuildPrompt("Style.", names);

        Assert.Contains("Common terms:", prompt);
        Assert.True(prompt.IndexOf("Common terms:", StringComparison.Ordinal) < prompt.IndexOf("Names: ", StringComparison.Ordinal));
        Assert.True(prompt.Length <= 600 + 2, $"prompt is {prompt.Length} characters");
    }

    [Fact]
    public void Terms_are_not_repeated_when_the_configured_hint_already_has_them()
    {
        var configured = "Shop bot. Ali ka udhaar 500 advance.";

        Assert.Equal(configured, OpenAiAudioTranscriber.WithCommerceTerms(configured));
        Assert.Equal(1, CountOf(OpenAiAudioTranscriber.WithCommerceTerms("Shop bot."), "Common terms:"));
    }

    [Fact]
    public void The_interpreter_prompt_tells_the_model_to_keep_only_the_final_correction()
    {
        var field = typeof(OpenAiTurnInterpreter).GetField("Prompt", BindingFlags.NonPublic | BindingFlags.Static);
        var prompt = (string)field!.GetRawConstantValue()!;

        Assert.Contains("Self-corrections", prompt);
        Assert.Contains("ONLY the final corrected value", prompt);
    }

    private static int CountOf(string text, string part) => text.Split(part).Length - 1;
}
