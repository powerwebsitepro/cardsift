using System.Globalization;
using System.Text;

namespace Cardsift.Detection.Tests;

/// <summary>
/// One test per row of docs/look-alikes.md, with generated numbers in the context they were found in, so a change to
/// the rules can't re-rate a known look-alike without a test saying so. Rows rated high are known gaps: when a rule
/// lands that rates one low, change its expected level here and in look-alikes.md.
/// </summary>
public class LookAlikeTests
{
    private static IReadOnlyList<Finding> Scan(string text) => DetectionSession.Scan(Encoding.UTF8.GetBytes(text));

    // {0} in the context is replaced by a Luhn-valid number with the given prefix and length (prefixes from the IIN table
    // that real look-alikes share), so only the context and the rules decide the result.
    private static Confidence Rate(string context, string prefix, int length, char? groupWith = null)
    {
        string number = TestCards.Generate(prefix, length, new Random(7));
        if (groupWith is char separator)
        {
            number = string.Join(separator, number.Chunk(4).Select(c => new string(c)));
        }

        Finding f = Assert.Single(Scan(string.Format(CultureInfo.InvariantCulture, context, number)));
        Assert.NotEqual(Confidence.Test, f.Confidence);
        return f.Confidence;
    }

    // "Reported today"

    [Theory]
    [InlineData("id: {0}", "45", 13)]                  // South African ID number (born in the 1940s)
    [InlineData("ean {0}", "400", 13)]                 // EAN-13 barcode, Germany
    [InlineData("ean {0}", "49", 13)]                  // EAN-13 barcode, Japan
    [InlineData("tel +{0}", "4915", 13)]               // German mobile number in international form
    [InlineData("id {0}", "62", 18)]                   // Chinese resident ID, Gansu
    [InlineData("id {0}", "36", 18)]                   // Chinese resident ID, Jiangxi
    [InlineData("\"FormSign\": {0},", "4", 19)]        // 64-bit ID written as a decimal
    [InlineData("\"FormSign\": {0},", "3528", 19)]
    public void Reported_look_alike_with_an_unusual_length_is_low(string context, string prefix, int length)
    {
        Assert.Equal(Confidence.Low, Rate(context, prefix, length));
    }

    [Fact]
    public void French_iban_in_groups_is_low_by_the_list_rule()
    {
        // FR76 3000 6000 0112 3456 7890 189: the card-shaped part has another four-digit group after it.
        Assert.Equal(Confidence.Low, Rate("IBAN FR76 {0} 7890 189", "3000", 16, groupWith: ' '));
    }

    [Theory]
    [InlineData("cnpj {0}", "300", 14)]                // Brazilian company ID, digits only
    [InlineData("cnpj {0}", "36", 14)]
    [InlineData("gtin {0}", "301", 14)]                // GTIN-14 case code with indicator 3
    [InlineData("order {0}", "4", 16)]                 // random 16-digit database ID or order number
    [InlineData("order {0}", "53", 16)]
    [InlineData("order {0}", "62", 16)]
    [InlineData("order {0}", "65", 16)]
    [InlineData("account {0}", "4", 16)]               // US bank account number
    [InlineData("imsi {0}", "340", 15)]                // mobile subscriber ID, Caribbean country code
    [InlineData("imsi {0}", "370", 15)]
    [InlineData("mid {0}", "51", 16)]                  // merchant ID shaped like a Mastercard
    [InlineData("mid {0}", "34", 15)]                  // merchant ID shaped like an Amex
    public void Reported_look_alike_without_a_pattern_is_still_high(string context, string prefix, int length)
    {
        Assert.Equal(Confidence.High, Rate(context, prefix, length));
    }

    // "Seen in a full scan (December 2026)"

    [Theory]
    [InlineData("{{\"op\":\"add\",\"path\":\"/settings/UTCAllow:::{0}\",\"value\":2}}", "4", 16)] // hex ID, no letters
    [InlineData("rng = np.random.default_rng({0})", "4", 16)]                                  // random seed
    [InlineData("rng = np.random.default_rng({0})", "37", 15)]
    public void Look_alike_seen_in_a_full_scan_after_an_id_prefix_is_low(string context, string prefix, int length)
    {
        Assert.Equal(Confidence.Low, Rate(context, prefix, length));
    }

