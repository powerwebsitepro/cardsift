using System.Text;

namespace Cardsift.Detection.Tests;

/// <summary>Limits and edge cases, many found by mutation testing (Stryker).</summary>
public class EdgeCaseTests
{
    private static IReadOnlyList<Finding> Scan(string text, Encoding? encoding = null) =>
        DetectionSession.Scan((encoding ?? Encoding.UTF8).GetBytes(text));

    // Brand prefix, shortest and longest valid length.
    public static TheoryData<string, int, int, CardBrand> BrandLengths() => new()
    {
        { "4", 13, 19, CardBrand.Visa },
        { "51", 16, 16, CardBrand.Mastercard },
        { "2221", 16, 16, CardBrand.Mastercard },
        { "34", 15, 15, CardBrand.AmericanExpress },
        { "6011", 16, 19, CardBrand.Discover },
        { "65", 16, 19, CardBrand.Discover },
        { "3528", 16, 19, CardBrand.Jcb },
        { "300", 14, 19, CardBrand.DinersClub },
        { "38", 16, 19, CardBrand.DinersClub },
        { "6200", 16, 19, CardBrand.UnionPay }, // not "62": 622126–622925 is Discover
        { "6759", 12, 19, CardBrand.Maestro },
        { "2200", 16, 19, CardBrand.Mir },
        { "9792", 16, 16, CardBrand.Troy },
    };

    [Theory]
    [MemberData(nameof(BrandLengths))]
    public void Brand_accepts_its_shortest_and_longest_length_and_nothing_outside(string prefix, int min, int max, CardBrand brand)
    {
        // Fixed seed: string.GetHashCode is randomized per process and made this test flaky.
        var random = new Random((prefix.Length * 1000) + (min * 20) + max);
        foreach (string pan in new[] { min, max }.Select(length => TestCards.Generate(prefix, length, random)))
        {
            Assert.True(PanValidator.TryValidate(TestCards.Digits(pan), out CardBrand found), $"{pan} should be valid");
            Assert.Equal(brand, found);
            Assert.Equal(TestCards.Mask(pan), Assert.Single(Scan($" {pan} ")).MaskedPan);
        }

        // Lengths just outside the brand's range, skipping ones that are valid for another reason
        // (outside 12–19 overall, or Visa's 16 and 19 next to its 13).
        IEnumerable<int> outside = new[] { min - 1, max + 1 }
            .Where(length => length is >= PanValidator.MinLength and <= PanValidator.MaxLength)
            .Where(length => !(brand == CardBrand.Visa && length is 16 or 19));
        foreach (string pan in outside.Select(length => TestCards.Generate(prefix, length, random)))
        {
            Assert.Equal(CardBrand.Unknown, PanValidator.LookupBrand(TestCards.Digits(pan)));
            Assert.Empty(Scan($" {pan} "));
        }
    }

    [Fact]
    public void Visa_lengths_14_15_17_18_are_rejected()
    {
        var random = new Random(3);
        foreach (int length in new[] { 14, 15, 17, 18 })
        {
            Assert.Empty(Scan(" " + TestCards.Generate("4", length, random) + " "));
        }
    }

