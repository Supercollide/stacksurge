using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Unity.Services.Authentication;
using Unity.Services.CloudSave;
using UnityEngine;

namespace StackSurge.Meta
{
    /// <summary>
    /// Keeps the streak and the play log in the player's Cloud Save (key "streak", private to the player). The save
    /// file is the only other place they live, so this is what brings a streak back after the file is lost, the game
    /// is reinstalled, or the player moves to a new phone. The record is also readable in the Unity dashboard
    /// (Player Management, the player, Cloud Save), which is how to check the days a player says they played.
    /// Merging never throws a streak away: see <see cref="Combine"/>.
    /// </summary>
    public class StreakBackup
    {
        public const string CloudKey = "streak";

        /// <summary>What is stored. Field names are what the dashboard shows.</summary>
        [Serializable]
        public class Record
        {
            public int streak;
            public string lastPlayDay = "";   // the phone's local day of the last finished game
            public string savedUtc = "";
            public string appVersion = "";
            public int offsetMin;             // the phone's offset from UTC when this was saved, in minutes
            public int unityOffsetMin;        // what Unity took it to be
            public List<PlayDay> days = new List<PlayDay>();
            public List<StreakEnd> streakEnds = new List<StreakEnd>();
        }

        readonly SaveData _save;
        readonly IOnlineConnection _connection;
        Task<bool> _syncTask;
        string _uploaded; // fingerprint of what the cloud holds, as far as this phone knows; null until the first sync

        public StreakBackup(SaveData save, IOnlineConnection connection)
        {
            _save = save;
            _connection = connection;
            LocalProgress.EnsureLogs(_save);
        }

        static bool SignedIn => AuthenticationService.Instance != null && AuthenticationService.Instance.IsSignedIn;
        bool CanReach => _connection != null && _connection.IsOnline && SignedIn;

        /// <summary>
        /// Reads the cloud copy, folds it into this phone's save and uploads the result if this phone knew more.
        /// Returns true when the streak or the log on this phone changed (the menu should redraw).
        /// </summary>
        public Task<bool> SyncAsync()
        {
            if (_syncTask != null && !_syncTask.IsCompleted) return _syncTask;
            _syncTask = SyncInternalAsync();
            return _syncTask;
        }

        async Task<bool> SyncInternalAsync()
        {
            if (!CanReach) return false;

            Record cloud = null;
            try
            {
                var data = await CloudSaveService.Instance.Data.Player.LoadAsync(new HashSet<string> { CloudKey });
                if (data != null && data.TryGetValue(CloudKey, out var item) && item?.Value != null)
                    cloud = item.Value.GetAs<Record>();
            }
            catch (Exception e)
            {
                Debug.LogWarning("[StreakBackup] Cloud Save load failed: " + e.Message);
                return false;
            }

            int before = _save.Streak;
            bool changed = cloud != null && MergeInto(_save, cloud, LocalClock.Today);
            if (changed)
            {
                LocalProgress.Save(_save);
                Debug.Log($"[StreakBackup] Merged the cloud copy: streak {before} -> {_save.Streak}, last finished game {_save.LastPlayDate}.");
            }
            _uploaded = cloud == null ? Fingerprint(0, "", null, null) : Fingerprint(cloud.streak, cloud.lastPlayDay, cloud.days, cloud.streakEnds);
            await SaveIfChangedAsync();
            return changed;
        }

        /// <summary>Uploads the streak and log when they differ from the cloud copy. Does nothing before the first sync,
        /// so a phone that hasn't read the cloud yet can't overwrite it.</summary>
        public async Task SaveIfChangedAsync()
        {
            if (_uploaded == null || !CanReach) return;
            LocalProgress.EnsureLogs(_save);
            string now = Fingerprint(_save.Streak, _save.LastPlayDate, _save.PlayLog, _save.StreakEnds);
            if (now == _uploaded) return;

            try
            {
                DateTime utc = DateTime.UtcNow;
                var record = new Record
                {
                    streak = Math.Max(0, _save.Streak),
                    lastPlayDay = _save.LastPlayDate ?? "",
                    savedUtc = LocalProgress.Stamp(utc),
                    appVersion = Application.version,
                    offsetMin = (int)Math.Round(LocalClock.OffsetAt(utc).TotalMinutes),
                    unityOffsetMin = (int)Math.Round(LocalClock.UnityOffsetAt(utc).TotalMinutes),
                    days = new List<PlayDay>(_save.PlayLog),
                    streakEnds = new List<StreakEnd>(_save.StreakEnds),
                };
                await CloudSaveService.Instance.Data.Player.SaveAsync(new Dictionary<string, object> { { CloudKey, record } });
                _uploaded = now;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[StreakBackup] Cloud Save write failed: " + e.Message);
            }
        }

        // ── Merging ─────────────────────────────────────────────────────
        /// <summary>Folds a cloud copy into the save. Returns true when the save changed.</summary>
        public static bool MergeInto(SaveData save, Record cloud, DateTime todayLocal)
        {
            if (save == null || cloud == null) return false;
            bool changed = LocalProgress.NormalizeDailyState(save); // a streak that ran out on this phone is noted before the merge

            var (day, streak) = Combine(ParseDay(save.LastPlayDate), save.Streak, ParseDay(cloud.lastPlayDay), cloud.streak, todayLocal);
            string dayText = day.HasValue ? LocalProgress.FormatDay(day.Value) : save.LastPlayDate ?? "";
            if (streak != save.Streak || dayText != (save.LastPlayDate ?? ""))
            {
                save.Streak = streak;
                save.LastPlayDate = dayText;
                changed = true;
            }

            changed |= MergeDays(save.PlayLog, cloud.days);
            changed |= MergeEnds(save.StreakEnds, cloud.streakEnds);
            return changed;
        }

