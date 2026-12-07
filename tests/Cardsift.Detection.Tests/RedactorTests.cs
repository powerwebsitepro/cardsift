namespace Cardsift.Detection.Tests;

public class RedactorTests
{
    [Fact]
    public void Masks_numbers_and_tracks_in_text()
    {
        string text = $"C:\\data\\{TestCards.Visa}.txt failed; track ;{TestCards.Amex}=2512101? and %B{TestCards.Jcb}^DOE/J^2512101?";
        string redacted = Redactor.Redact(text);
        Assert.Equal(
            "C:\\data\\411111******1111.txt failed; track [track2 378282*****0005] and [track1 353011******0000]",
            redacted);
    }

    [Fact]
    public void Masks_numbers_that_look_like_decimals_too()
    {
        // The detector skips decimals to avoid false positives; the redactor masks them anyway, because
        // hiding a little too much in a log line is harmless.
        Assert.Equal($"w=-0.{TestCards.Mask(TestCards.Visa)}", Redactor.Redact($"w=-0.{TestCards.Visa}"));
        Assert.Equal($"{TestCards.Mask(TestCards.Visa)}.25", Redactor.Redact($"{TestCards.Visa}.25"));
    }

    [Fact]
    public void Leaves_text_without_card_data_unchanged()
    {
        const string text = "nothing here 1234567890123 x";
        Assert.Same(text, Redactor.Redact(text));
    }

    [Fact]
    public void Masked_digits_never_form_a_new_number_with_the_text_after_them()
    {
        // Found by fuzzing: a 19-digit Diners number whose last 4 digits plus "-822463-10005"
        // form a valid grouped Amex number once the rest is masked.
        const string text = "3056930902590473782-822463-10005";
        string redacted = Redactor.Redact(text);
        Assert.Equal("305693*********378282*****0005", redacted);
        Assert.Same(redacted, Redactor.Redact(redacted));
    }

    [Fact]
    public void Handles_empty_text()
    {
        Assert.Equal("", Redactor.Redact(""));
    }
}
