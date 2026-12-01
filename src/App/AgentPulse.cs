using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace Resesh.App;

/// <summary>
/// Fades an element in and out while set: the tab's "agent working" dot, so a dot that is
/// still on screen when work stops reads as a change, not as more of the same. The fade runs
/// on the compositor, not the UI thread. With Windows animation effects off — or while the
/// element is unloaded, parked, or its window is inactive/hidden — the element stays fully
/// visible so the compositor does not wake at 60/120 Hz for an unseen dot.
/// </summary>
public static class AgentPulse
{
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.RegisterAttached(
        "IsActive", typeof(bool), typeof(AgentPulse), new PropertyMetadata(false, OnChanged));

    public static void SetIsActive(DependencyObject target, bool value) => target.SetValue(IsActiveProperty, value);
    public static bool GetIsActive(DependencyObject target) => (bool)target.GetValue(IsActiveProperty);

    private static readonly DependencyProperty LifecycleHookedProperty = DependencyProperty.RegisterAttached(
        "LifecycleHooked", typeof(bool), typeof(AgentPulse), new PropertyMetadata(false));

    private const string Property = nameof(Visual.Opacity);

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

    private static void Apply(UIElement element, bool active)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation(Property);
        visual.Opacity = 1;
        if (active && AppMotion.Enabled)
            visual.StartAnimation(Property, Animation(visual.Compositor));
    }

    // One animation per compositor (one per window thread), shared by every pulsing dot.
    [ThreadStatic] private static ScalarKeyFrameAnimation? t_animation;

    private static ScalarKeyFrameAnimation Animation(Compositor compositor)
    {
        if (t_animation is { } cached && cached.Compositor == compositor)
            return cached;
        // A slow sine-like breath that never fades out entirely, so the dot stays findable.
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.37f, 0), new Vector2(0.63f, 1));
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0, 1);
        animation.InsertKeyFrame(0.5f, 0.3f, ease);
        animation.InsertKeyFrame(1, 1, ease);
        animation.Duration = TimeSpan.FromMilliseconds(1600);
        animation.IterationBehavior = AnimationIterationBehavior.Forever;
        return t_animation = animation;
    }
}
