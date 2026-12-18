using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

namespace StackSurge.Meta
{
    /// <summary>A local day on which the player finished at least one game (see <see cref="SaveData.PlayLog"/>).</summary>
    [Serializable]
    public class PlayDay
    {
        public string Day = "";      // the phone's local day, yyyy-MM-dd
        public int Games;            // games finished that day
        public int Best;             // the best score among them
        public string FirstUtc = ""; // when the first and the last of them ended, in UTC
        public string LastUtc = "";
        public int OffsetMin;        // the phone's offset from UTC at the last one, in minutes
        public int UnityOffsetMin;   // what Unity took it to be; differs only where Unity gets the phone's local time wrong
        public int Streak;           // the streak after the last one
    }

    /// <summary>A streak that ran out (see <see cref="SaveData.StreakEnds"/>).</summary>
    [Serializable]
    public class StreakEnd
    {
        public string SeenUtc = "";     // when the game noticed, in UTC
        public string SeenDay = "";     // the phone's local day at that moment
        public string LastPlayDay = ""; // the local day of the last finished game before it
        public int Was;                 // how long the streak was
        public int OffsetMin;
        public int UnityOffsetMin;
    }

    [Serializable]
    public class SaveData
    {
        public int AllTimeHigh;
        public string DailyDate = "";
        public int DailyBest;
        public string LastPlayDate = "";
        public int Streak;
        public int[] ChallengeBits = Array.Empty<int>();

        /// <summary>Granular progress values parallel to ChallengeBits (e.g. current score towards target).</summary>
        public int[] ChallengeProgress = Array.Empty<int>();

        /// <summary>ISO date of when the current challenge set was fetched; used to detect daily rotation.</summary>
        public string ChallengeSetDate = "";

        /// <summary>Ids of the challenge set the progress above belongs to (a different set starts fresh).</summary>
        public string ChallengeSetIds = "";

        /// <summary>Claimed flags parallel to ChallengeBits, kept locally so an offline claim can't be repeated.</summary>
        public bool[] ChallengeClaimed = Array.Empty<bool>();

        /// <summary>The ChallengeSetDate whose finish-all-three bonus was already added.</summary>
        public string ChallengeBonusDate = "";

        /// <summary>Local day (yyyy-MM-dd) the last 7-day streak reward was added, so it's given once per milestone.</summary>
        public string StreakRewardDate = "";

        /// <summary>Unclaimed reward points to apply at the start of the next run.</summary>
        public int PendingRewardPoints;

        /// <summary>Display name chosen by the player, synced to UGS Authentication.</summary>
        public string PlayerDisplayName = "";

        /// <summary>True if the user has completed or skipped the interactive tutorial.</summary>
        public bool TutorialCompleted;

        /// <summary>
        /// The best score not yet on every leaderboard: kept from the moment a game ends until all three boards have it,
        /// so a game closed mid-send, or played offline, still sends it on the next sign-in. -1 means none.
        /// </summary>
        public int PendingLeaderboardScore = -1;
        /// <summary>When that score was made (UTC ticks), so a late send skips a daily or weekly board that has reset
        /// since. 0 when unknown (queued by an older version): it then goes to the all-time board only.</summary>
        public long PendingLeaderboardScoreTicks;
        public string PendingPlayerName = "";      // a name changed while offline, sent on the next sign-in

        // ── Notification Settings & State ──────────────────────────────
        public bool NotifyLeaderboardDrops = true;
        public bool NotifyFriendActivity = true;
        public bool NotifyReminders = true;
        // Per-scope last known ranks (-1 = never seen)
        public int LastKnownRankDaily = -1;
        public int LastKnownRankWeekly = -1;
        public int LastKnownRankAllTime = -1;
        // Period the daily/weekly rank was recorded in, so a board reset is not mistaken for a drop.
        public string LastKnownRankDailyPeriod = "";
        public string LastKnownRankWeeklyPeriod = "";

