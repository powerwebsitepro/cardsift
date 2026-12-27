using System.Security.Cryptography;
using System.Text;
using static Cardsift.Pdf.Tests.PdfBuilder;

namespace Cardsift.Pdf.Tests;

/// <summary>Opening encrypted PDFs and decrypting their strings and streams, see PdfSecurity.cs.</summary>
public class PdfSecurityTests
{
    // The file key PdfEncryption.Aes256 uses.
    private static readonly byte[] Key256 = [.. Enumerable.Range(0, 32).Select(i => (byte)(200 - i))];

    private sealed record Opened(PdfDocument Doc, byte[] File, PdfSecurity? Security) : IDisposable
    {
        public void Dispose() => Security?.Dispose();
    }

    private static Opened Open(string encryptDict, Action<PdfBuilder>? more = null, string? trailer = null)
    {
        var b = new PdfBuilder();
        more?.Invoke(b);
        int encrypt = b.Add($"<<{encryptDict}>>");
        int root = b.Add("<</Type /Catalog>>");
        byte[] file = b.Build(root, trailer ?? PdfEncryption.Trailer(encrypt));
        var doc = PdfDocument.Load(file, CancellationToken.None);
        return new Opened(doc, file, PdfSecurity.Open(doc, file));
    }

    private static Opened Open(PdfEncryption e, Action<PdfBuilder>? more = null) => Open(e.Dict, more);

    [Fact]
    public void Each_kind_of_encryption_opens_with_its_ciphers()
    {
        using (Opened o = Open(PdfEncryption.Rc4(2, 40)))
        {
            Assert.Equal(PdfSecurity.Cipher.Rc4, o.Security!.Streams);
            Assert.Equal(PdfSecurity.Cipher.Rc4, o.Security.Strings);
            Assert.Equal(PdfSecurity.Cipher.Rc4, o.Security.Files);
            Assert.True(o.Security.EncryptMetadata);
        }

        using (Opened o = Open(PdfEncryption.Rc4(3, 128)))
        {
            Assert.Equal(PdfSecurity.Cipher.Rc4, o.Security!.Strings);
        }

        using (Opened o = Open(PdfEncryption.Aes128(encryptMetadata: false)))
        {
            Assert.Equal(PdfSecurity.Cipher.Aes128, o.Security!.Streams);
            Assert.Equal(PdfSecurity.Cipher.Aes128, o.Security.Strings);
            Assert.Equal(PdfSecurity.Cipher.Aes128, o.Security.Files);
            Assert.False(o.Security.EncryptMetadata);
        }

        using (Opened o = Open(PdfEncryption.Aes256()))
        {
            Assert.Equal(PdfSecurity.Cipher.Aes256, o.Security!.Streams);
            Assert.Equal(PdfSecurity.Cipher.Aes256, o.Security.Strings);
        }
    }

    [Fact]
    public void Crypt_filters_can_differ_for_strings_streams_and_files()
    {
        string dict = PdfEncryption.Aes128().Dict
            .Replace("/StrF /StdCF", "/StrF /Identity /EFF /FileCF", StringComparison.Ordinal)
            .Replace("/CF <<", "/CF <</FileCF <</CFM /V2 /Length 16>> ", StringComparison.Ordinal);
        using Opened o = Open(dict);
        Assert.Equal(PdfSecurity.Cipher.Aes128, o.Security!.Streams);
        Assert.Equal(PdfSecurity.Cipher.None, o.Security.Strings);
        Assert.Equal(PdfSecurity.Cipher.Rc4, o.Security.Files);
    }

    [Theory]
    [InlineData("/StmF /StdCF", "/StmF /Nope")]
    [InlineData("/CFM /AESV2", "/CFM /None")]
    [InlineData("/CFM /AESV2", "/CFM /AESV9")]
    [InlineData("/V 4", "/V 3")]
    [InlineData("/V 4", "/V 6")]
    [InlineData("/R 4", "/R 7")]
    [InlineData("/R 4", "/R 1")]
    [InlineData("/V 4", "/V 5")]
    [InlineData("/StrF /StdCF", "/StrF /Nope")]
    public void Handler_that_cant_be_used_gives_none(string from, string to)
    {
        using Opened o = Open(PdfEncryption.Aes128().Dict.Replace(from, to, StringComparison.Ordinal));
        Assert.Null(o.Security);
    }

