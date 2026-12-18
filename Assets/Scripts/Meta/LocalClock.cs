using System;
using System.Threading;
using UnityEngine;

namespace StackSurge.Meta
{
    /// <summary>
    /// The phone's own wall clock, for everything that counts local days: the streak, its countdown and reminders, the
    /// play log. On an Android phone the offset from UTC is asked from Android (java.util.TimeZone), because Unity's
    /// TimeZoneInfo.Local quietly turns into UTC when it can't work out the phone's zone, and a "local" day would then
    /// end at UTC midnight. In the Editor, on other platforms, and if Android can't be asked, it is Unity's local time.
    /// Times it returns have no Kind (they are wall-clock readings); use <see cref="ToUtc"/> to get the moment back.
    /// </summary>
    public static class LocalClock
    {
        public static DateTime Now => FromUtc(DateTime.UtcNow);
        public static DateTime Today => Now.Date;

        /// <summary>How far the phone's clock is from UTC right now.</summary>
        public static TimeSpan Offset => OffsetAt(DateTime.UtcNow);

        /// <summary>What Unity believes the same offset is. The play log keeps both, so a phone where they differ shows up.</summary>
        public static TimeSpan UnityOffset => UnityOffsetAt(DateTime.UtcNow);

        /// <summary>True on a phone where Unity's local time isn't the phone's (a whole minute or more apart).</summary>
        public static bool UnityDisagrees => Math.Abs((Offset - UnityOffset).TotalMinutes) >= 1;

        public static DateTime FromUtc(DateTime utc) => DateTime.SpecifyKind(utc + OffsetAt(utc), DateTimeKind.Unspecified);

        /// <summary>The moment a wall-clock reading stands for, as a UTC time. A UTC time passes through unchanged.</summary>
        public static DateTime ToUtc(DateTime local)
        {
            if (local.Kind == DateTimeKind.Utc) return local;
            var wall = DateTime.SpecifyKind(local, DateTimeKind.Utc);
            var near = wall - OffsetAt(wall);   // right unless a clock change (daylight saving) lies in between
            return wall - OffsetAt(near);
        }

        /// <summary>The phone's offset from UTC at the given moment.</summary>
        public static TimeSpan OffsetAt(DateTime utc)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (TryDeviceOffset(utc, out var device)) return device;
#endif
            return UnityOffsetAt(utc);
        }

        public static TimeSpan UnityOffsetAt(DateTime utc)
        {
            try { return TimeZoneInfo.Local.GetUtcOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)); }
            catch (Exception) { return TimeSpan.Zero; }
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        const long ReuseTicks = 5 * TimeSpan.TicksPerSecond; // the countdown asks every second; Android is asked every five

        static int _mainThreadId;
        static bool _haveOffset, _warned;
        static TimeSpan _offset;
        static long _offsetForTicks;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void RememberMainThread() => _mainThreadId = Thread.CurrentThread.ManagedThreadId;

        static bool TryDeviceOffset(DateTime utc, out TimeSpan offset)
        {
            offset = _offset;
            if (_haveOffset && Math.Abs(utc.Ticks - _offsetForTicks) < ReuseTicks) return true;
            // Java is only reachable from Unity's main thread here; any other thread gets the last answer.
            if (Thread.CurrentThread.ManagedThreadId != _mainThreadId) return _haveOffset;
            try
            {
                long millis = (utc.Ticks - Epoch.Ticks) / TimeSpan.TicksPerMillisecond;
                using (var zones = new AndroidJavaClass("java.util.TimeZone"))
                using (var zone = zones.CallStatic<AndroidJavaObject>("getDefault"))
                    offset = TimeSpan.FromMilliseconds(zone.Call<int>("getOffset", millis));
                _offset = offset;
                _offsetForTicks = utc.Ticks;
                _haveOffset = true;
                return true;
            }
            catch (Exception e)
            {
                if (!_warned) Debug.LogWarning("[LocalClock] Couldn't ask Android for the time zone, using Unity's: " + e.Message);
                _warned = true;
                return _haveOffset;
            }
        }
#endif
    }
}
