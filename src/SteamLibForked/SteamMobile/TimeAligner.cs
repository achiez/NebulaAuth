using System.Diagnostics;
using AchiesUtilities.Models;
using Newtonsoft.Json.Linq;
using SteamLib.Core;

namespace SteamLib.SteamMobile;

public static class TimeAligner
{
    private const string TIME_ALIGN_ENDPOINT = "/ITwoFactorService/QueryTime/v0001";
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(15)
    }) {Timeout = TimeSpan.FromSeconds(10)};
    private static readonly object AlignLock = new();

    private static bool _aligned;
    private static int _timeDifference;
    private static Task? _inFlightAlign;

    public static UnixTimeStamp UtcNow => UnixTimeStamp.FromDateTime(DateTime.UtcNow);

    /// <summary>
    ///     Raised when time alignment completes or the offset changes.
    /// </summary>
    public static event Action<int>? TimeAligned;

    public static bool IsAligned => Volatile.Read(ref _aligned);

    /// <summary>
    ///     Returns the current estimated Steam time immediately without performing network I/O.
    ///     Falls back to the local UTC clock until <see cref="AlignTimeAsync" /> finishes.
    /// </summary>
    public static long GetSteamTimeImmediate()
    {
        return UtcNow.ToLong() + Volatile.Read(ref _timeDifference);
    }

    public static async ValueTask<long> GetSteamTimeAsync(CancellationToken cancellationToken = default)
    {
        if (!Volatile.Read(ref _aligned))
        {
            await AlignTimeAsync(cancellationToken).ConfigureAwait(false);
        }

        return UtcNow.ToLong() + Volatile.Read(ref _timeDifference);
    }

    public static long GetSteamTime()
    {
        if (!Volatile.Read(ref _aligned))
        {
            AlignTime();
        }

        return UtcNow.ToLong() + Volatile.Read(ref _timeDifference);
    }

    public static void AlignTime()
    {
        var sw = Stopwatch.StartNew();
        using var req = new HttpRequestMessage(HttpMethod.Post, SteamConstants.STEAM_API + TIME_ALIGN_ENDPOINT);
        using var response = Client.Send(req).EnsureSuccessStatusCode();
        sw.Stop();
        using var stream = new StreamReader(response.Content.ReadAsStream());
        var respStr = stream.ReadToEnd();
        ApplyServerTime(respStr, sw.Elapsed);
    }

    public static Task AlignTimeAsync(CancellationToken cancellationToken = default)
    {
        Task alignTask;
        lock (AlignLock)
        {
            if (_inFlightAlign == null || _inFlightAlign.IsCompleted)
            {
                _inFlightAlign = AlignTimeCoreAsync();
                // Observe faults on the shared task so cancelling a WaitAsync caller never triggers UnobservedTaskException
                _ = _inFlightAlign.ContinueWith(static t => _ = t.Exception,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            }

            alignTask = _inFlightAlign;
        }

        return cancellationToken.CanBeCanceled ? alignTask.WaitAsync(cancellationToken) : alignTask;
    }

    private static async Task AlignTimeCoreAsync()
    {
        var sw = Stopwatch.StartNew();
        using var response = await Client.PostAsync(SteamConstants.STEAM_API + TIME_ALIGN_ENDPOINT, null)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        sw.Stop();
        var respStr = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        ApplyServerTime(respStr, sw.Elapsed);
    }

    private static void ApplyServerTime(string respStr, TimeSpan elapsed)
    {
        var j = JObject.Parse(respStr);
        var serverTime = j["response"]?["server_time"]?.Value<long>()
                         ?? throw new InvalidDataException("Missing server_time in Steam QueryTime response.");
        var now = UtcNow - TimeSpan.FromTicks(elapsed.Ticks / 2);
        SetTimeDifference((int) (serverTime - now.ToLong()));
    }

    public static void SetTimeDifference(int timeDifference)
    {
        var previous = Interlocked.Exchange(ref _timeDifference, timeDifference);
        Volatile.Write(ref _aligned, true);
        if (previous != timeDifference)
        {
            TimeAligned?.Invoke(timeDifference);
        }
    }
}