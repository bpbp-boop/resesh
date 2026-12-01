using Resesh.App;

namespace Resesh.AppLogic.Tests;

public sealed class AgentPulseClockTests
{
    [Fact]
    public void FirstTargetStartsClockAtFullOpacityAndLastTargetStopsIt()
    {
        var clock = new AgentPulseClock<string>();

        Assert.False(clock.IsRunning);
        Assert.Equal(1f, clock.CurrentOpacity);

        Assert.True(clock.Register("tab-1", out var initial1));
        Assert.Equal(1f, initial1);
        Assert.True(clock.IsRunning);
        Assert.Equal(1, clock.ActiveCount);

        Assert.True(clock.Advance(out var step1));
        Assert.True(step1 < 1f && step1 > 0.3f);

        // A second tab joins in phase without restarting the timer.
        Assert.False(clock.Register("tab-2", out var initial2));
        Assert.Equal(step1, initial2);
        Assert.Equal(2, clock.ActiveCount);

        // Removing one tab keeps the clock running; removing the last stops and resets it.
        Assert.False(clock.Unregister("tab-1"));
        Assert.True(clock.IsRunning);
        Assert.True(clock.Unregister("tab-2"));
        Assert.False(clock.IsRunning);
        Assert.Equal(1f, clock.CurrentOpacity);
        Assert.False(clock.Advance(out var stoppedOpacity));
        Assert.Equal(1f, stoppedOpacity);
    }

    [Fact]
    public void ReRegisteringSameTargetIsIdempotent()
    {
        var clock = new AgentPulseClock<string>();

        Assert.True(clock.Register("tab-1", out _));
        Assert.True(clock.Advance(out var expected));
        Assert.False(clock.Register("tab-1", out var rejoined));
        Assert.Equal(expected, rejoined);
        Assert.Equal(1, clock.ActiveCount);
        Assert.True(clock.Unregister("tab-1"));
        Assert.False(clock.Unregister("tab-1"));
    }

    [Fact]
    public void WaveformStaysVisibleAndLoopsSymmetrically()
    {
        var clock = new AgentPulseClock<string>();
        clock.Register("tab-1", out var start);
        var seen = new List<float> { start };

        for (var i = 0; i < AgentPulseClock<string>.StepCount; i++)
        {
            Assert.True(clock.Advance(out var opacity));
            Assert.InRange(opacity, 0.3f, 1.0f);
            Assert.NotEqual(seen[^1], opacity);
            seen.Add(opacity);
        }

        // Full cycle returns to peak opacity and visits the trough.
        Assert.Equal(1f, seen[^1]);
        Assert.Contains(0.3f, seen);
    }

    [Fact]
    public void ClearDropsAllTargetsAndResetsPhase()
    {
        var clock = new AgentPulseClock<string>();
        clock.Register("tab-1", out _);
        clock.Register("tab-2", out _);
        clock.Advance(out _);

        clock.Clear();

        Assert.False(clock.IsRunning);
        Assert.Equal(0, clock.ActiveCount);
        Assert.Equal(1f, clock.CurrentOpacity);
        Assert.True(clock.Register("tab-3", out var restarted));
        Assert.Equal(1f, restarted);
    }
}
