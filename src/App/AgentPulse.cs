using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace Resesh.App;

/// <summary>
/// Gently pulses an element's opacity while set: the tab's "agent working" dot, so a dot that
/// is still on screen when work stops reads as a change, not as more of the same. Driven by one
/// shared 4 Hz timer per UI thread instead of an infinite Composition animation, because a
/// continuous <see cref="ScalarKeyFrameAnimation"/> wakes WinUI's in-process compositor and GPU
/// on every VSync (60/120 Hz) even for a 6 px dot. With Windows animation effects off — or while
/// the element is unloaded, parked, or its window is inactive/hidden — the timer stops and the
/// dot stays at full opacity.
/// </summary>
public static class AgentPulse
{
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.RegisterAttached(
        "IsActive", typeof(bool), typeof(AgentPulse), new PropertyMetadata(false, OnChanged));

    public static void SetIsActive(DependencyObject target, bool value) => target.SetValue(IsActiveProperty, value);
    public static bool GetIsActive(DependencyObject target) => (bool)target.GetValue(IsActiveProperty);

    private static readonly DependencyProperty LifecycleHookedProperty = DependencyProperty.RegisterAttached(
        "LifecycleHooked", typeof(bool), typeof(AgentPulse), new PropertyMetadata(false));

    // One shared 4 Hz clock per UI thread so every pulsing dot updates in a single commit.
    [ThreadStatic] private static PulseRunner? t_runner;

    private static void OnChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement element)
            return;
        if (!(bool)element.GetValue(LifecycleHookedProperty))
        {
            element.SetValue(LifecycleHookedProperty, true);
            element.Loaded += OnElementLoaded;
            element.Unloaded += OnElementUnloaded;
        }
        Apply(element, (bool)args.NewValue && element.IsLoaded);
    }

    private static void OnElementLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement element)
            Apply(element, GetIsActive(element));
    }

    private static void OnElementUnloaded(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement element)
            Apply(element, active: false);
    }

    private static void Apply(FrameworkElement element, bool active)
    {
        if (!active || !AppMotion.Enabled)
        {
            t_runner?.Remove(element);
            ElementCompositionPreview.GetElementVisual(element).Opacity = 1f;
            return;
        }
        if (element.DispatcherQueue is not { } queue)
            return;
        var runner = t_runner;
        if (runner is null || runner.Queue != queue)
            t_runner = runner = new PulseRunner(queue);
        runner.Add(element, ElementCompositionPreview.GetElementVisual(element));
    }

    private sealed class PulseRunner
    {
        private readonly AgentPulseClock<FrameworkElement> _clock = new();
        private readonly Dictionary<FrameworkElement, Visual> _visuals = [];
        private readonly List<FrameworkElement> _stale = [];
        private readonly DispatcherQueueTimer _timer;

        public DispatcherQueue Queue { get; }

        public PulseRunner(DispatcherQueue queue)
        {
            Queue = queue;
            _timer = queue.CreateTimer();
            _timer.Interval = AgentPulseClock<FrameworkElement>.StepInterval;
            _timer.IsRepeating = true;
            _timer.OnTick(Tick);
        }

        public void Add(FrameworkElement element, Visual visual)
        {
            _visuals[element] = visual;
            var start = _clock.Register(element, out var opacity);
            visual.Opacity = opacity;
            if (start)
                _timer.Start();
        }

        public void Remove(FrameworkElement element)
        {
            if (_visuals.Remove(element, out var visual))
                visual.Opacity = 1f;
            if (_clock.Unregister(element))
                _timer.Stop();
        }

        private void Tick()
        {
            if (!AppMotion.Enabled)
            {
                foreach (var visual in _visuals.Values)
                    visual.Opacity = 1f;
                _visuals.Clear();
                _clock.Clear();
                _timer.Stop();
                return;
            }

            _stale.Clear();
            foreach (var element in _visuals.Keys)
            {
                if (!element.IsLoaded)
                    _stale.Add(element);
            }
            foreach (var element in _stale)
                Remove(element);
            _stale.Clear();

            if (!_clock.Advance(out var opacity))
            {
                _timer.Stop();
                return;
            }

            foreach (var visual in _visuals.Values)
                visual.Opacity = opacity;
        }
    }
}
