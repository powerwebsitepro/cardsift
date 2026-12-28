using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Cardsift.Detection;

/// <summary>
/// Card numbers that card brands and payment processors publish for testing. They are not real accounts,
/// but they appear in source code, documentation and test data everywhere, so findings of them are marked
/// as test numbers. The whole number is compared: a real card can share the first 6 and last 4 digits.
/// </summary>
internal static class TestNumbers
{
    // Only numbers from the public test-card lists of Stripe, Braintree, PayPal and Authorize.net that are
    // widely copied into code and docs. When unsure, a number is left out: wrongly marking a real card as a
    // test number would hide it.
    private static readonly string[] Published =
    [
        // Visa
        "4111111111111111", "4012888888881881", "4222222222222", "4242424242424242", "4000056655665556",
        "4000000000000002", "4000000000000077", "4000000000000069", "4000000000000119", "4000000000000101",
        "4000000000000341", "4000000000003220", "4000002500003155", "4000000000009995",
        "4005519200000004", "4009348888881881", "4012000033330026", "4012000077777777", "4217651111111119",
        // Mastercard
        "5555555555554444", "5105105105105100", "5200828282828210", "5454545454545454", "5500000000000004",
        "2223003122003222", "2223000048400011",
        // American Express
        "378282246310005", "371449635398431", "378734493671000", "370000000000002",
        // Discover
        "6011111111111117", "6011000990139424", "6011000000000004",
        // Diners Club
        "30569309025904", "36227206271667", "3056930009020004",
        // JCB
        "3530111333300000", "3566002020360505", "3566111111111113",
        // UnionPay
        "6200000000000005", "6205500000000000004", "6250941006528599",
    ];

    private static readonly HashSet<string> Set = new(Published, StringComparer.Ordinal);

    /// <summary>All entries, for tests.</summary>
    internal static IReadOnlyList<string> All => Published;

    /// <summary>True when the digit values (0–9, not characters) are a published test number.</summary>
    public static bool Contains(ReadOnlySpan<byte> digits)
    {
        if (digits.Length is < PanValidator.MinLength or > PanValidator.MaxLength)
        {
            return false;
        }

        Span<char> chars = stackalloc char[PanValidator.MaxLength];
        try
        {
            for (int i = 0; i < digits.Length; i++)
            {
                chars[i] = (char)('0' + digits[i]);
            }

            return Set.GetAlternateLookup<ReadOnlySpan<char>>().Contains(chars[..digits.Length]);
        }
        finally
        {
            // Only public test numbers can match, but the input may be a real card number.
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(chars));
        }
    }
}
