namespace Cardsift.Detection;

/// <summary>Checks whether a run of digits is a plausible payment card number.</summary>
public static class PanValidator
{
    /// <summary>Shortest card number checked.</summary>
    public const int MinLength = 12;

    /// <summary>Longest card number checked.</summary>
    public const int MaxLength = 19;

    private readonly record struct IinRange(int PrefixLength, int Low, int High, CardBrand Brand, int Lengths);

    private static int Len(int from, int to)
    {
        int mask = 0;
        for (int i = from; i <= to; i++)
        {
            mask |= 1 << i;
        }

        return mask;
    }

    // Order matters: the first range that matches wins, so narrower ranges come before wider ones.
    private static readonly IinRange[] Table =
    [
        new(6, 622126, 622925, CardBrand.Discover, Len(16, 19)),
        new(4, 6011, 6011, CardBrand.Discover, Len(16, 19)),
        new(3, 644, 649, CardBrand.Discover, Len(16, 19)),
        new(2, 65, 65, CardBrand.Discover, Len(16, 19)),
        new(2, 62, 62, CardBrand.UnionPay, Len(16, 19)),
        new(4, 2200, 2204, CardBrand.Mir, Len(16, 19)),
        new(4, 2221, 2720, CardBrand.Mastercard, Len(16, 16)),
        new(2, 51, 55, CardBrand.Mastercard, Len(16, 16)),
        new(2, 34, 34, CardBrand.AmericanExpress, Len(15, 15)),
        new(2, 37, 37, CardBrand.AmericanExpress, Len(15, 15)),
        new(4, 3528, 3589, CardBrand.Jcb, Len(16, 19)),
        new(3, 300, 305, CardBrand.DinersClub, Len(14, 19)),
        new(4, 3095, 3095, CardBrand.DinersClub, Len(14, 19)),
        new(2, 36, 36, CardBrand.DinersClub, Len(14, 19)),
        new(2, 38, 39, CardBrand.DinersClub, Len(16, 19)),
        new(4, 5018, 5018, CardBrand.Maestro, Len(12, 19)),
        new(4, 5020, 5020, CardBrand.Maestro, Len(12, 19)),
        new(4, 5038, 5038, CardBrand.Maestro, Len(12, 19)),
        new(4, 5893, 5893, CardBrand.Maestro, Len(12, 19)),
        new(4, 6304, 6304, CardBrand.Maestro, Len(12, 19)),
        new(4, 6759, 6759, CardBrand.Maestro, Len(12, 19)),
        new(4, 6761, 6763, CardBrand.Maestro, Len(12, 19)),
        new(1, 4, 4, CardBrand.Visa, (1 << 13) | (1 << 16) | (1 << 19)),
        new(4, 9792, 9792, CardBrand.Troy, Len(16, 16)),
    ];

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="digits"/> (values 0–9, not ASCII) has a valid
    /// length, a known brand range, a length valid for that brand, and a correct Luhn check digit.
    /// </summary>
    public static bool TryValidate(ReadOnlySpan<byte> digits, out CardBrand brand)
    {
        brand = CardBrand.Unknown;
        if (digits.Length is < MinLength or > MaxLength)
        {
            return false;
        }

        CardBrand found = LookupBrand(digits);
        if (found == CardBrand.Unknown || !LuhnValid(digits))
        {
            return false;
        }

        brand = found;
        return true;
    }

    /// <summary>Brand for the digits' prefix and length, or <see cref="CardBrand.Unknown"/>.</summary>
    public static CardBrand LookupBrand(ReadOnlySpan<byte> digits)
    {
        foreach (IinRange range in Table)
        {
            if (digits.Length < range.PrefixLength)
            {
                continue;
            }

            int prefix = 0;
            for (int i = 0; i < range.PrefixLength; i++)
            {
                prefix = (prefix * 10) + digits[i];
            }

            if (prefix >= range.Low && prefix <= range.High)
            {
                return (range.Lengths & (1 << digits.Length)) != 0 ? range.Brand : CardBrand.Unknown;
            }
        }

        return CardBrand.Unknown;
    }

    /// <summary>Luhn (mod 10) check over digit values 0–9.</summary>
    public static bool LuhnValid(ReadOnlySpan<byte> digits)
    {
        int sum = 0;
        bool doubleIt = false;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            int v = digits[i];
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

        return sum % 10 == 0;
    }
}
