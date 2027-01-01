using System.Text;

namespace Cardsift.Detection.Tests;

public class ConfidenceTests
{
    private static Finding Single(string text) => Assert.Single(DetectionSession.Scan(Encoding.UTF8.GetBytes(text)));

    private static Finding SingleInBinary(string number) =>
        Assert.Single(DetectionSession.Scan([0, 1, 2, 0, .. Encoding.ASCII.GetBytes($" {number} ")]));

    private static string Generated(string prefix, int length) => TestCards.Generate(prefix, length, new Random(42));

    [Fact]
    public void Every_listed_test_number_is_a_valid_card_number()
    {
        // A list entry that fails the card checks could never match, so it would be dead weight.
        Assert.All(TestNumbers.All, n => Assert.True(PanValidator.TryValidate(TestCards.Digits(n), out _), n));
        Assert.Equal(TestNumbers.All.Count, TestNumbers.All.Distinct().Count());
    }

    [Fact]
    public void Published_test_number_in_text_is_test()
    {
        Assert.Equal(Confidence.Test, Single($"card {TestCards.Visa}").Confidence);
        Assert.Equal(Confidence.Test, Single($"amex {TestCards.Amex}").Confidence);
        Assert.Equal(Confidence.Test, Single("grouped 4111 1111 1111 1111 ok").Confidence);
    }

    [Fact]
    public void Test_number_in_track_data_is_test()
    {
        Assert.Equal(Confidence.Test, Single($";{TestCards.Visa}=2512101?").Confidence);
    }

    [Fact]
    public void Test_number_in_binary_data_is_still_test()
    {
        Assert.Equal(Confidence.Test, SingleInBinary(TestCards.Visa).Confidence);
    }

    [Fact]
    public void Same_first_6_and_last_4_as_a_test_number_is_not_test()
    {
        // 411111 ... 1111 with a different middle (generated): the masked form matches the test number, the card doesn't.
        const string other = "4111110000091111";
        Assert.True(PanValidator.TryValidate(TestCards.Digits(other), out _), other);
        Finding f = Single($"card {other}");
        Assert.Equal(TestCards.Mask(TestCards.Visa), f.MaskedPan);
        Assert.Equal(Confidence.High, f.Confidence);
    }

    [Fact]
    public void Other_number_in_text_with_a_common_length_is_high()
    {
        Assert.Equal(Confidence.High, Single($"card {Generated("4", 16)}").Confidence);
        Assert.Equal(Confidence.High, Single($"amex {Generated("37", 15)}").Confidence);
        Assert.Equal(Confidence.High, Single($"diners {Generated("36", 14)}").Confidence);
    }

    [Fact]
    public void Number_in_binary_data_is_low()
    {
        Assert.Equal(Confidence.Low, SingleInBinary(Generated("4", 16)).Confidence);
    }

    [Theory]
    [InlineData("4", 13)]
    [InlineData("4", 19)]
    [InlineData("62", 17)]
    [InlineData("62", 18)]
    public void Unusual_length_is_low(string prefix, int length)
    {
        Assert.Equal(Confidence.Low, Single($"id {Generated(prefix, length)}").Confidence);
    }

    [Theory]
    [InlineData("VATIT-")]   // certificate organization identifier
    [InlineData("order-")]
    [InlineData("ID_7-")]
    [InlineData("2024-")]
    public void Number_joined_to_a_word_by_a_hyphen_is_low(string prefix)
    {
        Finding f = Single($"x {prefix}{Generated("37", 15)} y");
        Assert.Equal(Confidence.Low, f.Confidence);
        Assert.Equal(Confidence.Low, Assert.Single(DetectionSession.Scan(Encoding.Unicode.GetBytes($"x {prefix}{Generated("4", 16)} y"))).Confidence);
    }

    [Fact]
    public void Hyphenated_word_at_the_start_of_the_input_is_low()
    {
        Assert.Equal(Confidence.Low, Single($"x-{Generated("4", 16)}").Confidence);
    }

    [Theory]
    [InlineData("card -")]   // hyphen after a space: a list item or a minus sign, not part of a word
    [InlineData("-")]
    [InlineData("--")]
    [InlineData("card: ")]
    public void Hyphen_not_joined_to_a_word_keeps_high(string prefix)
    {
        Assert.Equal(Confidence.High, Single($"{prefix}{Generated("4", 16)} y").Confidence);
    }

    [Fact]
    public void Hyphen_rule_does_not_hide_test_numbers()
    {
        Assert.Equal(Confidence.Test, Single($"PAN-{TestCards.Visa}").Confidence);
    }

