namespace Cardsift.Detection.Tests;

public class LaneTests
{
    [Fact]
    public void Vectorized_utf16_decoding_matches_scalar_rule_for_every_unit()
    {
        // Every 16-bit value, at several lengths so both the vector loop and the remainder run.
        var source = new byte[65536 * 2];
        for (int u = 0; u < 65536; u++)
        {
            source[2 * u] = (byte)u;
            source[(2 * u) + 1] = (byte)(u >> 8);
        }

        foreach (int units in new[] { 0, 1, 15, 16, 17, 33, 65536 })
        {
            var destination = new byte[units];
            Lane.WideToSymbols(source.AsSpan(0, units * 2), destination);
            for (int u = 0; u < units; u++)
            {
                Assert.Equal(SymbolMatcher.ToSymbol(u), destination[u]);
            }
        }
    }
}
