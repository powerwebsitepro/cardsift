using System.Security.Cryptography;

namespace Cardsift.Pdf;

/// <summary>
/// The standard security handler (ISO 32000-1, section 7.6.3, and ISO 32000-2 for 256-bit AES), for PDFs that open
/// without a password: their user password is empty, and only the owner password (which restricts printing, copying or
/// editing) is set. Every encrypted string and stream is decrypted in place, in the locked copy of the file.
/// </summary>
/// <remarks>
/// RC4 and MD5 are broken, but they're what the PDF format uses: nothing here protects anything, it only reads what
/// any PDF viewer shows without asking.
/// </remarks>
internal sealed class PdfSecurity : IDisposable
{
    // The padding of a password to 32 bytes (Algorithm 2, step a): here the whole of an empty password.
    private static readonly byte[] Pad =
    [
        0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41, 0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
        0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80, 0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A,
    ];

    private readonly byte[] _key;
    private readonly Aes _aes = Aes.Create();

    private PdfSecurity(byte[] key, Cipher streams, Cipher strings, Cipher files, bool encryptMetadata)
    {
        _key = key;
        Streams = streams;
        Strings = strings;
        Files = files;
        EncryptMetadata = encryptMetadata;
    }

    internal enum Cipher
    {
        /// <summary>Not encrypted (the <c>Identity</c> crypt filter).</summary>
        None,
        Rc4,
        Aes128,
        Aes256,
    }

    public Cipher Streams { get; }

    public Cipher Strings { get; }

    /// <summary>For embedded files (<c>/EFF</c>).</summary>
    public Cipher Files { get; }

    public bool EncryptMetadata { get; }

    /// <summary>
    /// The handler for <paramref name="doc"/>, when it's encrypted with the standard handler and its user password is
    /// empty; <see langword="null"/> when it needs a password, uses another handler (certificates, an app's own), or has
    /// a cipher its key doesn't fit.
    /// </summary>
    public static PdfSecurity? Open(PdfDocument doc, ReadOnlySpan<byte> file)
    {
        if (doc.Dict(doc.TrailerValue("Encrypt")) is not { } enc || doc.NameOf(enc["Filter"]) != "Standard")
        {
            return null;
        }

        int v = (int)(doc.NumberOf(enc["V"]) ?? 0);
        int r = (int)(doc.NumberOf(enc["R"]) ?? 0);
        bool encryptMetadata = doc.Resolve(enc["EncryptMetadata"]) is not PdfKeyword { Value: "false" };
        int bits = (int)(doc.NumberOf(enc["Length"]) ?? 40);
        Cipher streams, strings, files;
        switch (v)
        {
            case 1:
                streams = strings = files = Cipher.Rc4;
                bits = 40;
                break;
            case 2:
                streams = strings = files = Cipher.Rc4;
                break;
            case 4 or 5:
            {
                PdfDict? filters = doc.Dict(enc["CF"]);
                // One check each, not joined with ||: mutation testing can't compile a joined one with its "out" values.
                if (!TryFilter(doc, filters, enc["StmF"], ref bits, out streams))
                {
                    return null;
                }

                if (!TryFilter(doc, filters, enc["StrF"], ref bits, out strings))
                {
                    return null;
                }

                if (!TryFilter(doc, filters, enc["EFF"] ?? enc["StmF"], ref bits, out files))
                {
                    return null;
                }

                break;
            }

            default:
                return null; // V 3 was never published; later versions don't exist yet
        }

        // 256-bit AES comes with /V 5 and the other ciphers with earlier versions: the key doesn't fit another one.
        Cipher[] ciphers = [streams, strings, files];
        if (ciphers.Any(c => c != Cipher.None && (c == Cipher.Aes256) != (v == 5)))
        {
            return null;
        }

        byte[] o = String(doc, file, enc["O"]);
        byte[] u = String(doc, file, enc["U"]);
        byte[]? key;
        if (r is >= 2 and <= 4)
        {
            if (v == 5 || o.Length < 32 || u.Length < (r == 2 ? 32 : 16))
            {
                return null;
            }

            int n = Math.Clamp(bits <= 16 ? bits : bits / 8, 5, 16); // some files give the length in bytes
            if (streams == Cipher.Aes128 || strings == Cipher.Aes128)
            {
                n = 16;
            }

            byte[] id = doc.Resolve(doc.TrailerValue("ID")) is PdfArray { Items.Count: > 0 } ids ? String(doc, file, ids.Items[0]) : [];
            int p = unchecked((int)(long)(doc.NumberOf(enc["P"]) ?? 0)); // written signed or unsigned
            key = Rc4Key(o, p, id, r, n, encryptMetadata);
            if (!Rc4UserPasswordIsEmpty(key, u, id, r))
            {
                return null;
            }
        }
        else if (r is 5 or 6 && v == 5)
        {
            key = Aes256Key(u, String(doc, file, enc["UE"]), r);
            if (key is null)
            {
                return null;
            }
        }
        else
        {
            return null;
        }

        return new PdfSecurity(key, streams, strings, files, encryptMetadata);
    }

