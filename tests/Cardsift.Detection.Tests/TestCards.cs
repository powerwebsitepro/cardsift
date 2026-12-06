using System.Text;

namespace Cardsift.Detection.Tests;

/// <summary>Published test card numbers and a generator for Luhn-valid numbers. Never real card data.</summary>
internal static class TestCards
{
    public const string Visa = "4111111111111111";
    public const string Mastercard = "5555555555554444";
    public const string Mastercard2 = "2223003122003222";
    public const string Amex = "378282246310005";
    public const string Discover = "6011111111111117";
    public const string Jcb = "3530111333300000";
    public const string Diners14 = "30569309025904";
    public const string UnionPay = "6200000000000005";

    /// <summary>Completes <paramref name="prefix"/> with random digits and a Luhn check digit.</summary>
    public static string Generate(string prefix, int length, Random random)
    {
        var sb = new StringBuilder(prefix);
        while (sb.Length < length - 1)
        {
            sb.Append((char)('0' + random.Next(10)));
        }

        sb.Append((char)('0' + CheckDigit(sb.ToString())));
        return sb.ToString();
    }

    public static int CheckDigit(string payload)
    {
        int sum = 0;
        bool doubleIt = true;
        for (int i = payload.Length - 1; i >= 0; i--)
        {
            int v = payload[i] - '0';
            if (doubleIt)
            {
                v *= 2;
                if (v > 9)
                {
                    v -= 9;
                }
            }

            sum += v;
            doubleIt = !doubleIt;
        }

        return (10 - (sum % 10)) % 10;
    }

    /// <summary>Changes the last digit so the Luhn check fails.</summary>
    public static string BreakLuhn(string pan) => pan[..^1] + (char)('0' + ((pan[^1] - '0' + 1) % 10));

    public static byte[] Digits(string pan) => pan.Select(c => (byte)(c - '0')).ToArray();

    public static string Mask(string pan) => pan.Length >= 15
        ? pan[..6] + new string('*', pan.Length - 10) + pan[^4..]
        : pan[..1] + new string('*', pan.Length - 5) + pan[^4..];
}
