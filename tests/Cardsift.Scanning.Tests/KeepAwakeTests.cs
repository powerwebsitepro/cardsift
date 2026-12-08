namespace Cardsift.Scanning.Tests;

public class KeepAwakeTests
{
    // Windows has no call that only reads the state: set one, then put back what it returned.
    private static uint CurrentState()
    {
        uint state = NativeMethods.SetThreadExecutionState(NativeMethods.EsContinuous);
        _ = NativeMethods.SetThreadExecutionState(state);
        return state;
    }

    [Fact]
    public void Holds_off_idle_sleep_until_disposed()
    {
        // Execution state belongs to the thread, so this test must stay on one thread (no await).
        uint before = CurrentState();
        try
        {
            using (var awake = KeepAwake.Start())
            {
                Assert.True(awake.Active);
                Assert.Equal(NativeMethods.EsContinuous | NativeMethods.EsSystemRequired, CurrentState());
            }

            Assert.Equal(NativeMethods.EsContinuous, CurrentState());
        }
        finally
        {
            _ = NativeMethods.SetThreadExecutionState(before == 0 ? NativeMethods.EsContinuous : before);
        }
    }

    [Fact]
    public void Disposing_twice_is_harmless()
    {
        var awake = KeepAwake.Start();
        awake.Dispose();
        awake.Dispose();
        Assert.Equal(NativeMethods.EsContinuous, CurrentState());
    }
}
