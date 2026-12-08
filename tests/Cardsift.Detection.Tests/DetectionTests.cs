using System.Text;

namespace Cardsift.Detection.Tests;

public class DetectionTests
{
    private static IReadOnlyList<Finding> Scan(string text, Encoding? encoding = null) =>
        DetectionSession.Scan((encoding ?? Encoding.UTF8).GetBytes(text));

    private static Finding Single(string text, Encoding? encoding = null) => Assert.Single(Scan(text, encoding));

    [Theory]
    [InlineData(TestCards.Visa)]
    [InlineData(TestCards.Mastercard)]
    [InlineData(TestCards.Amex)]
    [InlineData(TestCards.Diners14)]
    public void Finds_plain_number(string pan)
    {
        Finding f = Single($"order 17 paid with {pan}.\n");
        Assert.Equal(FindingKind.Pan, f.Kind);
        Assert.Equal(TestCards.Mask(pan), f.MaskedPan);
        Assert.Equal(TextEncodingKind.Utf8, f.Encoding);
        Assert.Equal(19, f.ByteOffset);
        Assert.Equal(1, f.Line);
    }

    [Theory]
    [InlineData("-0." + TestCards.Visa + ",")]        // fraction part, as in model weights
    [InlineData("weight 12." + TestCards.Visa)]
    [InlineData(TestCards.Visa + ".25 total")]        // whole part of a decimal
    [InlineData("4111 1111 1111 1111.5")]
    [InlineData("[0." + TestCards.Amex + ", 1." + TestCards.Mastercard + "]")]
    [InlineData("[-." + TestCards.Visa + ",." + TestCards.Amex + "]")]   // minified: no leading zero
    [InlineData("x=." + TestCards.Visa + ";y:." + TestCards.Mastercard)]
    [InlineData("f(+." + TestCards.Visa + ") ." + TestCards.Amex)]
    public void Decimal_numbers_are_not_card_numbers(string text)
    {
        Assert.Empty(Scan(text));
        Assert.Empty(Scan(text, Encoding.Unicode));
        Assert.Empty(Scan(text, Encoding.BigEndianUnicode));
    }

    [Theory]
    [InlineData("card " + TestCards.Visa + ". Next")]  // end of a sentence
    [InlineData("card " + TestCards.Visa + ".")]
    [InlineData("no." + TestCards.Visa)]               // dot after a letter
    [InlineData("." + TestCards.Visa)]
    [InlineData("card..." + TestCards.Visa)]           // ellipsis
    [InlineData("\"." + TestCards.Visa)]
    [InlineData("1. " + TestCards.Visa)]               // numbered list
    [InlineData(TestCards.Visa + ".txt")]
    [InlineData("12," + TestCards.Visa + ",34")]       // CSV: a comma is never a decimal point here
    public void Dots_that_are_not_decimal_points_dont_hide_a_number(string text)
    {
        Assert.Equal(TestCards.Mask(TestCards.Visa), Single(text).MaskedPan);
    }

    [Theory]
    [InlineData("4111 1111 1111 1111")]
    [InlineData("4111-1111-1111-1111")]
    [InlineData("3782 822463 10005")]
    [InlineData("3056-930902-5904")]
    public void Finds_grouped_number(string grouped)
    {
        Finding f = Single($"card: {grouped} ok");
        Assert.Equal(TestCards.Mask(grouped.Replace(" ", "").Replace("-", "")), f.MaskedPan);
    }

    [Theory]
    [InlineData("4111 1111-1111 1111")]  // mixed separators
    [InlineData("4111  1111 1111 1111")] // double space
    [InlineData("41 11 11 11 11 11 11 11")]
    [InlineData("411111 1111 111111")]
    public void Rejects_unusual_grouping(string text)
    {
        Assert.Empty(Scan(text));
    }

    [Fact]
    public void Grouped_number_followed_by_more_digits_is_still_found()
    {
        Finding f = Single("4111 1111 1111 1111 123");
        Assert.Equal("411111******1111", f.MaskedPan);
    }

    [Theory]
    [InlineData("x4111111111111111")]
    [InlineData("4111111111111111x")]
    [InlineData("_4111111111111111")]
    [InlineData("4111111111111111_")]
    [InlineData("94111111111111111")]
    [InlineData("41111111111111119")]
    [InlineData("12344111111111111111123")]
    [InlineData("4111 1111 1111 1111abc")]
    public void Rejects_number_joined_to_letters_digits_or_underscore(string text)
    {
        Assert.Empty(Scan(text));
    }

    [Theory]
    [InlineData("(4111111111111111)")]
    [InlineData("\"4111111111111111\",")]
    [InlineData("pan=4111111111111111&x=1")]
    [InlineData("é4111111111111111é")]
    [InlineData("\t4111111111111111\r\n")]
    public void Accepts_number_next_to_punctuation_or_non_ascii(string text)
    {
        Assert.Single(Scan(text));
    }

    [Fact]
    public void Rejects_luhn_failure()
    {
        Assert.Empty(Scan(TestCards.BreakLuhn(TestCards.Visa)));
    }

    [Fact]
    public void Line_numbers_count_newlines()
    {
        IReadOnlyList<Finding> f = Scan($"a\nb\r\n{TestCards.Visa}\n\n\nx {TestCards.Amex}");
        Assert.Equal([3L, 6L], f.Select(x => x.Line!.Value));
    }

