using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Cardsift.Scanning.Tests;

/// <summary>
/// Encrypts strings and streams for test PDFs with the standard security handler (ISO 32000-1, section 7.6.3, and
/// ISO 32000-2 for 256-bit AES). The owner password isn't needed to open a file, so <c>/O</c> is fixed filler.
/// </summary>
#pragma warning disable CA5351 // MD5 and RC4 are what the PDF format uses
internal sealed class PdfEncryption
{
    private static readonly byte[] Pad =
    [
        0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41, 0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
        0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80, 0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A,
    ];

    private static readonly byte[] FileId = Convert.FromHexString("0123456789ABCDEF0123456789ABCDEF");

    private readonly byte[] _key;
    private readonly bool _aes;
    private readonly bool _aes256;
    private int _ivCounter;

    private PdfEncryption(byte[] key, bool aes, bool aes256, string dict)
    {
        _key = key;
        _aes = aes;
        _aes256 = aes256;
        Dict = dict;
    }

    /// <summary>The inside of the encryption dictionary.</summary>
    public string Dict { get; }

    /// <summary>The trailer entries: <c>/Encrypt</c> (object <paramref name="encrypt"/>) and the file ID.</summary>
    public static string Trailer(int encrypt) => $"/Encrypt {encrypt} 0 R /ID [<{Convert.ToHexString(FileId)}> <{Convert.ToHexString(FileId)}>]";

    /// <summary>RC4: revision 2 (40-bit, <c>/V 1</c>) or 3 (<paramref name="bits"/>, <c>/V 2</c>).</summary>
    public static PdfEncryption Rc4(int revision, int bits, string userPassword = "")
    {
        int n = revision == 2 ? 5 : bits / 8;
        byte[] o = [.. Enumerable.Range(0, 32).Select(i => (byte)(i * 7))];
        const int p = -3904;
        byte[] key = Rc4Key(userPassword, o, p, revision, n, encryptMetadata: true);
        byte[] u = UserEntry(key, revision);
        string v = revision == 2 ? "/V 1" : $"/V 2 /Length {bits}";
        return new PdfEncryption(key, aes: false, aes256: false,
            $"/Filter /Standard {v} /R {revision} /P {p} /O <{Convert.ToHexString(o)}> /U <{Convert.ToHexString(u)}>");
    }

    /// <summary>128-bit AES (<c>/V 4 /R 4</c>), with <paramref name="strF"/> as the string crypt filter.</summary>
    public static PdfEncryption Aes128(bool encryptMetadata = true, string strF = "/StdCF", string userPassword = "")
    {
        byte[] o = [.. Enumerable.Range(0, 32).Select(i => (byte)(i * 5))];
        const int p = -1028;
        byte[] key = Rc4Key(userPassword, o, p, 4, 16, encryptMetadata);
        byte[] u = UserEntry(key, 4);
        string metadata = encryptMetadata ? "" : "/EncryptMetadata false ";
        return new PdfEncryption(key, aes: true, aes256: false,
            $"/Filter /Standard /V 4 /R 4 /Length 128 /CF <</StdCF <</CFM /AESV2 /AuthEvent /DocOpen /Length 16>>>> /StmF /StdCF /StrF {strF} {metadata}/P {p} /O <{Convert.ToHexString(o)}> /U <{Convert.ToHexString(u)}>");
    }

    /// <summary>256-bit AES (<c>/V 5 /R 6</c>, PDF 2.0).</summary>
    public static PdfEncryption Aes256(string userPassword = "")
    {
        byte[] password = Encoding.UTF8.GetBytes(userPassword);
        byte[] key = [.. Enumerable.Range(0, 32).Select(i => (byte)(200 - i))];
        byte[] validationSalt = Convert.FromHexString("1122334455667788");
        byte[] keySalt = Convert.FromHexString("99AABBCCDDEEFF00");
        byte[] u = [.. Hash6(password, validationSalt), .. validationSalt, .. keySalt];
        using Aes aes = Aes.Create();
        aes.Key = Hash6(password, keySalt);
        byte[] ue = aes.EncryptCbc(key, new byte[16], PaddingMode.None);
        string filler = new('A', 96);
        return new PdfEncryption(key, aes: true, aes256: true,
            $"/Filter /Standard /V 5 /R 6 /Length 256 /CF <</StdCF <</CFM /AESV3 /AuthEvent /DocOpen /Length 32>>>> /StmF /StdCF /StrF /StdCF /P -1028 /O <{filler}> /U <{Convert.ToHexString(u)}> /OE <{filler[..64]}> /UE <{Convert.ToHexString(ue)}> /Perms <{filler[..32]}>");
    }

