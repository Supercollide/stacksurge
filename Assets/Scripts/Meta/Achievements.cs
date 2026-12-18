using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Unity.Services.Authentication;
using Unity.Services.CloudSave;
using UnityEngine;

namespace StackSurge.Meta
{
    /// <summary>Highest tier earned for one achievement, as a tier of six: what app versions before ten tiers read.</summary>
    [Serializable]
    public struct EarnedTier
    {
        public string Key;
        public int Tier;
    }

    /// <summary>Highest badge earned for one achievement, by its picture (the art pack's step, 1-12), so a later change
    /// to the goals or the number of tiers never shows a smaller badge.</summary>
    [Serializable]
    public struct EarnedStep
    {
        public string Key;
        public int Step;
    }

    /// <summary>
    /// Lifetime totals and records the achievements count, the tiers earned and the badge on show.
    /// Kept in the local save and in Cloud Save, so a reinstall (or a linked account on a new phone) gets it back.
    /// </summary>
    [Serializable]
    public class AchievementProgress
    {
        public int Runs;
        public int RowClears;
        public int PerfectClears;
        public int Bombs;  // still counted with no achievement listed, so one can come back with everyone's totals
        public int Combos; // clears made within 3 seconds of the one before
        public int DailyAllDoneDays;  // days on which all of that day's challenges were completed
        public string LastAllDoneDay = ""; // the latest of those days (UTC, yyyy-MM-dd), so a day counts once
        public int BestChain;
        public int BestStreak;
        public int BestScore;
        public int BestRunSeconds; // the longest run, in whole seconds
        // Counted for achievements Remote Config may add later.
        public int ChainsMade;     // chains of 2 or more clears
        public int SecondsPlayed;  // every run's length added up
        public long TotalPoints;   // every run's score added up
        public int DaysPlayed;     // days with at least one finished run
        public string LastPlayedDay = ""; // the latest of those days (the save's local yyyy-MM-dd), so a day counts once

        /// <summary>When each record was set (UTC ticks). 0 when unknown: a record carried over from before achievements.</summary>
        public long BestChainTicks;
        public long BestStreakTicks;
        public long BestScoreTicks;
        public long BestRunTicks;

        /// <summary>Each achievement's tier as last recorded, by picture. The tier shown always comes from the numbers;
        /// this only tells which tiers are new, so they get the "New badge" toast.</summary>
        public List<EarnedStep> EarnedSteps = new List<EarnedStep>();
        /// <summary>The same as tiers of six, kept up to date for older app versions signed in to the same account.</summary>
        public List<EarnedTier> Earned = new List<EarnedTier>();

        /// <summary>Key of the achievement whose badge is on the profile. "" before any badge, <see cref="AchievementCatalog.HiddenBadge"/> when the player hid it.</summary>
        public string ShownBadge = "";
        /// <summary>When ShownBadge last changed (UTC ticks), so the newer choice wins when two devices are merged.</summary>
        public long ShownBadgeTicks;

        /// <summary>1 once the records the game kept before achievements existed (best score, streak, runs) were counted.</summary>
        public int Seeded;
    }

    /// <summary>
    /// Counts what the achievements need, records new tiers, and keeps the progress in Cloud Save. The badge on show is
    /// published with the public social preferences (see <see cref="FriendsService.PublishSocialPrefsAsync"/>).
    /// </summary>
    public class AchievementService
    {
        public const string CloudKey = "achievements";

        readonly SaveData _save;
        readonly IOnlineConnection _connection;
        Task _syncTask;
        string _announcedBadge;    // the public badge as of the last PublicBadgeChanged (or launch)
        bool _choiceUnsaved;       // the player picked a badge; saved and published once the screen closes

        /// <summary>Raised when the badge other players see changes (a new choice, or the shown one went up a tier).</summary>
        public event Action PublicBadgeChanged;
        /// <summary>Raised after progress or the chosen badge changed, so open screens can redraw.</summary>
        public event Action Changed;

        public AchievementProgress Progress => _save.Achievements;

