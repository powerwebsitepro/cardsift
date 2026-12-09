namespace Cardsift.Detection.Tests;

public class LaneTests
{
    [Fact]
    public void Vectorized_utf16_decoding_matches_scalar_rule_for_every_unit()
    {
        // Every 16-bit value, at several lengths so both the vector loop and the remainder run.
        var source = new byte[65536 * 2];
        for (int u = 0; u < 65536; u++)
        {
            source[2 * u] = (byte)u;
            source[(2 * u) + 1] = (byte)(u >> 8);
        }

        foreach (int units in new[] { 0, 1, 15, 16, 17, 33, 65536 })
        {
            var destination = new byte[units];
            Lane.WideToSymbols(source.AsSpan(0, units * 2), destination);
            for (int u = 0; u < units; u++)
            {
                Assert.Equal(SymbolMatcher.ToSymbol(u), destination[u]);
            }
        }
    }

    // The test card's first 15 digits, then a last character whose low byte is the digit '1' and whose
    // high byte isn't zero: 'ı' (U+0131) in UTF-16. It isn't a digit, so there's no card number.
    private static byte[] Utf16WithLastCharacter(char last) =>
        System.Text.Encoding.Unicode.GetBytes(" " + TestCards.Visa[..^1] + last + " ");

    private static List<Finding> ScanOneByteAtATime(byte[] data, bool emptyChunksBetween)
    {
        using var session = new DetectionSession();
        var findings = new List<Finding>();
        foreach (byte b in data)
        {
            session.Feed([b], findings);
            if (emptyChunksBetween)
            {
                session.Feed([], findings); // between the two bytes of a 16-bit character, half the time
            }
        }

        session.Complete(findings);
        return findings;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_character_split_across_chunks_keeps_its_high_byte(bool emptyChunksBetween)
    {
        Assert.Single(ScanOneByteAtATime(Utf16WithLastCharacter('1'), emptyChunksBetween));
        Assert.Empty(ScanOneByteAtATime(Utf16WithLastCharacter('ı'), emptyChunksBetween));
    }

    // Card data must not stay in memory longer than needed: everything past the symbols in use is zero.
    private static void AssertUnusedPartIsZero(Lane lane) =>
        Assert.True(lane.BufferForTests[lane.LengthForTests..].IndexOfAnyExcept((byte)0) < 0, "unused buffer holds old data");

    private static byte[] Text(string s) => System.Text.Encoding.ASCII.GetBytes(s);

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public void Symbols_that_are_no_longer_needed_are_wiped(bool wide, int alignment)
    {
        using var lane = new Lane(wide, alignment);
        var findings = new List<Finding>();
        byte[] chunk = Text($"order {TestCards.Visa} paid " + new string('x', 300));
        for (int i = 0; i < 40; i++)
        {
            lane.Append(chunk);
            lane.Process(final: false, findings);
            AssertUnusedPartIsZero(lane);
        }

        lane.Process(final: true, findings);
        AssertUnusedPartIsZero(lane);
        Assert.True(lane.LengthForTests < chunk.Length, "symbols before the cursor are dropped");
    }

    [Fact]
    public void Reset_wipes_the_buffer()
    {
        using var lane = new Lane(wide: false, alignment: 0);
        lane.Append(Text(TestCards.Visa));
        lane.Reset();
        Assert.Equal(0, lane.LengthForTests);
        AssertUnusedPartIsZero(lane);
    }

    [Fact]
    public void Growing_the_buffer_wipes_the_old_one()
    {
        using var lane = new Lane(wide: false, alignment: 0);
        lane.Append(Text(TestCards.Visa));
        byte[] old = lane.BufferForTests.ToArray(); // a copy, to compare sizes
        ReadOnlySpan<byte> before = lane.BufferForTests;
        lane.Append(new byte[old.Length]); // more than fits, so the buffer grows
        Assert.True(lane.BufferForTests.Length > old.Length);
        Assert.True(before.IndexOfAnyExcept((byte)0) < 0, "old buffer holds card data");
        Assert.True(lane.BufferForTests.StartsWith(Text(TestCards.Visa)), "data is kept in the new buffer");
    }

    [Fact]
    public void Dispose_wipes_the_buffer()
    {
        // `using` as well, so the lane is disposed even if a step fails; disposing more than once is allowed.
        using var lane = new Lane(wide: false, alignment: 0);
        lane.Append(Text(TestCards.Visa));
        ReadOnlySpan<byte> buffer = lane.BufferForTests;
        lane.Dispose();
        lane.Dispose(); // a second call does nothing
        Assert.True(buffer.IndexOfAnyExcept((byte)0) < 0);
    }

    [Fact]
    public void Short_utf16_input_decoded_without_vectors_keeps_the_high_byte()
    {
        // Fewer than 16 characters, so only the scalar loop decodes them.
        Assert.Single(DetectionSession.Scan(Utf16WithLastCharacter('1')));
        Assert.Empty(DetectionSession.Scan(Utf16WithLastCharacter('ı')));
    }
}
