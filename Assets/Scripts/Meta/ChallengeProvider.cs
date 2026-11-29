using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using Unity.Services.Core;
using Unity.Services.Authentication;
using Unity.Services.CloudSave;
using Unity.Services.RemoteConfig;

namespace StackSurge.Meta
{
    /// <summary>Whether the game is signed in to Unity Gaming Services, and a way to try again when it isn't.</summary>
    public interface IOnlineConnection
    {
        bool IsOnline { get; }

        /// <summary>
        /// Tries to sign in when the game is offline. Cheap to call often: it returns at once when already online, when
        /// the phone has no network, while another attempt is running, or when the last attempt was too recent.
        /// </summary>
        /// <param name="userAction">True when the player asked for it (opened a screen, tapped TRY AGAIN): a shorter wait
        /// between attempts.</param>
        Task<bool> TryReconnectAsync(bool userAction);

        /// <summary>Raised once when a retry signs in, after the challenge progress made offline is uploaded.</summary>
        event Action WentOnline;
    }

    /// <summary>
    /// Async service that manages the full challenge lifecycle:
    /// authentication → Remote Config fetch → today's set → Cloud Save load/save → offline fallback.
    ///
    /// Where the day's challenges come from, first match wins:
    /// 1. Challenge assets assigned in the Inspector (a fixed set, every day).
    /// 2. Remote Config "daily_challenges": a fixed set, every day.
    /// 3. Remote Config "challenge_pool", or the built-in <see cref="ChallengePool"/>: one easy, one medium and one hard
    ///    picked per UTC day, the same for every player.
    /// Finishing all of a day's challenges adds <see cref="AllDoneBonusPoints"/> to the next run.
    /// </summary>
    public class ChallengeProvider : IOnlineConnection
    {
        public const int AllDoneBonusPoints = 2000; // on top of the three rewards (1,000 / 2,000 / 3,000)

        // ── Public state ──────────────────────────────────────────────
        public ChallengeDefinition[] ActiveChallenges { get; private set; } = Array.Empty<ChallengeDefinition>();
        public int[] Progress { get; private set; } = Array.Empty<int>();
        public int[] CompletionBits { get; private set; } = Array.Empty<int>();
        public bool[] Claimed { get; private set; } = Array.Empty<bool>();
        public bool IsOnline { get; private set; }
        public int PendingRewardPoints { get; private set; }

        /// <summary>True once today's all-done bonus has been added (it's added the moment the last one completes).</summary>
        public bool AllDoneBonusGranted =>
            !string.IsNullOrEmpty(_save?.ChallengeBonusDate) && _save.ChallengeBonusDate == _save.ChallengeSetDate;

        // ── Private ───────────────────────────────────────────────────
        SaveData _save;
        bool _initialised;
        ChallengeDefinition[] _fixedSet;           // set when the day's challenges don't rotate (Inspector or Remote Config)
        ChallengeDefinition[] _pool = Array.Empty<ChallengeDefinition>();

        const string CloudKey_Progress = "challenge_progress";
        const string CloudKey_Bits = "challenge_bits";
        const string CloudKey_Claimed = "challenge_claimed";
        const string CloudKey_SetDate = "challenge_set_date";
        const string CloudKey_SetIds = "challenge_set_ids";
        const string CloudKey_BonusDate = "challenge_bonus_date";

        static string TodayUtc => DateTime.UtcNow.Date.ToString("yyyy-MM-dd");

        // ── Remote Config fetch attributes (required by the API) ─────
        struct UserAttributes { }
        struct AppAttributes { }

        // ── Initialise ───────────────────────────────────────────────
        public async Task InitializeAsync(SaveData save, ChallengeDefinition[] fixedAssets)
        {
            _save = save;

            await TrySignInAsync();

            // Where today's challenges come from, then which ones they are.
            _fixedFromInspector = fixedAssets != null && fixedAssets.Length > 0;
            if (_fixedFromInspector) _fixedSet = fixedAssets;
            else await FetchRemoteDefinitionsAsync();
            if (_fixedSet == null && _pool.Length == 0) _pool = ChallengePool.ToDefinitions(ChallengePool.BuiltIn());
            ActiveChallenges = PickFor(TodayUtc);

            // Load progress (cloud or local)
            await LoadProgressAsync();

            // A Remote Config change during the day doesn't swap today's set while its challenges are still in the pool.
            var kept = KeptSet(TodayUtc);
            if (kept != null) ActiveChallenges = kept;

            // A new day, or a different set than the saved progress belongs to, starts fresh.
            EnsureToday();

            _initialised = true;
        }

