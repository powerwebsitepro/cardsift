using System.Buffers;
using System.Security.Cryptography;

namespace Cardsift.Detection;

/// <summary>A match found by <see cref="SymbolMatcher"/>. Start and End are symbol indices (End exclusive).</summary>
internal readonly record struct SymbolMatch(int Start, int End, FindingKind Kind, CardBrand Brand, string MaskedPan, Evidence Evidence);

/// <summary>
/// Matches card numbers and track data in a span of "symbols": one byte per character, where ASCII
/// characters keep their value, NUL stays 0 and every other character becomes <see cref="Other"/>.
/// The same matcher serves every encoding and the log redactor.
/// </summary>
/// <remarks>
/// The matcher never looks more than <see cref="Lookahead"/> symbols past the start position, so a
/// streaming caller that holds back the last <see cref="Lookahead"/> symbols of a chunk gets exactly the
/// same results as a caller that sees the whole input at once.
/// </remarks>
internal static class SymbolMatcher
{
    /// <summary>Symbol used for any non-ASCII character.</summary>
    public const byte Other = 0x80;

    /// <summary>Upper bound on how far past a start position the matcher reads (including one boundary symbol).</summary>
    public const int Lookahead = 128;

    private const int Track1MaxData = 76; // 79 characters minus start sentinel, end sentinel and LRC.
    private const int Track2MaxData = 37; // 40 characters minus start sentinel, end sentinel and LRC.
    private const int NameMin = 2;
    private const int NameMax = 26;
    private const int FirstGroupMax = PanValidator.MaxLength + 1;
    private const int LaterGroupMax = 7;
    private const int MaxGroups = 5;

    /// <summary>Symbols at which a match can start.</summary>
    public static readonly SearchValues<byte> StartSymbols = SearchValues.Create("0123456789%;B"u8);

    // Accepted digit groupings when a number is split by spaces or dashes; longest first.
    private static readonly int[][] Layouts =
    [
        [4, 4, 4, 4, 3],
        [4, 4, 4, 4],
        [4, 6, 5],
        [4, 6, 4],
    ];

    public static bool IsDigit(byte b) => (uint)(b - '0') <= 9;

    /// <summary>Letters, digits and underscore join onto a number and make it part of a longer token.</summary>
    public static bool IsJoining(byte b) => IsDigit(b) || (uint)((b | 0x20) - 'a') <= 'z' - 'a' || b == '_';

    /// <summary>
    /// Symbols before a match that the matcher may look at: a decimal point or hyphen and the character before it,
    /// a group of four digits, its separator and the character before the group, <c>seed(</c>, or the start of a PDF
    /// array (<c>/K [ </c>, <c>0 ] </c>) or an object reference in one (<c>5 0 R </c>).
    /// </summary>
    public const int LookBehind = 6;

    /// <summary>
    /// True when the digits at <paramref name="p"/> are the fraction part of a decimal number, as in
    /// <c>-0.4111111111111111</c>: model weights, coordinates and measurements are full of these.
    /// Minified code drops the leading zero (<c>[-.4111111111111111,.5]</c>), so a dot after a sign, comma,
    /// bracket, <c>=</c>, <c>:</c> or a space counts too. A dot after a letter (<c>no.</c>) or another dot
    /// (<c>...</c>) doesn't.
    /// </summary>
    private static bool AfterDecimalPoint(ReadOnlySpan<byte> s, int p) =>
        p >= 2 && s[p - 1] == '.' && (IsDigit(s[p - 2]) || s[p - 2] is (byte)'-' or (byte)'+' or (byte)',' or (byte)'['
            or (byte)'(' or (byte)'=' or (byte)':' or (byte)' ' or (byte)'\t');

    /// <summary>True when the digits ending at <paramref name="end"/> are the whole part of a decimal, as in <c>4111111111111111.25</c>.</summary>
    private static bool BeforeDecimalPoint(ReadOnlySpan<byte> s, int end) => end + 1 < s.Length && s[end] == '.' && IsDigit(s[end + 1]);