    private static string Grouped(string digits, char separator = ' ') =>
        string.Join(separator, Enumerable.Range(0, digits.Length / 4).Select(i => digits.Substring(i * 4, 4)));

    [Theory]
    [InlineData("/Certs[{0} 1234]/Encrypt")]   // PDF array of object numbers: a fifth group after
    [InlineData("/Certs[1234 {0}]/Encrypt")]   // and a group before
    [InlineData("ids 1234 {0} 5678")]
    [InlineData("1234 {0}")]                   // the group before starts the input
    [InlineData("{0} 1234")]                   // the group after ends the input
    public void Grouped_number_in_a_list_of_four_digit_groups_is_low(string format)
    {
        string number = Grouped(Generated("4", 16));
        Finding f = Single(string.Format(System.Globalization.CultureInfo.InvariantCulture, format, number));
        Assert.Equal(Confidence.Low, f.Confidence);
    }

    [Fact]
    public void Dash_grouped_number_in_a_dash_list_is_low()
    {
        Assert.Equal(Confidence.Low, Single($"x 1234-{Grouped(Generated("4", 16), '-')} y").Confidence);
    }

    [Theory]
    [InlineData("card {0} 123 ok")]        // followed by a security code: 3 digits
    [InlineData("card {0} 12/25 ok")]      // or an expiry date
    [InlineData("card {0} 12345 ok")]      // 5 digits is not a group of four
    [InlineData("card {0}-1234 ok")]       // a different separator
    [InlineData("card 1234/{0} ok")]
    [InlineData("card 12345 {0} ok")]
    [InlineData("card {0}\n1234 ok")]      // the next line's number isn't part of the list
    [InlineData("1234\n{0} ok")]
    [InlineData("card {0} 12ab")]          // four characters that aren't all digits
    [InlineData("card {0} a234")]
    [InlineData("card {0} 1a34")]
    [InlineData("card {0} 123a")]
    public void Grouped_number_next_to_other_numbers_keeps_high(string format)
    {
        string number = Grouped(Generated("4", 16));
        string text = string.Format(System.Globalization.CultureInfo.InvariantCulture, format, number);
        Assert.Equal(Confidence.High, Single(text).Confidence);
    }

    [Theory]
    [InlineData("/settings/UTCAllow:::")]       // Windows diagnostics settings: 64-bit hex IDs
    [InlineData(":::")]                         // at the start of the input
    [InlineData("np.random.default_rng(")]      // random seeds
    [InlineData("random.seed(")]
    [InlineData("torch.manual_seed(")]
    [InlineData("np.random.SEED(")]
    [InlineData("Rng(")]
    public void Number_after_an_id_prefix_is_low(string prefix)
    {
        Assert.Equal(Confidence.Low, Single($"x = {prefix}{Generated("4", 16)})").Confidence);
        Assert.Equal(Confidence.Low, Assert.Single(DetectionSession.Scan(Encoding.Unicode.GetBytes($"{prefix}{Generated("37", 15)})"))).Confidence);
    }

    [Theory]
    [InlineData("seed( ")]      // something in between
    [InlineData("seed(\"")]
    [InlineData("seed=")]
    [InlineData("seeds ")]
    [InlineData("pay(")]        // any other call
    [InlineData("charge(")]
    [InlineData("card::")]      // two colons
    [InlineData("card: ")]
    public void Number_after_another_prefix_keeps_high(string prefix)
    {
        Assert.Equal(Confidence.High, Single($"x = {prefix}{Generated("4", 16)})").Confidence);
    }

    [Fact]
    public void Id_prefix_rule_does_not_hide_test_numbers()
    {
        Assert.Equal(Confidence.Test, Single($"random.seed({TestCards.Visa})").Confidence);
    }

    [Fact]
    public void Id_prefix_split_across_chunks_is_still_low()
    {
        // The prefix ends one chunk and the number starts the next: the lane keeps enough symbols to look back.
        byte[] text = Encoding.UTF8.GetBytes($"x = np.random.default_rng({Generated("4", 16)})");
        int split = Array.IndexOf(text, (byte)'(') + 1;
        using var session = new DetectionSession();
        var findings = new List<Finding>();
        session.Feed(text.AsSpan(0, split), findings);
        session.Feed(text.AsSpan(split), findings);
        session.Complete(findings);
        Assert.Equal(Confidence.Low, Assert.Single(findings).Confidence);
    }