        // ── Sign-in, and trying again later ──────────────────────────
        // Sign-in happens at launch. If that fails, TryReconnectAsync retries at moments the game is busy with anyway
        // (back in the foreground, a screen that needs the server, a finished run, TRY AGAIN). There is no timer and
        // nothing runs in the background, and no attempt is made while the phone reports no network.
        static readonly TimeSpan AutoRetryGap = TimeSpan.FromSeconds(30);
        static readonly TimeSpan UserRetryGap = TimeSpan.FromSeconds(3);
        DateTime _lastSignInAttemptUtc = DateTime.MinValue; // when the last attempt finished
        Task<bool> _reconnectTask;

        public event Action WentOnline;

        /// <summary>The Google Play Games link of the signed-in player (Android); Settings shows it.</summary>
        public PlayGamesAccount PlayGames { get; }

        public ChallengeProvider()
        {
            PlayGames = new PlayGamesAccount(this, signedOut: () => IsOnline = false);
        }

        /// <summary>Raised when the last of the day's challenges is completed, with the day the set belongs to
        /// (UTC, yyyy-MM-dd). Counts toward the Daily challenges achievement.</summary>
        public event Action<string> AllChallengesDone;

        async Task<bool> TrySignInAsync()
        {
            try
            {
                if (UnityServices.State != ServicesInitializationState.Initialized)
                    await UnityServices.InitializeAsync();

                if (!AuthenticationService.Instance.IsSignedIn)
                {
                    // No saved session means a new install (or cleared data). If Play Games signs in by itself, its
                    // account brings back the player it's linked to, instead of starting a new anonymous one.
                    if (AuthenticationService.Instance.SessionTokenExists || !await PlayGames.TrySignInWithPlayGamesAsync())
                        await AuthenticationService.Instance.SignInAnonymouslyAsync();
                }

                IsOnline = true;
                Debug.Log("[ChallengeProvider] Signed in. PlayerID: " + AuthenticationService.Instance.PlayerId);
                _ = PlayGames.CheckLinkAsync();
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ChallengeProvider] Sign-in failed, playing offline: " + e.Message);
                IsOnline = false;
            }
            finally
            {
                _lastSignInAttemptUtc = DateTime.UtcNow;
            }
            return IsOnline;
        }

        public Task<bool> TryReconnectAsync(bool userAction)
        {
            if (IsOnline) return Task.FromResult(true);
            if (!_initialised) return Task.FromResult(false); // the launch attempt is still running
            if (_reconnectTask != null && !_reconnectTask.IsCompleted) return _reconnectTask;
            if (Application.internetReachability == NetworkReachability.NotReachable) return Task.FromResult(false);
            if (DateTime.UtcNow - _lastSignInAttemptUtc < (userAction ? UserRetryGap : AutoRetryGap)) return Task.FromResult(false);

            _reconnectTask = ReconnectAsync();
            return _reconnectTask;
        }

        async Task<bool> ReconnectAsync()
        {
            if (!await TrySignInAsync()) return false;
            Debug.Log("[ChallengeProvider] Back online.");

            // The progress made offline is the newest copy, so it goes up rather than the cloud copy coming down.
            // Remote Config isn't fetched here: a different set would replace today's challenges and lose their progress.
            await SaveAsync();

            try { WentOnline?.Invoke(); }
            catch (Exception e) { Debug.LogWarning("[ChallengeProvider] WentOnline handler failed: " + e.Message); }
            return true;
        }

