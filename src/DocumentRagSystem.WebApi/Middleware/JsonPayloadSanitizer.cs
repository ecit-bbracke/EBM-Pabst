using System;
using System.Text;
using System.Text.Json;

namespace DocumentRagSystem.WebApi.Middleware;

/// <summary>
/// Defensive sanitizer for JSON payloads intercepted from the wild (Teams, Outlook, Word, Power Automate).
/// </summary>
public static class JsonPayloadSanitizer
{
    // Common Unicode whitespace variants and invisible gremlins that destroy standard RFC 8259 JSON parsing
    private static readonly char[] SuspiciousChars =
    [
        '\u00A0', // Non-breaking space (the classic copy-paste saboteur from Microsoft Teams & Outlook)
        '\u202F', // Narrow no-break space
        '\u2007', // Figure space
        '\u2000', // En quad
        '\u2001', // Em quad
        '\u2002', // En space
        '\u2003', // Em space
        '\u2004', // Three-per-em space
        '\u2005', // Four-per-em space
        '\u2006', // Six-per-em space
        '\u2008', // Punctuation space
        '\u2009', // Thin space
        '\u200A', // Hair space
        '\u3000', // Ideographic space
        '\u200B', // Zero-width space
        '\u200C', // Zero-width non-joiner
        '\u200D', // Zero-width joiner
        '\uFEFF'  // Zero-width no-break space / UTF-8 Byte Order Mark
    ];

    /// <summary>
    /// Evaluates and cleanses raw request body text.
    /// Returns true if modifications were performed; otherwise false.
    /// </summary>
    public static bool TrySanitize(string input, out string sanitized)
    {
        sanitized = input;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var modified = false;
        var current = input;

        // Step 1: Cleanse Unicode whitespace and stealth zero-width characters
        if (current.IndexOfAny(SuspiciousChars) >= 0)
        {
            current = NormalizeUnicodeSpaces(current);
            modified = true;
        }

        // Step 2: Unwrap double-serialized JSON strings (e.g., when Power Automate or a REST client encodes JSON inside a string)
        var trimmed = current.Trim();
        if (trimmed.Length >= 2 && trimmed.StartsWith('"') && trimmed.EndsWith('"'))
        {
            if (TryUnwrapDoubleSerializedJson(trimmed, out var unwrapped))
            {
                current = unwrapped;

                // Scrub inner text in case the embedded string payload also carried stray non-breaking spaces
                if (current.IndexOfAny(SuspiciousChars) >= 0)
                {
                    current = NormalizeUnicodeSpaces(current);
                }

                modified = true;
            }
        }

        if (modified)
        {
            sanitized = current;
            return true;
        }

        return false;
    }

    private static string NormalizeUnicodeSpaces(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            switch (ch)
            {
                // Normalize all rogue Unicode spaces into civilized ASCII space 0x20
                case '\u00A0':
                case '\u202F':
                case '\u2007':
                case '\u2000':
                case '\u2001':
                case '\u2002':
                case '\u2003':
                case '\u2004':
                case '\u2005':
                case '\u2006':
                case '\u2008':
                case '\u2009':
                case '\u200A':
                case '\u3000':
                    sb.Append(' ');
                    break;

                // Strip invisible characters that have zero business being inside JSON payloads
                case '\u200B':
                case '\u200C':
                case '\u200D':
                case '\uFEFF':
                    break;

                default:
                    sb.Append(ch);
                    break;
            }
        }

        return sb.ToString();
    }

    private static bool TryUnwrapDoubleSerializedJson(string quotedString, out string unwrapped)
    {
        unwrapped = string.Empty;

        try
        {
            // Why deserialize as string? Because if a client accidentally serialized twice,
            // the top-level token is a quoted JSON string containing escaped JSON text.
            var deserialized = JsonSerializer.Deserialize<string>(quotedString);
            if (string.IsNullOrWhiteSpace(deserialized))
            {
                return false;
            }

            var candidate = deserialized.Trim();
            if ((candidate.StartsWith('{') && candidate.EndsWith('}')) ||
                (candidate.StartsWith('[') && candidate.EndsWith(']')))
            {
                // Verify that the unwrapped payload parses into a valid JSON structure before blessing it
                using var doc = JsonDocument.Parse(candidate);
                unwrapped = candidate;
                return true;
            }
        }
        catch (JsonException)
        {
            // Not a double-serialized JSON payload, leave it for standard error reporting downstream
        }

        return false;
    }
}
