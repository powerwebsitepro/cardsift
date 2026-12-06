using System.Security.Cryptography;

namespace Cardsift.Detection;

/// <summary>Builds the masked form of a card number directly from its digits.</summary>
public static class PanMasker
{
    /// <summary>
    /// Masks digit values 0–9: first 6 and last 4 digits shown for 15 digits or more;
    /// first digit and last 4 shown for shorter numbers.
    /// </summary>
    public static string Mask(ReadOnlySpan<byte> digits)
    {
        if (digits.Length is < PanValidator.MinLength or > PanValidator.MaxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(digits), "Card numbers are 12 to 19 digits.");
        }

        int head = digits.Length >= 15 ? 6 : 1;
        int tail = digits.Length - 4;
        Span<char> chars = stackalloc char[PanValidator.MaxLength];
        try
        {
            for (int i = 0; i < digits.Length; i++)
            {
                chars[i] = i < head || i >= tail ? (char)('0' + digits[i]) : '*';
            }

            return new string(chars[..digits.Length]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(chars));
        }
    }
}
