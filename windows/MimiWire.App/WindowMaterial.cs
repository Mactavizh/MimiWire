using System.Diagnostics;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using MimiWire.Core.Config;
using Windows.UI;

namespace MimiWire.App;

internal sealed class WindowMaterial(WindowBackdropMode mode) : IDisposable
{
    private ISystemBackdropControllerWithTargets? controller;
    private readonly SystemBackdropConfiguration configuration = new();
    private (bool Dark, DarkContrastMode Contrast, Color Surface)? appearance;

    internal WindowBackdropMode Mode { get; } = mode;
    internal bool IsAttached => controller is not null;
    internal bool AttachmentFailed { get; private set; }
    internal bool FailedControllerDisposed { get; private set; }

    internal static bool IsSupported(WindowBackdropMode mode) => mode switch
    {
        WindowBackdropMode.Mica => MicaController.IsSupported(),
        WindowBackdropMode.Acrylic or WindowBackdropMode.FrostedGlass => DesktopAcrylicController.IsSupported(),
        _ => false
    };

    internal void SetAppearance(bool dark, DarkContrastMode contrast, Color surface)
    {
        var next = (dark, contrast, surface);
        if (appearance == next) return;
        appearance = next;
        configuration.Theme = dark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
        if (controller is DesktopAcrylicController acrylic) SetColors(acrylic, next);
    }

    internal void SetInputActive(bool active) => configuration.IsInputActive = active;

    internal void Attach(Func<ICompositionSupportsSystemBackdrop> getTarget, bool forceFailure)
    {
        ISystemBackdropControllerWithTargets? candidate = null;
        try
        {
            if (Mode == WindowBackdropMode.Mica)
            {
                var mica = new MicaController();
                candidate = mica;
                mica.Kind = MicaKind.BaseAlt;
            }
            else
            {
                var acrylicController = new DesktopAcrylicController();
                candidate = acrylicController;
                acrylicController.Kind = Mode == WindowBackdropMode.FrostedGlass ? DesktopAcrylicKind.Thin : DesktopAcrylicKind.Base;
            }
            candidate.SetSystemBackdropConfiguration(configuration);
            if (candidate is DesktopAcrylicController acrylic && appearance is { } palette)
                SetColors(acrylic, palette);
            if (!forceFailure && candidate.AddSystemBackdropTarget(getTarget()))
            {
                controller = candidate;
                return;
            }
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
        }

        if (candidate is not null)
        {
            try
            {
                ((IDisposable)candidate).Dispose();
                FailedControllerDisposed = true;
            }
            catch (Exception error) { Debug.WriteLine(error); }
        }
        AttachmentFailed = true;
    }

    public void Dispose()
    {
        var attached = controller;
        controller = null;
        (attached as IDisposable)?.Dispose();
    }

    private void SetColors(DesktopAcrylicController acrylic, (bool Dark, DarkContrastMode Contrast, Color Surface) palette)
    {
        var (dark, contrast, surface) = palette;
        bool glass = Mode == WindowBackdropMode.FrostedGlass;
        acrylic.TintColor = dark ? surface : Microsoft.UI.Colors.White;
        acrylic.FallbackColor = surface;
        (float tint, float luminosity) = (dark, glass, contrast) switch
        {
            (true, false, DarkContrastMode.Enhanced) => (.52f, .92f),
            (true, false, DarkContrastMode.Soft) => (.38f, .88f),
            (true, false, _) => (.45f, .90f),
            (true, true, DarkContrastMode.Enhanced) => (.30f, .82f),
            (true, true, DarkContrastMode.Soft) => (.20f, .76f),
            (true, true, _) => (.25f, .79f),
            (false, false, _) => (.16f, .82f),
            _ => (.10f, .74f)
        };
        acrylic.TintOpacity = tint;
        acrylic.LuminosityOpacity = luminosity;
    }
}