    [Theory]
    [InlineData("%B4111111111111111^DOE/JOHN^2512101000000000000000?")]
    [InlineData("B4111111111111111^DOE/JOHN^2512101000000000000000")]
    [InlineData("xx %B4111111111111111^DOE/JOHN^25121010000?;")]
    public void Finds_track1(string text)
    {
        Finding f = Single(text);
        Assert.Equal(FindingKind.Track1, f.Kind);
        Assert.Equal("411111******1111", f.MaskedPan);
    }

    [Theory]
    [InlineData(";4111111111111111=25121010000000000000?")]
    [InlineData("4111111111111111=25121010000000000000")]
    [InlineData("track ;4111111111111111=2512101? end")]
    public void Finds_track2_once(string text)
    {
        Finding f = Single(text);
        Assert.Equal(FindingKind.Track2, f.Kind);
        Assert.Equal("411111******1111", f.MaskedPan);
    }

    [Theory]
    [InlineData("%B4111111111111111^DOE/JOHN^2513101000?")]   // month 13
    [InlineData("%B4111111111111111^D^2512101000?")]          // name too short
    [InlineData("%B4111111111111111^DOE/JOHN^2512301000?")]   // service code starts with 3
    [InlineData("%B4111111111111112^DOE/JOHN^2512101000?")]   // Luhn
    public void Rejects_invalid_track1(string text)
    {
        Assert.Empty(Scan(text));
    }

    [Theory]
    [InlineData("41111111111111111111=2512101?")]           // 20 digits before the track 2 separator
    [InlineData(";41111111111111111111=2512101?")]
    [InlineData("%B41111111111111111111^DOE/J^2512101?")]  // 20 digits in track 1
    [InlineData("B41111111111111111111^DOE/J^2512101")]
    public void Too_many_digits_before_a_track_separator_is_no_match_not_a_crash(string text)
    {
        // Found by fuzzing: exactly 20 digits followed by '=' or '^' used to read past the digit buffer.
        Assert.Empty(Scan(text));
    }

    [Fact]
    public void Invalid_track2_falls_back_to_plain_number()
    {
        Finding f = Single("4111111111111111=2513101");
        Assert.Equal(FindingKind.Pan, f.Kind);
    }

    [Fact]
    public void Finds_utf16_little_and_big_endian()
    {
        Finding le = Single($"x {TestCards.Visa}\n", Encoding.Unicode);
        Assert.Equal(TextEncodingKind.Utf16LittleEndian, le.Encoding);
        Assert.Equal(4, le.ByteOffset);

        Finding be = Single($"x {TestCards.Visa}\n", Encoding.BigEndianUnicode);
        Assert.Equal(TextEncodingKind.Utf16BigEndian, be.Encoding);
        Assert.Equal(4, be.ByteOffset);
    }

    [Fact]
    public void Finds_utf16_at_odd_offset_once()
    {
        // Little-endian text shifted by one byte reads as big-endian text; it is found once either way.
        byte[] data = [0xFF, .. Encoding.Unicode.GetBytes($" {TestCards.Visa} ")];
        Finding f = Assert.Single(DetectionSession.Scan(data));
        Assert.Equal(TextEncodingKind.Utf16BigEndian, f.Encoding);
        Assert.Equal(2, f.ByteOffset);
    }

    [Fact]
    public void Binary_data_gets_offset_not_line()
    {
        byte[] data = [0, 1, 2, .. Encoding.ASCII.GetBytes($"\n{TestCards.Visa}\n")];
        Finding f = Assert.Single(DetectionSession.Scan(data));
        Assert.Null(f.Line);
        Assert.Equal(4, f.ByteOffset);
    }

    [Fact]
    public void Nul_after_first_8000_bytes_keeps_text_classification()
    {
        byte[] data = [.. Encoding.ASCII.GetBytes(new string('a', 8000) + "\n" + TestCards.Visa), 0];
        Assert.Equal(2, Assert.Single(DetectionSession.Scan(data)).Line);
    }

    [Fact]
    public void Reset_discards_previous_input()
    {
        using var session = new DetectionSession();
        var findings = new List<Finding>();
        session.Feed(Encoding.ASCII.GetBytes("x 4111111111111"), findings);
        session.Reset();
        session.Feed(Encoding.ASCII.GetBytes("111 y"), findings);
        session.Complete(findings);
        Assert.Empty(findings);
    }

    [Fact]
    public void Feed_after_complete_requires_reset()
    {
        using var session = new DetectionSession();
        session.Complete([]);
        Assert.Throws<InvalidOperationException>(() => session.Feed([1], []));
    }

    [Fact]
    public void Disposed_session_throws()
    {
        var session = new DetectionSession();
        session.Dispose();
        Assert.Throws<ObjectDisposedException>(() => session.Reset());
    }

    [Fact]
    public void Finding_never_contains_full_number()
    {
        foreach (string pan in new[] { TestCards.Visa, TestCards.Amex, TestCards.Diners14 })
        {
            IReadOnlyList<Finding> found = Scan($"{pan} ;{pan}=2512101? %B{pan}^A B^2512101?");
            Assert.Equal(3, found.Count);
            Assert.All(found, f => Assert.DoesNotContain(pan, f.ToString(), StringComparison.Ordinal));
        }
    }
}
