using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

// Screens 0 / 0b / 10e: post-language start choice, "change language" anytime, and the Business Setup summary.
// Wording lives in Templates/Messages/language.json; button labels stay here because the engine matches on them.
public partial class ConversationEngine
{
    // "Language badlein" was the third button; the seller has just picked a language, so that slot now offers moving data over (typing "change language" still works).
    private static readonly string[] StartChoiceButtons = { MessageTemplates.Get("language.start.setup"), MessageTemplates.Get("language.start.guide"), "📥 Purana data" };
    private string[] StartChoiceButtonsFor() => _features.OldDataImport ? StartChoiceButtons : StartChoiceButtons[..2];
    private static readonly string[] BusinessNameButtons =
        { MessageTemplates.Get("business.name.button.guide"), MessageTemplates.Get("business.name.button.language"), MessageTemplates.Get("business.name.button.later") };
    // The guide was just sent above the question, so its button is left out.
    private static readonly string[] BusinessNameButtonsAfterGuide = BusinessNameButtons[1..];
    private static readonly string[] AfterLanguageButtons = { "📋 Menu", "📦 New Order", "📖 Guide" };
    private static readonly string[] BusinessSetupButtons = { "Business Info", "Payment Method", "Language" };
    // Normalised (ButtonWords) labels of the start and name-step buttons, so a tap is never saved as a shop name.
    private static readonly HashSet<string> ButtonLikeOnboardingWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "setup shuru karein", "pehle guide dekhein", "guide dekhein", "purana data", "puraana data",
        "language badlein", "zaban tabdeel karein", "change language", "baad mein karunga", "baad mein karein", "baad mein"
    };

    private static string LanguageChosenText(string language, bool onboarding) => (language, onboarding) switch
    {
        (Lang.UrduScript, true) => MessageTemplates.Get("language.chosen.onboarding.urdu"),
        (Lang.English, true) => MessageTemplates.Get("language.chosen.onboarding.english"),
        (_, true) => MessageTemplates.Get("language.chosen.onboarding.roman"),
        (Lang.UrduScript, false) => MessageTemplates.Get("language.chosen.urdu"),
        (Lang.English, false) => MessageTemplates.Get("language.chosen.english"),
        _ => MessageTemplates.Get("language.chosen.roman")
    };

    private Task AskBusinessNameAsync(Seller seller, ConversationSession session, CancellationToken ct, bool guideShown = false)
    {
        SetState(session, ConversationState.OnboardingBusinessName);
        return _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber,
            MessageTemplates.Get("business.name.ask"), guideShown ? BusinessNameButtonsAfterGuide : BusinessNameButtons, ct);
    }

    private Task AskLanguageAsync(Seller seller, CancellationToken ct) =>
        _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("language.ask"), Lang.ButtonLabels, ct);

    /// <summary>Called when the seller picks a language during onboarding (screen 0).</summary>
    private async Task OnboardingLanguageChosenAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        if (!Lang.TryResolve(message, out var language))
        {
            await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, LanguagePromptText, Lang.ButtonLabels, ct);
            return;
        }
        seller.PreferredLanguage = language;
        if (ctx.ReturnToShopName)
        {
            ctx.ReturnToShopName = false;
            await AskBusinessNameAsync(seller, session, ct);
            return;
        }
        SetState(session, ConversationState.OnboardingStartChoice);
        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, LanguageChosenText(seller.PreferredLanguage, true), StartChoiceButtonsFor(), ct);
    }

    /// <summary>A language button tapped again after the language is already chosen (duplicate tap). Matched on the same normalised words as the other buttons.</summary>
    private static bool IsLanguageButton(string message) =>
        Lang.ButtonLabels.Any(label => ButtonWords(label) == ButtonWords(message));

    /// <summary>A setup button typed or tapped in its English or Urdu wording, as the Roman Urdu label the handlers match; other text is unchanged.</summary>
    private static string SetupButtonAsRoman(string message)
    {
        var words = ButtonWords(message);
        foreach (var label in StartChoiceButtons.Concat(BusinessNameButtons))
            foreach (var language in new[] { Lang.English, Lang.UrduScript })
                if (MessageTranslations.TryTranslate(label, language, out var shown) && ButtonWords(shown) == words) return label;
        return message;
    }

    private async Task HandleOnboardingStartChoiceAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        message = SetupButtonAsRoman(message);
        // A name offered at the last message waits for yes / no; any other message is handled as usual below.
        if (ctx.PendingShopName is { } pendingName)
        {
            ctx.PendingShopName = null;
            if (CommandParser.IsAffirmative(message))
            {
                SetState(session, ConversationState.OnboardingBusinessName);
                await HandleOnboardingAsync(seller, session, ctx, pendingName, ct);
                return;
            }
            if (CommandParser.IsNegative(message))
            {
                await AskBusinessNameAsync(seller, session, ct);
                return;
            }
        }
        // "1" / "2" / "3" typed instead of a tap: the button in that place.
        var buttons = StartChoiceButtonsFor();
        if (int.TryParse(message.Trim(), out var picked))
        {
            // A number with no button ("3" when only two are shown) is not a choice and not a shop name: show the choices again.
            if (picked < 1 || picked > buttons.Length)
            {
                await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("guidance.004"), buttons, ct);
                return;
            }
            message = buttons[picked - 1];
        }
        // The shop's name typed straight away ("Ali Clothing") answers the next question, but a spoken or typed sentence ("Mera naam Ali Clothing hai")
        // may not be a name, so it is saved only after the seller says yes.
        // A greeting or small talk is not a shop name: the AI says so for any wording, and the start choice is shown again instead of asking to save it.
        // With no AI answer the usual yes / no confirmation below still protects the name.
        else if (IsTypedShopName(message) && await _ai.LooksLikeBusinessNameAsync(message.Trim(), ct) != false)
        {
            ctx.PendingShopName = message.Trim();
            await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("business.name.confirm", ctx.PendingShopName),
                new[] { MessageTemplates.Get("business.name.confirm.yes"), MessageTemplates.Get("business.name.confirm.no") }, ct);
            return;
        }

        // A repeated language tap must not restart the language step or lose the start choice: show the start choice again.
        if (IsLanguageButton(message))
        {
            await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("guidance.004"), StartChoiceButtonsFor(), ct);
            return;
        }

        var choice = ButtonWords(message);
        if (choice.Contains("language") || choice == "zaban tabdeel karein")
        {
            SetState(session, ConversationState.OnboardingLanguage);
            await AskLanguageAsync(seller, ct);
            return;
        }

        // "Purana data" (or typing import / import template customers): explain, offer the template files, and stay on this choice.
        // The seller then sends the filled file, or taps "Setup shuru karein" to carry on.
        if (choice is "purana data" or "puraana data" || CommandParser.TryParse(message) is { Kind: CommandKind.ImportHelp or CommandKind.ImportTemplate })
        {
            var import = CommandParser.TryParse(message);
            if (import is { Kind: CommandKind.ImportTemplate })
                await HandleImportTemplateAsync(seller, import.Text, ct);
            else
                await HandleImportHelpAsync(seller, ct);
            return;
        }

        // Only a setup or guide answer starts setup. Anything else ("kal order kitne aaye", "menu", "hi") is not an answer to this question:
        // the choices come back instead of the shop-name step starting unasked.
        if (!(choice.Contains("guide") || choice.Contains("setup") || choice.Contains("shuru") || StartChoiceAnswerWords.Contains(choice)
              || AcknowledgementWords.Contains(choice) || CommandParser.IsAffirmative(message)))
        {
            await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("guidance.004"), StartChoiceButtonsFor(), ct);
            return;
        }

        if (choice.Contains("guide"))
            await ReplyAsync(seller, ShortGuideFor(seller), ct);

        await AskBusinessNameAsync(seller, session, ct, guideShown: choice.Contains("guide"));
    }

    /// <summary>At the shop-name question: runs a button tap, and rejects text that is not a name, so neither is saved as the business name.</summary>
    private async Task<bool> TryOnboardingShortcutAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        var choice = ButtonWords(SetupButtonAsRoman(message));
        // "Pehle guide dekhein" is the start-step button label; sellers type it back when they reply to the question.
        if (choice is "guide dekhein" or "guide" or "pehle guide dekhein")
        {
            await ReplyAsync(seller, ShortGuideFor(seller), ct);
            await AskBusinessNameAsync(seller, session, ct, guideShown: true);
            return true;
        }

        if (choice is "zaban tabdeel karein" or "language badlein" or "change language")
        {
            ctx.ReturnToShopName = true;
            SetState(session, ConversationState.OnboardingLanguage);
            await AskLanguageAsync(seller, ct);
            return true;
        }

        if (choice is "baad mein karein" or "baad mein karunga" or "baad mein" or "skip")
        {
            await DeferSetupAsync(seller, session, ctx, ct);
            return true;
        }

        if (IsOnboardingGreeting(message))
        {
            await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber,
                MessageTemplates.Get(SalamWords.IsMatch(ButtonWords(message)) ? "business.name.greeting.salam" : "business.name.greeting"), BusinessNameButtons, ct);
            return true;
        }

        // A start-step or language button that reached the name question (an old or mangled tap) is never the shop name: ask again, move on only after a real name.
        if (ButtonLikeOnboardingWords.Contains(choice) || IsLanguageButton(message))
        {
            await AskBusinessNameAsync(seller, session, ct);
            return true;
        }

        // Digits or symbols, a question, a one-word reply or a command: not a shop name. Say so and ask again instead of saving it.
        if (!message.Any(char.IsLetter) || IsNotAShopName(message))
        {
            await ReplyAsync(seller, MessageTemplates.Get("business.name.invalid", message.Trim()), ct);
            await AskBusinessNameAsync(seller, session, ct);
            return true;
        }

        return false;
    }

    // Matched on ButtonWords, and only during setup: in CommandParser a greeting is silent, and "assalam o alaikum" after setup should still get a reply.
    private static readonly Regex GreetingWords = new(
        @"^(?:hi|hello|hey|aoa|(?:as+)?\s*sala+m(?:\s*u?\s*o?\s*a?laikum)?|(?:السلام|اسلام)\s+علیکم|سلام|ہیلو)(?:\s+(?:ji|jee|bhai|جی|بھائی))?$", RegexOptions.Compiled);
    private static readonly Regex SalamWords = new(@"sala+m|^aoa|سلام|علیکم", RegexOptions.Compiled);

    private static bool IsOnboardingGreeting(string message) => GreetingWords.IsMatch(ButtonWords(message));

    /// <summary>"Baad mein karein": setup ends without a shop name and the trial starts, as when an order is sent during setup.</summary>
    private async Task DeferSetupAsync(Seller seller, ConversationSession session, SessionContextData ctx, CancellationToken ct)
    {
        seller.OnboardingComplete = true;
        StartTrial(seller);
        SetState(session, ConversationState.Idle);
        ctx.PendingShopName = null;
        ctx.ReturnToShopName = false;
        var text = MessageTemplates.Get("business.name.later");
        if (TrialStartedText(seller).Trim() is { Length: > 0 } trial) text += "\n\n" + trial;
        await ReplyAsync(seller, text, ct);
    }

    // Only the labelled form ("dukaan ka naam: Ali Clothing"), so no ordinary message is taken as a name.
    private static readonly Regex ShopNameLine = new(
        @"^(?:(?:dukaan|dukan|shop|business)(?:\s+ka)?\s+(?:naam|name)|(?:دکان|دوکان|کاروبار)(?:\s+کا)?\s+نام)\s*[:：]\s*(?<name>.+?)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The shop name added after setup was deferred. Only while no name is saved.</summary>
    private async Task<bool> TrySaveDeferredShopNameAsync(Seller seller, ConversationSession session, string message, CancellationToken ct)
    {
        if (session.State != ConversationState.Idle || !seller.OnboardingComplete || !string.IsNullOrWhiteSpace(seller.BusinessName)) return false;
        var match = ShopNameLine.Match(message.Trim());
        if (!match.Success || !match.Groups["name"].Value.Any(char.IsLetter)) return false;
        seller.BusinessName = FitShopName(match.Groups["name"].Value);
        await ReplyAsync(seller, MessageTemplates.Get("business.name.saved", seller.BusinessName), ct);
        // The rest of the setup questions that were put off with the name.
        if (string.IsNullOrWhiteSpace(seller.City))
            await AskCityAsync(seller, session, ct);
        else if (_features.IndustryQuestion && string.IsNullOrWhiteSpace(seller.BusinessType))
        {
            SetState(session, ConversationState.OnboardingIndustry);
            await AskIndustryAsync(seller, null, ct);
        }
        return true;
    }

    /// <summary>
    /// Chat or a command at the shop-name question ("kya?", "ok", "menu", "orders today"). A name given as "shop name: X" is kept, and so are
    /// texts that read as a new customer or product ("New Customer Care"): those have their own handling.
    /// </summary>
    private static bool IsNotAShopName(string message)
    {
        if (CommandParser.TryParseShopName(message, out _)) return false;
        var words = ButtonWords(message);
        return message.Contains('?') || message.Contains('؟') || StartChoiceAnswerWords.Contains(words) || AcknowledgementWords.Contains(words)
               || CommandParser.IsAffirmative(message) || CommandParser.IsNegative(message)
               || CommandParser.TryParse(message) is { Kind: not (CommandKind.CustomerAdd or CommandKind.AddProduct) };
    }

    // Words that answer the start question itself ("setup", "haan", "ok") rather than name the shop.
    private static readonly HashSet<string> StartChoiceAnswerWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "setup", "setup karein", "setup karo", "shuru", "shuru karein", "start", "guide", "haan", "han", "ha", "yes", "ji haan", "no", "nahi"
    };

    /// <summary>
    /// Typed text at the start choice that is the shop's name: two or more words, not a question, and no button, answer word, acknowledgement or
    /// command. A single word ("xyz", "change") is too often stray text, so the name is asked for instead of guessed.
    /// </summary>
    private static bool IsTypedShopName(string message)
    {
        var words = ButtonWords(message);
        return message.Any(char.IsLetter) && words.Contains(' ') && !IsOnboardingGreeting(message) && !message.Contains('?') && !message.Contains('؟')
               && !ButtonLikeOnboardingWords.Contains(words) && !StartChoiceAnswerWords.Contains(words) && !AcknowledgementWords.Contains(words)
               && !words.Contains("setup") && !words.Contains("guide") && !words.Contains("language") && !words.Contains("purana") && !words.Contains("import")
               && !IsLanguageButton(message) && !CommandParser.IsAffirmative(message) && !CommandParser.IsNegative(message)
               && CommandParser.TryParse(message) is null;
    }

    // Screen 0b: "change language" works anytime.
    private async Task StartChangeLanguageAsync(Seller seller, ConversationSession session, CancellationToken ct)
    {
        SetState(session, ConversationState.AwaitingLanguageChoice);
        await AskLanguageAsync(seller, ct);
    }

    private async Task HandleLanguageChoiceAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        // A bare number here is not a language: outside onboarding it may mean anything.
        if (message.Trim().All(char.IsDigit) || !Lang.TryResolve(message, out var language))
        {
            SetState(session, ConversationState.Idle);
            await HandleIdleAsync(seller, session, ctx, message, ct);
            return;
        }

        SetState(session, ConversationState.Idle);
        seller.PreferredLanguage = language;
        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, LanguageChosenText(seller.PreferredLanguage, false), AfterLanguageButtons, ct);
    }

    // Screen 10e: one place to see and update everything set during onboarding.
    private async Task HandleBusinessSetupAsync(Seller seller, CancellationToken ct)
    {
        var methods = await _db.PaymentMethods.Where(p => p.SellerId == seller.Id).OrderBy(p => p.Id).ToListAsync(ct);
        var payment = methods.Count == 0
            ? "—"
            : string.Join(", ", methods.Select(m => $"{PaymentMethodName(m.Type)} {m.AccountNumberOrId}"));
        var languageName = Lang.Normalize(seller.PreferredLanguage) switch
        {
            Lang.English => MessageTemplates.Get("language.name.english"),
            Lang.UrduScript => MessageTemplates.Get("language.name.urdu"),
            _ => MessageTemplates.Get("language.name.roman")
        };

        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber,
            MessageTemplates.Get("business.setup.summary",
                seller.BusinessName, seller.City ?? "—", seller.BusinessType ?? "—", seller.InstagramHandle ?? "—", payment, languageName),
            BusinessSetupButtons.Where(b => !IsCutCommandText(b)).ToArray(), ct);
    }

    private async Task StartPaymentMethodInputAsync(Seller seller, ConversationSession session, CancellationToken ct)
    {
        SetState(session, ConversationState.AwaitingPaymentMethodInput);
        await ReplyAsync(seller, MessageTemplates.Get("payment.method.prompt"), ct);
    }

    private async Task HandlePaymentMethodInputAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        SetState(session, ConversationState.Idle);
        if (CommandParser.TryParse(message) is { } other && other.Kind != CommandKind.AddPaymentMethod)
        {
            await ExecuteCommandAsync(seller, session, ctx, other, ct);
            return;
        }
        if (IsOutOfMvp(CommandKind.AddPaymentMethod))
        {
            // A state left from before the MVP cut: the method is not saved.
            await ReplyAsync(seller, MessageTemplates.Get("mvp.001"), ct);
            return;
        }

        var command = CommandParser.TryParse($"add payment: {message.Replace("،", ",").Trim()}");
        if (command is { Kind: CommandKind.AddPaymentMethod, Text2: not null })
        {
            await HandleAddPaymentMethodAsync(seller, command, ct);
            return;
        }

        SetState(session, ConversationState.AwaitingPaymentMethodInput);
        await ReplyAsync(seller, MessageTemplates.Get("payment.method.format"), ct);
    }
}