        // ── Streak & Reminder State ────────────────────────────────────
        /// <summary>
        /// How LastPlayDate is interpreted: 0 = legacy UTC date (old saves), 1 = the local date as Unity reported it,
        /// 2 = the local date on the phone's own clock (<see cref="LocalClock"/>). Moved up to 2 on the first streak
        /// normalize/update (see LocalProgress.MigrateStreakDay).
        /// </summary>
        public int StreakDayMode;
        /// <summary>One entry per local day with a finished game, oldest first, the last 60 such days. Backed up with
        /// the streak (see StreakBackup), so a player's days can be checked when they say a streak ended wrongly.</summary>
        public List<PlayDay> PlayLog = new List<PlayDay>();
        /// <summary>The last few times a streak ran out, oldest first.</summary>
        public List<StreakEnd> StreakEnds = new List<StreakEnd>();
        /// <summary>Completed runs per local hour of day (24 buckets). The busiest hour times the reminders.</summary>
        public int[] PlayHourHistogram = new int[24];

        // ── Push Permission Soft Prompt ────────────────────────────────
        /// <summary>How many times the in-game "turn on notifications" prompt was shown (max 2).</summary>
        public int PushAskCount;
        /// <summary>ISO-8601 UTC time the prompt was last shown ("" = never).</summary>
        public string LastPushAskUtc = "";
        /// <summary>Local day (yyyy-MM-dd) the one late "streak on the line" nudge was armed for, so leaving the app
        /// repeatedly that evening doesn't re-arm it every time.</summary>
        public string LastLateStreakNudgeDay = "";

        // ── Social Settings ────────────────────────────────────────────
        /// <summary>When false, other players cannot send this player friend requests (published to Cloud Save public data).</summary>
        public bool AllowFriendRequests = true;

        // ── Privacy ────────────────────────────────────────────────────
        /// <summary>Unity Analytics consent: 0 = not asked yet, 1 = allowed, -1 = declined (see AnalyticsConsent).</summary>
        public int AnalyticsConsent = 0;

        // ── Achievements ───────────────────────────────────────────────
        /// <summary>Lifetime totals, earned tiers and the badge on show (see AchievementService).</summary>
        public AchievementProgress Achievements = new AchievementProgress();
    }

    public static class LocalProgress
    {
        const string FileName = "stack_surge_save.json";

        static string Path => System.IO.Path.Combine(Application.persistentDataPath, FileName);

        static string BackupPath => Path + ".bak";
        static string TempPath => Path + ".tmp";

        /// <summary>
        /// Reads the save. If the file can't be read (cut short by a kill or power loss on a version that wrote it in
        /// place, or damaged), the backup copy from the save before it is used instead of starting from nothing.
        /// </summary>
        public static SaveData Load()
        {
            SaveData d = TryRead(Path);
            if (d == null && (d = TryRead(BackupPath)) != null)
            {
                Debug.LogWarning("[LocalProgress] The save file couldn't be read; continuing from the backup copy.");
                // The unreadable file goes first, so the save below can't move it over the good backup.
                try { if (File.Exists(Path)) File.Delete(Path); }
                catch (Exception e) { Debug.LogWarning("[LocalProgress] Removing the unreadable save failed: " + e.Message); }
                NormalizeDailyState(d);
                Save(d);
                return d;
            }
            if (d == null) return new SaveData();

            // Persist a one-time streak migration right away so a crash cannot replay it differently.
            if (NormalizeDailyState(d)) Save(d);
            return d;
        }

