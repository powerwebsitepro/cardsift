using System.Text;
using FsCheck;
using FsCheck.Fluent;

namespace Cardsift.Detection.Tests;

/// <summary>Results must not depend on how the input is split into chunks.</summary>
public class StreamingTests
{
    private static readonly string[] Samples =
    [
        $"a {TestCards.Visa} b",
        $"%B{TestCards.Visa}^DOE/JOHN^2512101000000000000000?",
        $";{TestCards.Amex}=25121010000?",
        $"4111 1111 1111 1111\n{TestCards.Diners14}\r\n",
        $"x{TestCards.Visa} {TestCards.Mastercard}9 {TestCards.Jcb}",
    ];

    internal static List<Finding> ScanInChunks(byte[] data, IEnumerable<int> sizes)
    {
        using var session = new DetectionSession();
        var findings = new List<Finding>();
        int offset = 0;
        foreach (int size in sizes)
        {
            if (offset >= data.Length)
            {
                break;
            }

            int n = Math.Min(size, data.Length - offset);
            session.Feed(data.AsSpan(offset, n), findings);
            offset += n;
        }

        if (offset < data.Length)
        {
            session.Feed(data.AsSpan(offset), findings);
        }

        session.Complete(findings);
        return findings;
    }

    public static TheoryData<string, string> SampleCases()
    {
        var data = new TheoryData<string, string>();
        foreach (string s in Samples)
        {
            data.Add(s, "utf-8");
            data.Add(s, "utf-16le");
            data.Add(s, "utf-16be");
        }

        return data;
    }

    private static byte[] Encode(string text, string encoding) => encoding switch
    {
        "utf-16le" => Encoding.Unicode.GetBytes(text),
        "utf-16be" => Encoding.BigEndianUnicode.GetBytes(text),
        _ => Encoding.UTF8.GetBytes(text),
    };

    [Theory]
    [MemberData(nameof(SampleCases))]
    public void Every_split_point_gives_the_same_result(string text, string encoding)
    {
        byte[] data = Encode(text, encoding);
        List<Finding> whole = [.. DetectionSession.Scan(data)];
        Assert.NotEmpty(whole);
        for (int split = 0; split <= data.Length; split++)
        {
            Assert.Equal(whole, ScanInChunks(data, [split, data.Length]));
        }

        Assert.Equal(whole, ScanInChunks(data, Enumerable.Repeat(1, data.Length)));
    }

    [Fact]
    public void Decimal_point_is_seen_wherever_the_chunks_split()
    {
        // The decimal check looks two symbols back ("0."), so those must survive the move to the next chunk.
        // Long enough that the detector scans before the last chunk (it waits for the start of the file to
        // classify it as text or binary).
        string padding = new('.', 10_000);
        string text = padding + "w=-0." + TestCards.Visa + ", ok " + TestCards.Amex + "\n" + padding;
        foreach (Encoding encoding in new[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode })
        {
            byte[] data = encoding.GetBytes(text);
            int at = encoding.GetByteCount(padding);
            for (int split = at; split < at + 400; split++)
            {
                Finding f = Assert.Single(ScanInChunks(data, [split, data.Length - split]));
                Assert.Equal(TestCards.Mask(TestCards.Amex), f.MaskedPan);
            }
        }
    }

    [Fact]
    public void Number_list_is_seen_wherever_the_chunks_split()
    {
        // The list check looks six symbols back ("1234 " and the symbol before it), so those must survive the move
        // to the next chunk. Generated numbers: test numbers would be rated test whatever their neighbours.
        string digits = TestCards.Generate("4", 16, new Random(3));
        string grouped = string.Join(' ', Enumerable.Range(0, 4).Select(i => digits.Substring(i * 4, 4)));
        string padding = new('.', 10_000);
        string text = padding + "[1234 " + grouped + "]" + padding;
        foreach (Encoding encoding in new[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode })
        {
            byte[] data = encoding.GetBytes(text);
            int at = encoding.GetByteCount(padding);
            for (int split = at; split < at + 100; split++)
            {
                Finding f = Assert.Single(ScanInChunks(data, [split, data.Length - split]));
                Assert.Equal(Confidence.Low, f.Confidence);
            }
        }
    }

    [Fact]
    public void Number_across_a_large_chunk_boundary_is_found_once()
    {
        byte[] data = Encoding.ASCII.GetBytes(new string('.', (1 << 20) - 8) + TestCards.Visa + new string('.', 100));
        Assert.Single(ScanInChunks(data, [1 << 20, 1 << 20]));
    }

    [Fact]
    public void Utf8_and_utf16_find_the_same_numbers()
    {
        foreach (string s in Samples)
        {
            var utf8 = DetectionSession.Scan(Encode(s, "utf-8")).Select(f => (f.Kind, f.MaskedPan, f.Line));
            var le = DetectionSession.Scan(Encode(s, "utf-16le")).Select(f => (f.Kind, f.MaskedPan, f.Line));
            var be = DetectionSession.Scan(Encode(s, "utf-16be")).Select(f => (f.Kind, f.MaskedPan, f.Line));
            Assert.Equal(utf8, le);
            Assert.Equal(utf8, be);
        }
    }

    [Fact]
    public void Random_text_and_random_chunk_sizes_give_the_same_result()
    {
        Gen<string> token = Gen.OneOf(
            Gen.Elements(TestCards.Visa, TestCards.Amex, "4111 1111 1111 1111", $";{TestCards.Visa}=2512101?",
                $"%B{TestCards.Jcb}^A/B^2512101?", " ", "\n", "-", "x", "%", ";", "B", "=", "^", "\0", ".", "0."),
            Gen.Choose(0, 9).Select(d => d.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Gen<string> text = token.ListOf().Select(t => string.Concat(t));
        Gen<int[]> sizes = Gen.Choose(1, 300).ArrayOf();

        Prop.ForAll(text.ToArbitrary(), sizes.ToArbitrary(), (t, s) =>
        {
            return new[] { "utf-8", "utf-16le", "utf-16be" }
                .Select(encoding => Encode(t, encoding))
                .All(data => DetectionSession.Scan(data).SequenceEqual(ScanInChunks(data, s)));
        }).QuickCheckThrowOnFailure();
    }
}