    [Theory]
    [InlineData("card {0}", "4", 16, Evidence.None)]
    [InlineData("id {0}", "4", 13, Evidence.UnusualLength)]
    [InlineData("id {0}", "62", 18, Evidence.UnusualLength)]
    [InlineData("VATIT-{0}", "37", 15, Evidence.HyphenatedWord)]
    [InlineData("order-{0}", "4", 19, Evidence.HyphenatedWord | Evidence.UnusualLength)]
    [InlineData("random.seed({0})", "4", 16, Evidence.IdPrefix)]
    [InlineData("UTCAllow:::{0}", "4", 13, Evidence.IdPrefix | Evidence.UnusualLength)]
    public void Evidence_lists_every_rule_that_applied(string format, string prefix, int length, Evidence expected)
    {
        Finding f = Single(string.Format(System.Globalization.CultureInfo.InvariantCulture, format, Generated(prefix, length)));
        Assert.Equal(expected, f.Evidence);
        Assert.Equal(expected == Evidence.None ? Confidence.High : Confidence.Low, f.Confidence);
    }

    [Theory]
    [InlineData("%B{0}^DOE/JOHN^2512101?", "4", 16, FindingKind.Track1, Evidence.None)]
    [InlineData("%B{0}^DOE/JOHN^2512101?", "4", 19, FindingKind.Track1, Evidence.UnusualLength)]
    [InlineData(";{0}=2512101?", "4", 16, FindingKind.Track2, Evidence.None)]
    [InlineData(";{0}=2512101?", "4", 19, FindingKind.Track2, Evidence.UnusualLength)]
    [InlineData("seed({0}=2512101)", "4", 13, FindingKind.Track2, Evidence.IdPrefix | Evidence.UnusualLength)]
    [InlineData("order-;{0}=2512101?", "4", 16, FindingKind.Track2, Evidence.None)]   // the text before a start sentinel doesn't count
    [InlineData("order-%B{0}^DOE/JOHN^2512101?", "4", 16, FindingKind.Track1, Evidence.None)]
    [InlineData("order-{0} ok", "4", 19, FindingKind.Pan, Evidence.HyphenatedWord | Evidence.UnusualLength)]
    public void Evidence_is_the_same_for_every_kind_encoding_and_chunk_split(string format, string prefix, int length, FindingKind kind, Evidence expected)
    {
        string text = string.Format(System.Globalization.CultureInfo.InvariantCulture, format, Generated(prefix, length));
        Encoding[] encodings = [Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode];
        foreach (byte[] bytes in encodings.Select(e => e.GetBytes(text)))
        {
            for (int split = 0; split <= bytes.Length; split++)
            {
                using var session = new DetectionSession();
                var findings = new List<Finding>();
                session.Feed(bytes.AsSpan(0, split), findings);
                session.Feed(bytes.AsSpan(split), findings);
                session.Complete(findings);
                Finding f = Assert.Single(findings);
                Assert.Equal(kind, f.Kind);
                Assert.Equal(expected, f.Evidence);
                Assert.Equal(expected == Evidence.None ? Confidence.High : Confidence.Low, f.Confidence);
            }
        }
    }

    [Fact]
    public void Evidence_for_a_list_of_groups()
    {
        Finding f = Single($"ids 1234 {Grouped(Generated("4", 16))}");
        Assert.Equal(Evidence.NumberList, f.Evidence);
    }

    [Theory]
    [InlineData("/W[3[250 333]{0}[600]]")]             // width table: between two arrays of widths
    [InlineData("/W [ 3 [ 250 333 ] {0} [ 600 ] ]")]   // the same with spaces
    [InlineData("/W[3[250 333]\n{0}\n[600]]")]         // and with line breaks
    [InlineData("/W[{0}[600]]")]                       // at the start of the table
    [InlineData("/W [ {0} [600]]")]
    [InlineData("<</S/P/K[{0}]/P 9 0 R>>")]            // structure list
    [InlineData("<</S/P/K [ {0} 5 0 R]/P 9 0 R>>")]
    [InlineData("<</S/P/K[7 25 0 R {0} 26 0 R 8]/P 9 0 R>>")] // after a reference in the list
    [InlineData("<</S/P/K[7 25 0 R\n{0}]/P 9 0 R>>")]
    public void Pdf_array_is_a_number_list_in_every_encoding_and_chunk_split(string format)
    {
        string text = string.Format(System.Globalization.CultureInfo.InvariantCulture, format, Grouped(Generated("4", 16)));
        Encoding[] encodings = [Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode];
        foreach (byte[] bytes in encodings.Select(e => e.GetBytes(text)))
        {
            for (int split = 0; split <= bytes.Length; split++)
            {
                using var session = new DetectionSession();
                var findings = new List<Finding>();
                session.Feed(bytes.AsSpan(0, split), findings);
                session.Feed(bytes.AsSpan(split), findings);
                session.Complete(findings);
                Finding f = Assert.Single(findings);
                Assert.Equal(Evidence.NumberList, f.Evidence);
                Assert.Equal(Confidence.Low, f.Confidence);
            }
        }
    }