    /// <summary>
    /// Found by fuzzing: a 256-bit key with a cipher that makes a key for each object didn't fit its buffer, which threw.
    /// </summary>
    [Theory]
    [InlineData("/V 5", "/CFM /AESV3", "/CFM /AESV2")]
    [InlineData("/V 5", "/CFM /AESV3", "/CFM /V2")]
    [InlineData("/V 5", "/StrF /StdCF", "/StrF /Old")]
    [InlineData("/V 5", "/StmF /StdCF", "/StmF /Old /EFF /StdCF")]
    [InlineData("/V 5", "/StmF /StdCF", "/StmF /StdCF /EFF /Old")]
    [InlineData("/V 4", "/CFM /AESV2", "/CFM /AESV3")]
    public void Cipher_that_the_key_doesnt_fit_gives_no_handler(string version, string from, string to)
    {
        string dict = (version == "/V 5" ? PdfEncryption.Aes256() : PdfEncryption.Aes128()).Dict;
        Assert.Contains(version, dict, StringComparison.Ordinal);
        Assert.Contains(from, dict, StringComparison.Ordinal);
        using Opened o = Open(dict.Replace(from, to, StringComparison.Ordinal)
            .Replace("/CF <<", "/CF <</Old <</CFM /AESV2 /Length 16>> ", StringComparison.Ordinal));
        Assert.Null(o.Security);
    }

    [Fact]
    public void Embedded_files_use_the_stream_filter_when_they_have_none_of_their_own()
    {
        string dict = PdfEncryption.Aes128().Dict.Replace("/StrF /StdCF", "/StrF /Identity", StringComparison.Ordinal);
        using Opened o = Open(dict);
        Assert.Equal(PdfSecurity.Cipher.Aes128, o.Security!.Files);
        Assert.Equal(PdfSecurity.Cipher.None, o.Security.Strings);
    }

    [Theory]
    [InlineData("rc4-40")]
    [InlineData("rc4-128")]
    [InlineData("aes-128")]
    [InlineData("aes-256")]
    public void A_user_password_means_no_handler(string kind)
    {
        PdfEncryption e = kind switch
        {
            "rc4-40" => PdfEncryption.Rc4(2, 40, "pw"),
            "rc4-128" => PdfEncryption.Rc4(3, 128, "pw"),
            "aes-128" => PdfEncryption.Aes128(userPassword: "pw"),
            _ => PdfEncryption.Aes256("pw"),
        };
        using Opened o = Open(e);
        Assert.Null(o.Security);
    }

    [Theory]
    [InlineData("/Filter /Standard /V 2 /R 3 /Length 128 /O <00> /U <00>")]
    [InlineData("/Filter /Standard /V 5 /R 6 /U <00> /UE <00>")]
    [InlineData("/Filter /Standard /V 5 /R 4")]
    [InlineData("/Filter /Standard /V 4 /R 5")]
    public void Short_password_entries_mean_no_handler(string dict)
    {
        using Opened o = Open(dict);
        Assert.Null(o.Security);
    }

    [Fact]
    public void Rc4_key_length_given_in_bytes_is_understood()
    {
        string bits = PdfEncryption.Rc4(3, 128).Dict;
        using Opened o = Open(bits.Replace("/Length 128", "/Length 16", StringComparison.Ordinal));
        Assert.NotNull(o.Security);
    }

    [Fact]
    public void Rc4_streams_and_strings_decrypt_with_the_object_key()
    {
        PdfEncryption e = PdfEncryption.Rc4(3, 128);
        using Opened o = Open(e);
        byte[] plain = Latin1("Card 4000123412349017 in object 0x123456, generation 0x203");
        byte[] data = e.Encrypt(0x123456, plain, generation: 0x203);
        Assert.Equal(data.Length, o.Security!.Decrypt(data, 0x123456, 0x203, PdfSecurity.Cipher.Rc4, new byte[64]));
        Assert.Equal(plain, data);

        data = e.Encrypt(7, plain);
        o.Security.Decrypt(data, 7, 1, PdfSecurity.Cipher.Rc4, new byte[64]);
        Assert.NotEqual(plain, data); // another generation, another key
    }

    [Fact]
    public void Rc4_40_bit_keys_work()
    {
        PdfEncryption e = PdfEncryption.Rc4(2, 40);
        using Opened o = Open(e);
        byte[] plain = Latin1("forty bits");
        byte[] data = e.Encrypt(300, plain);
        o.Security!.Decrypt(data, 300, 0, PdfSecurity.Cipher.Rc4, new byte[64]);
        Assert.Equal(plain, data);
    }

