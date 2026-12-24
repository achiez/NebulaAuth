using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using NebulaAuth.Core;
using NebulaAuth.Model;

namespace NebulaAuth.Converters.Background;

/// <summary>
///     BackgroundMode -> Bitmap. Custom: <c>Background.png</c> in the data folder (<see cref="DataRoot" />),
///     otherwise (or when that file is missing/unreadable) the embedded default background.
/// </summary>
public class BackgroundSourceConverter : IValueConverter
{
    private const string CUSTOM_BACKGROUND_FILE = "Background.png";

    // Decoding the 2880px source to this width keeps the image sharp on large windows but saves memory
    private const int DECODE_WIDTH = 1920;

    private static readonly Uri DefaultUri = new("avares://NebulaAuth/Theme/Background.png");
    private static readonly object DefaultLock = new();
    private static Bitmap? _default;
    private static Task<Bitmap>? _defaultPreload;
    private static Task<Bitmap?>? _customPreload;

    /// <summary>
    ///     Starts decoding the configured background image on a background thread during startup so
    ///     <see cref="Convert" /> does not stall the UI thread when <see cref="MainWindow" /> binds.
    /// </summary>
    public static void Preload(BackgroundMode mode)
    {
        if (mode == BackgroundMode.Color) return;

        if (mode == BackgroundMode.Custom)
        {
            var customFile = DataRoot.Combine(CUSTOM_BACKGROUND_FILE);
            if (File.Exists(customFile))
            {
                Volatile.Write(ref _customPreload, Task.Run(() => TryDecodeCustom(customFile)));
                return;
            }
        }

        EnsureDefaultPreload();
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is BackgroundMode.Color) return null;

        if (value is BackgroundMode.Custom)
        {
            var preloaded = Interlocked.Exchange(ref _customPreload, null);
            if (preloaded != null)
            {
                var custom = preloaded.GetAwaiter().GetResult();
                if (custom != null) return custom;
            }

            var customFile = DataRoot.Combine(CUSTOM_BACKGROUND_FILE);
            if (File.Exists(customFile))
            {
                var custom = TryDecodeCustom(customFile);
                if (custom != null) return custom;
            }
        }

        return GetDefault();
    }

    private static Bitmap GetDefault()
    {
        if (Volatile.Read(ref _default) is { } cached) return cached;
        var task = EnsureDefaultPreload();
        return task.GetAwaiter().GetResult();
    }

    private static Task<Bitmap> EnsureDefaultPreload()
    {
        lock (DefaultLock)
        {
            if (Volatile.Read(ref _default) is { } cached) return Task.FromResult(cached);
            if (_defaultPreload is null or {IsFaulted: true} or {IsCanceled: true})
            {
                _defaultPreload = Task.Run(() =>
                {
                    using var stream = AssetLoader.Open(DefaultUri);
                    var bmp = Bitmap.DecodeToWidth(stream, DECODE_WIDTH);
                    Volatile.Write(ref _default, bmp);
                    return bmp;
                });
            }

            return _defaultPreload;
        }
    }

    private static Bitmap? TryDecodeCustom(string path)
    {
        try
        {
            // Read into memory so the file is not locked and a replaced file is picked up on the next conversion
            using var stream = new MemoryStream(File.ReadAllBytes(path));
            return Bitmap.DecodeToWidth(stream, DECODE_WIDTH);
        }
        catch (Exception ex)
        {
            Shell.Logger.Warn(ex, "Can't load the custom background image");
            return null;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
