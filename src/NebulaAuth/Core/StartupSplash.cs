using System;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace NebulaAuth.Core;

/// <summary>
///     Delayed startup splash screen. Only creates and shows the splash window if startup takes longer than
///     <see cref="ShowDelay" /> (for example when loading many accounts or slow disk I/O), so fast launches open
///     <see cref="MainWindow" /> directly as the first window without extra GPU surface setup or window-focus handoff.
/// </summary>
public sealed class StartupSplash
{
    private static readonly TimeSpan ShowDelay = TimeSpan.FromMilliseconds(250);

    private DispatcherTimer? _timer;
    private Window? _window;
    private bool _closed;
    private bool _paused;

    public void Schedule()
    {
        if (_closed || _paused || _window != null || _timer != null) return;
        _timer = new DispatcherTimer {Interval = ShowDelay};
        _timer.Tick += (_, _) =>
        {
            StopTimer();
            if (_closed || _paused || _window != null) return;
            _window = CreateSplashWindow();
            _window.Show();
        };
        _timer.Start();
    }

    public void Pause()
    {
        _paused = true;
        StopTimer();
        _window?.Hide();
    }

    public void Resume()
    {
        if (_closed) return;
        _paused = false;
        if (_window != null) _window.Show();
        else Schedule();
    }

    public void Close()
    {
        _closed = true;
        StopTimer();
        if (_window is not { } window) return;
        _window = null;
        window.Close();
    }

    private void StopTimer()
    {
        if (_timer == null) return;
        _timer.Stop();
        _timer = null;
    }

    private static Window CreateSplashWindow()
    {
        using var stream = AssetLoader.Open(new Uri("avares://NebulaAuth/Theme/SplashScreen.png"));
        var bitmap = new Bitmap(stream);
        var image = new Image {Source = bitmap, Stretch = Stretch.Uniform};
        var window = new Window
        {
            Title = "NebulaAuth",
            WindowDecorations = WindowDecorations.None,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            CanResize = false,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            Background = Brushes.Transparent,
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
            Content = image
        };

        // One image pixel per screen pixel: the splash keeps the image's pixel size (384 px) on every display scaling
        void FitToPixels()
        {
            var scaling = window.RenderScaling > 0 ? window.RenderScaling : 1;
            image.Width = bitmap.PixelSize.Width / scaling;
            image.Height = bitmap.PixelSize.Height / scaling;
        }

        FitToPixels();
        window.ScalingChanged += (_, _) => FitToPixels();
        return window;
    }
}