    /// <summary>The cipher of a crypt filter (section 7.6.5); false for one cardsift doesn't know.</summary>
    private static bool TryFilter(PdfDocument doc, PdfDict? filters, PdfValue? name, ref int bits, out Cipher cipher)
    {
        cipher = Cipher.None;
        string? n = doc.NameOf(name);
        if (n is null or "Identity")
        {
            return true;
        }

        if (doc.Dict(filters?[n]) is not { } filter)
        {
            return false;
        }

        switch (doc.NameOf(filter["CFM"]))
        {
            case "V2":
                cipher = Cipher.Rc4;
                break;
            case "AESV2":
                cipher = Cipher.Aes128;
                break;
            case "AESV3":
                cipher = Cipher.Aes256;
                break;
            default:
                return false; // None: decrypted by an app's own handler
        }

        if (doc.NumberOf(filter["Length"]) is { } length)
        {
            bits = (int)length;
        }

        return true;
    }

    private static byte[] String(PdfDocument doc, ReadOnlySpan<byte> file, PdfValue? value) =>
        doc.Resolve(value) is PdfString s ? s.Bytes(file) : [];

    /// <summary>The file key for revisions 2 to 4, from an empty user password (Algorithm 2).</summary>
    private static byte[] Rc4Key(byte[] o, int p, byte[] id, int r, int n, bool encryptMetadata)
    {
        bool noMetadata = r >= 4 && !encryptMetadata;
        byte[] input = new byte[32 + 32 + 4 + id.Length + (noMetadata ? 4 : 0)];
        Pad.CopyTo(input, 0);
        o.AsSpan(0, 32).CopyTo(input.AsSpan(32));
        BitConverter.TryWriteBytes(input.AsSpan(64), p); // low-order byte first, as Windows is
        id.CopyTo(input, 68);
        if (noMetadata)
        {
            input.AsSpan(68 + id.Length).Fill(0xFF);
        }

#pragma warning disable CA5351 // MD5 is what the PDF format uses
        byte[] hash = MD5.HashData(input);
        if (r >= 3)
        {
            for (int i = 0; i < 50; i++)
            {
                hash = MD5.HashData(hash.AsSpan(0, n));
            }
        }
#pragma warning restore CA5351

        return hash[..n];
    }

    /// <summary>Whether <paramref name="key"/> is right, so the user password is empty (Algorithms 4 and 5).</summary>
    private static bool Rc4UserPasswordIsEmpty(byte[] key, byte[] u, byte[] id, int r)
    {
        if (r == 2)
        {
            byte[] check = (byte[])Pad.Clone();
            Rc4(key, check);
            return check.AsSpan().SequenceEqual(u.AsSpan(0, 32));
        }

#pragma warning disable CA5351 // MD5 is what the PDF format uses
        byte[] x = MD5.HashData([.. Pad, .. id]);
#pragma warning restore CA5351
        byte[] k = new byte[key.Length];
        for (int i = 0; i < 20; i++)
        {
            for (int j = 0; j < k.Length; j++)
            {
                k[j] = (byte)(key[j] ^ i);
            }

            Rc4(k, x);
        }

        return x.AsSpan().SequenceEqual(u.AsSpan(0, 16));
    }

    /// <summary>
    /// The file key for revisions 5 and 6 (256-bit AES), from an empty user password (ISO 32000-2, Algorithms 2.A
    /// and 11); <see langword="null"/> when the password isn't empty.
    /// </summary>
    private static byte[]? Aes256Key(byte[] u, byte[] ue, int r)
    {
        if (u.Length < 48 || ue.Length < 32)
        {
            return null;
        }

        byte[] check = Hash(u.AsSpan(32, 8), r);
        if (!check.AsSpan().SequenceEqual(u.AsSpan(0, 32)))
        {
            return null;
        }

        using Aes aes = Aes.Create();
        aes.Key = Hash(u.AsSpan(40, 8), r);
        return aes.DecryptCbc(ue.AsSpan(0, 32), new byte[16], PaddingMode.None);
    }

