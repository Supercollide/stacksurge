using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Unity.Services.Authentication;
using Unity.Services.Leaderboards;
using Unity.Services.Leaderboards.Models;
using UnityEngine;

namespace StackSurge.Meta
{
    /// <summary>
    /// Data returned per leaderboard row to the UI layer.
    /// Named *Data to avoid collision with the SDK's own LeaderboardEntry model.
    /// Serializable so the leaderboard panel can keep the last list on the device.
    /// </summary>
    [Serializable]
    public struct LeaderboardEntryData
    {
        public int    Rank;
        public string PlayerId;
        public string PlayerName;
        public double Score;
        public bool   IsCurrentPlayer;
    }

    public enum LeaderboardScope
    {
        Daily,
        Weekly,
        AllTime
    }

    /// <summary>One player's place on one board, for their profile.</summary>
    public struct BoardPlace
    {
        public bool   Loaded;   // false: the board could not be read
        public bool   HasScore; // false: no score on this board yet (today, this week, ever)
        public double Score;
        public int    Rank;     // 1 = top of the board
    }

    /// <summary>
    /// Thin async wrapper around Unity Gaming Services Leaderboards.
    /// Supports daily, weekly, and all-time leaderboards via separate leaderboard IDs.
    ///
    /// Offline behaviour: scores are saved locally and submitted automatically the next time
    /// the service is online (either at startup or after reconnecting).
    /// </summary>
    public class LeaderboardService
    {
        const string DailyLeaderboardId   = "daily_highs";
        const string WeeklyLeaderboardId  = "weekly_highs";
        const string AllTimeLeaderboardId = "all_time_highs";
        const int    TopCount             = 15;

        readonly IOnlineConnection _connection;
        readonly SaveData          _save;
        readonly FriendsService    _friendsService;

        bool _isOnline => _connection != null && _connection.IsOnline;

        public LeaderboardService(IOnlineConnection connection, SaveData save, FriendsService friendsService = null)
        {
            _connection     = connection;
            _save           = save;
            _friendsService = friendsService;

            // Flush any score that was queued while the player was offline
            if (_isOnline) CatchUp();
            if (_connection != null) _connection.WentOnline += CatchUp;
        }

        /// <summary>Sends what waited for a connection: the best offline score, and a name changed while offline.</summary>
        void CatchUp()
        {
            if (_save == null) return;
            if (_save.PendingLeaderboardScore >= 0) _ = FlushPendingScoreAsync();
            if (!string.IsNullOrEmpty(_save.PendingPlayerName)) _ = SetPlayerNameAsync(_save.PendingPlayerName);
        }

        /// <summary>When the game is offline, asks the connection to try signing in again (it limits how often).</summary>
        async Task ReconnectIfOfflineAsync(bool userAction)
        {
            if (!_isOnline && _connection != null) await _connection.TryReconnectAsync(userAction);
        }

        // ── Submit ──────────────────────────────────────────────────────────
        static readonly string[] AllBoards = { DailyLeaderboardId, WeeklyLeaderboardId, AllTimeLeaderboardId };

        /// <summary>
        /// Submits the player's score to the daily, weekly and all-time boards. The score is kept on the phone first and
        /// cleared once every board has it, so a game closed mid-send, or played offline, sends it on the next sign-in.
        /// The dashboard "Best score" update type means UGS only stores the value if it is higher.
        /// </summary>
        /// <param name="score">The run's score.</param>
        /// <param name="previousBest">The player's all-time best BEFORE this run, or -1 if unknown.
        /// Friend "overtaken" notifications only fire when this run is a new personal best.</param>
        public async Task SubmitScoreAsync(int score, int previousBest = -1)
        {
            // Google's pre-launch robots play real runs; keep them off the leaderboard (not queued either).
            if (PlayTestDevice.IsTestLab) return;

            QueueForLater(score, DateTime.UtcNow.Ticks);

            await ReconnectIfOfflineAsync(userAction: false);
            if (!CanSend) return; // sent with the next score or sign-in

            if (await SubmitToCloudAsync(score, previousBest, AllBoards))
            {
                // Every board now holds this score or better, which covers a queued score that wasn't higher.
                if (_save != null && _save.PendingLeaderboardScore >= 0 && _save.PendingLeaderboardScore <= score)
                    ClearQueue();
                if (_save != null && _save.PendingLeaderboardScore >= 0) _ = FlushPendingScoreAsync();
            }
        }