    [Theory]
    [InlineData("\"dsn\":\"https://0123abcd@o123456.ingest.sentry.io/{0}\"", "4", 16)]          // Sentry project ID
    [InlineData("<a href=\"https://www.facebook.com/page/videos/some-title/{0}/\">", "4", 16)]  // video ID
    [InlineData("<registryValue name=\"GracePeriodStates\" valueType=\"REG_QWORD\" value=\"{0}\" />", "4", 16)]
    [InlineData("u=\"12|1234|{0}|abc\"", "4", 16)]                                             // pipe-separated: high on purpose
    [InlineData("{{\"asinId\":\"B07VC8BZB1\",\"adId\":\"{0}\",\"lowResImage\":\"x.jpg\"}}", "300", 15)] // Amazon ad ID
    [InlineData("\"encryptedMerchantId\":\"A82951HIGDZVV\",\"campaignId\":\"{0}\",", "301", 15)]       // Amazon campaign ID
    [InlineData("\\u0026quot;B0FJY1M561:{0}\\u0026quot;,", "301", 15)]                                 // ASIN:ad ID pair
    [InlineData("log-action.html?qualifier=1774144862&amp;id={0}&amp;widgetName=sp_detail2", "2342", 16)] // Amazon tracking ID
    [InlineData("250 2.6.0 <a1b2c3@geopod-ismtpd-1> [InternalId={0}, Hostname=mail.example.com]", "36", 14)] // mail server ID
    [InlineData("250 2.6.0 <a1b2c3@geopod-ismtpd-1> [InternalId={0}, Hostname=mail.example.com]", "5893", 14)]
    [InlineData("299410:\"3d0f28d840e43f27\",299423:\"{0}\",299576:\"e098c0b3d9febc20\",", "4", 16)] // hex hash, no letters
    [InlineData("g = {0}*t**16 + 146337*t**14", "4", 16)]                                        // polynomial coefficient
    [InlineData("mpmath.mpf((0, {0}, -54, 53))*mpmath.exp(-l_M_tilde)", "6011", 16)]             // mpmath mantissa
    [InlineData("ddadd7541 add '{0}' 0.5           -> '1' Inexact Rounded", "65", 16)]           // Python decimal tests
    [InlineData("dddiv4041 divide  {0}   1  ->  1.000000000002632  Inexact Rounded", "5235", 16)]
    [InlineData("decd409 apply   0                       -> #{0}", "2238", 16)]                  // decimal64 encoding in hex
    [InlineData("InsecurePrivateNetworkSubresourceRequest:{{chromeStatusFeature:{0},milestone:92}}", "5436", 16)] // Chrome Status ID
    [InlineData("{{link:\"https://chromestatus.com/feature/{0}\",linkTitle:x}}", "5130", 16)]
    [InlineData("# Panasonic BB-HCM381 Model {0} Firmware(Boot) 1.32", "622", 16)]               // nmap-os-db model number
    [InlineData("mysql> select format_time({0});", "34", 15)]                                    // MySQL sys schema example
    [InlineData("    [\"Mir\", \"{0}\"],", "2200", 16)]                                          // zod's card validator tests
    [InlineData("    [\"Troy\", \"{0}\"],", "9792", 16)]
    public void Look_alike_seen_in_a_full_scan_is_still_high(string context, string prefix, int length)
    {
        Assert.Equal(Confidence.High, Rate(context, prefix, length));
    }

    [Theory]
    [InlineData("/W[3[250 333 408]{0}[600]4210 4230 500]", "4188")]       // glyph numbers in a font's width table
    [InlineData("<</S/P/K[{0}]/P 512 0 R/Pg 498 0 R>>", "2411")]          // marked-content numbers in the page structure
    public void Pdf_array_seen_in_a_full_scan_is_low(string context, string prefix)
    {
        Assert.Equal(Confidence.Low, Rate(context, prefix, 16, groupWith: ' '));
    }

    [Fact]
    public void Postgres_catalog_row_is_still_high()
    {
        // Four 4-digit IDs in a row with single-digit fields around them: the list rule needs another four-digit group.
        Assert.Equal(Confidence.High, Rate("insert ( 2 {0} 0 f t )", "4", 16, groupWith: ' '));
    }

    [Fact]
    public void Charset_table_code_points_are_still_high()
    {
        // MySQL's charsets\keybcs2.xml: four hex code points in a row that happen to have no letters. The groups next
        // to them have letters, so the list rule doesn't apply.
        Assert.Equal(Confidence.High, Rate(" 2261 00B1 {0} 00F7 2248", "2265", 16, groupWith: ' '));
    }

    // "Already rejected": not reported at all, even when the check digit is right.

    [Theory]
    [InlineData("mid {0}", "518", 15)]                 // 15-digit merchant ID: Mastercard is 16 digits only
    [InlineData("imei {0}", "35", 15)]                 // IMEI: JCB 35xx is 16–19 digits
    [InlineData("imei {0}", "86", 15)]
    [InlineData("iccid {0}", "89", 19)]                // SIM card number
    [InlineData("iccid {0}", "89", 20)]
    [InlineData("trace {0}", "021", 15)]               // ACH trace number with a routing-number prefix
    [InlineData("trace {0}", "11", 15)]
    [InlineData("trace {0}", "21", 15)]
    [InlineData("ts {0}", "17", 13)]                   // Unix time in milliseconds
    [InlineData("ts {0}", "17", 16)]                   // microseconds
    [InlineData("ts {0}", "17", 19)]                   // nanoseconds
    [InlineData("ticks {0}", "639", 18)]               // .NET ticks
    [InlineData("ft {0}", "134", 18)]                  // Windows file time
    [InlineData("card {0}", "7", 16)]                  // fuel and fleet cards (industry digit 7)
    [InlineData("card {0}", "8", 16)]                  // healthcare cards (industry digit 8)
    [InlineData("track {0}", "9", 22)]                 // USPS tracking number
    [InlineData("arn {0}", "2", 23)]                   // dispute reference number (ARN)
    [InlineData("iban FR76{0}", "3000", 16)]           // compact IBAN: joined to letters
    public void Rejected_look_alike_is_not_reported(string context, string prefix, int length)
    {
        string number = TestCards.Generate(prefix, length, new Random(7));
        Assert.Empty(Scan(string.Format(CultureInfo.InvariantCulture, context, number)));
    }

    [Fact]
    public void Amazon_order_number_is_not_reported()
    {
        // Grouped 3-7-7, not a card grouping.
        Assert.Empty(Scan("order 114-4111111-1111111 shipped"));
    }

    [Fact]
    public void Ach_trace_number_starting_30_is_reported_as_diners()
    {
        // Thrift routing prefixes 21–32 include 30, and Diners Club 300–305 takes 15 digits, so a trace number
        // starting 300–305 that passes Luhn is reported (high). docs/look-alikes.md lists this under the high rows.
        Assert.Equal(Confidence.High, Rate("trace {0}", "302", 15));
    }
}