    /// <summary>The hash of an empty password with <paramref name="salt"/> (Algorithm 2.B; plain SHA-256 for revision 5).</summary>
    private static byte[] Hash(ReadOnlySpan<byte> salt, int r)
    {
        byte[] k = SHA256.HashData(salt);
        if (r == 5)
        {
            return k;
        }

        using Aes aes = Aes.Create();
        byte[] e = [];
        for (int i = 0; i < 64 || e[^1] > i - 32; i++)
        {
            // K1 is the password, K and the user key data, 64 times: here K alone.
            byte[] k1 = new byte[k.Length * 64];
            for (int j = 0; j < 64; j++)
            {
                k.CopyTo(k1, j * k.Length);
            }

            aes.Key = k[..16];
            e = aes.EncryptCbc(k1, k.AsSpan(16, 16), PaddingMode.None);
            int sum = 0;
            for (int j = 0; j < 16; j++)
            {
                sum += e[j];
            }

            k = (sum % 3) switch // the first 16 bytes as a number, modulo 3
            {
                0 => SHA256.HashData(e),
                1 => SHA384.HashData(e),
                _ => SHA512.HashData(e),
            };
        }

        return k[..32];
    }

    /// <summary>
    /// Decrypts, in <paramref name="file"/> itself, the strings of every object read from the file and then every
    /// encrypted stream. Strings in object streams aren't encrypted on their own: the object stream is. The encryption
    /// dictionary, cross-reference streams and the trailer aren't encrypted, nor a signature's <c>/Contents</c>.
    /// </summary>
    public void DecryptDocument(PdfDocument doc, Span<byte> file, Span<byte> work, CancellationToken cancellation)
    {
        int encrypt = doc.TrailerValue("Encrypt") is PdfRef r ? r.Number : -1;
        var strings = new List<PdfString>();
        int done = 0;
        foreach (PdfFileObject o in doc.FileObjects)
        {
            if (Strings == Cipher.None || o.Number == encrypt || (o.Value is PdfStream x && doc.NameOf(x.Dict["Type"]) == "XRef"))
            {
                continue;
            }

            strings.Clear();
            CollectStrings(doc, o.Value is PdfStream s ? s.Dict : o.Value, strings, 0);
            foreach (PdfString str in strings)
            {
                if (str.Start + str.Length > file.Length || doc.InStream(str.Start))
                {
                    continue; // a damaged file: never write over a stream's data
                }

                Span<byte> data = file.Slice(str.Start, str.Length);
                int n = str.Hex ? PdfLexer.DecodeHex(data) : PdfLexer.UnescapeLiteral(data);
                data[n..].Fill((byte)' ');
                Decrypt(data[..n], o.Number, o.Generation, Strings, work);
            }

            if (++done % 4096 == 0)
            {
                cancellation.ThrowIfCancellationRequested();
            }
        }

        foreach (PdfStream s in doc.Streams)
        {
            Cipher cipher = CipherOf(doc, s);
            if (cipher != Cipher.None)
            {
                s.Decrypted(Decrypt(file.Slice(s.Start, s.Length), s.ObjectNumber, s.Generation, cipher, work));
            }

            cancellation.ThrowIfCancellationRequested();
        }
    }

    private static void CollectStrings(PdfDocument doc, PdfValue value, List<PdfString> into, int depth)
    {
        if (depth > PdfParser.MaxDepth)
        {
            return;
        }

        switch (value)
        {
            case PdfString s:
                into.Add(s);
                break;
            case PdfArray a:
                foreach (PdfValue item in a.Items)
                {
                    CollectStrings(doc, item, into, depth + 1);
                }

                break;
            case PdfDict d:
                bool signature = doc.NameOf(d["Type"]) is "Sig" or "DocTimeStamp" && d.Items.ContainsKey("ByteRange");
                foreach ((string key, PdfValue item) in d.Items)
                {
                    if (!(signature && key == "Contents"))
                    {
                        CollectStrings(doc, item, into, depth + 1);
                    }
                }

                break;
        }
    }

    /// <summary>Whether a stream is encrypted, and how: not cross-reference streams, nor ones with their own crypt filter.</summary>
    public Cipher CipherOf(PdfDocument doc, PdfStream s)
    {
        PdfDict d = s.Dict;
        if (doc.NameOf(d["Type"]) == "XRef" || HasCryptFilter(doc, d))
        {
            return Cipher.None;
        }

        return doc.NameOf(d["Type"]) switch
        {
            "Metadata" when !EncryptMetadata => Cipher.None,
            "EmbeddedFile" => Files,
            _ => Streams,
        };
    }

