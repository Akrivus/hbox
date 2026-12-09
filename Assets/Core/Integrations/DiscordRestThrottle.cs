using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

// Pin limits are shared across messages and loaded show contexts using the same bot/channel.
public sealed class DiscordRestThrottle
{
    private static readonly Dictionary<string, DiscordRestThrottle> bots = new Dictionary<string, DiscordRestThrottle>(StringComparer.Ordinal);
    private readonly object sync = new object();
    private readonly Dictionary<string, Window> pins = new Dictionary<string, Window>(StringComparer.Ordinal);
    private DateTimeOffset globalUntil;

    public sealed class Window
    {
        public readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
        internal DateTimeOffset NextRequest;
    }

    public static DiscordRestThrottle ForBot(string token)
    {
        lock (bots)
        {
            if (!bots.TryGetValue(token ?? "", out var value)) bots[token ?? ""] = value = new DiscordRestThrottle();
            return value;
        }
    }

    public Window Pins(string channel)
    {
        lock (sync)
        {
            if (!pins.TryGetValue(channel, out var window)) pins[channel] = window = new Window();
            return window;
        }
    }

    public DateTimeOffset AllowedAt(Window window)
    {
        lock (sync) return window != null && window.NextRequest > globalUntil ? window.NextRequest : globalUntil;
    }

    public void Pause(Window window, DateTimeOffset now, TimeSpan delay, bool global)
    {
        lock (sync)
        {
            var until = now + delay;
            if (window != null && until > window.NextRequest) window.NextRequest = until;
            if (global && until > globalUntil) globalUntil = until;
        }
    }

    public void ObservePinHeaders(Window window, DateTimeOffset now, string remaining, string resetAfter)
    {
        if (window == null || !int.TryParse(remaining, out var count) || count < 0 ||
            !double.TryParse(resetAfter, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
            double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0) return;
        // Spread the remaining allowance instead of dumping an entire cleanup backlog into one bucket.
        Pause(window, now, TimeSpan.FromSeconds(seconds / (count + 1d)), false);
    }

    public static TimeSpan CleanupBackoff(int failures, TimeSpan serverDelay)
    {
        var seconds = Math.Min(900, 30 * Math.Pow(2, Math.Min(5, Math.Max(0, failures - 1))));
        return serverDelay > TimeSpan.FromSeconds(seconds) ? serverDelay : TimeSpan.FromSeconds(seconds);
    }
}
