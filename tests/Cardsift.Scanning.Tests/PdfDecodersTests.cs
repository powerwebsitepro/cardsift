using static Cardsift.Scanning.Tests.PdfBuilder;

namespace Cardsift.Scanning.Tests;

/// <summary>The LZW and ASCII85 decoders on their own, see PdfDecoders.cs.</summary>
public class PdfDecodersTests
{
    private static PdfLzwStream LzwStream(byte[] data, int early = 1) =>
        new(new MemoryStream(data), early, new byte[PdfLzwStream.WorkSize]);

    private static PdfAscii85Stream Ascii85Stream(string data) => new(Latin1(data), new byte[PdfAscii85Stream.WorkSize]);

    private static byte[] ReadAll(Stream s, int readSize = 4096)
    {
        using (s)
        {
            var all = new List<byte>();
            byte[] buffer = new byte[readSize];
            int n;
            while ((n = s.Read(buffer, 0, buffer.Length)) > 0)
            {
                all.AddRange(buffer.AsSpan(0, n));
            }

            return [.. all];
        }
    }

    /// <summary>What comes out before the damage, which must then be reported, and every time after.</summary>
    private static byte[] ReadToDamage(Stream s)
    {
        using (s)
        {
            byte[] buffer = new byte[4096];
            int n = 0;
            try
            {
                n = s.Read(buffer);
            }
            catch (InvalidDataException)
            {
                // nothing before the damage
            }

            Assert.Throws<InvalidDataException>(() => s.Read(buffer));
            Assert.Throws<InvalidDataException>(() => s.Read(buffer));
            return buffer[..n];
        }
    }

    /// <summary>Packs codes that are all <paramref name="width"/> bits long.</summary>
    private static byte[] Codes(int width, params int[] codes)
    {
        string bits = string.Concat(codes.Select(c => Convert.ToString(c, 2).PadLeft(width, '0')));
        bits = bits.PadRight((bits.Length + 7) / 8 * 8, '0');
        return [.. bits.Chunk(8).Select(b => Convert.ToByte(new string(b), 2))];
    }

    private static byte[] Mixed(int size)
    {
        var random = new Random(5);
        byte[] data = new byte[size];
        for (int i = 0; i < size; i++)
        {
            data[i] = i % 9000 < 6000 ? (byte)random.Next(256) : (byte)('a' + (i / 1000 % 3));
        }

        return data;
    }