    [Fact]
    public void Aes128_decrypts_with_the_object_key()
    {
        PdfEncryption e = PdfEncryption.Aes128();
        using Opened o = Open(e);
        byte[] plain = Latin1("Card 4000123412349017, and a bit more to fill blocks");
        byte[] data = e.Encrypt(0x10203, plain, generation: 0x405);
        int n = o.Security!.Decrypt(data, 0x10203, 0x405, PdfSecurity.Cipher.Aes128, new byte[256]);
        Assert.Equal(plain, data[..n]);
    }

    [Fact]
    public void No_cipher_leaves_the_data()
    {
        using Opened o = Open(PdfEncryption.Aes256());
        byte[] data = Latin1("plain");
        Assert.Equal(5, o.Security!.Decrypt(data, 1, 0, PdfSecurity.Cipher.None, new byte[64]));
        Assert.Equal("plain", Encoding.Latin1.GetString(data));
    }

    private static byte[] Aes256Encrypt(byte[] plain, PaddingMode padding)
    {
        byte[] iv = [.. Enumerable.Range(0, 16).Select(i => (byte)(i * 13 + 1))];
        using Aes aes = Aes.Create();
        aes.Key = Key256;
        return [.. iv, .. aes.EncryptCbc(plain, iv, padding)];
    }

    [Theory]
    [InlineData(1, 100_003)]
    [InlineData(48, 100_003)]
    [InlineData(55, 100_003)]
    [InlineData(200_000, 300_000)]
    [InlineData(4096, 15)]
    [InlineData(4096, 16)]
    [InlineData(4096, 0)]
    public void Aes_decrypts_in_pieces_of_the_work_buffer(int workSize, int plainSize)
    {
        using Opened o = Open(PdfEncryption.Aes256());
        byte[] plain = [.. Enumerable.Range(0, plainSize).Select(i => (byte)(i * 7 + (i >> 8)))];
        byte[] data = Aes256Encrypt(plain, PaddingMode.PKCS7);
        byte[] work = new byte[Math.Max(workSize, 16)];
        work.AsSpan().Fill(0xAA);

        int n = o.Security!.Decrypt(data, 1, 0, PdfSecurity.Cipher.Aes256, work);

        Assert.Equal(plainSize, n);
        Assert.Equal(plain, data[..n]);
        Assert.True(data.AsSpan(n).IndexOfAnyExcept((byte)' ') < 0, "the rest is spaces");
        int chunk = Math.Min(work.Length, 64 << 10) & ~15;
        int used = Math.Min(chunk, data.Length - 16);
        Assert.True(work.AsSpan(0, used).IndexOfAnyExcept((byte)0) < 0, "the work buffer is cleared");
        Assert.True(work.AsSpan(used).IndexOfAnyExcept((byte)0xAA) < 0, "the rest of the work buffer isn't touched");
    }