        /// <summary>
        /// Online as this phone's own player. False while the game is briefly signed in as a linked Play Games player
        /// to show their profile, so nothing of this phone's goes to that player's entries.
        /// </summary>
        bool CanSend => _isOnline && AuthenticationService.Instance.Profile != PlayGamesAccount.PeekProfile;

        /// <summary>Keeps the best score not yet on every board, with when it was made, for the next sign-in.</summary>
        void QueueForLater(int score, long madeTicks)
        {
            if (_save == null || score <= _save.PendingLeaderboardScore) return;
            _save.PendingLeaderboardScore = score;
            _save.PendingLeaderboardScoreTicks = madeTicks;
            LocalProgress.Save(_save);
        }

        void ClearQueue()
        {
            _save.PendingLeaderboardScore = -1;
            _save.PendingLeaderboardScoreTicks = 0;
            LocalProgress.Save(_save);
        }

        // ── Flush pending score ─────────────────────────────────────────────
        bool _flushing;

        private async Task FlushPendingScoreAsync()
        {
            if (_flushing || _save == null || _save.PendingLeaderboardScore < 0 || !CanSend) return;
            _flushing = true;
            try
            {
                int pending = _save.PendingLeaderboardScore;
                long made = _save.PendingLeaderboardScoreTicks;
                Debug.Log($"[LeaderboardService] Sending queued score: {pending}");

                // A late score still counts for all time, but for today or this week only if that board hasn't reset
                // since the game was played (otherwise yesterday's score would show on today's board).
                var boards = new List<string> { AllTimeLeaderboardId };
                foreach (string id in new[] { DailyLeaderboardId, WeeklyLeaderboardId })
                {
                    bool? samePeriod = await StillSamePeriodAsync(id, made);
                    if (samePeriod == null) return; // couldn't check; try again with the next score or sign-in
                    if (samePeriod.Value) boards.Add(id);
                }

                // Previous best unknown for a queued score; skip friend notifications to avoid spurious pushes.
                bool sent = await SubmitToCloudAsync(pending, previousBest: int.MaxValue, boards);

                // Clear the queue only when the boards took it, and only if no higher score was queued meanwhile.
                if (sent && _save.PendingLeaderboardScore == pending) ClearQueue();
            }
            finally
            {
                _flushing = false;
            }
        }

        /// <summary>
        /// True when the board hasn't reset since the given time, false when it has (or the time is unknown),
        /// null when the server couldn't be asked.
        /// </summary>
        static async Task<bool?> StillSamePeriodAsync(string leaderboardId, long madeTicks)
        {
            if (madeTicks <= 0) return false;
            try
            {
                // The most recent archived version ends where the current period starts.
                var versions = await LeaderboardsService.Instance.GetVersionsAsync(leaderboardId, new GetVersionsOptions { Limit = 1 });
                if (versions?.Results == null || versions.Results.Count == 0) return true; // never reset
                DateTime end = versions.Results[0].End;
                DateTime periodStart = end.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(end, DateTimeKind.Utc) : end.ToUniversalTime();
                return new DateTime(madeTicks, DateTimeKind.Utc) >= periodStart;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[LeaderboardService] Couldn't read when '{leaderboardId}' last reset: " + e.Message);
                return null;
            }
        }

        // ── Internal submit ─────────────────────────────────────────────────
        /// <summary>
        /// Sends the score to the given boards, all at once rather than one after another, so a game closed right after
        /// the game over doesn't leave the later boards without it. True when every board took it.
        /// </summary>
        private async Task<bool> SubmitToCloudAsync(int score, int previousBest, IReadOnlyList<string> boards)
        {
            bool[] sent = await Task.WhenAll(boards.Select(id => SendToBoardAsync(id, score)));

            // The "you passed a friend" push is about the all-time board, so only once that board has the score.
            int allTime = Array.IndexOf(boards.ToArray(), AllTimeLeaderboardId);
            if (allTime >= 0 && sent[allTime]) await NotifyOvertakenFriendsAsync(score, previousBest);
            return sent.All(s => s);
        }