    [Fact]
    public void Lzw_example_in_the_pdf_standard()
    {
        // ISO 32000-1, section 7.4.4.2, example 1.
        Assert.Equal(new byte[] { 45, 45, 45, 45, 45, 65, 45, 45, 45, 66 },
            ReadAll(LzwStream([0x80, 0x0B, 0x60, 0x50, 0x22, 0x0C, 0x0C, 0x85, 0x01])));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(0, false)]
    public void Lzw_data_of_any_length_comes_back(int early, bool clearWhenFull)
    {
        // Every length around where codes get longer (after 254, 766 and 1,790 codes) and the table fills up.
        byte[] data = Mixed(100_000);
        int[] lengths = [0, 1, 2, .. Enumerable.Range(245, 20), .. Enumerable.Range(755, 25), .. Enumerable.Range(1780, 25), .. Enumerable.Range(3820, 40), data.Length];
        foreach (int length in lengths)
        {
            byte[] encoded = Lzw(data[..length], early, clearWhenFull);
            Assert.Equal(data[..length], ReadAll(LzwStream(encoded, early)));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(70_000)]
    public void Read_size_doesnt_matter(int readSize)
    {
        byte[] data = Mixed(20_000);
        Assert.Equal(data, ReadAll(LzwStream(Lzw(data)), readSize));
        Assert.Equal(data, ReadAll(Ascii85Stream(System.Text.Encoding.Latin1.GetString(Ascii85(data))), readSize));
    }

    [Fact]
    public void Longest_lzw_string_fits()
    {
        byte[] data = new byte[8_000_000]; // one byte over and over: each string is one longer than the last
        Assert.Equal(data, ReadAll(LzwStream(Lzw(data, clearWhenFull: false)), 1 << 20));
    }

    [Fact]
    public void Lzw_without_a_clear_code_or_an_end_code_is_read()
    {
        Assert.Equal("AB"u8.ToArray(), ReadAll(LzwStream(Codes(9, 'A', 'B'))));
        Assert.Empty(ReadAll(LzwStream([])));
        Assert.Empty(ReadAll(LzwStream([0x20]))); // less than one code
    }

    [Fact]
    public void Nothing_after_the_end_is_read()
    {
        Assert.Equal("A"u8.ToArray(), ReadAll(LzwStream(Codes(9, 256, 'A', 257, 'B'))));
        Assert.Equal("Man "u8.ToArray(), ReadAll(Ascii85Stream("9jqo^~>9jqo^")));
    }

    [Theory]
    [InlineData(259)] // 258 would be the next one
    [InlineData(400)]
    public void Lzw_code_past_the_table_is_damage(int code)
    {
        Assert.Equal("AB"u8.ToArray(), ReadToDamage(LzwStream(Codes(9, 256, 'A', 'B', code + 1, 'C'))));
        Assert.Empty(ReadToDamage(LzwStream(Codes(9, 256, 258)))); // nothing to repeat yet
        Assert.Equal("AB"u8.ToArray(), ReadToDamage(LzwStream(Codes(9, 'A', 'B', 256, 258)))); // the table was cleared
    }

    [Theory]
    [InlineData("9jqo^BlbD-BleB1DJ+*+F(f,q~>", "Man is distinguished")] // made with Python's base64.a85encode
    [InlineData("z@:B~>", "\0\0\0\0ab")]
    [InlineData("s8W-!!<~>", "\u00ff\u00ff\u00ff\u00ff\u0001")]
    [InlineData(" 9j\r\nqo\t^ \0~\n>", "Man ")]
    [InlineData("9jqo^", "Man ")] // no end marker
    [InlineData("9jqo^9~>", "Man ")] // one character can't hold a byte
    [InlineData("9jqo~>", "Man")]
    [InlineData("~>", "")]
    [InlineData("", "")]
    public void Ascii85_is_decoded(string encoded, string expected)
    {
        Assert.Equal(Latin1(expected), ReadAll(Ascii85Stream(encoded)));
    }

    [Theory]
    [InlineData("9jqo^v~>")] // not an ASCII85 character
    [InlineData("9jqo^\u0080~>")]
    [InlineData("9jqo^!z~>")] // z inside a group
    [InlineData("9jqo^s8W-\"~>")] // 2^32
    [InlineData("9jqo^uu~>")] // a short group past 2^32
    public void Damaged_ascii85_gives_what_came_before(string encoded)
    {
        Assert.Equal("Man "u8.ToArray(), ReadToDamage(Ascii85Stream(encoded)));
    }

    [Fact]
    public void Damage_in_ascii85_under_lzw_gives_what_came_before()
    {
        string encoded = System.Text.Encoding.Latin1.GetString(Ascii85(Codes(9, 256, 'A', 'B', 'C', 'D', 'E', 'F')));
        using var lzw = new PdfLzwStream(Ascii85Stream(encoded[..5] + "v"), 1, new byte[PdfLzwStream.WorkSize]);
        Assert.Equal("AB"u8.ToArray(), ReadToDamage(lzw)); // 4 bytes hold three codes
    }

    [Fact]
    public void Work_memory_is_cleared()
    {
        byte[] work = new byte[PdfLzwStream.WorkSize + PdfAscii85Stream.WorkSize];
        var ascii85 = new PdfAscii85Stream(Ascii85(Lzw(Mixed(5000))), new ArraySegment<byte>(work, PdfLzwStream.WorkSize, PdfAscii85Stream.WorkSize));
        var lzw = new PdfLzwStream(ascii85, 1, new ArraySegment<byte>(work, 0, PdfLzwStream.WorkSize));
        using (lzw)
        {
            Assert.Equal(4000, lzw.Read(new byte[4000]));
            Assert.True(work.AsSpan(0, PdfLzwStream.WorkSize).ContainsAnyExcept((byte)0));
            Assert.True(work.AsSpan(PdfLzwStream.WorkSize).ContainsAnyExcept((byte)0));
        }

        Assert.False(work.AsSpan().ContainsAnyExcept((byte)0));
        Assert.Equal(0, lzw.Read(new byte[10])); // and nothing more comes out
    }

    [Fact]
    public void Streams_only_read_forward()
    {
        using PdfAscii85Stream s = Ascii85Stream("~>");
        Assert.True(s.CanRead);
        Assert.False(s.CanSeek);
        Assert.False(s.CanWrite);
        s.Flush();
        Assert.Throws<NotSupportedException>(() => s.Length);
        Assert.Throws<NotSupportedException>(() => s.Position);
        Assert.Throws<NotSupportedException>(() => s.Position = 0);
        Assert.Throws<NotSupportedException>(() => s.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => s.SetLength(0));
        Assert.Throws<NotSupportedException>(() => s.Write([], 0, 0));
    }
}
