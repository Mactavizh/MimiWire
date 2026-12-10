using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using MimiWire.Core.Config;
using Windows.Foundation;

namespace MimiWire.App;

public sealed partial class MainWindow
{
    private readonly Dictionary<FrameworkElement, (Storyboard Animation, EventHandler<object> Finished, Action? Settle)> windowAnimations = [];
    private bool PlayfulMotion => effectiveMotion == MotionStyle.Playful && !highContrast && activeWindow && visible && !closing;

    private void AnimatePage(string previousPage)
    {
        if (reduceMotion || !visible || !Root.IsLoaded) return;
        var shift = new TranslateTransform();
        pageFrame.RenderTransform = shift;
        bool aboutTransition = page == "about" || previousPage == "about";
        PlayMotion(pageFrame, null,
            Tween(pageFrame, "Opacity", .45, 1, 200),
            aboutTransition ? Tween(shift, "X", page == "about" ? 16 : -16, 0, 200) :
                Tween(shift, "Y", 12, 0, 200));
    }

    private (Button Toggle, FrameworkElement Viewport) Disclosure(string glyph, string name, FrameworkElement content, Action<bool> changed)
    {
        var chevron = Glyph("\uE70D", 14);
        var rotation = new RotateTransform();
        chevron.RenderTransformOrigin = new Point(.5, .5);
        chevron.RenderTransform = rotation;
        bool expanded = false;
        var viewport = new DisclosureViewport(content) { Visibility = Visibility.Collapsed };
        var button = new Button
        {
            Content = Split(SettingLabel(glyph, name, null), chevron, 18),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12)
        };
        StyleCardButton(button);
        button.Click += (_, _) =>
        {
            double fromHeight = viewport.Visibility == Visibility.Collapsed ? 0 :
                double.IsNaN(viewport.Height) ? viewport.ActualHeight : viewport.Height;
            double fromAngle = rotation.Angle;
            StopMotion(viewport);
            expanded = !expanded;
            bool animate = !reduceMotion && visible && Root.IsLoaded;
            viewport.Visibility = Show(expanded || animate);
            viewport.IsHitTestVisible = expanded;
            rotation.Angle = expanded ? 180 : 0;
            AutomationProperties.SetItemStatus(button, expanded ? "已展开" : "已折叠");
            changed(expanded);
            if (!animate) return;
            content.Measure(new Size(button.ActualWidth, double.PositiveInfinity));
            viewport.Height = fromHeight;
            var height = Tween(viewport, nameof(FrameworkElement.Height), fromHeight, expanded ? content.DesiredSize.Height : 0, 220);
            height.EnableDependentAnimation = true;
            PlayMotion(viewport, () =>
            {
                viewport.Visibility = Show(expanded);
                viewport.Height = double.NaN;
                viewport.Clip = null;
            }, height, Tween(rotation, "Angle", fromAngle, rotation.Angle, 220));
        };
        AutomationProperties.SetName(button, name);
        AutomationProperties.SetItemStatus(button, "已折叠");
        return (button, viewport);
    }

    private sealed class DisclosureViewport : Panel
    {
        private readonly FrameworkElement content;
        private readonly RectangleGeometry clip = new();

        internal DisclosureViewport(FrameworkElement content)
        {
            this.content = content;
            Children.Add(content);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            content.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            return new Size(content.DesiredSize.Width, Math.Min(content.DesiredSize.Height, availableSize.Height));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            // Keep the child at its natural height while the animated viewport reveals it.
            content.Arrange(new Rect(0, 0, finalSize.Width, content.DesiredSize.Height));
            if (!double.IsNaN(Height))
            {
                clip.Rect = new Rect(0, 0, finalSize.Width, finalSize.Height);
                Clip ??= clip;
            }
            return finalSize;
        }
    }

    private void SetFlowContentVisibility(FrameworkElement content, bool show, bool connected)
    {
        bool shown = content.Visibility == Visibility.Visible;
        if ((!show && !shown) || (show && shown && content.IsHitTestVisible)) return;
        bool animate = connected && !reduceMotion && visible && Root.IsLoaded;
        if (animate && !show && !content.IsHitTestVisible) return;
        double from = shown ? content.Opacity : 0;
        StopMotion(content);
        content.IsHitTestVisible = show;
        content.Visibility = Show(show || animate);
        if (animate)
            PlayMotion(content, () => content.Visibility = Show(show), Tween(content, "Opacity", from, show ? 1 : 0, 180));
    }

    private void StopWindowMotion()
    {
        foreach (var owner in windowAnimations.Keys.ToArray()) StopMotion(owner);
        homeBrand?.StopMotion();
        aboutBrand?.StopMotion();
        StopHomeDrawing();
    }

    internal static DoubleAnimation Tween(DependencyObject target, string property, double from, double to, int milliseconds)
    {
        var animation = new DoubleAnimation
        {
            From = from, To = to, Duration = TimeSpan.FromMilliseconds(milliseconds),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        return animation;
    }

    private void PlayMotion(FrameworkElement owner, Action? settle, params DoubleAnimation[] animations)
    {
        StopMotion(owner);
        if (animations.Any(animation =>
                animation.From is double from && !double.IsFinite(from) ||
                animation.To is double to && !double.IsFinite(to) ||
                animation.By is double by && !double.IsFinite(by)))
        {
            settle?.Invoke();
            return;
        }
        var storyboard = new Storyboard();
        foreach (var animation in animations) storyboard.Children.Add(animation);
        windowAnimations.Add(owner, (storyboard, Finished, settle));
        storyboard.Completed += Finished;
        storyboard.Begin();

        void Finished(object? sender, object args)
        {
            if (windowAnimations.TryGetValue(owner, out var current) && ReferenceEquals(storyboard, current.Animation))
                StopMotion(owner);
        }
    }

    private void StopMotion(FrameworkElement owner)
    {
        if (!windowAnimations.Remove(owner, out var motion)) return;
        motion.Animation.Completed -= motion.Finished;
        motion.Animation.Stop();
        motion.Settle?.Invoke();
    }
}
