namespace Resesh.App;

/// <summary>
/// Stepped opacity schedule and active-target tracking for <see cref="AgentPulse"/>, kept
/// free of WinUI types so its cadence and lifecycle transitions can be tested headless.
/// </summary>
internal sealed class AgentPulseClock<TTarget> where TTarget : notnull
{
    /// <summary>4 Hz tick: 15x fewer compositor/GPU commits than a 60 Hz animation and 30x fewer
    /// than 120 Hz, while still reading as a calm 1.5 s breath across six distinct steps.</summary>
    public static readonly TimeSpan StepInterval = TimeSpan.FromMilliseconds(250);

    // Symmetric cosine breath between 1.0 and 0.30 (0.65 + 0.35 * cos(2*pi*i/6)): never fades
    // out entirely so the dot stays findable, and every consecutive step changes meaningfully.
    private static readonly float[] StepOpacities = [1.00f, 0.83f, 0.48f, 0.30f, 0.48f, 0.83f];

    private readonly HashSet<TTarget> _targets = [];
    private int _step;

    public static int StepCount => StepOpacities.Length;

    public static float OpacityAt(int step) =>
        StepOpacities[((step % StepOpacities.Length) + StepOpacities.Length) % StepOpacities.Length];

    public int ActiveCount => _targets.Count;

    public bool IsRunning => _targets.Count > 0;

    public float CurrentOpacity => _targets.Count > 0 ? StepOpacities[_step] : 1f;

    /// <summary>Adds <paramref name="target"/> to the pulse clock. Returns true when the caller
    /// should start the timer (transition from 0 to 1 active targets). Newly added targets join
    /// the current phase so every pulsing dot breathes together in one compositor commit.</summary>
    public bool Register(TTarget target, out float initialOpacity)
    {
        var wasEmpty = _targets.Count == 0;
        _targets.Add(target);
        if (wasEmpty)
            _step = 0;
        initialOpacity = StepOpacities[_step];
        return wasEmpty;
    }

    /// <summary>Removes <paramref name="target"/> from the pulse clock. Returns true when the
    /// last active target was removed and the caller should stop the timer.</summary>
    public bool Unregister(TTarget target)
    {
        if (!_targets.Remove(target))
            return false;
        if (_targets.Count == 0)
        {
            _step = 0;
            return true;
        }
        return false;
    }

    /// <summary>Advances to the next opacity step. Returns false when no targets are active.</summary>
    public bool Advance(out float opacity)
    {
        if (_targets.Count == 0)
        {
            _step = 0;
            opacity = 1f;
            return false;
        }
        _step = (_step + 1) % StepOpacities.Length;
        opacity = StepOpacities[_step];
        return true;
    }

    /// <summary>Clears every active target and resets phase (e.g. when Windows animation effects
    /// are turned off while dots are pulsing).</summary>
    public void Clear()
    {
        _targets.Clear();
        _step = 0;
    }
}
