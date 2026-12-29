namespace Cardsift.Detection;

/// <summary>What kind of card data was found.</summary>
public enum FindingKind
{
    /// <summary>A card number on its own.</summary>
    Pan,
    /// <summary>Magnetic stripe track 1 data.</summary>
    Track1,
    /// <summary>Magnetic stripe track 2 data.</summary>
    Track2,
}

/// <summary>How likely a finding is to be real card data.</summary>
public enum Confidence
{
    /// <summary>A card number in text, with a common length. Review these first.</summary>
    High,
    /// <summary>
    /// Found in binary data, an unusual length (12, 13 or 17–19 digits), or in a context that marks an ID or a list of
    /// numbers (see docs/design.md): often a long ID or random bytes.
    /// </summary>
    Low,
    /// <summary>A card number that card brands and payment processors publish for testing.</summary>
    Test,
}

/// <summary>
/// Why a finding got its level: every rule that applied. <see cref="TestNumber"/> makes it <see cref="Confidence.Test"/>,
/// any other rule <see cref="Confidence.Low"/>, and none <see cref="Confidence.High"/>.
/// </summary>
[Flags]
public enum Evidence
{
    /// <summary>No rule applied: a card number in text, with a common length.</summary>
    None = 0,
    /// <summary>The whole number is a published test number.</summary>
    TestNumber = 1,
    /// <summary>Found in binary data, not text.</summary>
    Binary = 1 << 1,
    /// <summary>12, 13 or 17–19 digits long.</summary>
    UnusualLength = 1 << 2,
    /// <summary>Joined to a word by a hyphen, as in <c>VATIT-…</c>.</summary>
    HyphenatedWord = 1 << 3,
    /// <summary>
    /// A grouped number with another group of four digits right before or after it, or one in a PDF's own lists of
    /// numbers (glyph widths, page structure, object positions).
    /// </summary>
    NumberList = 1 << 4,
    /// <summary>Right after <c>:::</c> or a random seed call (<c>rng(</c>, <c>seed(</c>).</summary>
    IdPrefix = 1 << 5,
}

/// <summary>The text encoding a finding was found in.</summary>
public enum TextEncodingKind
{
    /// <summary>ASCII or UTF-8 (digits are single bytes in both).</summary>
    Utf8,
    /// <summary>UTF-16 little-endian.</summary>
    Utf16LittleEndian,
    /// <summary>UTF-16 big-endian.</summary>
    Utf16BigEndian,
}

/// <summary>
/// One detected card number or track. Contains only the masked card number; never the full number,
/// the cardholder name, expiry or other track fields.
/// </summary>
/// <param name="Kind">Plain card number or track data.</param>
/// <param name="Brand">Card brand.</param>
/// <param name="MaskedPan">Masked card number, for example <c>411111******1111</c>.</param>
/// <param name="Encoding">Encoding the match was found in.</param>
/// <param name="ByteOffset">Byte offset of the first character of the match in the input.</param>
/// <param name="Line">1-based line number when the input looks like text in this encoding; otherwise <see langword="null"/>.</param>
public sealed record Finding(
    FindingKind Kind,
    CardBrand Brand,
    string MaskedPan,
    TextEncodingKind Encoding,
    long ByteOffset,
    long? Line)
{
    /// <summary>How likely this is to be real card data. Every level is still reported and counts as card data found.</summary>
    public Confidence Confidence { get; init; }

    /// <summary>Why the finding got its <see cref="Confidence"/>: every rule that applied.</summary>
    public Evidence Evidence { get; init; }

    /// <summary>
    /// This finding with <paramref name="more"/> added to its <see cref="Evidence"/>, and rated again: for a caller that
    /// knows more about the place a number was found in than the text around it shows.
    /// </summary>
    public Finding WithEvidence(Evidence more)
    {
        Evidence all = Evidence | more;
        return this with { Evidence = all, Confidence = Lane.Rate(all) };
    }
}

/// <summary>Helpers for report names.</summary>
public static class FindingNames
{
    /// <summary>Report name for a finding kind.</summary>
    public static string ToReportName(this FindingKind kind) => kind switch
    {
        FindingKind.Track1 => "track1",
        FindingKind.Track2 => "track2",
        _ => "pan",
    };

    /// <summary>Report name for a confidence level.</summary>
    public static string ToReportName(this Confidence confidence) => confidence switch
    {
        Confidence.Low => "low",
        Confidence.Test => "test",
        _ => "high",
    };

    private static readonly (Evidence Flag, string Name)[] EvidenceNames =
    [
        (Evidence.TestNumber, "test_number"),
        (Evidence.Binary, "binary"),
        (Evidence.UnusualLength, "unusual_length"),
        (Evidence.HyphenatedWord, "hyphenated_word"),
        (Evidence.NumberList, "number_list"),
        (Evidence.IdPrefix, "id_prefix"),
    ];

    /// <summary>Report names for every rule in <paramref name="evidence"/>, in a fixed order; empty for none.</summary>
    public static IEnumerable<string> ToReportNames(this Evidence evidence) =>
        EvidenceNames.Where(e => (evidence & e.Flag) != 0).Select(e => e.Name);

    /// <summary>Report name for an encoding.</summary>
    public static string ToReportName(this TextEncodingKind encoding) => encoding switch
    {
        TextEncodingKind.Utf16LittleEndian => "utf-16le",
        TextEncodingKind.Utf16BigEndian => "utf-16be",
        _ => "utf-8",
    };
}