    /// <summary>Encrypts a string or a stream's data for object <paramref name="number"/>.</summary>
    public byte[] Encrypt(int number, byte[] data, int generation = 0)
    {
        byte[] key = _aes256 ? _key : ObjectKey(number, generation);
        if (!_aes)
        {
            byte[] copy = (byte[])data.Clone();
            Rc4(key, copy);
            return copy;
        }

        byte[] iv = [.. Enumerable.Range(0, 16).Select(i => (byte)(i + 31 * ++_ivCounter))];
        using Aes aes = Aes.Create();
        aes.Key = key;
        return [.. iv, .. aes.EncryptCbc(data, iv, PaddingMode.PKCS7)];
    }

    /// <summary>A string for object <paramref name="number"/>, encrypted and written in hex.</summary>
    public string String(int number, string text) => "<" + Convert.ToHexString(Encrypt(number, Encoding.Latin1.GetBytes(text))) + ">";

    /// <summary>A stream for object <paramref name="number"/>: Flate-compressed (when the filter says so), then encrypted.</summary>
    public byte[] Stream(int number, string dict, byte[] data, string? filter = "/FlateDecode")
    {
        byte[] body = Encrypt(number, filter == "/FlateDecode" ? PdfBuilder.Flate(data) : data);
        string f = filter is null ? "" : $"/Filter {filter} ";
        return [.. PdfBuilder.Latin1($"<<{dict} {f}/Length {body.Length.ToString(CultureInfo.InvariantCulture)}>>\nstream\n"), .. body, .. PdfBuilder.Latin1("\nendstream")];
    }

    private byte[] ObjectKey(int number, int generation)
    {
        byte[] input = [.. _key, (byte)number, (byte)(number >> 8), (byte)(number >> 16), (byte)generation, (byte)(generation >> 8),
            .. _aes ? "sAlT"u8.ToArray() : []];
        return MD5.HashData(input)[..Math.Min(_key.Length + 5, 16)];
    }

    private static byte[] Padded(string password)
    {
        byte[] p = Encoding.Latin1.GetBytes(password);
        return [.. p.Take(32), .. Pad.Take(32 - Math.Min(p.Length, 32))];
    }

    private static byte[] Rc4Key(string password, byte[] o, int p, int revision, int n, bool encryptMetadata)
    {
        byte[] input = [.. Padded(password), .. o, (byte)p, (byte)(p >> 8), (byte)(p >> 16), (byte)(p >> 24), .. FileId,
            .. revision >= 4 && !encryptMetadata ? new byte[] { 0xFF, 0xFF, 0xFF, 0xFF } : []];
        byte[] hash = MD5.HashData(input);
        for (int i = 0; revision >= 3 && i < 50; i++)
        {
            hash = MD5.HashData(hash[..n]);
        }

        return hash[..n];
    }

    /// <summary>The <c>/U</c> entry (Algorithms 4 and 5), padded to 32 bytes.</summary>
    private static byte[] UserEntry(byte[] key, int revision)
    {
        if (revision == 2)
        {
            byte[] u2 = (byte[])Pad.Clone();
            Rc4(key, u2);
            return u2;
        }

        byte[] u = MD5.HashData([.. Pad, .. FileId]);
        for (int i = 0; i < 20; i++)
        {
            Rc4([.. key.Select(b => (byte)(b ^ i))], u);
        }

        return [.. u, .. new byte[16]];
    }

    /// <summary>Algorithm 2.B, for a user password (so no user key data).</summary>
    private static byte[] Hash6(byte[] password, byte[] salt)
    {
        byte[] k = SHA256.HashData([.. password, .. salt]);
        byte[] e = [];
        using Aes aes = Aes.Create();
        for (int round = 0; round < 64 || e[^1] > round - 32; round++)
        {
            byte[] k1 = [.. Enumerable.Repeat(0, 64).SelectMany(_ => password.Concat(k))];
            aes.Key = k[..16];
            e = aes.EncryptCbc(k1, k[16..32], PaddingMode.None);
            k = (e.Take(16).Sum(b => b) % 3) switch
            {
                0 => SHA256.HashData(e),
                1 => SHA384.HashData(e),
                _ => SHA512.HashData(e),
            };
        }

        return k[..32];
    }

    private static void Rc4(byte[] key, byte[] data)
    {
        byte[] s = [.. Enumerable.Range(0, 256).Select(i => (byte)i)];
        for (int i = 0, j = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
        }

        for (int k = 0, x = 0, y = 0; k < data.Length; k++)
        {
            x = (x + 1) & 0xFF;
            y = (y + s[x]) & 0xFF;
            (s[x], s[y]) = (s[y], s[x]);
            data[k] ^= s[(s[x] + s[y]) & 0xFF];
        }
    }
}
#pragma warning restore CA5351
