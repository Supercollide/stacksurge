using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace StackSurge.Meta
{
    /// <summary>How a stat's numbers read on screen.</summary>
    public enum StatFormat
    {
        Count,    // 1,500
        Days,     // 12 days
        RunTime,  // 7:05, from seconds
        PlayTime, // 3h 20m, from seconds
    }

    /// <summary>
    /// Something the game counts that an achievement can be built on. The list is fixed in code: Remote Config can
    /// only build achievements on these, and an achievement on a stat this version doesn't know is left out.
    /// </summary>
    public sealed class AchievementStat
    {
        public readonly string Id;
        public readonly StatFormat Format;
        readonly Func<AchievementProgress, int> _value;
        readonly Func<AchievementProgress, long> _setAt;

        public AchievementStat(string id, StatFormat format, Func<AchievementProgress, int> value, Func<AchievementProgress, long> setAt = null)
        {
            Id = id;
            Format = format;
            _value = value;
            _setAt = setAt;
        }

        /// <summary>A best-ever (it keeps the day it was set); otherwise an all-time total.</summary>
        public bool IsRecord => _setAt != null;
        public int Value(AchievementProgress p) => p == null ? 0 : _value(p);
        public long SetAtTicks(AchievementProgress p) => p == null || _setAt == null ? 0 : _setAt(p);
    }

    /// <summary>One achievement: what it counts, the ten goals that earn its badge tiers, and its badge art.</summary>
    public sealed class AchievementDef
    {
        public readonly string Key;
        public readonly string Name;
        public readonly AchievementStat Stat;
        /// <summary>Listed under personal records on the achievements screen; the rest go under awards.</summary>
        public readonly bool ListedAsRecord;
        public readonly int[] Goals;
        /// <summary>The badge set, "shape-colour" (e.g. "shield-master"): Resources/Badges/shield-master-1 to -12.</summary>
        public readonly string Art;
        /// <summary>The art's main colour: tier meters, the profile card's band.</summary>
        public readonly Color Color;
        readonly string _goal;
        readonly string _goalOne;

        public AchievementDef(string key, string name, AchievementStat stat, bool listedAsRecord, int[] goals, string art, Color color,
            string goal, string goalOne)
        {
            Key = key;
            Name = name;
            Stat = stat;
            ListedAsRecord = listedAsRecord && stat.IsRecord;
            Goals = goals;
            Art = art;
            Color = color;
            _goal = goal;
            _goalOne = goalOne;
        }

        /// <summary>True for a best-ever record (score, run length, chain, streak); false for an all-time total.</summary>
        public bool IsRecord => Stat.IsRecord;
        public StatFormat Format => Stat.Format;
        public int Value(AchievementProgress p) => Stat.Value(p);

        /// <summary>For a record: when it was set (UTC ticks), or 0 when unknown.</summary>
        public long SetAtTicks(AchievementProgress p) => Stat.SetAtTicks(p);

        /// <summary>The goal for a tier in words, e.g. "a chain of 28" or "a 6:30 run".</summary>
        public string GoalText(int tier)
        {
            int goal = Goals[Mathf.Clamp(tier, 1, Goals.Length) - 1];
            string text = goal == 1 && !string.IsNullOrEmpty(_goalOne) ? _goalOne : _goal;
            return text.Replace("{n}", AchievementCatalog.FormatGoal(Format, goal));
        }

        /// <summary>How many goals this value reaches (0 to <see cref="AchievementCatalog.Tiers"/>).</summary>
        public int TierForValue(int value)
        {
            int tier = 0;
            while (tier < Goals.Length && value >= Goals[tier]) tier++;
            return tier;
        }
    }

    /// <summary>
    /// The achievements: built into the game (Resources/Achievements.json), replaced by Remote Config's "achievements"
    /// key when that's set. Goals, names, order, sections and art can change there without an app update; the last
    /// list that arrived is kept on the device, so it applies from the next launch even offline. Removing the key goes
    /// back to the built-in list. See RemoteConfig/ACHIEVEMENTS.md.
    /// </summary>
    public static class AchievementCatalog
    {
        public const int Tiers = 10;
        public const string HiddenBadge = "-";
        public const string RemoteConfigKey = "achievements";
        const string CacheKey = "achievements_config";
        const string BuiltInResource = "Achievements";

        /// <summary>The pack step (1-12) each tier's picture uses. Steps 4 and 8 are left out: they barely differ from
        /// their neighbours.</summary>
        static readonly int[] Steps = { 1, 2, 3, 5, 6, 7, 9, 10, 11, 12 };
        /// <summary>The steps of the six tiers older app versions have (their tier 3 is step 5, and so on).</summary>
        static readonly int[] LegacySteps = { 1, 3, 5, 7, 9, 12 };

        public static readonly string[] ArtShapes = { "diamond", "hexagon", "shield" };
        public static readonly string[] ArtColours = { "amethyst", "bronze", "gold", "master", "onyx", "platinum", "ruby", "sapphire", "silver", "wood" };

        static readonly Dictionary<string, Color32> ArtColourTint = new Dictionary<string, Color32>
        {
            ["amethyst"] = new Color32(0x8A, 0x5C, 0xE6, 0xFF),
            ["bronze"] = new Color32(0xDD, 0x55, 0x40, 0xFF),
            ["gold"] = new Color32(0xF2, 0xB5, 0x3A, 0xFF),
            ["master"] = new Color32(0x9C, 0xCB, 0xF0, 0xFF),
            ["onyx"] = new Color32(0x7A, 0x93, 0xAB, 0xFF),
            ["platinum"] = new Color32(0x4F, 0xD6, 0xC8, 0xFF),
            ["ruby"] = new Color32(0xE0, 0x39, 0x4E, 0xFF),
            ["sapphire"] = new Color32(0x3D, 0x7B, 0xF0, 0xFF),
            ["silver"] = new Color32(0xA3, 0xB1, 0xC2, 0xFF),
            ["wood"] = new Color32(0xE0, 0x70, 0x48, 0xFF),
        };

        /// <summary>Everything an achievement can count. New entries need an app update; RemoteConfig/ACHIEVEMENTS.md lists them.</summary>
        static readonly AchievementStat[] Stats =
        {
            new AchievementStat("best_score", StatFormat.Count, p => p.BestScore, p => p.BestScoreTicks),
            new AchievementStat("longest_run", StatFormat.RunTime, p => p.BestRunSeconds, p => p.BestRunTicks),
            new AchievementStat("longest_chain", StatFormat.Count, p => p.BestChain, p => p.BestChainTicks),
            new AchievementStat("longest_streak", StatFormat.Days, p => p.BestStreak, p => p.BestStreakTicks),
            new AchievementStat("runs", StatFormat.Count, p => p.Runs),
            new AchievementStat("row_clears", StatFormat.Count, p => p.RowClears),
            new AchievementStat("perfect_clears", StatFormat.Count, p => p.PerfectClears),
            new AchievementStat("bombs", StatFormat.Count, p => p.Bombs),
            new AchievementStat("combos", StatFormat.Count, p => p.Combos),
            new AchievementStat("chains", StatFormat.Count, p => p.ChainsMade),
            new AchievementStat("daily_challenge_days", StatFormat.Days, p => p.DailyAllDoneDays),
            new AchievementStat("days_played", StatFormat.Days, p => p.DaysPlayed),
            new AchievementStat("time_played", StatFormat.PlayTime, p => p.SecondsPlayed),
            new AchievementStat("points", StatFormat.Count, p => (int)Math.Min(int.MaxValue, Math.Max(0L, p.TotalPoints))),
        };

        static AchievementDef[] _all;

        /// <summary>Raised when Remote Config brings a different list (goals, names, art...). Screens rebuild, and
        /// tiers that lower goals now reach are stored and announced.</summary>
        public static event Action Changed;

        public static AchievementDef[] All
        {
            get
            {
                EnsureLoaded();
                return _all;
            }
        }

        public static int TotalBadges => All.Length * Tiers;

        public static AchievementDef Find(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            foreach (var def in All)
                if (def.Key == key) return def;
            return null;
        }

        // ── Loading ─────────────────────────────────────────────────────
        static void EnsureLoaded()
        {
            if (_all != null) return;
            _all = BuiltIn();
            string cached = PlayerPrefs.GetString(CacheKey, "");
            if (string.IsNullOrEmpty(cached)) return;
            var defs = Parse(cached, out string problem);
            if (defs != null) _all = defs;
            else
            {
                Debug.LogWarning("[AchievementCatalog] The saved Remote Config list can't be used: " + problem);
                PlayerPrefs.DeleteKey(CacheKey);
            }
        }

        static AchievementDef[] BuiltIn()
        {
            var asset = Resources.Load<TextAsset>(BuiltInResource);
            if (asset == null)
            {
                Debug.LogError("[AchievementCatalog] Missing Resources/" + BuiltInResource + ".json");
                return Array.Empty<AchievementDef>();
            }
            var defs = Parse(asset.text, out string problem);
            if (defs != null) return defs;
            Debug.LogError("[AchievementCatalog] The built-in list can't be used: " + problem);
            return Array.Empty<AchievementDef>();
        }

        /// <summary>
        /// Takes the "achievements" value from a fresh Remote Config answer ("" when the key isn't set). A list that
        /// can't be used is ignored, keeping the current one; no key means the built-in list.
        /// </summary>
        public static void ApplyRemote(string json)
        {
            EnsureLoaded();
            json = json?.Trim() ?? "";
            string cached = PlayerPrefs.GetString(CacheKey, "");
            if (json == cached) return;

            AchievementDef[] defs;
            if (json.Length == 0)
            {
                defs = BuiltIn();
                PlayerPrefs.DeleteKey(CacheKey);
                Debug.Log("[AchievementCatalog] No '" + RemoteConfigKey + "' in Remote Config: using the built-in list.");
            }
            else
            {
                defs = Parse(json, out string problem);
                if (defs == null)
                {
                    Debug.LogWarning($"[AchievementCatalog] Remote Config '{RemoteConfigKey}' ignored: {problem}");
                    return;
                }
                PlayerPrefs.SetString(CacheKey, json);
                Debug.Log($"[AchievementCatalog] {defs.Length} achievements from Remote Config.");
            }
            PlayerPrefs.Save();
            _all = defs;
            try { Changed?.Invoke(); }
            catch (Exception e) { Debug.LogWarning("[AchievementCatalog] Changed handler failed: " + e.Message); }
        }

        [Serializable]
        class ConfigJson
        {
            public AchievementJson[] achievements;
        }

        [Serializable]
        class AchievementJson
        {
            public string key;
            public string name;
            public string stat;
            public string section;
            public string art;
            public string color;
            public int[] goals;
            public string goal;
            public string goalOne;
        }

        /// <summary>Reads a list (an object with "achievements", or the bare array). Null, with the reason, when nothing
        /// in it can be used; single achievements that can't be used are skipped.</summary>
        public static AchievementDef[] Parse(string json, out string problem)
        {
            problem = null;
            ConfigJson config;
            try
            {
                string text = (json ?? "").Trim();
                config = JsonUtility.FromJson<ConfigJson>(text.StartsWith("[") ? "{\"achievements\":" + text + "}" : text);
            }
            catch (Exception e)
            {
                problem = "it isn't valid JSON (" + e.Message + ")";
                return null;
            }
            if (config?.achievements == null || config.achievements.Length == 0)
            {
                problem = "it has no achievements";
                return null;
            }

            var defs = new List<AchievementDef>();
            var keys = new HashSet<string>();
            foreach (var a in config.achievements)
            {
                if (a == null) continue;
                string skip = Check(a, out var stat);
                if (skip == null && !keys.Add(a.key)) skip = "its key is used twice";
                if (skip != null)
                {
                    Debug.LogWarning($"[AchievementCatalog] Left out '{a.key}': {skip}.");
                    continue;
                }
                string art = Array.IndexOf(ArtSets, a.art) >= 0 ? a.art : null;
                if (art == null)
                {
                    Debug.LogWarning($"[AchievementCatalog] '{a.key}': no badge art \"{a.art}\"; using hexagon-silver.");
                    art = "hexagon-silver";
                }
                Color color = !string.IsNullOrEmpty(a.color) && ColorUtility.TryParseHtmlString(a.color, out var c) ? c : (Color)ArtColourTint[art.Substring(art.IndexOf('-') + 1)];
                bool inRecords = string.IsNullOrEmpty(a.section) ? stat.IsRecord : a.section.Trim().ToLowerInvariant() == "records";
                defs.Add(new AchievementDef(a.key, a.name.Trim(), stat, inRecords, a.goals, art, color, a.goal, a.goalOne));
            }
            if (defs.Count == 0)
            {
                problem = "none of its achievements can be used";
                return null;
            }
            return defs.ToArray();
        }

        /// <summary>Why an achievement can't be used, or null.</summary>
        static string Check(AchievementJson a, out AchievementStat stat)
        {
            stat = null;
            if (string.IsNullOrEmpty(a.key)) return "it has no key";
            foreach (char ch in a.key)
                if (!(ch >= 'a' && ch <= 'z' || ch >= '0' && ch <= '9' || ch == '_')) return "its key may only use a-z, 0-9 and _";
            if (string.IsNullOrWhiteSpace(a.name)) return "it has no name";
            stat = Array.Find(Stats, s => s.Id == a.stat);
            if (stat == null) return $"this version of the game doesn't count \"{a.stat}\"";
            if (a.goals == null || a.goals.Length != Tiers) return $"it needs exactly {Tiers} goals";
            for (int i = 0; i < a.goals.Length; i++)
                if (a.goals[i] <= 0 || (i > 0 && a.goals[i] <= a.goals[i - 1])) return "its goals must be above 0 and each higher than the last";
            if (string.IsNullOrWhiteSpace(a.goal)) return "it has no goal text";
            return null;
        }

        static string[] _artSets;
        /// <summary>Every badge set in the game: "diamond-amethyst" to "shield-wood".</summary>
        public static string[] ArtSets
        {
            get
            {
                if (_artSets != null) return _artSets;
                var sets = new List<string>();
                foreach (var shape in ArtShapes)
                    foreach (var colour in ArtColours)
                        sets.Add(shape + "-" + colour);
                return _artSets = sets.ToArray();
            }
        }

        // ── Tiers and pictures ──────────────────────────────────────────
        /// <summary>The pack step (1-12) of a tier's picture.</summary>
        public static int StepOf(int tier) => Steps[Mathf.Clamp(tier, 1, Tiers) - 1];

        /// <summary>The highest tier whose picture is at or below this step.</summary>
        public static int TierForStep(int step)
        {
            int tier = 0;
            while (tier < Steps.Length && Steps[tier] <= step) tier++;
            return tier;
        }

        static int LegacyTierForStep(int step)
        {
            int tier = 0;
            while (tier < LegacySteps.Length && LegacySteps[tier] <= step) tier++;
            return tier;
        }

        static int StepOfLegacyTier(int tier) => tier <= 0 ? 0 : LegacySteps[Mathf.Min(tier, LegacySteps.Length) - 1];

        /// <summary>
        /// Tier earned for an achievement: always what the numbers reach under the current goals, so a raised goal
        /// takes the tier away until the player reaches it again.
        /// </summary>
        public static int TierOf(AchievementProgress p, AchievementDef def)
        {
            if (p == null || def == null) return 0;
            return def.TierForValue(def.Value(p));
        }

        /// <summary>The tier the save last recorded (by picture, or a tier of six from an older app version). Only used
        /// to tell which tiers are new, for the "New badge" toast, and by older app versions on the same account.</summary>
        public static int StoredTier(AchievementProgress p, string key) => TierForStep(StoredStep(p, key));

        public static int StoredStep(AchievementProgress p, string key)
        {
            int step = 0;
            if (p?.EarnedSteps != null)
                foreach (var e in p.EarnedSteps)
                    if (e.Key == key) step = Mathf.Max(step, e.Step);
            if (p?.Earned != null)
                foreach (var e in p.Earned)
                    if (e.Key == key) step = Mathf.Max(step, StepOfLegacyTier(e.Tier));
            return step;
        }

        /// <summary>Records the tier an achievement is at now, up or down, by its picture and as the matching tier of
        /// six for older app versions on the same account. Tier 0 clears it.</summary>
        public static void SetStoredTier(AchievementProgress p, string key, int tier)
        {
            p.EarnedSteps.RemoveAll(e => e.Key == key);
            p.Earned.RemoveAll(e => e.Key == key);
            if (tier <= 0) return;
            int step = StepOf(tier);
            p.EarnedSteps.Add(new EarnedStep { Key = key, Step = step });
            p.Earned.Add(new EarnedTier { Key = key, Tier = LegacyTierForStep(step) });
        }

        public static void SetStep(List<EarnedStep> steps, string key, int step)
        {
            for (int i = 0; i < steps.Count; i++)
            {
                if (steps[i].Key != key) continue;
                if (steps[i].Step < step) steps[i] = new EarnedStep { Key = key, Step = step };
                return;
            }
            steps.Add(new EarnedStep { Key = key, Step = step });
        }

        public static int EarnedBadges(AchievementProgress p)
        {
            int sum = 0;
            foreach (var def in All) sum += TierOf(p, def);
            return sum;
        }

        // ── The badge other players see ─────────────────────────────────
        /// <summary>The badge on the profile, "achievement@picture" (e.g. "chain@6"), or "" when none is chosen or it
        /// isn't earned. Published as <see cref="SocialPrefs.badgeStep"/>.</summary>
        public static string PublicBadge(AchievementProgress p)
        {
            var def = Find(p?.ShownBadge);
            int tier = TierOf(p, def);
            return tier > 0 ? $"{def.Key}@{StepOf(tier)}" : "";
        }

        /// <summary>The same badge as older app versions read it, "achievement:tier" with six tiers (e.g. "chain:3").</summary>
        public static string LegacyBadge(AchievementProgress p)
        {
            var def = Find(p?.ShownBadge);
            int tier = TierOf(p, def);
            return tier > 0 ? $"{def.Key}:{LegacyTierForStep(StepOf(tier))}" : "";
        }

        /// <summary>Reads a published badge: "chain@6" (by picture) or "chain:3" (a tier of six, from older app
        /// versions). False for "", an achievement not in the list, or a number out of range.</summary>
        public static bool TryParseBadge(string badge, out AchievementDef def, out int tier)
        {
            def = null;
            tier = 0;
            if (string.IsNullOrEmpty(badge)) return false;
            int at = badge.IndexOf('@');
            int split = at > 0 ? at : badge.IndexOf(':');
            if (split <= 0) return false;
            var found = Find(badge.Substring(0, split));
            if (found == null || !int.TryParse(badge.Substring(split + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)) return false;
            int step = at > 0 ? n : StepOfLegacyTier(n >= 1 && n <= LegacySteps.Length ? n : 0);
            int t = TierForStep(step);
            if (t < 1) return false;
            def = found;
            tier = t;
            return true;
        }

        // ── Numbers in words ────────────────────────────────────────────
        static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);

        /// <summary>A value as it reads in a count: "1,500", "7:05", "3h 20m".</summary>
        public static string FormatNumber(StatFormat format, int value)
        {
            value = Mathf.Max(0, value);
            switch (format)
            {
                case StatFormat.RunTime: return $"{value / 60}:{value % 60:00}";
                case StatFormat.PlayTime:
                    int minutes = value / 60;
                    return minutes >= 60 ? (minutes % 60 == 0 ? $"{N(minutes / 60)}h" : $"{N(minutes / 60)}h {minutes % 60}m") : $"{minutes}m";
                default: return N(value);
            }
        }

        /// <summary>A record's big number: as <see cref="FormatNumber"/>, with "days" on day counts.</summary>
        public static string FormatRecord(StatFormat format, int value)
        {
            if (format == StatFormat.Days) return value == 1 ? "1 day" : $"{N(Mathf.Max(0, value))} days";
            return FormatNumber(format, value);
        }

        /// <summary>Short enough to sit under a badge: "800", "15K", "750K", "1.2M", "6:30", "20h".</summary>
        public static string FormatCompact(StatFormat format, int value)
        {
            switch (format)
            {
                case StatFormat.RunTime: return FormatNumber(format, value);
                case StatFormat.PlayTime:
                    return value >= 3600 ? (value / 3600f).ToString("0.#", CultureInfo.InvariantCulture) + "h" : $"{value / 60}m";
                case StatFormat.Days: return N(value);
                default: return Compact(value);
            }
        }

        /// <summary>A number short enough to sit on a badge: "800", "2,500", "15K", "750K", "1.2M".</summary>
        public static string Compact(int n)
        {
            if (n >= 1_000_000) return (n / 1_000_000f).ToString(n % 1_000_000 == 0 ? "0" : "0.#", CultureInfo.InvariantCulture) + "M";
            if (n >= 10_000) return (n / 1_000).ToString(CultureInfo.InvariantCulture) + "K";
            return N(n);
        }

        /// <summary>The {n} in a goal's text: "25,000"; for a run "6-minute" on whole minutes, else "6:30" (so "a {n}
        /// run" reads either way); for time played "20 hours" or "90 minutes".</summary>
        public static string FormatGoal(StatFormat format, int goal)
        {
            switch (format)
            {
                case StatFormat.RunTime:
                    return goal % 60 == 0 ? $"{goal / 60}-minute" : FormatNumber(format, goal);
                case StatFormat.PlayTime:
                    if (goal % 3600 == 0) return goal == 3600 ? "1 hour" : $"{N(goal / 3600)} hours";
                    if (goal % 60 == 0) return goal == 60 ? "1 minute" : $"{N(goal / 60)} minutes";
                    return FormatNumber(StatFormat.RunTime, goal);
                default: return N(goal);
            }
        }
    }
}