    [Fact]
    public void Eleven_and_twenty_digits_are_never_card_numbers()
    {
        Assert.False(PanValidator.TryValidate(TestCards.Digits("67590000000"), out _));
        Assert.False(PanValidator.TryValidate(TestCards.Digits("41111111111111111111"), out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => PanMasker.Mask(TestCards.Digits("67590000000")));
        Assert.Throws<ArgumentOutOfRangeException>(() => PanMasker.Mask(TestCards.Digits("41111111111111111111")));
    }

    [Theory]
    [InlineData("2501")] // January
    [InlineData("2512")] // December
    public void Track_expiry_month_limits_are_accepted(string expiry)
    {
        Assert.Equal(FindingKind.Track2, Assert.Single(Scan($";{TestCards.Visa}={expiry}101?")).Kind);
        Assert.Equal(FindingKind.Track1, Assert.Single(Scan($"%B{TestCards.Visa}^DOE/J^{expiry}101?")).Kind);
    }

    [Theory]
    [InlineData("2500")]
    [InlineData("2513")]
    public void Track_expiry_month_outside_limits_is_rejected(string expiry)
    {
        Assert.Empty(Scan($"%B{TestCards.Visa}^DOE/J^{expiry}101?"));
        Assert.Equal(FindingKind.Pan, Assert.Single(Scan($";{TestCards.Visa}={expiry}101?")).Kind);
    }

    [Theory]
    [InlineData('1', true)]
    [InlineData('2', true)]
    [InlineData('5', true)]
    [InlineData('6', true)]
    [InlineData('7', true)]
    [InlineData('9', true)]
    [InlineData('0', false)]
    [InlineData('3', false)]
    [InlineData('4', false)]
    [InlineData('8', false)]
    public void Service_code_first_digit(char first, bool valid)
    {
        IReadOnlyList<Finding> f = Scan($"%B{TestCards.Visa}^DOE/J^2512{first}01?");
        Assert.Equal(valid ? 1 : 0, f.Count);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(26, true)]
    [InlineData(27, false)]
    public void Track1_name_length_limits(int length, bool valid)
    {
        string name = new('A', length);
        Assert.Equal(valid ? 1 : 0, Scan($"%B{TestCards.Visa}^{name}^2512101?").Count);
    }

    [Fact]
    public void Track1_name_allows_track_characters_only()
    {
        Assert.Single(Scan($"%B{TestCards.Visa}^O'NEIL/J. -X_^2512101?"));
        Assert.Empty(Scan($"%B{TestCards.Visa}^doe/john^2512101?")); // lowercase is outside track 1 characters
    }

    [Fact]
    public void Track1_stops_at_76_data_characters()
    {
        // B + 16 digits + ^ + 2-char name + ^ + 7 = 28 characters, then 60 more: the track ends at 76.
        // The digits left over are joined to the track's last digit, so they are not a separate number.
        string data = $"%B{TestCards.Visa}^AB^2512101" + new string('0', 60) + "? " + TestCards.Amex;
        IReadOnlyList<Finding> f = Scan(data);
        Assert.Equal([FindingKind.Track1, FindingKind.Pan], f.Select(x => x.Kind));
        Assert.Equal("378282*****0005", f[1].MaskedPan);
    }

    [Theory]
    [InlineData(37, true)]
    [InlineData(38, false)]
    public void Track2_data_length_limit(int dataLength, bool isTrack)
    {
        // PAN (16) + '=' + 7 = 24; pad discretionary digits to the wanted data length.
        string track = $"{TestCards.Visa}=2512101" + new string('0', dataLength - 24);
        Finding f = Assert.Single(Scan($";{track}?"));
        Assert.Equal(isTrack ? FindingKind.Track2 : FindingKind.Pan, f.Kind);
    }

    [Fact]
    public void Twelve_digit_maestro_is_found_plain()
    {
        string pan = TestCards.Generate("6759", 12, new Random(5));
        Finding f = Assert.Single(Scan($"x {pan} y"));
        Assert.Equal(CardBrand.Maestro, f.Brand);
        Assert.Equal(pan[..1] + "*******" + pan[^4..], f.MaskedPan);
    }

    [Fact]
    public void Findings_from_different_encodings_come_out_in_offset_order()
    {
        byte[] data = [.. Encoding.Unicode.GetBytes($" {TestCards.Amex} "), .. Encoding.ASCII.GetBytes($" {TestCards.Visa} ")];
        IReadOnlyList<Finding> f = DetectionSession.Scan(data);
        Assert.Equal(2, f.Count);
        Assert.True(f[0].ByteOffset < f[1].ByteOffset);
        Assert.Equal(TextEncodingKind.Utf16LittleEndian, f[0].Encoding);
        Assert.Equal(TextEncodingKind.Utf8, f[1].Encoding);
    }

    [Fact]
    public void Findings_are_returned_per_feed_and_not_repeated()
    {
        using var session = new DetectionSession();
        var first = new List<Finding>();
        // Findings are held until 8000 bytes are seen (text or binary is decided first), so feed more than that.
        session.Feed(Encoding.ASCII.GetBytes($" {TestCards.Visa} " + new string('.', 9000)), first);
        var second = new List<Finding>();
        session.Feed(Encoding.ASCII.GetBytes(new string('.', 200)), second);
        session.Complete(second);
        Assert.Single(first);
        Assert.Empty(second);
    }

    [Fact]
    public void Complete_twice_adds_nothing_more()
    {
        using var session = new DetectionSession();
        var findings = new List<Finding>();
        session.Feed(Encoding.ASCII.GetBytes(TestCards.Visa), findings);
        session.Complete(findings);
        session.Complete(findings);
        Assert.Single(findings);
    }

    [Fact]
    public void Arguments_and_disposal_are_checked()
    {
        using var session = new DetectionSession();
        Assert.Throws<ArgumentNullException>(() => session.Feed([1], null!));
        Assert.Throws<ArgumentNullException>(() => session.Complete(null!));
        session.Dispose();
        session.Dispose(); // second dispose is harmless (and `using` disposes a third time)
        Assert.Throws<ObjectDisposedException>(() => session.Feed([1], []));
        Assert.Throws<ObjectDisposedException>(() => session.Complete([]));
    }

    [Fact]
    public void Odd_length_utf16_input_finds_number_at_the_very_end()
    {
        // Big-endian text read from an odd offset ends with a lone byte.
        byte[] be = Encoding.BigEndianUnicode.GetBytes($"x {TestCards.Visa}");
        byte[] data = [0x41, .. be[..^1], be[^1]];
        Finding f = Assert.Single(DetectionSession.Scan(data));
        Assert.Equal("411111******1111", f.MaskedPan);
    }

    [Fact]
    public void Utf16_text_and_binary_classification_uses_the_first_4000_characters()
    {
        // A NUL character within the first 4000 UTF-16 characters means binary; after that, still text.
        string pad = new('a', 3990);
        byte[] early = Encoding.Unicode.GetBytes(pad + "\0\n" + TestCards.Visa);
        Assert.Null(Assert.Single(DetectionSession.Scan(early)).Line);

        byte[] late = Encoding.Unicode.GetBytes(new string('a', 4000) + "\0\n" + TestCards.Visa);
        Assert.Equal(2, Assert.Single(DetectionSession.Scan(late)).Line);
    }

    [Fact]
    public void Large_single_feed_grows_buffers()
    {
        byte[] data = Encoding.Unicode.GetBytes(new string('.', 200_000) + TestCards.Visa);
        Finding f = Assert.Single(DetectionSession.Scan(data));
        Assert.Equal(400_000, f.ByteOffset);
    }

    [Fact]
    public void Every_report_name_is_set()
    {
        foreach (CardBrand b in Enum.GetValues<CardBrand>())
        {
            Assert.False(string.IsNullOrEmpty(b.ToReportName()));
        }

        Assert.Equal(["visa", "mastercard", "discover", "jcb", "diners_club", "unionpay", "maestro", "mir", "troy", "unknown"],
            new[] { CardBrand.Visa, CardBrand.Mastercard, CardBrand.Discover, CardBrand.Jcb, CardBrand.DinersClub, CardBrand.UnionPay, CardBrand.Maestro, CardBrand.Mir, CardBrand.Troy, CardBrand.Unknown }
                .Select(b => b.ToReportName()));
        Assert.Equal(["pan", "track1", "track2"], Enum.GetValues<FindingKind>().Select(k => k.ToReportName()));
        Assert.Equal(["utf-8", "utf-16le", "utf-16be"], Enum.GetValues<TextEncodingKind>().Select(e => e.ToReportName()));
    }
}
