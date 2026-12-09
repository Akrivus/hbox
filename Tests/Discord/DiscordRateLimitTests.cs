using System;
using System.Net;
using System.Threading.Tasks;

static class DiscordRateLimitTests
{
    private static int checks;
    public static async Task Run()
    {
        var token = Guid.NewGuid().ToString("N");
        var throttle = DiscordRestThrottle.ForBot(token);
        var pins = throttle.Pins("channel");
        var other = throttle.Pins("other-channel");
        var now = DateTimeOffset.UtcNow;
        Check(ReferenceEquals(throttle, DiscordRestThrottle.ForBot(token)) && ReferenceEquals(pins, throttle.Pins("channel")), "bot contexts share channel pin throttling");
        throttle.ObservePinHeaders(pins, now, "0", "60");
        Check(throttle.AllowedAt(pins) == now.AddSeconds(60), "exhausted pin bucket waits for reset before another message");
        throttle.Pause(pins, now, TimeSpan.FromSeconds(120), false);
        Check(throttle.AllowedAt(pins) == now.AddSeconds(120), "final 429 cooldown persists beyond one request batch");
        throttle.Pause(pins, now, TimeSpan.FromSeconds(1), false);
        Check(throttle.AllowedAt(pins) == now.AddSeconds(120), "shorter later cooldown does not erase longer one");
        Check(throttle.AllowedAt(other) <= now, "channel cooldown does not block unrelated channel");
        throttle.Pause(pins, now, TimeSpan.FromSeconds(90), true);
        Check(throttle.AllowedAt(other) == now.AddSeconds(90) && throttle.AllowedAt(null) == now.AddSeconds(90), "global cooldown pauses other bot routes too");
        Check(DiscordRestThrottle.ForBot(token + "-other").AllowedAt(null) <= now, "global cooldown belongs to its bot credentials");
        var paced = throttle.Pins("paced");
        throttle.ObservePinHeaders(paced, now.AddSeconds(100), "4", "20");
        Check(throttle.AllowedAt(paced) == now.AddSeconds(104), "pin cleanup is spread over remaining bucket allowance");
        await pins.Gate.WaitAsync();
        var queued = pins.Gate.WaitAsync();
        Check(!queued.IsCompleted, "pin requests serialize across bot instances");
        pins.Gate.Release(); await queued; pins.Gate.Release();
        Check(DiscordRestThrottle.CleanupBackoff(1, TimeSpan.Zero) == TimeSpan.FromSeconds(30) &&
            DiscordRestThrottle.CleanupBackoff(2, TimeSpan.Zero) == TimeSpan.FromSeconds(60) &&
            DiscordRestThrottle.CleanupBackoff(20, TimeSpan.Zero) == TimeSpan.FromMinutes(15), "persistent failures back off from 30 seconds to 15 minutes");
        Check(DiscordRestThrottle.CleanupBackoff(1, TimeSpan.FromHours(1)) == TimeSpan.FromHours(1), "Discord cooldown is never shortened by local backoff cap");
        Check(DiscordRateLimit.ParseRetryDelay("80", "1", "{retry_after:65.5,global:true}", out var global).TotalSeconds == 80 && global,
            "Retry-After header wins and global body flag is preserved");
        Check(DiscordRateLimit.ParseRetryDelay(null, null, "{retry_after:65.5,global:false}", out global).TotalSeconds == 65.5 && !global,
            "fractional JSON retry delay is respected");
        Check(DiscordRateLimit.ParseRetryDelay("NaN", "12", "broken", out global).TotalSeconds == 12, "reset-after header is a safe fallback");
        Check(DiscordRateLimit.ParseRetryDelay("Infinity", null, "{retry_after:-1}", out global).TotalSeconds == 1, "invalid retry values do not cause invalid waits");
        var error = new WebException("limited");
        error.Data["DiscordHttpStatus"] = 429; error.Data["DiscordRetryAfterSeconds"] = 120d;
        Check(DiscordRateLimit.TryGetRetryDelay(error, out var retry) && retry == TimeSpan.FromSeconds(120), "rate metadata remains readable after HTTP response disposal");
        Console.WriteLine($"{checks} Discord rate-limit checks passed.");
    }
    private static void Check(bool value, string label) { if (!value) throw new Exception(label); checks++; }
}
