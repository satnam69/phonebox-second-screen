using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

/// <summary>builtin:second-screen with a driver that only records what it is asked.</summary>
public class SecondScreenTests
{
    private sealed class FakeDriver : IVirtualDisplayDriver
    {
        public int Pings, Removed = -1;
        public bool Disposed;
        public volatile bool Alive = true;

        public int Add() => 3;
        public void Remove(int index) => Removed = index;
        public bool Ping() { Interlocked.Increment(ref Pings); return Alive; }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void Toggle_adds_pings_and_removes_the_monitor()
    {
        var driver = new FakeDriver();
        var extended = 0;
        var screen = new SecondScreen(() => driver, () => extended++);

        screen.Toggle();
        Assert.True(screen.On);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref driver.Pings) > 2, 5000));

        screen.Toggle();
        Assert.False(screen.On);
        Assert.Equal(3, driver.Removed);
        Assert.True(driver.Disposed);
        Assert.Equal(1, extended);
    }

    [Fact]
    public void A_driver_that_stops_answering_turns_the_key_off()
    {
        var driver = new FakeDriver();
        var screen = new SecondScreen(() => driver, () => { });

        screen.Toggle();
        driver.Alive = false;

        Assert.True(SpinWait.SpinUntil(() => !screen.On && driver.Disposed, 5000));
    }

    [Fact]
    public void Without_the_driver_it_says_what_is_missing()
    {
        var screen = new SecondScreen(() => null, () => { });

        var error = Assert.Throws<InvalidOperationException>(screen.Toggle);

        Assert.Contains("Parsec", error.Message);
        Assert.False(screen.On);
    }
}
