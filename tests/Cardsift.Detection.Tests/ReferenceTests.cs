using System.Text;
using System.Text.RegularExpressions;
using FsCheck;
using FsCheck.Fluent;

namespace Cardsift.Detection.Tests;

/// <summary>
/// Compares the hand-written detector with a simple regular expression reference on random text that
/// has no separators, sentinels or track characters, where the two definitions must agree exactly.
/// </summary>
public partial class ReferenceTests
{
    // Not joined to a letter, digit or underscore, and not part of a decimal (digit-dot before, or dot-digit after).
    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?<![0-9+,\[(=: \t-]\.)[0-9]{12,19}(?![A-Za-z0-9_])(?!\.[0-9])")]
    private static partial Regex PlainNumber();

    private static List<(long Offset, string Masked)> Reference(string text) =>
        PlainNumber().Matches(text)
            .Where(m => PanValidator.TryValidate(TestCards.Digits(m.Value), out _))
            .Select(m => ((long)m.Index, TestCards.Mask(m.Value)))
            .ToList();

    [Fact]
    public void Detector_matches_regex_reference_on_random_text()
    {
        var random = new Random(7);
        string[] valid = Enumerable.Range(0, 50)
            .Select(i => TestCards.Generate(i % 2 == 0 ? "4" : "51", i % 3 == 0 ? 19 : 16, random)
                .Substring(0, i % 3 == 0 && i % 2 == 1 ? 16 : i % 3 == 0 ? 19 : 16))
            .ToArray();

        Gen<string> token = Gen.OneOf(
            Gen.Elements(valid),
            Gen.Elements("a", "Z", "_", ".", ",", "/", "\n", "(", ")", "é"),
            Gen.Choose(0, 9).Select(d => d.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Gen<string> text = token.ListOf().Select(t => string.Concat(t));

        Prop.ForAll(text.ToArbitrary(), t =>
        {
            byte[] bytes = Encoding.Latin1.GetBytes(t);
            var detected = DetectionSession.Scan(bytes).Select(f => (f.ByteOffset, f.MaskedPan)).ToList();
            return detected.SequenceEqual(Reference(t));
        }).QuickCheckThrowOnFailure();
    }
}