        static SaveData TryRead(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string json = File.ReadAllText(path);
                return string.IsNullOrWhiteSpace(json) ? null : JsonUtility.FromJson<SaveData>(json);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[LocalProgress] Reading {System.IO.Path.GetFileName(path)} failed: {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// Brings a loaded (or long-lived) save up to date with the clock: clears a DailyBest from a past UTC day
        /// and zeroes a streak that has already lapsed, so the menu and the reminder scheduler never show a dead streak.
        /// Returns true if the streak state changed and should be saved.
        /// </summary>
        public static bool NormalizeDailyState(SaveData data)
        {
            if (data == null) return false;

            var today = DateTime.UtcNow.Date;
            string todayStr = today.ToString("yyyy-MM-dd");

            if (string.IsNullOrWhiteSpace(data.DailyDate) || data.DailyDate != todayStr)
                data.DailyBest = 0;

            EnsurePlayHourHistogram(data);
            EnsureLogs(data);
            return NormalizeStreak(data, LocalClock.Today);
        }

        /// <summary>
        /// Writes the save beside the old one and swaps it in whole, so a kill or power cut mid-write leaves the last
        /// good file in place. The file it replaces stays as the backup copy that <see cref="Load"/> falls back to.
        /// </summary>
        public static void Save(SaveData data)
        {
            try
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(JsonUtility.ToJson(data, true));
                using (var stream = new FileStream(TempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true); // on disk before the swap
                }

                if (File.Exists(Path))
                {
                    try
                    {
                        File.Replace(TempPath, Path, BackupPath); // old save -> backup, new file -> save
                        return;
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning("[LocalProgress] Swapping the save in failed, copying instead: " + e.Message);
                    }
                    if (File.Exists(Path))
                    {
                        File.Copy(Path, BackupPath, true);
                        File.Delete(Path);
                    }
                }
                File.Move(TempPath, Path);
            }
            catch (Exception e)
            {
                Debug.LogWarning("Save failed: " + e.Message);
            }
        }

        /// <summary>Saves a finished game (game over): its score, the streak and the play log. A game ended from the
        /// pause menu never gets here, so it leaves no trace in any of them.</summary>
        public static void RegisterRunEnd(int score, SaveData data)
        {
            // The daily leaderboard best stays on UTC days (matches the server board); the streak uses local days.
            DateTime nowUtc = DateTime.UtcNow;
            string todayStr = nowUtc.Date.ToString("yyyy-MM-dd");

            if (score > data.AllTimeHigh) data.AllTimeHigh = score;

            if (data.DailyDate != todayStr)
            {
                data.DailyDate = todayStr;
                data.DailyBest = score;
            }
            else if (score > data.DailyBest)
            {
                data.DailyBest = score;
            }

            DateTime todayLocal = LocalClock.FromUtc(nowUtc).Date;
            UpdateStreak(data, todayLocal);
            LogFinishedGame(data, score, nowUtc, todayLocal);
            Save(data);
        }

        // ── Streak (local days) ─────────────────────────────────────────
        static void UpdateStreak(SaveData data, DateTime todayLocal)
        {
            MigrateStreakDay(data, todayLocal);
            string todayStr = FormatDay(todayLocal);

            if (!TryParseDay(data.LastPlayDate, out var lastDay))
            {
                // First run ever (or an unreadable date): start counting, keeping any streak we can't disprove.
                if (data.Streak <= 0) data.Streak = 1;
                data.LastPlayDate = todayStr;
                return;
            }

            if (lastDay == todayLocal)
            {
                if (data.Streak <= 0) data.Streak = 1;
                return;
            }

            if (lastDay == todayLocal.AddDays(-1) && data.Streak > 0)
                data.Streak++;
            else if (lastDay < todayLocal)
            {
                if (data.Streak > 0) LogStreakEnd(data, todayLocal); // normally NormalizeStreak has noted it already
                data.Streak = 1;
            }
            else if (data.Streak <= 0)
                data.Streak = 1; // last play is "in the future" (clock or time zone moved back): keep the streak

            data.LastPlayDate = todayStr;
        }

        /// <summary>Zeroes a streak whose last local play day is before yesterday. Returns true if anything changed.</summary>
        static bool NormalizeStreak(SaveData data, DateTime todayLocal)
        {
            bool changed = MigrateStreakDay(data, todayLocal);

            if (data.Streak > 0 && TryParseDay(data.LastPlayDate, out var lastDay) && lastDay < todayLocal.AddDays(-1))
            {
                LogStreakEnd(data, todayLocal);
                data.Streak = 0; // LastPlayDate is kept; the next run restarts the streak at 1
                changed = true;
            }
            return changed;
        }

        /// <summary>
        /// LastPlayDate has been counted on three clocks. Old saves stored a UTC date. Later ones stored the local
        /// date as Unity reported it, which on a phone where Unity can't read the time zone is a UTC date as well.
        /// Now it is the local date on the phone's own clock. A date from another clock can be a day off in either
        /// direction, so the first time such a save is seen we are lenient exactly once: a last play up to 2 local
        /// days ago still counts as alive (re-anchored to yesterday), and a date ahead of today is treated as today.
        /// A save whose days already matched the phone's clock is only marked as moved over.
        /// </summary>
        static bool MigrateStreakDay(SaveData data, DateTime todayLocal)
        {
            if (data.StreakDayMode == StreakDayModeDeviceClock) return false;
            bool otherClock = data.StreakDayMode == StreakDayModeLegacyUtc || LocalClock.UnityDisagrees;
            data.StreakDayMode = StreakDayModeDeviceClock;

            if (otherClock && data.Streak > 0 && TryParseDay(data.LastPlayDate, out var lastDay))
            {
                int gapDays = (int)(todayLocal - lastDay).TotalDays;
                if (gapDays < 0)
                    data.LastPlayDate = FormatDay(todayLocal);
                else if (gapDays == 2)
                    data.LastPlayDate = FormatDay(todayLocal.AddDays(-1));
                else if (gapDays == 0 && LocalClock.Offset < TimeSpan.Zero)
                    // West of UTC an evening run is stored under the next UTC day, so "today" may really be
                    // yesterday's local play. Re-anchor to yesterday so today's run still advances the streak
                    // (lenient: a morning player may gain one day once, nobody loses one).
                    data.LastPlayDate = FormatDay(todayLocal.AddDays(-1));
            }
            return true;
        }

        public const int StreakDayModeLegacyUtc = 0;
        public const int StreakDayModeLocal = 1;       // local days as Unity reported them
        public const int StreakDayModeDeviceClock = 2; // local days on the phone's own clock

        // ── Play log ────────────────────────────────────────────────────
        public const int PlayLogDays = 60;
        public const int StreakEndsKept = 10;

        /// <summary>Old saves have neither list (JsonUtility leaves them null).</summary>
        public static void EnsureLogs(SaveData data)
        {
            if (data == null) return;
            if (data.PlayLog == null) data.PlayLog = new List<PlayDay>();
            if (data.StreakEnds == null) data.StreakEnds = new List<StreakEnd>();
        }

        /// <summary>UTC time as text ("2026-12-18T23:41:05Z"), readable in the Cloud Save dashboard and sortable.</summary>
        public static string Stamp(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        static void LogFinishedGame(SaveData data, int score, DateTime nowUtc, DateTime todayLocal)
        {
            EnsureLogs(data);
            string day = FormatDay(todayLocal);
            PlayDay entry = data.PlayLog.Find(d => d != null && d.Day == day);
            if (entry == null)
            {
                entry = new PlayDay { Day = day, FirstUtc = Stamp(nowUtc) };
                data.PlayLog.Add(entry);
                TrimPlayLog(data.PlayLog);
            }
            entry.Games++;
            entry.Best = Math.Max(entry.Best, score);
            entry.LastUtc = Stamp(nowUtc);
            entry.OffsetMin = (int)Math.Round(LocalClock.OffsetAt(nowUtc).TotalMinutes);
            entry.UnityOffsetMin = (int)Math.Round(LocalClock.UnityOffsetAt(nowUtc).TotalMinutes);
            entry.Streak = data.Streak;
        }

        /// <summary>Oldest day first, and no more than <see cref="PlayLogDays"/> of them.</summary>
        public static void TrimPlayLog(List<PlayDay> log)
        {
            log.RemoveAll(d => d == null || string.IsNullOrEmpty(d.Day));
            log.Sort((a, b) => string.CompareOrdinal(a.Day, b.Day));
            if (log.Count > PlayLogDays) log.RemoveRange(0, log.Count - PlayLogDays);
        }

        static void LogStreakEnd(SaveData data, DateTime todayLocal)
        {
            EnsureLogs(data);
            DateTime nowUtc = DateTime.UtcNow;
            data.StreakEnds.Add(new StreakEnd
            {
                SeenUtc = Stamp(nowUtc),
                SeenDay = FormatDay(todayLocal),
                LastPlayDay = data.LastPlayDate ?? "",
                Was = data.Streak,
                OffsetMin = (int)Math.Round(LocalClock.OffsetAt(nowUtc).TotalMinutes),
                UnityOffsetMin = (int)Math.Round(LocalClock.UnityOffsetAt(nowUtc).TotalMinutes),
            });
            TrimStreakEnds(data.StreakEnds);
        }

        public static void TrimStreakEnds(List<StreakEnd> ends)
        {
            ends.RemoveAll(e => e == null);
            ends.Sort((a, b) => string.CompareOrdinal(a.SeenUtc, b.SeenUtc));
            if (ends.Count > StreakEndsKept) ends.RemoveRange(0, ends.Count - StreakEndsKept);
        }

        /// <summary>
        /// When the streak runs out if no game is finished before then: the end of the local day after the last
        /// completed run, as a UTC time, so another phone in any time zone can tell whether it is still alive.
        /// Null when there is no streak.
        /// </summary>
        public static DateTime? StreakEndsUtc(SaveData data)
        {
            if (data == null || data.Streak <= 0 || !TryParseDay(data.LastPlayDate, out var lastDay)) return null;
            return LocalClock.ToUtc(lastDay.AddDays(2));
        }

        /// <summary>Local calendar day of the last completed run, if known.</summary>
        public static bool TryGetLastPlayDay(SaveData data, out DateTime lastPlayLocal)
        {
            lastPlayLocal = default;
            return data != null && TryParseDay(data.LastPlayDate, out lastPlayLocal);
        }

        public static string FormatDay(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        public static bool TryParseDay(string value, out DateTime day)
        {
            day = default;
            if (string.IsNullOrWhiteSpace(value)) return false;
            if (DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day)
                || DateTime.TryParse(value, out day))
            {
                day = day.Date;
                return true;
            }
            return false;
        }

        // ── Play-hour histogram ─────────────────────────────────────────
        const int HistogramBuckets = 24;
        const int HistogramDecayAt = 500; // halve all buckets past this so recent habits win over old ones

        /// <summary>Old saves have no histogram (null or empty after JsonUtility); give them a zeroed one.</summary>
        public static void EnsurePlayHourHistogram(SaveData data)
        {
            if (data == null) return;
            if (data.PlayHourHistogram != null && data.PlayHourHistogram.Length == HistogramBuckets) return;

            var fixedUp = new int[HistogramBuckets];
            if (data.PlayHourHistogram != null)
                Array.Copy(data.PlayHourHistogram, fixedUp, Math.Min(data.PlayHourHistogram.Length, HistogramBuckets));
            data.PlayHourHistogram = fixedUp;
        }

        /// <summary>Counts one completed run at the given local hour (0-23). Does not save.</summary>
        public static void RecordPlayHour(SaveData data, int localHour)
        {
            if (data == null || localHour < 0 || localHour >= HistogramBuckets) return;
            EnsurePlayHourHistogram(data);

            int[] h = data.PlayHourHistogram;
            if (++h[localHour] >= HistogramDecayAt)
            {
                for (int i = 0; i < h.Length; i++) h[i] /= 2;
            }
        }

        /// <summary>Total completed runs recorded in the histogram (runs before this feature shipped are not counted).</summary>
        public static int RecordedRunCount(SaveData data)
        {
            if (data?.PlayHourHistogram == null) return 0;
            int sum = 0;
            foreach (int c in data.PlayHourHistogram) sum += Math.Max(0, c);
            return sum;
        }
    }

    /// <summary>
    /// Every 7th day in a row (day 7, 14, 21...) the run that ends that day adds bonus points to the next run, once.
    /// The bonus grows each week of the streak: 3,000 on day 7, 5,000 on day 14, 7,000 on day 21... up to 10,000.
    /// </summary>
    public static class StreakReward
    {
        public const int Days = 7;
        public const int FirstWeekPoints = 3000;
        public const int ExtraPerWeek = 2000;
        public const int MaxPoints = 10000;

        /// <summary>Bonus for reaching the given week of a streak (1 = day 7, 2 = day 14...).</summary>
        public static int PointsForWeek(int week) =>
            week <= 0 ? 0 : Mathf.Min(FirstWeekPoints + ExtraPerWeek * (week - 1), MaxPoints);

        /// <summary>The bonus of the next milestone this streak reaches (today's, on a 7th day).</summary>
        public static int NextPoints(int streak) => PointsForWeek((Mathf.Max(1, streak) + Days - 1) / Days);

        /// <summary>Call after <see cref="LocalProgress.RegisterRunEnd"/>. Returns true when this run earned it.</summary>
        public static bool TryGrant(SaveData data, ChallengeProvider provider)
        {
            if (data == null || provider == null || data.Streak <= 0 || data.Streak % Days != 0) return false;
            string today = LocalProgress.FormatDay(LocalClock.Today);
            if (data.StreakRewardDate == today) return false;
            data.StreakRewardDate = today;
            provider.AddBonusPoints(PointsForWeek(data.Streak / Days)); // also saves
            return true;
        }

        /// <summary>Where today sits in the current run of 7: 1-7 (7 = reward day), or 0 with no streak.</summary>
        public static int DayInCycle(int streak) => streak <= 0 ? 0 : (streak - 1) % Days + 1;
    }
}