    private static bool HasCryptFilter(PdfDocument doc, PdfDict d) => doc.Resolve(d["Filter"]) switch
    {
        PdfName { Value: "Crypt" } => true,
        PdfArray a => a.Items.Exists(f => doc.NameOf(f) == "Crypt"),
        _ => false,
    };

    /// <summary>
    /// Decrypts <paramref name="data"/> in place and returns the length of the plain data, which starts where the
    /// encrypted data did; the rest is filled with spaces. <paramref name="work"/> (locked memory) holds AES output and is
    /// cleared after.
    /// </summary>
    public int Decrypt(Span<byte> data, int number, int generation, Cipher cipher, Span<byte> work)
    {
        switch (cipher)
        {
            case Cipher.None:
                return data.Length;
            case Cipher.Rc4:
                Rc4(ObjectKey(number, generation, aes: false), data);
                return data.Length;
            default:
                _aes.Key = cipher == Cipher.Aes256 ? _key : ObjectKey(number, generation, aes: true);
                return DecryptAes(data, work);
        }
    }

    /// <summary>The key for one object (Algorithm 1): not used for 256-bit AES.</summary>
    private byte[] ObjectKey(int number, int generation, bool aes)
    {
        Span<byte> input = stackalloc byte[16 + 5 + 4];
        _key.CopyTo(input);
        int n = _key.Length;
        input[n] = (byte)number;
        input[n + 1] = (byte)(number >> 8);
        input[n + 2] = (byte)(number >> 16);
        input[n + 3] = (byte)generation;
        input[n + 4] = (byte)(generation >> 8);
        n += 5;
        if (aes)
        {
            "sAlT"u8.CopyTo(input[n..]);
            n += 4;
        }

#pragma warning disable CA5351 // MD5 is what the PDF format uses
        byte[] hash = MD5.HashData(input[..n]);
#pragma warning restore CA5351
        return hash[..Math.Min(_key.Length + 5, 16)];
    }

    /// <summary>
    /// AES in CBC mode, the first 16 bytes being the IV, the last block padded (section 7.6.2). Each piece is decrypted
    /// into <paramref name="work"/> and copied back 16 bytes earlier, over the block before, already read.
    /// </summary>
    private int DecryptAes(Span<byte> data, Span<byte> work)
    {
        int end = data.Length < 16 ? 0 : 16 + ((data.Length - 16) & ~15); // a damaged last block is left out
        int chunk = Math.Min(work.Length, 64 << 10) & ~15;
        Span<byte> iv = stackalloc byte[16];
        int read = 16;
        try
        {
            if (end > 16)
            {
                data[..16].CopyTo(iv);
            }

            while (read < end)
            {
                int n = Math.Min(chunk, end - read);
                _aes.DecryptCbc(data.Slice(read, n), iv, work[..n], PaddingMode.None);
                data.Slice(read + n - 16, 16).CopyTo(iv);
                work[..n].CopyTo(data[(read - 16)..]);
                read += n;
            }
        }
        finally
        {
            work[..Math.Min(chunk, Math.Max(end - 16, 0))].Clear();
        }

        int length = Math.Max(end - 16, 0);
        int pad = length > 0 ? data[length - 1] : 0;
        if (pad is >= 1 and <= 16 && pad <= length && data.Slice(length - pad, pad).IndexOfAnyExcept((byte)pad) < 0)
        {
            length -= pad;
        }

        data[length..].Fill((byte)' ');
        return length;
    }

    /// <summary>RC4, in place.</summary>
    private static void Rc4(ReadOnlySpan<byte> key, Span<byte> data)
    {
        Span<byte> s = stackalloc byte[256];
        for (int i = 0; i < 256; i++)
        {
            s[i] = (byte)i;
        }

        int j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
        }

        int x = 0;
        int y = 0;
        for (int k = 0; k < data.Length; k++)
        {
            x = (x + 1) & 0xFF;
            y = (y + s[x]) & 0xFF;
            (s[x], s[y]) = (s[y], s[x]);
            data[k] ^= s[(s[x] + s[y]) & 0xFF];
        }

        s.Clear();
    }

    public void Dispose()
    {
        _aes.Dispose();
        Array.Clear(_key);
    }
}