        public AchievementService(SaveData save, IOnlineConnection connection)
        {
            _save = save;
            _connection = connection;
            Ensure(_save);
            SeedFromOldSave();
            _announcedBadge = AchievementCatalog.PublicBadge(Progress);
            if (_connection != null) _connection.WentOnline += () => _ = SyncAsync();
        }

        /// <summary>Old saves have no achievements object (JsonUtility leaves it null); give them an empty one.</summary>
        public static void Ensure(SaveData save)
        {
            if (save == null) return;
            if (save.Achievements == null) save.Achievements = new AchievementProgress();
            if (save.Achievements.Earned == null) save.Achievements.Earned = new List<EarnedTier>();
            if (save.Achievements.EarnedSteps == null) save.Achievements.EarnedSteps = new List<EarnedStep>();
            if (save.Achievements.LastPlayedDay == null) save.Achievements.LastPlayedDay = "";
            if (save.Achievements.ShownBadge == null) save.Achievements.ShownBadge = "";
            if (save.Achievements.LastAllDoneDay == null) save.Achievements.LastAllDoneDay = "";
        }

        /// <summary>
        /// Players who played before achievements existed keep their best score and streak, and the runs the
        /// play-hour histogram counted (an undercount: it halves itself past 500). The other totals start at zero.
        /// </summary>
        void SeedFromOldSave()
        {
            var p = Progress;
            // The save from before has the last day all three challenges were done: the day of the all-done bonus.
            // Outside the Seeded check, because test builds counted single challenges here before.
            if (p.DailyAllDoneDays == 0 && !string.IsNullOrEmpty(_save.ChallengeBonusDate))
            {
                p.DailyAllDoneDays = 1;
                p.LastAllDoneDay = _save.ChallengeBonusDate;
                LocalProgress.Save(_save);
            }
            if (p.Seeded != 0) return;
            p.Seeded = 1;
            p.BestScore = Mathf.Max(p.BestScore, _save.AllTimeHigh);
            if (_save.Streak > p.BestStreak)
            {
                // The streak last went up on the last day played, which the save does keep.
                p.BestStreak = _save.Streak;
                if (DateTime.TryParseExact(_save.LastPlayDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    p.BestStreakTicks = LocalClock.ToUtc(day.AddHours(12)).Ticks;
            }
            p.Runs = Mathf.Max(p.Runs, LocalProgress.RecordedRunCount(_save));
            LocalProgress.Save(_save);
        }

        public int TierOf(AchievementDef def) => AchievementCatalog.TierOf(Progress, def);

        // ── Counting ────────────────────────────────────────────────────
        /// <summary>
        /// Adds a finished run (call after <see cref="LocalProgress.RegisterRunEnd"/>, so the streak is today's).
        /// Returns the tiers this earned, best first.
        /// </summary>
        public List<(AchievementDef def, int tier)> RecordRun(RunStats run)
        {
            var p = Progress;
            if (run.Completed) p.Runs++; // like the streak, Runs played counts completed games only
            p.RowClears += Mathf.Max(0, run.RowsCleared);
            p.PerfectClears += Mathf.Max(0, run.PerfectClears);
            p.Bombs += Mathf.Max(0, run.Bombs);
            p.Combos += Mathf.Max(0, run.Combos);
            p.ChainsMade += Mathf.Max(0, run.ChainsMade);
            p.SecondsPlayed += Mathf.Max(0, Mathf.FloorToInt(run.SecondsAlive));
            p.TotalPoints += Math.Max(0, run.Score);
            string day = _save.LastPlayDate ?? ""; // today, set by RegisterRunEnd
            if (day.Length > 0 && string.CompareOrdinal(day, p.LastPlayedDay ?? "") > 0)
            {
                p.DaysPlayed++;
                p.LastPlayedDay = day;
            }
            long now = DateTime.UtcNow.Ticks;
            if (run.LongestChain > p.BestChain) { p.BestChain = run.LongestChain; p.BestChainTicks = now; }
            int seconds = Mathf.FloorToInt(run.SecondsAlive);
            if (seconds > p.BestRunSeconds) { p.BestRunSeconds = seconds; p.BestRunTicks = now; }
            int score = Mathf.Max(run.Score, _save.AllTimeHigh);
            if (score > p.BestScore) { p.BestScore = score; p.BestScoreTicks = now; }
            if (_save.Streak > p.BestStreak) { p.BestStreak = _save.Streak; p.BestStreakTicks = now; }
            return Commit();
        }

        /// <summary>The streak changed outside a run (the cloud copy carried it on): the Longest streak record follows.</summary>
        public List<(AchievementDef def, int tier)> NoteStreak()
        {
            var p = Progress;
            if (_save.Streak <= p.BestStreak) return new List<(AchievementDef def, int tier)>();
            p.BestStreak = _save.Streak;
            p.BestStreakTicks = DateTime.UtcNow.Ticks;
            return Commit();
        }

        /// <summary>
        /// All of a day's challenges are done (<paramref name="day"/>: the UTC day of the set). A day counts once, even if
        /// Remote Config swaps in a new set that day and the player finishes that one too.
        /// </summary>
        public List<(AchievementDef def, int tier)> RecordAllChallengesDone(string day)
        {
            var p = Progress;
            if (string.IsNullOrEmpty(day) || string.CompareOrdinal(day, p.LastAllDoneDay ?? "") <= 0)
                return new List<(AchievementDef def, int tier)>();
            p.DailyAllDoneDays++;
            p.LastAllDoneDay = day;
            return Commit();
        }

        /// <summary>Brings the save in line with what the numbers reach (first launch, merged cloud data, a new list of goals).</summary>
        public List<(AchievementDef def, int tier)> CheckNewTiers() => Commit();

        /// <summary>Records each achievement's tier as the numbers reach it now and returns the ones that went up.
        /// A tier that went down (a goal was raised) is recorded too, so reaching it again counts as new.</summary>
        List<(AchievementDef def, int tier)> Commit()
        {
            var earned = new List<(AchievementDef, int)>();
            var p = Progress;
            foreach (var def in AchievementCatalog.All)
            {
                int stored = AchievementCatalog.StoredTier(p, def.Key);
                int reached = def.TierForValue(def.Value(p));
                if (reached == stored) continue;
                AchievementCatalog.SetStoredTier(p, def.Key, reached);
                if (reached > stored) earned.Add((def, reached));
            }

            // The first badge goes on the profile by itself; after that the player chooses. A badge whose achievement
            // was taken out of the list counts as none chosen, so the next one earned takes its place.
            bool noneShown = string.IsNullOrEmpty(p.ShownBadge)
                || (p.ShownBadge != AchievementCatalog.HiddenBadge && AchievementCatalog.Find(p.ShownBadge) == null);
            if (earned.Count > 0 && noneShown)
            {
                var best = earned[0];
                foreach (var e in earned) if (e.Item2 > best.Item2) best = e;
                p.ShownBadge = best.Item1.Key;
                p.ShownBadgeTicks = DateTime.UtcNow.Ticks;
            }

            earned.Sort((a, b) => b.Item2.CompareTo(a.Item2));
            LocalProgress.Save(_save);
            RaiseChanged();
            AnnounceBadgeIfChanged();
            return earned;
        }

        // ── The badge on show ───────────────────────────────────────────
        /// <summary>
        /// Shows this achievement's badge on the profile, or hides the badge when key is null. Saved on the device at
        /// once; the cloud copy and what other players see update in <see cref="FlushBadgeChoice"/>, so trying a few
        /// badges in a row costs one upload.
        /// </summary>
        public void SetShownBadge(string key)
        {
            var def = AchievementCatalog.Find(key);
            if (def != null && TierOf(def) == 0) return; // not earned yet
            string value = def != null ? def.Key : AchievementCatalog.HiddenBadge;
            if (Progress.ShownBadge == value) return;

            Progress.ShownBadge = value;
            Progress.ShownBadgeTicks = DateTime.UtcNow.Ticks;
            LocalProgress.Save(_save);
            _choiceUnsaved = true;
            RaiseChanged();
        }

        /// <summary>Call when the Achievements screen closes: uploads and publishes a badge choice made there.</summary>
        public void FlushBadgeChoice()
        {
            if (!_choiceUnsaved) return;
            _choiceUnsaved = false;
            AnnounceBadgeIfChanged();
            _ = SaveAsync();
        }

        void RaiseChanged()
        {
            try { Changed?.Invoke(); }
            catch (Exception e) { Debug.LogWarning("[AchievementService] Changed handler failed: " + e.Message); }
        }

        void AnnounceBadgeIfChanged()
        {
            string badge = AchievementCatalog.PublicBadge(Progress);
            if (badge == _announcedBadge) return;
            _announcedBadge = badge;
            try { PublicBadgeChanged?.Invoke(); }
            catch (Exception e) { Debug.LogWarning("[AchievementService] PublicBadgeChanged handler failed: " + e.Message); }
        }

        // ── Cloud Save ──────────────────────────────────────────────────
        static bool SignedIn => AuthenticationService.Instance != null && AuthenticationService.Instance.IsSignedIn;

        /// <summary>
        /// Loads the cloud copy, keeps the higher of each number (so neither a reinstall nor offline play loses
        /// anything), and uploads the result when this device was ahead. Tiers the merge added are in
        /// <see cref="CloudMergeEarned"/> afterwards.
        /// </summary>
        /// <summary>
        /// The badge on the profile of whoever is signed in, from their Cloud Save copy ("chain@6", or "" for none or
        /// on failure). For the switch dialog's look at the other player; this phone's own progress isn't touched.
        /// </summary>
        public static async Task<string> LoadSignedInPublicBadgeAsync()
        {
            try
            {
                var data = await CloudSaveService.Instance.Data.Player.LoadAsync(new HashSet<string> { CloudKey });
                if (!data.TryGetValue(CloudKey, out var item)) return "";
                var progress = JsonUtility.FromJson<AchievementProgress>(item.Value.GetAs<string>());
                if (progress == null) return "";
                if (progress.Earned == null) progress.Earned = new List<EarnedTier>();
                if (progress.EarnedSteps == null) progress.EarnedSteps = new List<EarnedStep>();
                return AchievementCatalog.PublicBadge(progress) ?? "";
            }
            catch (Exception e)
            {
                Debug.LogWarning("[AchievementService] Couldn't load the signed-in player's badge: " + e.Message);
                return "";
            }
        }

        public Task SyncAsync()
        {
            if (_syncTask != null && !_syncTask.IsCompleted) return _syncTask;
            _syncTask = SyncInternalAsync();
            return _syncTask;
        }

        async Task SyncInternalAsync()
        {
            if (_connection == null || !_connection.IsOnline || !SignedIn) return;

            AchievementProgress cloud = null;
            try
            {
                var data = await CloudSaveService.Instance.Data.Player.LoadAsync(new HashSet<string> { CloudKey });
                if (data.TryGetValue(CloudKey, out var item))
                    cloud = JsonUtility.FromJson<AchievementProgress>(item.Value.GetAs<string>());
            }
            catch (Exception e)
            {
                Debug.LogWarning("[AchievementService] Cloud Save load failed: " + e.Message);
                return;
            }

            bool localAhead = cloud == null || Merge(Progress, cloud);
            LocalProgress.Save(_save);
            CloudMergeEarned = Commit();
            if (localAhead) await SaveAsync();
        }

        /// <summary>Tiers the last cloud merge added (e.g. restored on a new phone). Read once by the game for its toast.</summary>
        public List<(AchievementDef def, int tier)> CloudMergeEarned { get; private set; }

        /// <summary>Folds the cloud copy into the local one. Returns true when the local copy had anything newer.</summary>
        static bool Merge(AchievementProgress local, AchievementProgress cloud)
        {
            bool localAhead = false;
            int Max(int mine, int theirs)
            {
                if (mine > theirs) localAhead = true;
                return Math.Max(mine, theirs);
            }

            local.Runs = Max(local.Runs, cloud.Runs);
            local.RowClears = Max(local.RowClears, cloud.RowClears);
            local.PerfectClears = Max(local.PerfectClears, cloud.PerfectClears);
            local.Bombs = Max(local.Bombs, cloud.Bombs);
            local.Combos = Max(local.Combos, cloud.Combos);
            local.ChainsMade = Max(local.ChainsMade, cloud.ChainsMade);
            local.SecondsPlayed = Max(local.SecondsPlayed, cloud.SecondsPlayed);
            if (local.TotalPoints > cloud.TotalPoints) localAhead = true;
            local.TotalPoints = Math.Max(local.TotalPoints, cloud.TotalPoints);
            local.DaysPlayed = Max(local.DaysPlayed, cloud.DaysPlayed);
            int playedOrder = string.CompareOrdinal(local.LastPlayedDay ?? "", cloud.LastPlayedDay ?? "");
            if (playedOrder < 0) local.LastPlayedDay = cloud.LastPlayedDay;
            else if (playedOrder > 0) localAhead = true;
            local.DailyAllDoneDays = Max(local.DailyAllDoneDays, cloud.DailyAllDoneDays);
            int dayOrder = string.CompareOrdinal(local.LastAllDoneDay ?? "", cloud.LastAllDoneDay ?? "");
            if (dayOrder < 0) local.LastAllDoneDay = cloud.LastAllDoneDay;
            else if (dayOrder > 0) localAhead = true;
            // A record keeps the date it was set on whichever device set it; for a tie, the earlier date.
            void Record(ref int mine, ref long mineTicks, int theirs, long theirTicks)
            {
                if (theirs > mine) { mine = theirs; mineTicks = theirTicks; return; }
                if (mine > theirs) { localAhead = true; return; }
                if (theirTicks != 0 && (mineTicks == 0 || theirTicks < mineTicks)) mineTicks = theirTicks;
                else if (mineTicks != theirTicks) localAhead = true;
            }

            Record(ref local.BestChain, ref local.BestChainTicks, cloud.BestChain, cloud.BestChainTicks);
            Record(ref local.BestStreak, ref local.BestStreakTicks, cloud.BestStreak, cloud.BestStreakTicks);
            Record(ref local.BestScore, ref local.BestScoreTicks, cloud.BestScore, cloud.BestScoreTicks);
            Record(ref local.BestRunSeconds, ref local.BestRunTicks, cloud.BestRunSeconds, cloud.BestRunTicks);
            local.Seeded = Math.Max(local.Seeded, cloud.Seeded);

            // Badges: the bigger picture wins. A copy from an older app version has tiers of six only.
            if (cloud.Earned != null)
            {
                foreach (var e in cloud.Earned)
                {
                    bool found = false;
                    for (int i = 0; i < local.Earned.Count; i++)
                    {
                        if (local.Earned[i].Key != e.Key) continue;
                        found = true;
                        if (e.Tier > local.Earned[i].Tier) local.Earned[i] = e;
                    }
                    if (!found) local.Earned.Add(e);
                }
            }
            if (cloud.EarnedSteps != null)
                foreach (var e in cloud.EarnedSteps)
                    AchievementCatalog.SetStep(local.EarnedSteps, e.Key, e.Step);
            foreach (var e in local.EarnedSteps)
                if (e.Step > AchievementCatalog.StoredStep(cloud, e.Key)) localAhead = true;
            foreach (var e in local.Earned)
            {
                int theirs = 0;
                if (cloud.Earned != null)
                    foreach (var c in cloud.Earned)
                        if (c.Key == e.Key) theirs = Math.Max(theirs, c.Tier);
                if (e.Tier > theirs) localAhead = true;
            }

            if (cloud.ShownBadgeTicks > local.ShownBadgeTicks)
            {
                local.ShownBadge = cloud.ShownBadge ?? "";
                local.ShownBadgeTicks = cloud.ShownBadgeTicks;
            }
            else if (local.ShownBadgeTicks > cloud.ShownBadgeTicks) localAhead = true;

            return localAhead;
        }

        public async Task SaveAsync()
        {
            if (_connection == null || !_connection.IsOnline || !SignedIn) return;
            try
            {
                var data = new Dictionary<string, object> { { CloudKey, JsonUtility.ToJson(Progress) } };
                await CloudSaveService.Instance.Data.Player.SaveAsync(data);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[AchievementService] Cloud Save write failed: " + e.Message);
            }
        }
    }
}