    [Theory]
    [InlineData("0303", 32, 29)] // the last three bytes are 3
    [InlineData("00", 32, 32)]
    [InlineData("11", 32, 32)]
    [InlineData("050303", 32, 32)] // [05 03 03]: the third from the end isn't 3
    [InlineData("01", 32, 31)]
    [InlineData("0202", 32, 30)]
    [InlineData("10", 32, 16)] // sixteen 16s
    [InlineData("10", 16, 0)]
    [InlineData("0102", 16, 16)]
    public void Aes_padding_is_taken_off_only_when_its_right(string tail, int size, int expected)
    {
        using Opened o = Open(PdfEncryption.Aes256());
        byte[] plain = [.. Enumerable.Range(0, size).Select(i => (byte)('a' + (i % 26)))];
        byte[] t = Convert.FromHexString(tail);
        int pad = t[^1];
        if (tail == "10")
        {
            plain.AsSpan(size - 16).Fill(16);
        }
        else
        {
            t.CopyTo(plain, size - t.Length);
            if (pad is > 0 and <= 16 && t.All(b => b == pad))
            {
                plain.AsSpan(size - pad).Fill((byte)pad);
            }
        }

        byte[] data = Aes256Encrypt(plain, PaddingMode.None);
        int n = o.Security!.Decrypt(data, 1, 0, PdfSecurity.Cipher.Aes256, new byte[4096]);
        Assert.Equal(expected, n);
        Assert.Equal(plain[..n], data[..n]);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(15)]
    public void Aes_leaves_out_a_damaged_last_block(int extra)
    {
        using Opened o = Open(PdfEncryption.Aes256());
        byte[] plain = Latin1("0123456789abcdef0123456789abcde");
        byte[] good = Aes256Encrypt(plain, PaddingMode.PKCS7);
        byte[] data = [.. good, .. Enumerable.Repeat((byte)0x5A, extra)];
        int n = o.Security!.Decrypt(data, 1, 0, PdfSecurity.Cipher.Aes256, new byte[4096]);
        Assert.Equal(plain.Length, n);
        Assert.Equal(plain, data[..n]);
        Assert.True(data.AsSpan(n).IndexOfAnyExcept((byte)' ') < 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(16)]
    [InlineData(31)]
    public void Aes_data_without_a_whole_block_is_empty(int length)
    {
        using Opened o = Open(PdfEncryption.Aes256());
        byte[] data = [.. Enumerable.Repeat((byte)7, length)];
        Assert.Equal(0, o.Security!.Decrypt(data, 1, 0, PdfSecurity.Cipher.Aes256, new byte[64]));
        Assert.True(data.AsSpan().IndexOfAnyExcept((byte)' ') < 0);
    }

    [Fact]
    public void Which_streams_are_encrypted()
    {
        var numbers = new Dictionary<string, int>();
        void Add(PdfBuilder b, string name, string dict) => numbers[name] = b.AddStream(dict, Latin1("x"), filter: null);
        using Opened o = Open(PdfEncryption.Aes128(encryptMetadata: false).Dict.Replace("/StrF /StdCF", "/StrF /StdCF /EFF /Identity", StringComparison.Ordinal), b =>
        {
            Add(b, "plain", "");
            Add(b, "xref", "/Type /XRef");
            Add(b, "crypt", "/Filter /Crypt");
            Add(b, "crypt-array", "/Filter [/FlateDecode /Crypt]");
            Add(b, "flate-array", "/Filter [/FlateDecode]");
            Add(b, "metadata", "/Type /Metadata /Subtype /XML");
            Add(b, "file", "/Type /EmbeddedFile");
            Add(b, "crypt-ref", "/Filter 1 0 R");
        });
        PdfSecurity.Cipher Of(string name) => o.Security!.CipherOf(o.Doc, o.Doc.Streams.Single(s => s.ObjectNumber == numbers[name]));

        Assert.Equal(PdfSecurity.Cipher.Aes128, Of("plain"));
        Assert.Equal(PdfSecurity.Cipher.None, Of("xref"));
        Assert.Equal(PdfSecurity.Cipher.None, Of("crypt"));
        Assert.Equal(PdfSecurity.Cipher.None, Of("crypt-array"));
        Assert.Equal(PdfSecurity.Cipher.Aes128, Of("flate-array"));
        Assert.Equal(PdfSecurity.Cipher.None, Of("metadata"));
        Assert.Equal(PdfSecurity.Cipher.None, Of("file"));
        Assert.Equal(PdfSecurity.Cipher.Aes128, Of("crypt-ref")); // object 1 is a stream, not the name /Crypt
    }

    [Fact]
    public void Encrypted_metadata_is_decrypted()
    {
        int metadata = 0;
        using Opened o = Open(PdfEncryption.Aes128(), b => metadata = b.AddStream("/Type /Metadata", Latin1("x"), filter: null));
        Assert.Equal(PdfSecurity.Cipher.Aes128, o.Security!.CipherOf(o.Doc, o.Doc.Streams.Single(s => s.ObjectNumber == metadata)));
    }

    [Fact]
    public void Decrypting_the_document_leaves_out_what_isnt_encrypted()
    {
        PdfEncryption e = PdfEncryption.Rc4(3, 128);
        var objects = new Dictionary<string, int>();
        using Opened o = Open(e, b =>
        {
            int n = b.Reserve();
            objects["field"] = n;
            b.Set(n, $"<</V {e.String(n, "secret one")} /A [{e.String(n, "two")} [{e.String(n, "three")}]] /D <</E {e.String(n, "four")}>>>>");
            n = b.Reserve();
            objects["signature"] = n;
            b.Set(n, $"<</Type /Sig /ByteRange [0 1 2 3] /Contents <00112233> /Name {e.String(n, "signer")}>>");
            n = b.Reserve();
            objects["timestamp"] = n;
            b.Set(n, "<</Type /DocTimeStamp /ByteRange [0 1 2 3] /Contents <44556677>>>");
            n = b.Reserve();
            objects["not-signature"] = n;
            b.Set(n, $"<</Type /Sig /Contents {e.String(n, "contents")}>>");
            n = b.Reserve();
            objects["stream"] = n;
            b.SetRaw(n, e.Stream(n, $"/Info {e.String(n, "in dict")}", Latin1("stream data"), filter: null));
            n = b.Reserve();
            objects["xref"] = n;
            b.SetRaw(n, Stream("/Type /XRef /Note <8899aabb>", Latin1("xref"), filter: null));
        });

        o.Security!.DecryptDocument(o.Doc, o.File, new byte[4096], CancellationToken.None);
        string text = Encoding.Latin1.GetString(o.File);

        Assert.Contains("<secret one", text, StringComparison.Ordinal);
        Assert.Contains("<two", text, StringComparison.Ordinal);
        Assert.Contains("<three", text, StringComparison.Ordinal);
        Assert.Contains("<four", text, StringComparison.Ordinal);
        Assert.Contains("<signer", text, StringComparison.Ordinal);
        Assert.Contains("/Contents <00112233>", text, StringComparison.Ordinal);
        Assert.Contains("/Contents <44556677>", text, StringComparison.Ordinal);
        Assert.Contains("<contents", text, StringComparison.Ordinal);
        Assert.Contains("<in dict", text, StringComparison.Ordinal);
        Assert.Contains("stream data", text, StringComparison.Ordinal);
        Assert.Contains("/Note <8899aabb>", text, StringComparison.Ordinal);
        Assert.Contains("xref\nendstream", text, StringComparison.Ordinal);
        Assert.Contains("/O <", text, StringComparison.Ordinal); // the encryption dictionary stays as it is
        Assert.Contains(PdfEncryption.Rc4(3, 128).Dict, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Hex_string_is_decoded_in_place_and_the_rest_filled_with_spaces()
    {
        PdfEncryption e = PdfEncryption.Rc4(3, 128);
        int n = 0;
        using Opened o = Open(e, b =>
        {
            n = b.Reserve();
            b.Set(n, $"<</V {e.String(n, "abc")}>>");
        });
        o.Security!.DecryptDocument(o.Doc, o.File, new byte[64], CancellationToken.None);
        Assert.Contains("<</V <abc   >>>", Encoding.Latin1.GetString(o.File), StringComparison.Ordinal);
    }

    [Fact]
    public void Strings_arent_touched_when_their_filter_is_identity()
    {
        PdfEncryption e = PdfEncryption.Aes128(strF: "/Identity");
        using Opened o = Open(e, b => b.Add("<</V (plain text)>>"));
        byte[] before = [.. o.File];
        o.Security!.DecryptDocument(o.Doc, o.File, new byte[4096], CancellationToken.None);
        Assert.Equal(before, o.File);
    }

    [Fact]
    public void Encryption_dictionary_found_through_an_xref_stream_is_used()
    {
        PdfEncryption e = PdfEncryption.Rc4(3, 128);
        var b = new PdfBuilder();
        int encrypt = b.Add($"<<{e.Dict}>>");
        int root = b.Add("<</Type /Catalog>>");
        b.AddStream($"/Type /XRef /Root {root} 0 R {PdfEncryption.Trailer(encrypt)}", Latin1("x"), filter: null);
        byte[] file = b.Build(root, "");
        var doc = PdfDocument.Load(file, CancellationToken.None);
        Assert.True(doc.Encrypted);
        using PdfSecurity? security = PdfSecurity.Open(doc, file);
        Assert.NotNull(security);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/Encrypt 5")]
    [InlineData("/Encrypt <</Filter /Other>>")]
    [InlineData("/Encrypt <</Filter /Standard /V 2 /R 3>>")]
    public void Unusable_encryption_entries_give_no_handler(string trailer)
    {
        using Opened o = Open("/Filter /Standard", trailer: trailer);
        Assert.Null(o.Security);
    }

    [Fact]
    public void Decrypting_can_be_cancelled()
    {
        PdfEncryption e = PdfEncryption.Rc4(3, 128);
        using Opened o = Open(e, b => b.AddStream("", Latin1("data"), filter: null));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => o.Security!.DecryptDocument(o.Doc, o.File, new byte[64], cancel.Token));
    }
}
