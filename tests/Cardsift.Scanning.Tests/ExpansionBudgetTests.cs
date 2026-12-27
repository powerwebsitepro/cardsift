namespace Cardsift.Scanning.Tests;

public class ExpansionBudgetTests
{
    [Fact]
    public void Everything_up_to_the_limit_fits_and_nothing_past_it()
    {
        var budget = new ExpansionBudget(10, 3);
        Assert.True(budget.TryTake(29));
        Assert.False(budget.TryTake(2));
        Assert.Equal(29, budget.Used); // what was refused isn't counted
        Assert.True(budget.TryTake(1));
        Assert.False(budget.TryTake(1));
        Assert.Equal(30, budget.Used);
    }

    [Fact]
    public void Limit_too_large_for_a_long_doesnt_wrap_around()
    {
        var budget = new ExpansionBudget(long.MaxValue / 2, 3);
        Assert.True(budget.TryTake(long.MaxValue - 1));
        Assert.False(budget.TryTake(2));
        Assert.True(budget.TryTake(1));
        Assert.Equal(long.MaxValue, budget.Used);
    }
}