        static async Task<bool> SendToBoardAsync(string leaderboardId, int score)
        {
            try
            {
                await LeaderboardsService.Instance.AddPlayerScoreAsync(leaderboardId, score);
                Debug.Log($"[LeaderboardService] Score {score} submitted to '{leaderboardId}'.");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[LeaderboardService] Submit failed for '{leaderboardId}': " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// Notifies friends whose all-time score this run just passed. Only runs on a new personal best,
        /// and only for friends who were at or above the previous best, so nobody is pinged twice.
        /// </summary>
        private async Task NotifyOvertakenFriendsAsync(int score, int previousBest)
        {
            if (_friendsService == null) return;
            if (previousBest >= 0 && score <= previousBest) return; // not a new personal best

            try
            {
                var friendIds = await _friendsService.GetFriendPlayerIdsAsync();
                if (friendIds == null || friendIds.Count == 0) return;

                var friendEntries = await GetFriendsScoresAsync(LeaderboardScope.AllTime, friendIds);
                if (friendEntries == null) return; // couldn't load; try again on the next best
                var passed = new List<LeaderboardEntryData>();
                foreach (var friend in friendEntries)
                {
                    if (friend.IsCurrentPlayer || friend.Score <= 0) continue;
                    if (score <= friend.Score) continue;                          // not beaten
                    if (previousBest >= 0 && friend.Score < previousBest) continue; // were already above them

                    passed.Add(friend);
                    _ = NotificationService.Instance?.PushFriendBeatScoreAsync(friend.PlayerId, score, "AllTime");
                }

                // One toast for the whole submit, naming the strongest friend passed.
                if (passed.Count > 0)
                {
                    var names = passed.OrderByDescending(f => f.Score).Select(f => f.PlayerName).ToList();
                    NotificationService.Instance?.ShowBeatFriendsToast(names, score);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[LeaderboardService] Check beaten friend scores warning: {ex.Message}");
            }
        }

        private static string GetLeaderboardId(LeaderboardScope scope)
        {
            return scope switch
            {
                LeaderboardScope.Daily   => DailyLeaderboardId,
                LeaderboardScope.Weekly  => WeeklyLeaderboardId,
                _                        => AllTimeLeaderboardId,
            };
        }

        // ── Next reset ──────────────────────────────────────────────────────
        /// <summary>
        /// When the board next resets, as Unity has it scheduled (UTC). Null for the all-time board, which never
        /// resets, and when Unity can't be asked.
        /// </summary>
        public async Task<DateTime?> GetNextResetUtcAsync(LeaderboardScope scope)
        {
            if (scope == LeaderboardScope.AllTime || !_isOnline) return null;
            try
            {
                var versions = await LeaderboardsService.Instance.GetVersionsAsync(GetLeaderboardId(scope), new GetVersionsOptions { Limit = 1 });
                if (versions == null || versions.NextReset == default) return null;
                DateTime next = versions.NextReset;
                next = next.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(next, DateTimeKind.Utc) : next.ToUniversalTime();
                return next > DateTime.UtcNow ? next : (DateTime?)null;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[LeaderboardService] Couldn't read when '{GetLeaderboardId(scope)}' next resets: " + e.Message);
                return null;
            }
        }

        // ── Fetch top scores ────────────────────────────────────────────────
        /// <summary>
        /// Top scores for the scope. An empty array means the board has no scores yet; null means they could not be
        /// loaded (offline or a service error), so the UI can tell "nobody has played" from "try again".
        /// </summary>
        public async Task<LeaderboardEntryData[]> GetTopScoresAsync(LeaderboardScope scope = LeaderboardScope.AllTime)
        {
            await ReconnectIfOfflineAsync(userAction: true);
            if (!_isOnline) return null;
            try
            {
                var options = new GetScoresOptions { Limit = TopCount, Offset = 0 };
                string leaderboardId = GetLeaderboardId(scope);
                var page = await LeaderboardsService.Instance.GetScoresAsync(leaderboardId, options);

                string currentId = AuthenticationService.Instance.PlayerId;
                var entries = new LeaderboardEntryData[page.Results.Count];
                Debug.Log($"[LeaderboardService] Fetched {page.Results.Count} scores from '{leaderboardId}'.");

                for (int i = 0; i < page.Results.Count; i++)
                {
                    LeaderboardEntry r = page.Results[i];
                    entries[i] = new LeaderboardEntryData
                    {
                        Rank            = r.Rank + 1, // SDK ranks are 0-indexed
                        PlayerId        = r.PlayerId,
                        PlayerName      = string.IsNullOrEmpty(r.PlayerName)
                                              ? FormatAnonymousId(r.PlayerId)
                                              : r.PlayerName,
                        Score           = r.Score,
                        IsCurrentPlayer = r.PlayerId == currentId
                    };
                }
                return entries;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[LeaderboardService] Fetch failed: " + e.Message);
                return null;
            }
        }

        // ── Fetch friend scores ─────────────────────────────────────────────
        /// <summary>Your score and your friends' scores, highest first. Empty = none yet; null = could not load.</summary>
        public async Task<LeaderboardEntryData[]> GetFriendsScoresAsync(
            LeaderboardScope scope = LeaderboardScope.AllTime,
            List<string> friendPlayerIds = null)
        {
            await ReconnectIfOfflineAsync(userAction: true);
            if (!_isOnline) return null;

            try
            {
                string currentId = AuthenticationService.Instance != null && AuthenticationService.Instance.IsSignedIn
                    ? AuthenticationService.Instance.PlayerId
                    : null;

                var targetIds = new List<string>();
                if (!string.IsNullOrEmpty(currentId))
                    targetIds.Add(currentId);

                if (friendPlayerIds != null)
                {
                    foreach (var id in friendPlayerIds)
                    {
                        if (!string.IsNullOrEmpty(id) && !targetIds.Contains(id))
                            targetIds.Add(id);
                    }
                }

                if (targetIds.Count == 0) return Array.Empty<LeaderboardEntryData>();

                string leaderboardId = GetLeaderboardId(scope);
                var resultPage = await LeaderboardsService.Instance.GetScoresByPlayerIdsAsync(leaderboardId, targetIds);

                if (resultPage == null || resultPage.Results == null || resultPage.Results.Count == 0)
                    return Array.Empty<LeaderboardEntryData>();

                // Sort results by score descending
                var sortedResults = resultPage.Results.OrderByDescending(r => r.Score).ToList();
                var entries = new LeaderboardEntryData[sortedResults.Count];

                for (int i = 0; i < sortedResults.Count; i++)
                {
                    LeaderboardEntry r = sortedResults[i];
                    entries[i] = new LeaderboardEntryData
                    {
                        Rank            = i + 1, // Relative rank among friends
                        PlayerId        = r.PlayerId,
                        PlayerName      = string.IsNullOrEmpty(r.PlayerName)
                                              ? FormatAnonymousId(r.PlayerId)
                                              : r.PlayerName,
                        Score           = r.Score,
                        IsCurrentPlayer = r.PlayerId == currentId
                    };
                }

                return entries;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[LeaderboardService] GetFriendsScores failed: " + e.Message);
                return null;
            }
        }

        // ── Fetch one player's places ───────────────────────────────────────
        static readonly LeaderboardScope[] ProfileScopes = { LeaderboardScope.Daily, LeaderboardScope.Weekly, LeaderboardScope.AllTime };

#if STACKSURGE_SHOTS
        static readonly bool SampleDataBuild = true;  // screenshot builds show sample places while offline
#else
        static readonly bool SampleDataBuild = false;
#endif

        /// <summary>
        /// A player's score and rank on the daily, weekly and all-time boards, in that order, for their profile.
        /// Each board is read on its own, so one that fails comes back not Loaded and the others still show.
        /// </summary>
        public async Task<BoardPlace[]> GetPlayerPlacesAsync(string playerId)
        {
            var places = new BoardPlace[ProfileScopes.Length];
            if (string.IsNullOrEmpty(playerId)) return places;
            if (!_isOnline && SampleDataBuild) return SamplePlaces(playerId);

            await ReconnectIfOfflineAsync(userAction: true);
            if (!_isOnline) return places;

            var reads = new Task<BoardPlace>[ProfileScopes.Length];
            for (int i = 0; i < reads.Length; i++) reads[i] = GetPlaceAsync(GetLeaderboardId(ProfileScopes[i]), playerId);
            return await Task.WhenAll(reads);
        }

        static async Task<BoardPlace> GetPlaceAsync(string leaderboardId, string playerId)
        {
            try
            {
                var page = await LeaderboardsService.Instance.GetScoresByPlayerIdsAsync(leaderboardId, new List<string> { playerId });
                LeaderboardEntry entry = page?.Results?.FirstOrDefault(r => r.PlayerId == playerId);
                return entry == null
                    ? new BoardPlace { Loaded = true }
                    : new BoardPlace { Loaded = true, HasScore = true, Score = entry.Score, Rank = entry.Rank + 1 }; // SDK ranks are 0-indexed
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[LeaderboardService] Place on '{leaderboardId}' for {playerId} failed: " + e.Message);
                return new BoardPlace();
            }
        }

        /// <summary>Screenshot builds offline: places picked from the player ID, so each sample friend stays the same.</summary>
        static BoardPlace[] SamplePlaces(string playerId)
        {
            int hash = 0;
            foreach (char c in playerId) hash = unchecked(hash * 31 + c);
            hash &= 0x7fffffff;
            int allTime = 40000 + hash % 90000;
            return new[]
            {
                hash % 4 == 0 ? new BoardPlace { Loaded = true } // no game today yet
                              : new BoardPlace { Loaded = true, HasScore = true, Score = allTime / 3, Rank = 1 + hash % 9 },
                new BoardPlace { Loaded = true, HasScore = true, Score = allTime / 2, Rank = 2 + hash % 30 },
                new BoardPlace { Loaded = true, HasScore = true, Score = allTime, Rank = 3 + hash % 400 },
            };
        }

        /// <summary>
        /// Puts a best score on the all-time board only (the board keeps the higher of the two). For the best score a
        /// phone brings along when it switches to another player, and for a best the board is missing (a game closed
        /// while its score was being sent): no friend pushes, and the daily and weekly boards are left alone because
        /// the score may not be from today.
        /// </summary>
        public async Task SubmitAllTimeBestAsync(int score)
        {
            if (score <= 0 || PlayTestDevice.IsTestLab || !CanSend) return;
            try
            {
                await LeaderboardsService.Instance.AddPlayerScoreAsync(AllTimeLeaderboardId, score);
                Debug.Log($"[LeaderboardService] Best score {score} carried over to '{AllTimeLeaderboardId}'.");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[LeaderboardService] Carrying the best score over failed: " + e.Message);
            }
        }

        // ── Fetch current player's own entry ────────────────────────────────
        /// <summary>
        /// Returns the current player's leaderboard entry for the given scope,
        /// or null if they have no score or the service is offline.
        /// </summary>
        public async Task<LeaderboardEntryData?> GetPlayerEntryAsync(LeaderboardScope scope = LeaderboardScope.AllTime)
        {
            await ReconnectIfOfflineAsync(userAction: true);
            if (!_isOnline) return null;
            try
            {
                string leaderboardId = GetLeaderboardId(scope);
                var result = await LeaderboardsService.Instance.GetPlayerScoreAsync(leaderboardId);
                if (result == null) return null;

                string currentId = AuthenticationService.Instance.PlayerId;
                return new LeaderboardEntryData
                {
                    Rank            = result.Rank + 1,
                    PlayerId        = result.PlayerId,
                    PlayerName      = string.IsNullOrEmpty(result.PlayerName)
                                          ? FormatAnonymousId(result.PlayerId)
                                          : result.PlayerName,
                    Score           = result.Score,
                    IsCurrentPlayer = true
                };
            }
            catch (Exception e)
            {
                Debug.LogWarning("[LeaderboardService] GetPlayerEntry failed: " + e.Message);
                return null;
            }
        }

        // ── Set display name ────────────────────────────────────────────────
        /// <summary>
        /// Updates the player name on UGS Authentication. The leaderboard will
        /// reflect this name on subsequent score submissions and fetches.
        /// </summary>
        public async Task SetPlayerNameAsync(string name)
        {
            if (!_isOnline)
            {
                RememberPendingName(name); // sent when the game next signs in
                return;
            }
            try
            {
                await AuthenticationService.Instance.UpdatePlayerNameAsync(name);
                Debug.Log("[LeaderboardService] Player name updated to: " + name);
                RememberPendingName(""); // this name is the newest, whether it was typed now or waited offline
            }
            catch (Exception e)
            {
                Debug.LogWarning("[LeaderboardService] Name update failed: " + e.Message);
            }
        }

        void RememberPendingName(string name)
        {
            if (_save == null || _save.PendingPlayerName == name) return;
            _save.PendingPlayerName = name;
            LocalProgress.Save(_save);
        }

        // ── Helpers ─────────────────────────────────────────────────────────
        static string FormatAnonymousId(string id)
        {
            if (string.IsNullOrEmpty(id)) return "Player";
            return "Player #" + (id.Length >= 6 ? id.Substring(id.Length - 6).ToUpper() : id.ToUpper());
        }
    }
}