        /// <summary>
        /// Each side says "a streak of N days ending on day D", which is a run of days in a row. Two runs that touch
        /// or overlap are one run seen from two places, so the result covers both: a first game on a fresh install
        /// the day after the cloud's last day carries the cloud's streak on instead of restarting at 1, and days
        /// played offline on one phone join a streak that another phone, or a correction made in the dashboard, left
        /// in the cloud. With a day missing between them the later run stands alone. A run that ended before
        /// yesterday has run out. The day returned is the last finished game either side knows of.
        /// </summary>
        public static (DateTime? day, int streak) Combine(DateTime? dayA, int streakA, DateTime? dayB, int streakB, DateTime todayLocal)
        {
            DateTime yesterday = todayLocal.AddDays(-1);
            int a = dayA.HasValue ? Math.Max(0, streakA) : 0;
            int b = dayB.HasValue ? Math.Max(0, streakB) : 0;
            DateTime? latest = !dayA.HasValue ? dayB : !dayB.HasValue ? dayA : dayA.Value >= dayB.Value ? dayA : dayB;

            if (a > 0 && b > 0)
            {
                DateTime endA = dayA.Value, endB = dayB.Value;
                if (endA < endB) { (endA, endB) = (endB, endA); (a, b) = (b, a); } // A is the run that ends later
                DateTime startA = endA.AddDays(1 - a), startB = endB.AddDays(1 - b);
                if (startA <= endB.AddDays(1))
                {
                    DateTime start = startA < startB ? startA : startB;
                    a = (int)(endA - start).TotalDays + 1;
                }
                return endA >= yesterday ? (endA, a) : (latest, 0);
            }
            if (a > 0 && dayA.Value >= yesterday) return (dayA, a);
            if (b > 0 && dayB.Value >= yesterday) return (dayB, b);
            return (latest, 0);
        }

        static DateTime? ParseDay(string day) => LocalProgress.TryParseDay(day, out var parsed) ? parsed : (DateTime?)null;

        /// <summary>Adds the cloud's days to the local log; a day both have keeps the larger numbers. True if the local log changed.</summary>
        static bool MergeDays(List<PlayDay> local, List<PlayDay> cloud)
        {
            if (cloud == null || cloud.Count == 0) return false;
            string before = DaysPrint(local);
            foreach (var theirs in cloud)
            {
                if (theirs == null || string.IsNullOrEmpty(theirs.Day)) continue;
                var mine = local.Find(d => d != null && d.Day == theirs.Day);
                if (mine == null)
                {
                    local.Add(theirs);
                    continue;
                }
                mine.Games = Math.Max(mine.Games, theirs.Games);
                mine.Best = Math.Max(mine.Best, theirs.Best);
                if (!string.IsNullOrEmpty(theirs.FirstUtc) && (string.IsNullOrEmpty(mine.FirstUtc) || string.CompareOrdinal(theirs.FirstUtc, mine.FirstUtc) < 0))
                    mine.FirstUtc = theirs.FirstUtc;
                if (string.CompareOrdinal(theirs.LastUtc ?? "", mine.LastUtc ?? "") > 0)
                {
                    mine.LastUtc = theirs.LastUtc;
                    mine.OffsetMin = theirs.OffsetMin;
                    mine.UnityOffsetMin = theirs.UnityOffsetMin;
                    mine.Streak = theirs.Streak;
                }
            }
            LocalProgress.TrimPlayLog(local);
            return DaysPrint(local) != before;
        }

        static bool MergeEnds(List<StreakEnd> local, List<StreakEnd> cloud)
        {
            if (cloud == null || cloud.Count == 0) return false;
            string before = EndsPrint(local);
            foreach (var theirs in cloud)
                if (theirs != null && !local.Exists(e => e != null && e.SeenUtc == theirs.SeenUtc && e.Was == theirs.Was))
                    local.Add(theirs);
            LocalProgress.TrimStreakEnds(local);
            return EndsPrint(local) != before;
        }

        // ── Comparing ───────────────────────────────────────────────────
        static string Fingerprint(int streak, string day, List<PlayDay> days, List<StreakEnd> ends) =>
            $"{Math.Max(0, streak)}|{day}|{DaysPrint(days)}|{EndsPrint(ends)}";

        static string DaysPrint(List<PlayDay> days)
        {
            if (days == null) return "";
            var text = new StringBuilder();
            foreach (var d in days)
                if (d != null) text.Append(d.Day).Append(':').Append(d.Games).Append(':').Append(d.Best).Append(':')
                    .Append(d.FirstUtc).Append(':').Append(d.LastUtc).Append(':').Append(d.Streak).Append(';');
            return text.ToString();
        }

        static string EndsPrint(List<StreakEnd> ends)
        {
            if (ends == null) return "";
            var text = new StringBuilder();
            foreach (var e in ends)
                if (e != null) text.Append(e.SeenUtc).Append(':').Append(e.Was).Append(';');
            return text.ToString();
        }
    }
}
