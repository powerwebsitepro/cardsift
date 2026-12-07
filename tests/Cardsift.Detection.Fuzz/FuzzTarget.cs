using System.Text;

namespace Cardsift.Detection.Fuzz;

/// <summary>
/// Properties that must hold for any input. A violation throws, which the fuzzer reports as a crash.
/// </summary>
public static class FuzzTarget
{
    public static void Check(ReadOnlySpan<byte> data)
    {
        IReadOnlyList<Finding> whole = DetectionSession.Scan(data);

        // 1. Results don't depend on how the input is split into chunks.
        if (data.Length > 0)
        {
            int first = data[0] % (data.Length + 1);
            int second = first + ((data.Length > 1 ? data[1] : 0) % (data.Length - first + 1));
            List<Finding> chunked = ScanInChunks(data, first, second);
            if (!whole.SequenceEqual(chunked))
            {
                throw new InvalidOperationException($"Chunked scan differs: {whole.Count} vs {chunked.Count} findings (splits {first}, {second}).");
            }
        }

        // 2. Findings never carry a full card number.
        foreach (Finding f in whole)
        {
            int digits = f.MaskedPan.Count(char.IsAsciiDigit);
            int masked = f.MaskedPan.Count(c => c == '*');
            int length = f.MaskedPan.Length;
            bool ok = length is >= PanValidator.MinLength and <= PanValidator.MaxLength
                && digits + masked == length
                && digits == (length >= 15 ? 10 : 5);
            if (!ok)
            {
                throw new InvalidOperationException("A finding is not masked correctly.");
            }

            if (f.ByteOffset < 0 || f.ByteOffset >= data.Length || f.Line is < 1)
            {
                throw new InvalidOperationException("A finding has an invalid location.");
            }
        }

        // 3. Redacting text is stable: redacting again changes nothing, so nothing detectable is left.
        string text = Encoding.Latin1.GetString(data);
        string once = Redactor.Redact(text);
        if (Redactor.Redact(once) != once)
        {
            throw new InvalidOperationException("Redacted text still contains card data.");
        }
    }

    private static List<Finding> ScanInChunks(ReadOnlySpan<byte> data, int first, int second)
    {
        using var session = new DetectionSession();
        var findings = new List<Finding>();
        session.Feed(data[..first], findings);
        session.Feed(data[first..second], findings);
        session.Feed(data[second..], findings);
        session.Complete(findings);
        return findings;
    }
}
