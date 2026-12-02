using System;
using System.Text.RegularExpressions;
using System.Threading;

namespace AndroidSideloader.Utilities
{
    /// <summary>
    /// Paces requests to the public mirror (the public.json one) and backs off after it answers with an error.
    /// - After a 403, 429 or 5xx, no new public-mirror rclone process is started until the back-off ends:
    ///   1 min, then 2, 4, ... up to 30 min. The first success resets it.
    /// - The back-off is saved in settings, so relaunching inside the window doesn't hit the mirror.
    ///   It belongs to the public.json it was earned with and is dropped when that config changes.
    /// - At most <see cref="MaxConcurrent"/> public-mirror rclone processes run at once, and a new one
    ///   starts at most every <see cref="MinStartSpacing"/>. With --tpslimit 1 each, that caps the app at
    ///   about two mirror requests per second.
    /// </summary>
    public static class MirrorGate
    {
        private static readonly TimeSpan MinBackoff = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan MinStartSpacing = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan SlotWaitTimeout = TimeSpan.FromMinutes(2);
        private const int MaxConcurrent = 2;

        // "429 Too Many Requests" / "503 Service Unavailable" (rclone, Go) or "503 (Service Unavailable)" (.NET).
        private static readonly Regex ThrottleOrServerErrorRegex = new Regex(
            @"\b(?:429\s*\(?Too Many Requests|50[0-4]\s*\(?(?:Internal Server Error|Not Implemented|Bad Gateway|Service Unavailable|Gateway Time-?out))",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly object _lock = new object();
        private static readonly SemaphoreSlim _slots = new SemaphoreSlim(MaxConcurrent, MaxConcurrent);
        private static DateTime _lastStartUtc = DateTime.MinValue;

        /// <summary>True if rclone/HTTP error text shows the mirror answered 429 or a 5xx.</summary>
        public static bool IsThrottleOrServerError(string errorText)
        {
            return !string.IsNullOrEmpty(errorText) && ThrottleOrServerErrorRegex.IsMatch(errorText);
        }

        /// <summary>
        /// True while the public mirror is backed off after an error; <paramref name="remaining"/> is the time left.
        /// </summary>
        public static bool IsBackedOff(out TimeSpan remaining)
        {
            lock (_lock)
            {
                remaining = TimeSpan.Zero;
                var settings = SettingsManager.Instance;
                if (settings.MirrorBackoffUntil == default(DateTime))
                    return false;

                // Earned by another public.json: the new mirror starts with a clean slate.
                string configId = MirrorKeyProvider.ActiveConfigId;
                if (configId != null && !string.Equals(configId, settings.MirrorBackoffConfigId, StringComparison.Ordinal))
                {
                    Logger.Log("Mirror config changed; clearing the public mirror back-off.");
                    ClearLocked(settings);
                    return false;
                }

                DateTime until = DateTime.SpecifyKind(settings.MirrorBackoffUntil, DateTimeKind.Utc);
                DateTime now = DateTime.UtcNow;
                // A clock set back must not leave the mirror paused for longer than the cap.
                if (until - now > MaxBackoff)
                    until = now + MaxBackoff;
                if (now >= until)
                    return false;

                remaining = until - now;
                return true;
            }
        }

        /// <summary>A user-facing line for a request refused by the back-off.</summary>
        public static string PausedMessage(TimeSpan remaining)
        {
            int minutes = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
            return $"The public mirror is paused for {minutes} more minute{(minutes == 1 ? "" : "s")} after it returned an error. Try again later.";
        }

        /// <summary>Call after the mirror answered 403, 429 or 5xx. Extends the back-off exponentially.</summary>
        public static void ReportFailure(string reason)
        {
            lock (_lock)
            {
                var settings = SettingsManager.Instance;
                int level = Math.Max(0, settings.MirrorBackoffLevel);
                double minutes = Math.Min(MaxBackoff.TotalMinutes, MinBackoff.TotalMinutes * Math.Pow(2, Math.Min(level, 10)));
                TimeSpan wait = TimeSpan.FromMinutes(minutes);

                settings.MirrorBackoffLevel = level + 1;
                settings.MirrorBackoffUntil = DateTime.UtcNow + wait;
                settings.MirrorBackoffConfigId = MirrorKeyProvider.ActiveConfigId ?? string.Empty;
                settings.Save();
                Logger.Log($"Public mirror {reason}; pausing public mirror requests for {wait.TotalMinutes:0} min.", LogLevel.WARNING);
            }
        }

        /// <summary>Call after a public-mirror request succeeded. Resets the back-off.</summary>
        public static void ReportSuccess()
        {
            lock (_lock)
            {
                var settings = SettingsManager.Instance;
                if (settings.MirrorBackoffLevel == 0 && settings.MirrorBackoffUntil == default(DateTime))
                    return;
                ClearLocked(settings);
            }
        }

        private static void ClearLocked(SettingsManager settings)
        {
            settings.MirrorBackoffLevel = 0;
            settings.MirrorBackoffUntil = default(DateTime);
            settings.MirrorBackoffConfigId = string.Empty;
            settings.Save();
        }

        /// <summary>
        /// Waits for a free public-mirror slot and the start spacing. Dispose the result when the rclone
        /// process has exited. Returns null if no slot came free in time. Blocks: never call it on the UI thread.
        /// </summary>
        public static IDisposable EnterProcessSlot()
        {
            if (!_slots.Wait(SlotWaitTimeout))
            {
                Logger.Log("Timed out waiting for a free public mirror slot.", LogLevel.WARNING);
                return null;
            }

            TimeSpan delay;
            lock (_lock)
            {
                DateTime now = DateTime.UtcNow;
                DateTime start = _lastStartUtc + MinStartSpacing;
                if (start < now) start = now;
                _lastStartUtc = start;
                delay = start - now;
            }
            if (delay > TimeSpan.Zero)
                Thread.Sleep(delay);

            return new Slot();
        }

        private sealed class Slot : IDisposable
        {
            private int _released;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                    _slots.Release();
            }
        }
    }
}
