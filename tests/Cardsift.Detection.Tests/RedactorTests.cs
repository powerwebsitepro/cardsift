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
    public void Leaves_text_without_card_data_unchanged()
    {
        const string text = "nothing here 1234567890123 x";
        Assert.Same(text, Redactor.Redact(text));
    }

    [Fact]
    public void Handles_empty_text()
    {
        Assert.Equal("", Redactor.Redact(""));
    }
}