    [Theory]
    [InlineData("[card]{0}[/card]")]     // forum markup
    [InlineData("[12]{0}[/card]")]       // a number on one side only
    [InlineData("[card]{0}[12]")]
    [InlineData("[12]{0} ok")]
    [InlineData("[12]{0}[")]             // the input ends at the bracket
    [InlineData("[12]{0}")]
    [InlineData("]{0}[12]")]
    [InlineData("{0}[12]")]
    [InlineData("[{0}]")]                // a list with one number in it
    [InlineData("K[{0}]")]
    [InlineData("/k[{0}]")]              // PDF names are case-sensitive
    [InlineData("/W[{0}]")]
    [InlineData("[12]  {0}[12]")]        // two spaces
    [InlineData("25 0 R  {0}")]
    [InlineData("25 0 r {0}")]           // not a PDF reference
    [InlineData("x 0 R {0}")]
    [InlineData("0 R {0}")]
    [InlineData("25 0 R: {0}")]
    public void Grouped_number_near_other_brackets_stays_high(string format)
    {
        string number = Grouped(Generated("4", 16));
        Assert.Equal(Confidence.High, Single(string.Format(System.Globalization.CultureInfo.InvariantCulture, format, number)).Confidence);
    }

    [Fact]
    public void Pdf_array_rule_applies_only_to_grouped_numbers()
    {
        Assert.Equal(Confidence.High, Single($"/K[{Generated("4", 16)}]").Confidence);
        Assert.Equal(Confidence.High, Single($"[12]{Generated("4", 16)}[12]").Confidence);
    }

    [Fact]
    public void Added_evidence_is_kept_with_the_rest_and_rates_the_finding_again()
    {
        Finding low = Single($"card {Generated("4", 16)}").WithEvidence(Evidence.NumberList);
        Assert.Equal(Evidence.NumberList, low.Evidence);
        Assert.Equal(Confidence.Low, low.Confidence);

        Finding test = Single($"card {TestCards.Visa}").WithEvidence(Evidence.NumberList);
        Assert.Equal(Evidence.TestNumber | Evidence.NumberList, test.Evidence);
        Assert.Equal(Confidence.Test, test.Confidence);
    }

    [Fact]
    public void Evidence_in_binary_data()
    {
        Assert.Equal(Evidence.Binary, SingleInBinary(Generated("4", 16)).Evidence);
        Assert.Equal(Evidence.Binary | Evidence.UnusualLength, SingleInBinary(Generated("4", 19)).Evidence);
    }

    [Fact]
    public void Test_number_keeps_the_other_rules_in_its_evidence()
    {
        Assert.Equal(Evidence.TestNumber, Single($"card {TestCards.Visa}").Evidence);
        Finding f = SingleInBinary(TestCards.Visa);
        Assert.Equal(Confidence.Test, f.Confidence);
        Assert.Equal(Evidence.TestNumber | Evidence.Binary, f.Evidence);
        Assert.Equal(Evidence.TestNumber | Evidence.HyphenatedWord, Single($"PAN-{TestCards.Visa}").Evidence);
    }

    [Fact]
    public void Evidence_report_names_are_fixed_and_ordered()
    {
        Assert.Empty(Evidence.None.ToReportNames());
        Assert.Equal(
            ["test_number", "binary", "unusual_length", "hyphenated_word", "number_list", "id_prefix"],
            (Evidence.IdPrefix | Evidence.NumberList | Evidence.HyphenatedWord | Evidence.UnusualLength | Evidence.Binary | Evidence.TestNumber).ToReportNames());
        // Every flag has a name, so no rule can be left out of the report.
        foreach (Evidence e in Enum.GetValues<Evidence>().Where(e => e != Evidence.None))
        {
            Assert.Single(e.ToReportNames());
        }
    }

    [Fact]
    public void List_rule_applies_only_to_grouped_numbers()
    {
        Assert.Equal(Confidence.High, Single($"ids 1234 {Generated("4", 16)} 5678").Confidence);
    }
}
