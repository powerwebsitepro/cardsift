using System.Security.Cryptography;
using System.Text;

namespace Cardsift.Detection;

/// <summary>Replaces card numbers and track data in text with their masked form.</summary>
/// <remarks>Used on everything cardsift writes that is not a finding: log lines, exception text, file paths.</remarks>
public static class Redactor
{
    /// <summary>Returns <paramref name="text"/> with every detected card number or track masked.</summary>
    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        byte[] symbols = new byte[text.Length];
        try
        {
            for (int i = 0; i < text.Length; i++)
            {
                symbols[i] = SymbolMatcher.ToSymbol(text[i]);
            }

            StringBuilder? result = null;
            int copied = 0;
            int cursor = 0;
            ReadOnlySpan<byte> s = symbols;
            while (cursor < s.Length)
            {
                int rel = s[cursor..].IndexOfAny(SymbolMatcher.StartSymbols);
                if (rel < 0)
                {
                    break;
                }

                int p = cursor + rel;
                if (SymbolMatcher.TryMatch(s, p, out SymbolMatch match))
                {
                    result ??= new StringBuilder(text.Length);
                    result.Append(text, copied, match.Start - copied);
                    result.Append(match.Kind == FindingKind.Pan ? match.MaskedPan : $"[{match.Kind.ToReportName()} {match.MaskedPan}]");
                    copied = match.End;
                    cursor = match.End;
                }
                else
                {
                    cursor = SymbolMatcher.NextCandidate(s, p);
                }
            }

            return result is null ? text : result.Append(text, copied, text.Length - copied).ToString();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(symbols);
        }
    }
}
