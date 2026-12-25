namespace Cardsift.Scanning.Tests;

/// <summary>Looking up character codes in the ranges of a PDF font, see RangeMap.cs.</summary>
public class RangeMapTests
{
    private static RangeMap<string> Map(params (uint Low, uint High, string Value)[] ranges)
    {
        var map = new RangeMap<string>();
        foreach ((uint low, uint high, string value) in ranges)
        {
            map.Add(low, high, value);
        }

        return map;
    }

    /// <summary>The value and first code of the range <paramref name="code"/> is in.</summary>
    private static (string Value, uint Low)? Find(RangeMap<string> map, uint code) =>
        map.TryGet(code, out uint low, out string? value) ? (value, low) : null;

    [Fact]
    public void Empty_map_has_nothing()
    {
        Assert.Null(Find(Map(), 0));
        Assert.Null(Find(Map(), uint.MaxValue));
    }

    [Fact]
    public void Ranges_include_both_ends()
    {
        RangeMap<string> map = Map((20, 29, "b"), (10, 12, "a"));
        Assert.Null(Find(map, 9));
        Assert.Equal(("a", 10u), Find(map, 10));
        Assert.Equal(("a", 10u), Find(map, 12));
        Assert.Null(Find(map, 13));
        Assert.Null(Find(map, 19));
        Assert.Equal(("b", 20u), Find(map, 20));
        Assert.Equal(("b", 20u), Find(map, 29));
        Assert.Null(Find(map, 30));
    }

    [Fact]
    public void First_range_added_wins_and_the_rest_of_the_other_keeps_its_first_code()
    {
        RangeMap<string> map = Map((10, 12, "first"), (5, 20, "second"), (0, 30, "third"));
        Assert.Equal(("third", 0u), Find(map, 4));
        Assert.Equal(("second", 5u), Find(map, 9));
        Assert.Equal(("first", 10u), Find(map, 10));
        Assert.Equal(("first", 10u), Find(map, 12));
        Assert.Equal(("second", 5u), Find(map, 13));
        Assert.Equal(("second", 5u), Find(map, 20));
        Assert.Equal(("third", 0u), Find(map, 21));
    }

    [Fact]
    public void Largest_code_can_be_in_a_range()
    {
        RangeMap<string> map = Map((uint.MaxValue, uint.MaxValue, "last"), (0, uint.MaxValue, "all"));
        Assert.Equal(("all", 0u), Find(map, 0));
        Assert.Equal(("all", 0u), Find(map, uint.MaxValue - 1));
        Assert.Equal(("last", uint.MaxValue), Find(map, uint.MaxValue));
    }

    [Fact]
    public void Range_the_wrong_way_round_has_no_codes()
    {
        RangeMap<string> map = Map((9, 5, "wrong"), (6, 7, "right"));
        Assert.Null(Find(map, 5));
        Assert.Equal(("right", 6u), Find(map, 6));
        Assert.Null(Find(map, 9));
    }

    [Fact]
    public void Range_added_after_a_lookup_is_found()
    {
        RangeMap<string> map = Map((1, 2, "a"));
        Assert.Null(Find(map, 3));
        map.Add(3, 4, "b");
        Assert.Equal(("b", 3u), Find(map, 3));
        Assert.Equal(("a", 1u), Find(map, 2));
    }

    [Fact]
    public void Gives_the_same_as_a_search_from_the_start()
    {
        var random = new Random(1);
        for (int round = 0; round < 2000; round++)
        {
            // Few codes, so ranges overlap, touch and nest in every way; half the rounds end at the largest code.
            const int Codes = 40;
            uint start = round % 2 == 0 ? 0 : uint.MaxValue - Codes + 1;
            var ranges = new (uint Low, uint High, string Value)[random.Next(12)];
            for (int i = 0; i < ranges.Length; i++)
            {
                ranges[i] = (start + (uint)random.Next(Codes), start + (uint)random.Next(Codes), $"{i}");
            }

            RangeMap<string> map = Map(ranges);
            for (uint i = 0; i < Codes; i++)
            {
                uint code = start + i;
                int first = Array.FindIndex(ranges, r => code >= r.Low && code <= r.High);
                Assert.Equal(first < 0 ? null : (ranges[first].Value, ranges[first].Low), Find(map, code));
            }
        }
    }
}