        // ── Remote Config: a fixed set or a replacement pool ─────────
        async Task FetchRemoteDefinitionsAsync()
        {
            if (!IsOnline) return;
            _lastRemoteFetchUtc = DateTime.UtcNow;
            try
            {
                RemoteConfigService.Instance.FetchCompleted += ApplyRemoteConfig;
                await RemoteConfigService.Instance.FetchConfigsAsync(new UserAttributes(), new AppAttributes());
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ChallengeProvider] Remote Config fetch failed: " + e.Message);
            }
            finally
            {
                RemoteConfigService.Instance.FetchCompleted -= ApplyRemoteConfig;
            }
        }

        void ApplyRemoteConfig(ConfigResponse response)
        {
            var fixedSet = ReadChallengeList("daily_challenges");
            if (fixedSet != null) _fixedSet = fixedSet;
            var pool = ReadChallengeList("challenge_pool");
            if (pool != null) _pool = pool;
            if (response.requestOrigin == ConfigOrigin.Remote) ApplyAchievements();
        }

        /// <summary>The achievements list from a fresh answer (a failed fetch's old cached copy doesn't count: the
        /// device keeps its own copy of the last list that arrived).</summary>
        static void ApplyAchievements()
        {
            try { AchievementCatalog.ApplyRemote(RemoteConfigService.Instance.appConfig.GetJson(AchievementCatalog.RemoteConfigKey, "")); }
            catch (Exception e) { Debug.LogWarning("[ChallengeProvider] Applying the achievements list failed: " + e.Message); }
        }

        static ChallengeDefinition[] ReadChallengeList(string key)
        {
            try
            {
                string json = RemoteConfigService.Instance.appConfig.GetJson(key, "");
                if (string.IsNullOrEmpty(json)) return null;

                // JsonUtility needs a wrapper object for arrays
                var list = JsonUtility.FromJson<ChallengeDataList>("{\"Items\":" + json + "}");
                if (list?.Items == null || list.Items.Length == 0)
                {
                    Debug.LogWarning($"[ChallengeProvider] Remote Config '{key}' parsed but has no challenges.");
                    return null;
                }
                Debug.Log($"[ChallengeProvider] Loaded {list.Items.Length} challenges from Remote Config '{key}'.");
                return ChallengePool.ToDefinitions(list.Items);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ChallengeProvider] Failed to parse Remote Config '{key}': " + e.Message);
                return null;
            }
        }

        ChallengeDefinition[] PickFor(string day) => _fixedSet ?? ChallengePool.PickForDay(_pool, day);

        /// <summary>
        /// Today's saved set rebuilt from the current config, so edits to those challenges (wording, targets, rewards)
        /// apply. Null when the save is for another day, or one of today's challenges is no longer in the config.
        /// </summary>
        ChallengeDefinition[] KeptSet(string today)
        {
            if (_save == null || _save.ChallengeSetDate != today || string.IsNullOrEmpty(_save.ChallengeSetIds)) return null;
            var source = _fixedSet ?? _pool;
            if (source == null || source.Length == 0) return null;
            var ids = _save.ChallengeSetIds.Split(',');
            var set = new ChallengeDefinition[ids.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                string id = ids[i];
                set[i] = Array.Find(source, d => d != null && (string.IsNullOrEmpty(d.Id) ? d.Title : d.Id) == id);
                if (set[i] == null) return null;
            }
            return set;
        }

        // ── Refresh while the app stays open ─────────────────────────
        // Android rarely restarts a game that's only been in the background, so launch alone isn't enough.
        static readonly TimeSpan RemoteRefreshGap = TimeSpan.FromMinutes(30);
        DateTime _lastRemoteFetchUtc = DateTime.MinValue;
        bool _fixedFromInspector;
        Task<bool> _refreshTask;

        /// <summary>
        /// Called outside runs (back in the foreground, Challenges opened, back on the menu). Moves to a new day's set at
        /// once, and at most every 30 minutes re-reads Remote Config: edits to today's challenges apply now; a change
        /// that would swap today's set waits for the next day. Returns true when the challenges shown changed.
        /// </summary>
        public Task<bool> RefreshAsync()
        {
            if (_refreshTask != null && !_refreshTask.IsCompleted) return _refreshTask;
            _refreshTask = RefreshInternalAsync();
            return _refreshTask;
        }

        async Task<bool> RefreshInternalAsync()
        {
            if (!_initialised || _save == null) return false;
            string before = Signature();
            EnsureToday();

            if (IsOnline && !_fixedFromInspector && DateTime.UtcNow - _lastRemoteFetchUtc >= RemoteRefreshGap)
            {
                _lastRemoteFetchUtc = DateTime.UtcNow;
                bool fresh = false;
                void OnFetched(ConfigResponse response) => fresh = response.requestOrigin == ConfigOrigin.Remote;
                try
                {
                    RemoteConfigService.Instance.FetchCompleted += OnFetched;
                    await RemoteConfigService.Instance.FetchConfigsAsync(new UserAttributes(), new AppAttributes());
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[ChallengeProvider] Remote Config refresh failed: " + e.Message);
                }
                finally
                {
                    RemoteConfigService.Instance.FetchCompleted -= OnFetched;
                }

                // Only a fresh answer from the server counts; a failed fetch falls back to an old cached copy.
                if (fresh)
                {
                    ApplyAchievements();
                    _fixedSet = ReadChallengeList("daily_challenges");
                    _pool = ReadChallengeList("challenge_pool") ?? ChallengePool.ToDefinitions(ChallengePool.BuiltIn());
                    var kept = KeptSet(TodayUtc);
                    ActiveChallenges = kept ?? PickFor(TodayUtc);
                    if (!EnsureToday()) CompleteLoweredTargets(); // EnsureToday resets only if today's set had to change
                }
            }
            return Signature() != before;
        }

        /// <summary>A target lowered in Remote Config can already be met by today's progress.</summary>
        void CompleteLoweredTargets()
        {
            bool any = false;
            for (int i = 0; i < ActiveChallenges.Length && i < Progress.Length; i++)
            {
                if (CompletionBits[i] != 0 || ActiveChallenges[i] == null || Progress[i] < ActiveChallenges[i].TargetValue) continue;
                CompletionBits[i] = 1;
                any = true;
            }
            if (!any) return;
            GrantAllDoneBonusIfEarned();
            StoreLocally();
        }

        string Signature()
        {
            var sb = new System.Text.StringBuilder(_save?.ChallengeSetDate);
            foreach (var d in ActiveChallenges)
                if (d != null) sb.Append('|').Append(d.Id).Append(d.Title).Append(d.Description).Append(d.TargetValue).Append(d.RewardPoints).Append(d.Difficulty);
            foreach (int b in CompletionBits) sb.Append(b);
            return sb.ToString();
        }

        static string SetIds(ChallengeDefinition[] set)
        {
            var ids = new string[set.Length];
            for (int i = 0; i < set.Length; i++) ids[i] = string.IsNullOrEmpty(set[i].Id) ? set[i].Title : set[i].Id;
            return string.Join(",", ids);
        }

        // ── Load progress from Cloud Save or local ───────────────────
        async Task LoadProgressAsync()
        {
            int count = ActiveChallenges.Length;
            // Claimed points wait in the local save until the next run starts; restore them on every launch
            // (the signed-in path used to skip this, so claimed points were lost if the app restarted first).
            PendingRewardPoints = _save.PendingRewardPoints;

            if (IsOnline)
            {
                try
                {
                    var keys = new HashSet<string>
                    {
                        CloudKey_Progress,
                        CloudKey_Bits,
                        CloudKey_Claimed,
                        CloudKey_SetDate,
                        CloudKey_SetIds,
                        CloudKey_BonusDate
                    };

                    var data = await CloudSaveService.Instance.Data.Player.LoadAsync(keys);

                    Progress = DeserializeIntArray(data, CloudKey_Progress, count);
                    CompletionBits = DeserializeIntArray(data, CloudKey_Bits, count);
                    Claimed = DeserializeBoolArray(data, CloudKey_Claimed, count);

                    if (data.TryGetValue(CloudKey_SetDate, out var dateItem))
                        _save.ChallengeSetDate = dateItem.Value.GetAs<string>() ?? "";
                    if (data.TryGetValue(CloudKey_SetIds, out var idsItem))
                        _save.ChallengeSetIds = idsItem.Value.GetAs<string>() ?? "";
                    if (data.TryGetValue(CloudKey_BonusDate, out var bonusItem))
                        _save.ChallengeBonusDate = bonusItem.Value.GetAs<string>() ?? "";

                    // Sync to local save as backup
                    StoreLocally();

                    Debug.Log("[ChallengeProvider] Progress loaded from Cloud Save.");
                    return;
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[ChallengeProvider] Cloud Save load failed, using local: " + e.Message);
                }
            }

            // Fallback to local
            Progress = EnsureLength(_save.ChallengeProgress, count);
            CompletionBits = EnsureLength(_save.ChallengeBits, count);
            Claimed = EnsureLength(_save.ChallengeClaimed, count); // kept locally too, so an offline claim can't repeat
        }

        // ── Daily rotation ───────────────────────────────────────────
        /// <summary>
        /// Moves to today's challenges when the UTC day has changed (also mid-session: called as each run starts), or
        /// when the saved progress belongs to a different set. Returns true when progress was reset.
        /// </summary>
        public bool EnsureToday()
        {
            if (_save == null) return false;
            string today = TodayUtc;
            if (_save.ChallengeSetDate != today) ActiveChallenges = PickFor(today);

            string ids = SetIds(ActiveChallenges);
            if (_save.ChallengeSetDate == today && _save.ChallengeSetIds == ids &&
                Progress.Length == ActiveChallenges.Length) return false;

            Debug.Log($"[ChallengeProvider] New challenge set for {today}: {ids}");
            int count = ActiveChallenges.Length;
            Progress = new int[count];
            CompletionBits = new int[count];
            Claimed = new bool[count];
            _save.ChallengeSetDate = today;
            _save.ChallengeSetIds = ids;
            // The all-done bonus belongs to the set it was earned on. Without this, finishing one set and then
            // getting another the same day (a Remote Config change) showed "completed" and blocked the new bonus.
            _save.ChallengeBonusDate = "";
            StoreLocally();
            return true;
        }

        // ── Record progress for a specific challenge ─────────────────
        public void RecordProgress(int index, int value)
        {
            if (index < 0 || index >= ActiveChallenges.Length) return;
            if (CompletionBits[index] != 0) return; // already complete

            Progress[index] = Mathf.Max(Progress[index], value);

            if (Progress[index] >= ActiveChallenges[index].TargetValue)
            {
                CompletionBits[index] = 1;
                GrantAllDoneBonusIfEarned();
            }
        }

        /// <summary>The moment the day's last challenge completes, the all-done bonus waits for the next run.</summary>
        void GrantAllDoneBonusIfEarned()
        {
            if (ActiveChallenges.Length == 0 || AllDoneBonusGranted) return;
            foreach (int bit in CompletionBits)
                if (bit == 0) return;
            _save.ChallengeBonusDate = _save.ChallengeSetDate;
            AddBonusPoints(AllDoneBonusPoints);
            try { AllChallengesDone?.Invoke(_save.ChallengeSetDate); }
            catch (Exception e) { Debug.LogWarning("[ChallengeProvider] AllChallengesDone handler failed: " + e.Message); }
        }

        /// <summary>Points that start the next run (claimed challenges, the all-done bonus, the 7-day streak).</summary>
        public void AddBonusPoints(int points)
        {
            if (points <= 0) return;
            PendingRewardPoints += points;
            _save.PendingRewardPoints = PendingRewardPoints;
            LocalProgress.Save(_save);
        }

        // ── Claim reward ─────────────────────────────────────────────
        public bool ClaimReward(int index)
        {
            if (index < 0 || index >= ActiveChallenges.Length) return false;
            if (CompletionBits[index] == 0 || Claimed[index]) return false;

            Claimed[index] = true;
            _save.ChallengeClaimed = (bool[])Claimed.Clone();
            AddBonusPoints(ActiveChallenges[index].RewardPoints);
            return true;
        }

        /// <summary>Consume pending reward points (call at run start).</summary>
        public int ConsumePendingRewards()
        {
            int pts = PendingRewardPoints;
            PendingRewardPoints = 0;
            _save.PendingRewardPoints = 0;
            LocalProgress.Save(_save);
            return pts;
        }

        // ── Save progress to Cloud Save + local ──────────────────────
        public async Task SaveAsync()
        {
            // Always persist locally
            StoreLocally();

            if (!IsOnline) return;

            try
            {
                var data = new Dictionary<string, object>
                {
                    { CloudKey_Progress, JsonUtility.ToJson(new IntArrayWrapper { Values = Progress }) },
                    { CloudKey_Bits, JsonUtility.ToJson(new IntArrayWrapper { Values = CompletionBits }) },
                    { CloudKey_Claimed, JsonUtility.ToJson(new BoolArrayWrapper { Values = Claimed }) },
                    { CloudKey_SetDate, _save.ChallengeSetDate },
                    { CloudKey_SetIds, _save.ChallengeSetIds ?? "" },
                    { CloudKey_BonusDate, _save.ChallengeBonusDate ?? "" }
                };

                await CloudSaveService.Instance.Data.Player.SaveAsync(data);
                Debug.Log("[ChallengeProvider] Progress saved to Cloud Save.");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ChallengeProvider] Cloud Save write failed: " + e.Message);
            }
        }

        void StoreLocally()
        {
            _save.ChallengeProgress = (int[])Progress.Clone();
            _save.ChallengeBits = (int[])CompletionBits.Clone();
            _save.ChallengeClaimed = (bool[])Claimed.Clone();
            LocalProgress.Save(_save);
        }

        // ── Get display data for the UI ──────────────────────────────
        public ChallengeDisplayData[] GetDisplayData()
        {
            var result = new ChallengeDisplayData[ActiveChallenges.Length];
            for (int i = 0; i < ActiveChallenges.Length; i++)
            {
                var def = ActiveChallenges[i];
                result[i] = new ChallengeDisplayData
                {
                    Title = def.Title,
                    Description = def.Description,
                    Type = def.Type,
                    Difficulty = def.Difficulty,
                    Progress = Mathf.Min(Progress[i], def.TargetValue),
                    TargetValue = def.TargetValue,
                    Completed = CompletionBits[i] != 0,
                    Claimed = Claimed[i],
                    RewardPoints = def.RewardPoints
                };
            }
            return result;
        }

        /// <summary>
        /// Returns the time remaining until the next daily rotation (midnight UTC).
        /// </summary>
        public TimeSpan GetTimeUntilReset()
        {
            var now = DateTime.UtcNow;
            var midnight = now.Date.AddDays(1);
            return midnight - now;
        }

        // ── Helpers ──────────────────────────────────────────────────
        static T[] EnsureLength<T>(T[] arr, int len)
        {
            if (arr != null && arr.Length >= len) return arr;
            var n = new T[len];
            if (arr != null) Array.Copy(arr, n, Math.Min(arr.Length, len));
            return n;
        }

        static int[] DeserializeIntArray(Dictionary<string, Unity.Services.CloudSave.Models.Item> data, string key, int count)
        {
            if (data.TryGetValue(key, out var item))
            {
                try
                {
                    var wrapper = JsonUtility.FromJson<IntArrayWrapper>(item.Value.GetAs<string>());
                    if (wrapper?.Values != null && wrapper.Values.Length >= count)
                        return wrapper.Values;
                }
                catch { }
            }
            return new int[count];
        }

        static bool[] DeserializeBoolArray(Dictionary<string, Unity.Services.CloudSave.Models.Item> data, string key, int count)
        {
            if (data.TryGetValue(key, out var item))
            {
                try
                {
                    var wrapper = JsonUtility.FromJson<BoolArrayWrapper>(item.Value.GetAs<string>());
                    if (wrapper?.Values != null && wrapper.Values.Length >= count)
                        return wrapper.Values;
                }
                catch { }
            }
            return new bool[count];
        }

        [Serializable]
        class IntArrayWrapper { public int[] Values; }

        [Serializable]
        class BoolArrayWrapper { public bool[] Values; }
    }
}