    /// <summary>
    /// True when the digits at <paramref name="p"/> are joined to a word by a hyphen, as in <c>VATIT-123...</c> or
    /// <c>order-123...</c>: usually an identifier, so such a finding is rated low.
    /// </summary>
    private static bool AfterHyphenatedWord(ReadOnlySpan<byte> s, int p) => p >= 2 && s[p - 1] == '-' && IsJoining(s[p - 2]);

    /// <summary>
    /// True when the digits at <paramref name="p"/> come right after <c>:::</c>, as in the Windows diagnostics settings
    /// <c>UTCAllow:::&lt;64-bit hex ID&gt;</c>, or are the first argument of a random seed call, <c>rng(</c> or
    /// <c>seed(</c> in any case, as in <c>np.random.default_rng(...)</c> or <c>random.seed(...)</c>. Such a finding
    /// is rated low. Nothing may come in between: <c>seed( 4111...</c> keeps its level.
    /// </summary>
    private static bool AfterIdPrefix(ReadOnlySpan<byte> s, int p) =>
        EndsWith(s, p, ":::"u8) || EndsWith(s, p, "rng("u8) || EndsWith(s, p, "seed("u8);

    // True when the symbols just before p are the lowercase ASCII text, ignoring the case of letters in s.
    private static bool EndsWith(ReadOnlySpan<byte> s, int p, ReadOnlySpan<byte> text)
    {
        if (p < text.Length)
        {
            return false;
        }

        ReadOnlySpan<byte> before = s.Slice(p - text.Length, text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            byte b = before[i];
            if ((b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b | 0x20) : b) != text[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// True when a grouped number (<c>4111 1111 1111 1111</c>) has another group of exactly four digits right before or
    /// after it, with the same separator: a list of numbers, such as <c>/Certs[1234 5678 9012 3456 7890]</c> in a PDF.
    /// </summary>
    private static bool InNumberList(ReadOnlySpan<byte> s, int start, int end)
    {
        int i = start;
        while (i < end && IsDigit(s[i]))
        {
            i++;
        }

        if (i == end)
        {
            return false; // one run of digits, not grouped
        }

        byte separator = s[i];
        return InPdfArray(s, start, end) || (end < s.Length && s[end] == separator && IsFourDigitGroup(s, end + 1))
            || (start >= 5 && s[start - 1] == separator && IsFourDigitGroup(s, start - 5));
    }

    /// <summary>
    /// True when a grouped number is part of a PDF array that holds only small numbers: a font's width table, where a
    /// glyph number and nested arrays of widths take turns (<c>/W[3[250 333]4111 4112 500 4113[600]]</c>), or a list of
    /// marked-content numbers in the page structure (<c>/K[4111 4112 4113 4114]</c>), also after a reference to another
    /// object further along in the list (<c>/K[4110 25 0 R 4111 4112 4113 4114]</c>). Brackets around a number aren't
    /// enough, because logs and forum markup put them around anything (<c>[card]4111 1111 1111 1111[/card]</c>): in a
    /// width table there must be a number on the far side of both.
    /// </summary>
    private static bool InPdfArray(ReadOnlySpan<byte> s, int start, int end)
    {
        int before = SkipSpaceBack(s, start);
        if (EndsWithExact(s, before, "/K["u8) || EndsWithExact(s, before, "/K ["u8) || AfterPdfReference(s, before))
        {
            return true;
        }

        int after = SkipSpace(s, end);
        if (after >= s.Length || s[after] != '[' || (after = SkipSpace(s, after + 1)) >= s.Length || !IsDigit(s[after]))
        {
            return false;
        }

        if (EndsWithExact(s, before, "/W["u8) || EndsWithExact(s, before, "/W ["u8))
        {
            return true;
        }

        if (before == 0 || s[before - 1] != ']')
        {
            return false;
        }

        int inner = SkipSpaceBack(s, before - 1);
        return inner > 0 && IsDigit(s[inner - 1]);
    }

    // True right after a PDF object reference, such as 25 0 R. The 0 is the object's version, which is almost always 0.
    private static bool AfterPdfReference(ReadOnlySpan<byte> s, int p) =>
        p >= 5 && EndsWithExact(s, p, " 0 R"u8) && IsDigit(s[p - 5]);

    private static bool EndsWithExact(ReadOnlySpan<byte> s, int p, ReadOnlySpan<byte> text) => s[..p].EndsWith(text);

    // Past one space or line break, if there is one: PDF writers put at most one between the parts of an array.
    private static int SkipSpace(ReadOnlySpan<byte> s, int p) => p < s.Length && IsSpace(s[p]) ? p + 1 : p;

    private static int SkipSpaceBack(ReadOnlySpan<byte> s, int p) => p > 0 && IsSpace(s[p - 1]) ? p - 1 : p;

    private static bool IsSpace(byte b) => b is (byte)' ' or (byte)'\n' or (byte)'\r';

    private static bool IsFourDigitGroup(ReadOnlySpan<byte> s, int start)
    {
        if (start + 4 > s.Length || (start > 0 && IsDigit(s[start - 1])) || (start + 4 < s.Length && IsDigit(s[start + 4])))
        {
            return false;
        }

        return IsDigit(s[start]) && IsDigit(s[start + 1]) && IsDigit(s[start + 2]) && IsDigit(s[start + 3]);
    }

    // Track 1 characters are 0x20–0x5F (space to underscore); ^ % ? are field separators and sentinels.
    private static bool IsTrack1Char(byte b) => b is >= 0x20 and <= 0x5F and not (byte)'^' and not (byte)'%' and not (byte)'?';

    /// <summary>Maps a UTF-16 code unit (or a byte) to a symbol.</summary>
    public static byte ToSymbol(int unit) => unit switch
    {
        0 => 0,
        < 0x80 => (byte)unit,
        _ => Other,
    };

    /// <summary>Tries to match at <paramref name="p"/>, which must hold one of <see cref="StartSymbols"/>.</summary>
    /// <param name="s">The symbols.</param>
    /// <param name="p">The start position.</param>
    /// <param name="match">The match, when there is one.</param>
    /// <param name="includeDecimals">
    /// Also match numbers that are part of a decimal. The redactor sets this: masking too much is harmless there.
    /// </param>
    public static bool TryMatch(ReadOnlySpan<byte> s, int p, out SymbolMatch match, bool includeDecimals = false)
    {
        match = default;
        byte c = s[p];
        bool leftBoundary = p == 0 || !IsJoining(s[p - 1]);
        return c switch
        {
            (byte)'%' => p + 1 < s.Length && s[p + 1] == 'B' && TryTrack1(s, p, p + 2, out match),
            (byte)';' => TryTrack2(s, p, p + 1, out match),
            (byte)'B' => leftBoundary && TryTrack1(s, p, p + 1, out match),
            _ => leftBoundary && IsDigit(c) && TryNumber(s, p, includeDecimals, out match),
        };
    }

    // Track 2 without sentinels, or a plain card number.
    private static bool TryNumber(ReadOnlySpan<byte> s, int p, bool includeDecimals, out SymbolMatch match)
    {
        match = default;
        if (!includeDecimals && AfterDecimalPoint(s, p))
        {
            return false;
        }

        if (!CouldStartNumber(s, p))
        {
            return false;
        }

        if (TryTrack2(s, p, p, out match) || (TryPan(s, p, out match) && (includeDecimals || !BeforeDecimalPoint(s, match.End))))
        {
            match = match with { Evidence = match.Evidence | ContextEvidence(s, match.Start, match.End) };
            return true;
        }

        match = default;
        return false;
    }

    // Every rule about the text around a number. A new rule goes here, in Evidence and in its report name.
    private static Evidence ContextEvidence(ReadOnlySpan<byte> s, int start, int end) =>
        (AfterHyphenatedWord(s, start) ? Evidence.HyphenatedWord : Evidence.None)
        | (InNumberList(s, start, end) ? Evidence.NumberList : Evidence.None)
        | (AfterIdPrefix(s, start) ? Evidence.IdPrefix : Evidence.None);

    // Rules about the number itself.
    private static Evidence NumberEvidence(ReadOnlySpan<byte> digits) =>
        (TestNumbers.Contains(digits) ? Evidence.TestNumber : Evidence.None)
        | (digits.Length is 12 or 13 or >= 17 ? Evidence.UnusualLength : Evidence.None);

    /// <summary>
    /// Cheap filter: a card number starts with at least 12 digits in a row, or with a group of 4 digits
    /// followed by a space or dash. Most digit runs in real files (dates, times, amounts) fail this.
    /// </summary>
    private static bool CouldStartNumber(ReadOnlySpan<byte> s, int p)
    {
        int limit = Math.Min(s.Length - p, PanValidator.MinLength);
        int run = s.Slice(p, limit).IndexOfAnyExceptInRange((byte)'0', (byte)'9');
        if (run < 0)
        {
            return true; // 12 digits, or the input ends inside the run
        }

        return run == 4 && p + run < s.Length && s[p + run] is (byte)' ' or (byte)'-';
    }

    /// <summary>
    /// Where to look next after no match at <paramref name="p"/>. Digits that follow a digit can't start a
    /// match (no left boundary), so a whole digit run is skipped at once.
    /// </summary>
    public static int NextCandidate(ReadOnlySpan<byte> s, int p)
    {
        if (!IsDigit(s[p]))
        {
            return p + 1;
        }

        int run = s[(p + 1)..].IndexOfAnyExceptInRange((byte)'0', (byte)'9');
        return run < 0 ? s.Length : p + 1 + run;
    }

    // [%]B PAN ^ NAME ^ YYMM SSS discretionary [?]   — i points at the first PAN digit.
    private static bool TryTrack1(ReadOnlySpan<byte> s, int start, int i, out SymbolMatch match)
    {
        match = default;
        Span<byte> digits = stackalloc byte[PanValidator.MaxLength];
        try
        {
            int n = ReadPanDigits(s, i, digits);
            int j = i + n;
            if (n is < PanValidator.MinLength or > PanValidator.MaxLength || j >= s.Length || s[j] != '^')
            {
                return false;
            }

            j++;
            int nameStart = j;
            while (j < s.Length && IsTrack1Char(s[j]))
            {
                if (j - nameStart == NameMax)
                {
                    return false;
                }

                j++;
            }

            if (j - nameStart < NameMin || j >= s.Length || s[j] != '^')
            {
                return false;
            }

            j++;
            if (!ReadExpiryAndServiceCode(s, ref j))
            {
                return false;
            }

            int dataStart = i - 1; // the format code 'B'
            while (j < s.Length && j - dataStart < Track1MaxData && IsTrack1Char(s[j]))
            {
                j++;
            }

            if (j < s.Length && s[j] == '?')
            {
                j++;
            }

            if (!PanValidator.TryValidate(digits[..n], out CardBrand brand))
            {
                return false;
            }

            match = new SymbolMatch(start, j, FindingKind.Track1, brand, PanMasker.Mask(digits[..n]), NumberEvidence(digits[..n]));
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(digits);
        }
    }

    // [;] PAN = YYMM SSS discretionary [?]   — i points at the first PAN digit.
    private static bool TryTrack2(ReadOnlySpan<byte> s, int start, int i, out SymbolMatch match)
    {
        match = default;
        Span<byte> digits = stackalloc byte[PanValidator.MaxLength];
        try
        {
            int n = ReadPanDigits(s, i, digits);
            int j = i + n;
            if (n is < PanValidator.MinLength or > PanValidator.MaxLength || j >= s.Length || s[j] != '=')
            {
                return false;
            }

            j++;
            if (!ReadExpiryAndServiceCode(s, ref j))
            {
                return false;
            }

            while (j < s.Length && IsDigit(s[j]))
            {
                j++;
                if (j - i > Track2MaxData)
                {
                    return false;
                }
            }

            if (j < s.Length && s[j] == '?')
            {
                j++;
            }
            else if (j < s.Length && IsJoining(s[j]))
            {
                return false;
            }

            if (!PanValidator.TryValidate(digits[..n], out CardBrand brand))
            {
                return false;
            }

            match = new SymbolMatch(start, j, FindingKind.Track2, brand, PanMasker.Mask(digits[..n]), NumberEvidence(digits[..n]));
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(digits);
        }
    }

    /// <summary>Reads up to 19 digits; returns 20 when the run is longer (never a valid PAN).</summary>
    private static int ReadPanDigits(ReadOnlySpan<byte> s, int i, Span<byte> digits)
    {
        int n = 0;
        while (i + n < s.Length && IsDigit(s[i + n]))
        {
            if (n == PanValidator.MaxLength)
            {
                return n + 1;
            }

            digits[n] = (byte)(s[i + n] - '0');
            n++;
        }

        return n;
    }

    // YYMM (month 01–12) followed by a 3-digit service code whose first digit is 1, 2, 5, 6, 7 or 9.
    private static bool ReadExpiryAndServiceCode(ReadOnlySpan<byte> s, ref int j)
    {
        if (j + 7 > s.Length)
        {
            return false;
        }

        for (int k = 0; k < 7; k++)
        {
            if (!IsDigit(s[j + k]))
            {
                return false;
            }
        }

        int month = ((s[j + 2] - '0') * 10) + (s[j + 3] - '0');
        byte service = s[j + 4];
        if (month is < 1 or > 12 || service is not ((byte)'1' or (byte)'2' or (byte)'5' or (byte)'6' or (byte)'7' or (byte)'9'))
        {
            return false;
        }

        j += 7;
        return true;
    }

    private static bool TryPan(ReadOnlySpan<byte> s, int p, out SymbolMatch match)
    {
        match = default;
        Span<byte> digits = stackalloc byte[PanValidator.MaxLength];
        Span<int> lengths = stackalloc int[MaxGroups];
        Span<int> ends = stackalloc int[MaxGroups];
        try
        {
            int groups = 0;
            int stored = 0;
            byte separator = 0;
            int j = p;
            while (groups < MaxGroups)
            {
                int groupStart = j;
                int cap = groups == 0 ? FirstGroupMax : LaterGroupMax;
                while (j < s.Length && IsDigit(s[j]) && j - groupStart < cap)
                {
                    if (stored < PanValidator.MaxLength)
                    {
                        digits[stored++] = (byte)(s[j] - '0');
                    }

                    j++;
                }

                lengths[groups] = j - groupStart;
                ends[groups] = j;
                groups++;

                if (j - groupStart == cap)
                {
                    break; // too long for any layout; also stops a long run in the first group
                }

                bool more = j + 1 < s.Length
                    && (s[j] == ' ' || s[j] == '-')
                    && (separator == 0 || s[j] == separator)
                    && IsDigit(s[j + 1]);
                if (!more)
                {
                    break;
                }

                separator = s[j];
                j++;
            }

            // One unbroken run of 12–19 digits.
            if (lengths[0] >= PanValidator.MinLength)
            {
                return lengths[0] <= PanValidator.MaxLength
                    && RightBoundary(s, ends[0])
                    && Accept(p, ends[0], digits[..lengths[0]], out match);
            }

            // Digits split into groups by one kind of separator.
            foreach (int[] layout in Layouts)
            {
                if (groups < layout.Length)
                {
                    continue;
                }

                int total = 0;
                bool fits = true;
                for (int g = 0; g < layout.Length; g++)
                {
                    if (lengths[g] != layout[g])
                    {
                        fits = false;
                        break;
                    }

                    total += layout[g];
                }

                int end = ends[layout.Length - 1];
                if (fits && RightBoundary(s, end) && Accept(p, end, digits[..total], out match))
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(digits);
        }
    }

    private static bool RightBoundary(ReadOnlySpan<byte> s, int end) => end >= s.Length || !IsJoining(s[end]);

    private static bool Accept(int start, int end, ReadOnlySpan<byte> digits, out SymbolMatch match)
    {
        if (PanValidator.TryValidate(digits, out CardBrand brand))
        {
            match = new SymbolMatch(start, end, FindingKind.Pan, brand, PanMasker.Mask(digits), NumberEvidence(digits));
            return true;
        }

        match = default;
        return false;
    }
}
