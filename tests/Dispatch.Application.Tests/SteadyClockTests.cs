using Xunit;

namespace Dispatch.Application.Tests;

public sealed class SteadyClockTests
{
    private readonly JumpyClock _system = new();

    [Fact]
    public void Clock_that_behaves_is_followed_exactly()
    {
        var clock = new SteadyClock(_system);
        for (int i = 0; i < 100; i++)
        {
            _system.Advance(TimeSpan.FromMilliseconds(i));
            Assert.Equal(_system.GetUtcNow(), clock.GetUtcNow());
        }

        Assert.Equal(TimeSpan.Zero, clock.Drift);
    }

    [Theory]
    [InlineData(36)]
    [InlineData(-36)]
    public void Jump_is_absorbed_little_by_little_and_time_never_goes_back(int seconds)
    {
        var clock = new SteadyClock(_system);
        DateTimeOffset before = clock.GetUtcNow();
        _system.Jump(TimeSpan.FromSeconds(seconds));
        Assert.Equal(before, clock.GetUtcNow());
        Assert.Equal(TimeSpan.FromSeconds(seconds), clock.Drift);

        for (int i = 0; i < 720; i++) // 12 minutes: 36 s at 5%
        {
            DateTimeOffset last = clock.GetUtcNow();
            _system.Advance(TimeSpan.FromSeconds(1));
            Assert.InRange((clock.GetUtcNow() - last).TotalSeconds, 0.95, 1.05);
        }

        Assert.Equal(_system.GetUtcNow(), clock.GetUtcNow());
    }

    /// <summary>What a virtual machine does when two programs disagree about the time.</summary>
    [Fact]
    public void Clock_that_jumps_back_and_forth_does_not_disturb_the_deadlines()
    {
        var clock = new SteadyClock(_system);
        DateTimeOffset start = clock.GetUtcNow();
        for (int i = 1; i <= 120; i++)
        {
            _system.Advance(TimeSpan.FromSeconds(5));
            _system.Jump(TimeSpan.FromSeconds(i % 2 == 0 ? -36 : 36));
            Assert.InRange((clock.GetUtcNow() - start - TimeSpan.FromSeconds(5 * i)).TotalSeconds, -0.5, 0.5);
        }
    }

    [Fact]
    public void Concurrent_readers_never_see_time_go_back()
    {
        var clock = new SteadyClock(TimeProvider.System);
        Parallel.For(0, 8, _ =>
        {
            DateTimeOffset last = default;
            for (int i = 0; i < 20_000; i++)
            {
                DateTimeOffset now = clock.GetUtcNow();
                Assert.True(now >= last);
                last = now;
            }
        });
    }

    /// <summary>The time of day can jump; the counter only advances.</summary>
    private sealed class JumpyClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 20, 0, 0, TimeSpan.Zero);
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan time)
        {
            _now += time;
            _ticks += time.Ticks;
        }

        public void Jump(TimeSpan time) => _now += time;
    }
}
