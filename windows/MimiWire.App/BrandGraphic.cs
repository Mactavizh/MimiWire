using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;

namespace MimiWire.App;

internal enum BrandPose { Connected, Waiting, Degraded, Sleeping }

internal sealed class BrandGraphic : ContentControl
{
    private readonly Canvas head = new() { Width = 120, Height = 120 };
    private readonly Canvas left = new() { Width = 120, Height = 120 };
    private readonly Canvas right = new() { Width = 120, Height = 120 };
    private readonly List<Shape> fills = [], outlines = [], blushes = [];
    private readonly Shape[] cords;
    private readonly Shape[] waves;
    private readonly Shape sleep;
    private readonly Shape? cushions;
    private readonly Ellipse dot = new() { Width = 5, Height = 5, Opacity = 0 };
    private readonly Brush foreground;
    private readonly ParticleLayer? musicNotes, micPulses;
    private readonly bool solid, compact;
    private BrandPose? pose;
    private bool dark, motion;
    private Storyboard? ambient, reaction;

    internal BrandGraphic(double size, Brush foreground, bool solid = false, bool compact = false, Brush? microphoneInk = null)
    {
        this.foreground = foreground;
        this.solid = solid;
        this.compact = compact;
        Width = Height = size;
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        var canvas = new Canvas { Width = 120, Height = 120 };
        canvas.Children.Add(head);
        Content = new Viewbox { Child = canvas };
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        head.RenderTransform = Transform(60, 76);
        left.RenderTransform = Transform(42, 36);
        right.RenderTransform = Transform(78, 36);
        head.Children.Add(left);
        head.Children.Add(right);
        double thickness = compact ? 9 : solid ? 4.5 : 4;
        var blush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 209, 122, 150));
        AddEar(left, "M33.6 42 C31.2 34 30 27 31 21.5 C31.8 17.6 35 17 38 18.8 C43 21.8 47.4 25.8 50.6 30.4",
            "Q41 34 33.6 42 Z", "M36.2 36 C35.2 31 35.2 26.6 36.2 23.6 C39.6 25.2 42.6 27.6 45 30.4 C41.6 31.6 38.6 33.6 36.2 36 Z");
        AddEar(right, "M86.4 42 C88.8 34 90 27 89 21.5 C88.2 17.6 85 17 82 18.8 C77 21.8 72.6 25.8 69.4 30.4",
            "Q79 34 86.4 42 Z", "M83.8 36 C84.8 31 84.8 26.6 83.8 23.6 C80.4 25.2 77.4 27.6 75 30.4 C78.4 31.6 81.4 33.6 83.8 36 Z");
        Add(head, MakePath("M27 62 C27 43.8 41.8 29 60 29 C78.2 29 93 43.8 93 62", foreground, thickness), outlines);
        foreach (double x in new[] { 17d, 83d })
        {
            var cup = new Rectangle { Width = 20, Height = 28, RadiusX = 10, RadiusY = 10, Stroke = foreground, StrokeThickness = thickness };
            Canvas.SetLeft(cup, x);
            Canvas.SetTop(cup, 62);
            if (!compact)
            {
                var pad = new Rectangle { Width = 20, Height = 28, RadiusX = 10, RadiusY = 10, Fill = foreground };
                Canvas.SetLeft(pad, x);
                Canvas.SetTop(pad, 62);
                Add(head, pad, fills);
            }
            Add(head, cup, outlines);
        }
        if (!compact)
        {
            cushions = MakePath("M32.5 69 V83 M87.5 69 V83", foreground, 2.5);
            head.Children.Add(cushions);
        }
        cords = new[]
        {
            MakePath("M93 90 C93 101 99 106 110 106", foreground, thickness),
            MakePath("M93 90 C93 100 98 104 106 104 M106 102 V106 M106 104 H111", foreground, thickness),
            MakePath("M93 90 C93 101 99 106 110 106", foreground, thickness),
            MakePath("M93 90 C93 103 80 108 68 104 C60 101 60 94 66 93 M66 91 V95 M66 93 H71", foreground, thickness)
        };
        cords[2].StrokeDashArray = new DoubleCollection { 2.25, 1.75 };
        waves = [MakePath("M98 22 A10 10 0 0 1 98 36", foreground, 3),
            MakePath("M104 17 A17 17 0 0 1 104 41", foreground, 3)];
        sleep = MakePath("M99 30 H106 L99 38 H106", foreground, 2.5);
        foreach (var cord in cords) head.Children.Add(cord);
        foreach (var wave in waves)
        {
            wave.RenderTransform = Transform(95, 29);
            canvas.Children.Add(wave);
        }
        sleep.RenderTransform = new TranslateTransform();
        canvas.Children.Add(sleep);
        dot.Fill = foreground;
        dot.RenderTransform = new TranslateTransform();
        canvas.Children.Add(dot);
        if (microphoneInk is not null)
        {
            canvas.Children.Add(musicNotes = new ParticleLayer());
            canvas.Children.Add(micPulses = new ParticleLayer());
            foreach (string path in new[]
            {
                "M48 11 V6 L52 8 M48 11 C48 13.2 44 13.5 44 11.8 C44.3 10.6 46.4 10.3 48 11",
                "M63 11 V7 L69 5 V9 M63 11 C63 13.2 59 13.5 59 11.8 C59.3 10.6 61.4 10.3 63 11 M69 9 C69 11.2 65 11.5 65 9.8 C65.3 8.6 67.4 8.3 69 9",
                "M81 9 V5 L85 7 M81 9 C81 11.2 77 11.5 77 9.8 C77.3 8.6 79.4 8.3 81 9"
            })
            {
                var note = MakePath(path, foreground, 1.5);
                note.RenderTransform = new TranslateTransform();
                note.Opacity = 0;
                musicNotes.Children.Add(note);
            }
            foreach (string path in new[] { "M99 25 Q105 31 99 37", "M105 21 Q117 31 105 41" })
            {
                var arc = MakePath(path, microphoneInk, 2);
                arc.RenderTransform = Transform(97, 31);
                arc.Opacity = 0;
                micPulses.Children.Add(arc);
            }
        }
        SetPose(BrandPose.Connected, false, false, foreground);

        void AddEar(Canvas ear, string outline, string end, string inner)
        {
            if (!compact)
            {
                Add(ear, MakePath(outline + " " + end, null, 0, foreground), fills);
                Add(ear, MakePath(inner, null, 0, blush), blushes);
            }
            Add(ear, MakePath(outline, foreground, thickness), outlines);
        }
    }

    internal void SetPose(BrandPose next, bool darkMode, bool animate, Brush caution)
    {
        if (pose == next && dark == darkMode && motion == animate) return;
        var previous = pose;
        bool restart = previous != next || motion != animate;
        if (restart) StopMotion();
        pose = next;
        dark = darkMode;
        motion = animate;
        ((CompositeTransform)head.RenderTransform).Rotation = next == BrandPose.Sleeping ? -6 : 0;
        ((CompositeTransform)left.RenderTransform).Rotation = next == BrandPose.Sleeping ? -16 : 0;
        ((CompositeTransform)right.RenderTransform).Rotation = next switch
        {
            BrandPose.Sleeping => 16, BrandPose.Waiting => 11, BrandPose.Degraded => 24, _ => 0
        };
        double line = solid || compact ? 1 : (next switch { BrandPose.Waiting => .39, BrandPose.Sleeping => .39, _ => .47 }) + (dark ? .13 : 0);
        double fill = solid ? .16 : (next switch { BrandPose.Waiting => .13, BrandPose.Sleeping => .13, _ => .15 }) + (dark ? .05 : 0);
        double blush = solid ? .45 : (next switch { BrandPose.Waiting => .30, BrandPose.Sleeping => .27, BrandPose.Degraded => .27, _ => .32 }) + (dark ? .08 : 0);
        var ink = next == BrandPose.Degraded ? caution : foreground;
        foreach (var shape in outlines) { shape.Stroke = ink; shape.Opacity = line; }
        if (cushions is not null) { cushions.Stroke = ink; cushions.Opacity = dark ? .27 : .21; }
        foreach (var shape in fills) shape.Opacity = fill;
        foreach (var shape in blushes) shape.Opacity = blush;
        for (int i = 0; i < cords.Length; i++)
        {
            cords[i].Visibility = !compact && i == (int)next ? Visibility.Visible : Visibility.Collapsed;
            cords[i].Stroke = ink;
            cords[i].Opacity = line;
        }
        foreach (var wave in waves)
        {
            wave.Visibility = next == BrandPose.Waiting ? Visibility.Visible : Visibility.Collapsed;
            wave.Opacity = .2;
        }
        sleep.Visibility = next == BrandPose.Sleeping ? Visibility.Visible : Visibility.Collapsed;
        sleep.Opacity = .6 * line;
        if (animate && restart && !compact)
        {
            StartAmbient(next);
            if (next == BrandPose.Connected && previous is BrandPose.Sleeping or BrandPose.Waiting) Celebrate(about: false);
        }
    }

    private void StartAmbient(BrandPose next)
    {
        if (next == BrandPose.Sleeping)
        {
            ambient = Start(true,
                Keys(sleep.RenderTransform, "Y", (0, 2), (1700, -10), (2300, -10)),
                Keys(sleep, "Opacity", (0, 0), (460, .35), (1650, 0), (2300, 0)));
        }
        if (next == BrandPose.Waiting)
        {
            ambient = Start(true,
                Keys(right.RenderTransform, "Rotation", (0, 11), (500, 8), (1250, 14), (2100, 11)),
                Keys(waves[0], "Opacity", (0, 0), (340, .31), (1050, 0), (2100, 0)),
                Keys(waves[0].RenderTransform, "ScaleX", (0, .85), (1050, 1.18), (2100, 1.18)),
                Keys(waves[1], "Opacity", (0, 0), (320, 0), (740, .26), (1470, 0), (2100, 0)),
                Keys(waves[1].RenderTransform, "ScaleX", (0, .87), (320, .87), (1470, 1.16), (2100, 1.16)));
        }
    }

    internal void Breathe(float level)
    {
        var transform = (CompositeTransform)head.RenderTransform;
        transform.ScaleX = transform.ScaleY = 1 + (motion && pose == BrandPose.Connected && float.IsFinite(level)
            ? .02 * Math.Clamp(level, 0, 1) : 0);
    }

    internal bool MusicNotesVisible => musicNotes?.Active == true;
    internal bool MicPulsesVisible => micPulses?.Active == true;

    internal void SetIncomingAudio(bool music, bool mic, bool immediate = false)
    {
        if (musicNotes is null || micPulses is null) return;
        if (!music) musicNotes.Hide(immediate);
        else if (!musicNotes.Active && musicNotes.Show())
        {
            var animations = new List<Timeline>();
            for (int i = 0; i < musicNotes.Children.Count; i++)
            {
                var note = (Shape)musicNotes.Children[i];
                int start = i * 380;
                animations.Add(Keys(note.RenderTransform, "X", (start, 0), (start + 600, 3), (start + 1500, 8)));
                animations.Add(Keys(note.RenderTransform, "Y", (start, 0), (start + 600, -2), (start + 1500, -4)));
                animations.Add(Keys(note, "Opacity", (start, 0), (start + 350, .59 - i * .08), (start + 950, .40), (start + 1500, 0)));
            }
            musicNotes.Loop = Start(true, animations.ToArray());
        }
        if (!mic) micPulses.Hide(immediate);
        else if (!micPulses.Active && micPulses.Show())
        {
            var animations = new List<Timeline>();
            for (int i = 0; i < micPulses.Children.Count; i++)
            {
                var arc = (Shape)micPulses.Children[i];
                int start = i * 240;
                animations.Add(Keys(arc.RenderTransform, "ScaleX", (start, .84), (start + 950, 1.08)));
                animations.Add(Keys(arc.RenderTransform, "ScaleY", (start, .72), (start + 950, 1.12)));
                animations.Add(Keys(arc, "Opacity", (start, 0), (start + 290, .56 - i * .13), (start + 950, 0), (1700, 0)));
            }
            micPulses.Loop = Start(true, animations.ToArray());
        }
    }

    private sealed class ParticleLayer : Canvas
    {
        private Storyboard? fade;
        internal Storyboard? Loop { get; set; }
        internal bool Active => Loop is not null && fade is null;

        internal ParticleLayer() => Visibility = Visibility.Collapsed;

        internal bool Show()
        {
            StopFade();
            Visibility = Visibility.Visible;
            return Loop is null;
        }

        internal void Hide(bool immediate)
        {
            if (Loop is null) return;
            if (immediate) { StopParticles(); return; }
            if (fade is not null) return;
            fade = new Storyboard();
            fade.Children.Add(MainWindow.Tween(this, "Opacity", 1, 0, 125));
            fade.Completed += FinishFade;
            fade.Begin();
        }

        private void FinishFade(object? sender, object args)
        {
            if (ReferenceEquals(sender, fade)) StopParticles();
        }

        private void StopParticles()
        {
            Visibility = Visibility.Collapsed;
            StopFade();
            Loop?.Stop();
            Loop = null;
        }

        private void StopFade()
        {
            if (fade is null) return;
            fade.Completed -= FinishFade;
            fade.Stop();
            fade = null;
        }
    }

    internal void Twitch()
    {
        if (!motion || pose is BrandPose.Waiting) return;
        reaction?.Stop();
        double l = ((CompositeTransform)left.RenderTransform).Rotation;
        double r = ((CompositeTransform)right.RenderTransform).Rotation;
        reaction = Start(false,
            Keys(left.RenderTransform, "Rotation", (0, l), (70, l + 7), (155, l - 3), (260, l)),
            Keys(right.RenderTransform, "Rotation", (0, r), (75, r - 8), (160, r + 4), (260, r)));
    }

    internal void Celebrate(bool about)
    {
        reaction?.Stop();
        var animations = new List<Timeline>
        {
            Keys(left.RenderTransform, "Rotation", (0, -12), (90, 10), (188, -4), (320, 0)),
            Keys(right.RenderTransform, "Rotation", (0, 12), (90, -10), (188, 4), (320, 0)),
            Keys(left.RenderTransform, "TranslateY", (0, 0), (90, -3.5), (180, .7), (320, 0)),
            Keys(right.RenderTransform, "TranslateY", (0, 0), (90, -3.5), (180, .7), (320, 0))
        };
        foreach (var blush in blushes)
            animations.Add(Keys(blush, "Opacity", (0, blush.Opacity), (100, .7), (340, blush.Opacity)));
        if (about)
            animations.Add(Keys(head.RenderTransform, "Rotation", (0, 0), (88, -5), (164, 3), (235, -1.5), (340, 0)));
        else
        {
            animations.Add(Keys(dot.RenderTransform, "X", (0, 90.5), (170, 96), (350, 107.5)));
            animations.Add(Keys(dot.RenderTransform, "Y", (0, 87.5), (170, 100.5), (350, 103.5)));
            animations.Add(Keys(dot, "Opacity", (0, 0), (85, .8), (275, .65), (350, 0)));
        }
        reaction = Start(false, animations.ToArray());
    }

    internal void StopMotion()
    {
        SetIncomingAudio(false, false, immediate: true);
        ambient?.Stop();
        reaction?.Stop();
        ambient = reaction = null;
        motion = false;
        Breathe(0);
    }

    private static DoubleAnimationUsingKeyFrames Keys(DependencyObject target, string property, params (int At, double Value)[] points)
    {
        var animation = new DoubleAnimationUsingKeyFrames();
        foreach (var (at, value) in points)
            animation.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(at), Value = double.IsFinite(value) ? value : 0,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut } });
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        return animation;
    }

    private static Storyboard Start(bool repeat, params Timeline[] animations)
    {
        var storyboard = new Storyboard { FillBehavior = FillBehavior.Stop };
        if (repeat) storyboard.RepeatBehavior = RepeatBehavior.Forever;
        foreach (var animation in animations) storyboard.Children.Add(animation);
        storyboard.Begin();
        return storyboard;
    }

    private static CompositeTransform Transform(double x, double y) => new() { CenterX = x, CenterY = y };
    private static void Add(Canvas canvas, Shape shape, List<Shape> layer) { canvas.Children.Add(shape); layer.Add(shape); }
    private static Microsoft.UI.Xaml.Shapes.Path MakePath(string data, Brush? stroke, double thickness, Brush? fill = null)
    {
        var path = (Microsoft.UI.Xaml.Shapes.Path)Microsoft.UI.Xaml.Markup.XamlReader.Load($"<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Data='{data}' />");
        path.Fill = fill;
        path.Stroke = stroke;
        path.StrokeThickness = thickness;
        path.StrokeStartLineCap = path.StrokeEndLineCap = PenLineCap.Round;
        path.StrokeLineJoin = PenLineJoin.Round;
        return path;
    }
}
