namespace NativeAssistantPrototype;

/// <summary>
/// Token estimation that is close enough for a context gauge. A single /2.4 or /4 divisor is
/// wrong by 3x for Chinese text, and every prompt in this app is Chinese-heavy.
/// </summary>
internal static class TokenBudget
{
    /// <summary>Used when the provider or the LiteLLM table has no context length.</summary>
    public const int FallbackContextTokens = 32_768;

    public static int Estimate(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var wide = 0;
        foreach (var ch in text)
        {
            if (IsWide(ch))
            {
                wide++;
            }
        }

        var narrow = text.Length - wide;
        // CJK is close to one token per character; Latin text is close to four characters
        // per token. The +1 covers the per-message overhead.
        return (int)Math.Ceiling(wide + narrow / 4d) + 1;
    }

    /// <summary>Context length for a model, with the documented fallback and a flag.</summary>
    public static int ContextFor(int reported, out bool estimated)
    {
        estimated = reported <= 0;
        return estimated ? FallbackContextTokens : reported;
    }

    private static bool IsWide(char ch) =>
        ch is >= '\u1100' and <= '\u115F'   // Hangul Jamo
        or >= '\u2E80' and <= '\u303E'      // CJK radicals, punctuation
        or >= '\u3041' and <= '\u33FF'      // Kana, CJK symbols
        or >= '\u3400' and <= '\u4DBF'      // CJK ext A
        or >= '\u4E00' and <= '\u9FFF'      // CJK unified
        or >= '\uA000' and <= '\uA4CF'      // Yi
        or >= '\uAC00' and <= '\uD7A3'      // Hangul syllables
        or >= '\uF900' and <= '\uFAFF'      // CJK compatibility
        or >= '\uFE30' and <= '\uFE4F'      // CJK compatibility forms
        or >= '\uFF00' and <= '\uFF60'      // Fullwidth forms
        or >= '\uFFE0' and <= '\uFFE6';
}
