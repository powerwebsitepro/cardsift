namespace Cardsift.Detection.Tests;

public class ValidatorTests
{
    [Theory]
    [InlineData(TestCards.Visa, CardBrand.Visa)]
    [InlineData(TestCards.Mastercard, CardBrand.Mastercard)]
    [InlineData(TestCards.Mastercard2, CardBrand.Mastercard)]
    [InlineData(TestCards.Amex, CardBrand.AmericanExpress)]
    [InlineData(TestCards.Discover, CardBrand.Discover)]
    [InlineData(TestCards.Jcb, CardBrand.Jcb)]
    [InlineData(TestCards.Diners14, CardBrand.DinersClub)]
    [InlineData(TestCards.UnionPay, CardBrand.UnionPay)]
    public void Published_test_numbers_are_valid(string pan, CardBrand expected)
    {
        Assert.True(PanValidator.TryValidate(TestCards.Digits(pan), out CardBrand brand));
        Assert.Equal(expected, brand);
    }

    [Theory]
    [InlineData("6221260000000000", CardBrand.Discover)]
    [InlineData("6229250000000000", CardBrand.Discover)]
    [InlineData("6221250000000000", CardBrand.UnionPay)]
    [InlineData("2200000000000000", CardBrand.Mir)]
    [InlineData("6759000000000", CardBrand.Maestro)]
    [InlineData("9792000000000000", CardBrand.Troy)]
    [InlineData("4000000000000", CardBrand.Visa)]
    [InlineData("4000000000000000000", CardBrand.Visa)]
    public void Brand_lookup_uses_prefix_and_length(string digits, CardBrand expected)
    {
        Assert.Equal(expected, PanValidator.LookupBrand(TestCards.Digits(digits)));
    }

    [Theory]
    [InlineData("41111111111111")]      // Visa with 14 digits
    [InlineData("55555555555544441")]   // Mastercard with 17 digits
    [InlineData("3782822463100051")]    // Amex with 16 digits
    [InlineData("1111111111111111")]    // no brand
    [InlineData("0000000000000000")]
    public void Wrong_length_or_unknown_prefix_has_no_brand(string digits)
    {
        Assert.Equal(CardBrand.Unknown, PanValidator.LookupBrand(TestCards.Digits(digits)));
    }

    [Fact]
    public void Luhn_failure_is_rejected()
    {
        Assert.False(PanValidator.TryValidate(TestCards.Digits(TestCards.BreakLuhn(TestCards.Visa)), out _));
    }

    [Fact]
    public void Generated_numbers_pass_and_every_single_digit_change_fails()
    {
        var random = new Random(1);
        for (int n = 0; n < 200; n++)
        {
            string pan = TestCards.Generate("4", 16, random);
            Assert.True(PanValidator.LuhnValid(TestCards.Digits(pan)));
            for (int i = 0; i < pan.Length; i++)
            {
                for (char d = '0'; d <= '9'; d++)
                {
                    if (d != pan[i])
                    {
                        string changed = pan[..i] + d + pan[(i + 1)..];
                        Assert.False(PanValidator.LuhnValid(TestCards.Digits(changed)));
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData(TestCards.Visa, "411111******1111")]
    [InlineData(TestCards.Amex, "378282*****0005")]
    [InlineData(TestCards.Diners14, "3*********5904")]
    [InlineData("675900000000", "6*******0000")]
    [InlineData("4000000000000000000", "400000*********0000")]
    public void Masking_shows_six_and_four_or_one_and_four(string pan, string expected)
    {
        Assert.Equal(expected, PanMasker.Mask(TestCards.Digits(pan)));
    }

    [Fact]
    public void Report_names_are_stable()
    {
        Assert.Equal("american_express", CardBrand.AmericanExpress.ToReportName());
        Assert.Equal("track2", FindingKind.Track2.ToReportName());
        Assert.Equal("utf-16be", TextEncodingKind.Utf16BigEndian.ToReportName());
    }
}
