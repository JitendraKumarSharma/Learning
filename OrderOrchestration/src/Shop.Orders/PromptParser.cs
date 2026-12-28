using System.Text.RegularExpressions;

namespace Shop.Orders;

public sealed record ParsedPrompt(IReadOnlyList<RequestedItem> Items, IReadOnlyList<string> Errors);

/// <summary>Turns free text into items. Swap in an LLM-based parser through this interface.</summary>
public interface IPromptParser
{
    ParsedPrompt Parse(string? prompt);
}

/// <summary>
/// Rule-based and deliberately strict: if any part of the prompt is not understood,
/// the whole prompt is rejected, so nothing is silently dropped or guessed.
/// </summary>
public sealed partial class RuleBasedPromptParser : IPromptParser
{
    private const int MaxPromptLength = 500;
    private const string Example = "Try: \"order 2 abc and 3 xyz\".";

    private static readonly string[] NumberWords =
        ["one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten"];

    private const string Qty = @"(?<qty>\d+|an?|one|two|three|four|five|six|seven|eight|nine|ten)";
    private const string Name = @"(?<name>[a-z][a-z0-9\- ]*?)";

    [GeneratedRegex(@"^(?:(?:hi|hello|hey)\b[ ,!]*)?(?:please )?(?:(?:can|could) (?:you|i) )?(?:(?:i (?:want|need|would like|'d like)|i'd like)(?: to)? )?(?:please )?(?:(?:place an order (?:for|of)|order|buy|purchase|get)\b(?: me)?)?", RegexOptions.IgnoreCase)]
    private static partial Regex Lead();

    [GeneratedRegex(@"(?:[ ,]+(?:please|thanks|thank you|for me))+$", RegexOptions.IgnoreCase)]
    private static partial Regex Tail();

    [GeneratedRegex(@"\s*(?:,|;|\+|&|\band\b|\balso\b|\bplus\b)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex Separator();

    // "2 abc", "2x abc", "two units of abc"
    [GeneratedRegex("^" + Qty + @"(?:\s*x\s+|\s+(?:(?:units?|pieces?|pcs|nos)(?: of)? )?)" + Name + "$", RegexOptions.IgnoreCase)]
    private static partial Regex QuantityFirst();

    // "abc x 2", "abc qty 2", "abc with quantity 2", "abc: 2"
    [GeneratedRegex("^" + Name + @"(?:\s+x\s*|\s*:\s*|\s+(?:with )?(?:qty|quantity)(?: of)?\s*:?\s*)" + Qty + "$", RegexOptions.IgnoreCase)]
    private static partial Regex NameFirst();

    public ParsedPrompt Parse(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return Fail($"Please tell me what you want to order. {Example}");
        if (prompt.Length > MaxPromptLength)
            return Fail($"The request is too long (maximum {MaxPromptLength} characters).");

        var text = Regex.Replace(prompt, @"\s+", " ").Trim().TrimEnd('.', '!', '?').Replace('’', '\'');
        text = Lead().Replace(text, "", 1).Trim();
        text = Tail().Replace(text, "").Trim();

        var items = new List<RequestedItem>();
        var errors = new List<string>();

        foreach (var part in Separator().Split(text).Where(p => p.Length > 0))
        {
            var match = QuantityFirst().Match(part);
            if (!match.Success) match = NameFirst().Match(part);

            if (!match.Success)
                errors.Add($"I couldn't understand \"{part}\". Give each product with a quantity. {Example}");
            else if (!TryQuantity(match.Groups["qty"].Value, out var quantity))
                errors.Add($"The quantity in \"{part}\" is too large.");
            else
                items.Add(new RequestedItem(match.Groups["name"].Value.Trim(), quantity));
        }

        if (items.Count == 0 && errors.Count == 0)
            errors.Add($"I couldn't find any products in your request. {Example}");

        return new ParsedPrompt(items, errors);
    }

    private static bool TryQuantity(string value, out int quantity)
    {
        var word = value.ToLowerInvariant();
        if (word is "a" or "an") { quantity = 1; return true; }

        var index = Array.IndexOf(NumberWords, word);
        if (index >= 0) { quantity = index + 1; return true; }

        return int.TryParse(value, out quantity);
    }

    private static ParsedPrompt Fail(string error) => new([], [error]);
}
