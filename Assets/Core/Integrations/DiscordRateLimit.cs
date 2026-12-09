using System;
using System.Globalization;
using System.IO;
using System.Net;
using Newtonsoft.Json.Linq;

public static class DiscordRateLimit
{
    public static bool TryGetRetryDelay(Exception error, out TimeSpan retryDelay)
    {
        retryDelay = TimeSpan.FromSeconds(1);
        return error is WebException webException && TryGetRetryDelay(webException, out retryDelay);
    }

    public static bool TryGetRetryDelay(WebException exception, out TimeSpan retryDelay)
    {
        retryDelay = TimeSpan.FromSeconds(1);
        if (exception?.Data["DiscordHttpStatus"] is int status && status == 429 &&
            exception.Data["DiscordRetryAfterSeconds"] is double cached)
        {
            retryDelay = TimeSpan.FromSeconds(cached);
            return true;
        }
        if (exception?.Response is not HttpWebResponse response || (int)response.StatusCode != 429) return false;
        string body = null;
        try
        {
            using var reader = new StreamReader(response.GetResponseStream());
            body = reader.ReadToEnd();
        }
        catch { /* The Retry-After header still works when the response body is unavailable. */ }
        retryDelay = ParseRetryDelay(response.Headers["Retry-After"], response.Headers["X-RateLimit-Reset-After"], body, out var global);
        global |= string.Equals(response.Headers["X-RateLimit-Global"], "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(response.Headers["X-RateLimit-Scope"], "global", StringComparison.OrdinalIgnoreCase);
        exception.Data["DiscordGlobalRateLimit"] = global;
        exception.Data["DiscordRetryAfterSeconds"] = retryDelay.TotalSeconds;
        exception.Data["DiscordHttpStatus"] = 429;
        return true;
    }

    public static TimeSpan ParseRetryDelay(string retryAfter, string resetAfter, string body, out bool global)
    {
        global = false;
        JObject data = null;
        try { data = string.IsNullOrWhiteSpace(body) ? null : JObject.Parse(body); global = data?.Value<bool?>("global") == true; }
        catch { }
        bool Valid(string value, out double seconds) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) &&
            !double.IsNaN(seconds) && !double.IsInfinity(seconds) && seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds;
        if (!Valid(retryAfter, out var delay) && !Valid(data?["retry_after"]?.ToString(), out delay) && !Valid(resetAfter, out delay)) delay = 1;
        return TimeSpan.FromSeconds(Math.Max(0.25, delay));
    }
}
