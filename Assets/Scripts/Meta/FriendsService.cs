using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Unity.Services.Authentication;
using Unity.Services.CloudSave;
using Unity.Services.CloudSave.Models;
using Unity.Services.CloudSave.Models.Data.Player;
using Unity.Services.Friends.Models;
using Unity.Services.Friends.Notifications;
using UnityEngine;

// Alias to avoid name collision between StackSurge.Meta.FriendsService and Unity.Services.Friends.FriendsService
using UgsFriendsService = Unity.Services.Friends.FriendsService;
using SaveOptions = Unity.Services.CloudSave.Models.Data.Player.SaveOptions;
using LoadOptions = Unity.Services.CloudSave.Models.Data.Player.LoadOptions;

namespace StackSurge.Meta
{
    public enum PresenceStatus
    {
        Offline,
        Online,
        InGame,
        Busy
    }

    public struct FriendData
    {
        public string RelationshipId;
        public string PlayerId;
        public string PlayerName;
        public PresenceStatus Status;
        public string Activity;
    }

    public struct FriendRequestData
    {
        public string RelationshipId;
        public string PlayerId;
        public string PlayerName;
        public bool IsIncoming;
    }

    /// <summary>How the local player relates to another player. Used by the leaderboard to pick the row button state.</summary>
    public enum FriendRelationState
    {
        None,
        Friend,
        OutgoingPending,
        IncomingPending,
        Blocked,
        Self
    }

    public enum FriendRequestResult
    {
        Sent,
        AlreadyFriends,
        AlreadyPending,
        TargetDisallows,
        Blocked,
        NotFound,
        Failed
    }

    /// <summary>
    /// Publicly readable social preferences stored in Cloud Save (public access class)
    /// so other clients can honour them before contacting this player.
    /// </summary>
    [Serializable]
    public class SocialPrefs
    {
        public bool allowFriendRequests = true;
        public bool notifyFriendActivity = true;
        /// <summary>The badge on this player's profile as app versions before ten tiers read it, "achievement:tier"
        /// with six tiers (e.g. "chain:3"); "" for none.</summary>
        public string badge = "";
        /// <summary>The same badge by its picture, "achievement@step" (e.g. "chain@6"); "" for none or from an older version.</summary>
        public string badgeStep = "";

        /// <summary>The daily streak when this was published; -1 from app versions that don't publish streaks.</summary>
        public int streak = -1;
        /// <summary>When that streak runs out, in UTC ticks: the end of the day after the player's last finished game,
        /// in their own time zone. 0 with no streak.</summary>
        public long streakEndsUtcTicks;
        /// <summary>The player's longest streak ever; -1 from app versions that don't publish streaks.</summary>
        public int longestStreak = -1;

        /// <summary>The badge to show for this player: by picture when published, else the older tier of six.</summary>
        public string ShownBadge() => !string.IsNullOrEmpty(badgeStep) ? badgeStep : badge ?? "";

        /// <summary>False for players on app versions from before streaks were published.</summary>
        public bool SharesStreaks() => streak >= 0 && longestStreak >= 0;

        /// <summary>The streak as it stands now: 0 once the day it had to be kept by has ended, even if the player
        /// hasn't opened the game since to publish that.</summary>
        public int StreakNow(DateTime utcNow) => streak > 0 && utcNow.Ticks < streakEndsUtcTicks ? streak : 0;
    }

    /// <summary>
    /// Async service wrapper for Unity Gaming Services (UGS) Friends.
    /// Handles friend listing, sending/accepting requests, removing friends, blocking users,
    /// presence tracking and public social preferences. Screenshot builds get sample data while offline.
    /// </summary>
    public class FriendsService
    {
        public const string SocialPrefsCloudSaveKey = "social_prefs";

        private static readonly TimeSpan RefreshThrottle = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan PrefsCacheTtl = TimeSpan.FromSeconds(60);

        private readonly IOnlineConnection _connection;
        private readonly SaveData _save;
        private bool _isOnline => _connection != null && _connection.IsOnline;
        private bool _isInitialized = false;
        private Task _initTask;
        private DateTime _lastRefreshUtc = DateTime.MinValue;
        private Task _refreshTask;

        // Member IDs whose accept/send we handled locally, so the echo event does not toast twice.
        private readonly HashSet<string> _locallyHandledMembers = new HashSet<string>();

        // Cache of other players' public social prefs.
        private readonly Dictionary<string, (SocialPrefs prefs, DateTime fetchedUtc)> _prefsCache =
            new Dictionary<string, (SocialPrefs, DateTime)>();

        public event Action OnFriendsUpdated;

        // Sample friends and requests, for screenshot builds only (STACKSURGE_SHOTS). Every other build shows an
        // offline message when the friends server can't be reached, so players never see made-up names.
#if STACKSURGE_SHOTS
        private static readonly bool SampleDataBuild = true;
#else
        private static readonly bool SampleDataBuild = false;
#endif
        private readonly bool _useSampleData;

        // Sample storage (screenshot builds while offline)
        private readonly List<FriendData> _mockFriends = new List<FriendData>();
        private readonly List<FriendRequestData> _mockRequests = new List<FriendRequestData>();
        private readonly List<string> _mockBlocked = new List<string>();

        public FriendsService(IOnlineConnection connection, SaveData save)
        {
            _connection = connection;
            _save = save;

            _useSampleData = !_isOnline && SampleDataBuild;
            if (_useSampleData) InitializeMockData();

            if (_connection != null) _connection.WentOnline += OnWentOnline;
        }

        // The game started offline and has now signed in: start the Friends SDK and let open screens reload.
        private void OnWentOnline() => _ = StartAfterReconnectAsync();

        private async Task StartAfterReconnectAsync()
        {
            await EnsureInitializedAsync();
            OnFriendsUpdated?.Invoke();
        }

        /// <summary>When the game is offline, asks the connection to try signing in again (it limits how often).</summary>
        private async Task ReconnectIfOfflineAsync()
        {
            if (!_isOnline && _connection != null && !_useSampleData)
                await _connection.TryReconnectAsync(userAction: true);
        }

        private bool IsLive => _isOnline && _isInitialized && UgsFriendsService.Instance != null;

        /// <summary>
        /// False when the friends server can't be reached: offline at launch, or the Friends service failed to start.
        /// The lists come back empty then, and the screen should say so rather than "no friends yet".
        /// </summary>
        public bool IsAvailable => IsLive || _useSampleData;

        /// <summary>True when signed in, so <see cref="GetCurrentPlayerId"/> returns a real ID others can use.</summary>
        public bool HasPlayerId => _isOnline && AuthenticationService.Instance != null && AuthenticationService.Instance.IsSignedIn;

        // ── Initialization ──────────────────────────────────────────────────
        /// <summary>
        /// Initializes the UGS Friends SDK once. Concurrent callers share the same in-flight task
        /// so the SDK events are never subscribed twice.
        /// </summary>
        public Task EnsureInitializedAsync()
        {
            if (!_isOnline || _isInitialized) return Task.CompletedTask;
            if (_initTask != null && !_initTask.IsCompleted) return _initTask; // a finished, failed attempt may run again

            _initTask = InitializeInternalAsync();
            return _initTask;
        }

        private async Task InitializeInternalAsync()
        {
            try
            {
                if (UgsFriendsService.Instance != null && AuthenticationService.Instance != null && AuthenticationService.Instance.IsSignedIn)
                {
                    await UgsFriendsService.Instance.InitializeAsync();
                    _isInitialized = true;
                    _lastRefreshUtc = DateTime.UtcNow;
                    SubscribeToServiceEvents();
                    WatchSignOut();
                    Debug.Log("[FriendsService] UGS Friends Service initialized successfully.");

                    _ = PublishPresenceAsync(PresenceStatus.Online);
                    _ = PublishSocialPrefsAsync();
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[FriendsService] Initialization failed (falling back to local mode): " + e.Message);
            }
            finally
            {
                _initTask = null;
            }
        }

        /// <summary>
        /// Re-fetches the relationship list from the server. The SDK only refreshes its cache on
        /// InitializeAsync (first call) and on realtime events, so any event missed while the app
        /// was backgrounded would otherwise be invisible until restart.
        /// </summary>
        /// <param name="force">Bypass the throttle window.</param>
        public async Task RefreshAsync(bool force = false)
        {
            await ReconnectIfOfflineAsync();
            await EnsureInitializedAsync();
            if (!IsLive) return;

            if (!force && DateTime.UtcNow - _lastRefreshUtc < RefreshThrottle) return;

            if (_refreshTask != null)
            {
                await _refreshTask;
                return;
            }

            _refreshTask = RefreshInternalAsync();
            try { await _refreshTask; }
            finally { _refreshTask = null; }
        }

        private async Task RefreshInternalAsync()
        {
            try
            {
                await UgsFriendsService.Instance.ForceRelationshipsRefreshAsync();
                _lastRefreshUtc = DateTime.UtcNow;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[FriendsService] Refresh failed: " + e.Message);
            }
        }

        // ── Presence ────────────────────────────────────────────────────────
        /// <summary>
        /// Publishes the local player's presence availability to UGS Friends.
        /// Online on sign-in / resume, Offline on pause / quit. No-op in offline mode.
        /// </summary>
        public async Task PublishPresenceAsync(PresenceStatus status)
        {
            if (!IsLive) return;

            try
            {
                Availability availability = status switch
                {
                    PresenceStatus.Online => Availability.Online,
                    PresenceStatus.Busy   => Availability.Busy,
                    PresenceStatus.InGame => Availability.Online,
                    _                     => Availability.Offline
                };

                await UgsFriendsService.Instance.SetPresenceAvailabilityAsync(availability);
                Debug.Log($"[FriendsService] Presence published: {status}");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[FriendsService] PublishPresence failed: " + e.Message);
            }
        }

        // ── Realtime events ─────────────────────────────────────────────────
        private bool _watchingSignOut;

        /// <summary>Signing out clears the Friends SDK, so the next sign-in (maybe another player) starts it again.</summary>
        private void WatchSignOut()
        {
            if (_watchingSignOut) return;
            _watchingSignOut = true;
            AuthenticationService.Instance.SignedOut += OnSignedOut;
        }

        private void OnSignedOut()
        {
            if (!_isInitialized) return;
            _isInitialized = false;
            try
            {
                UgsFriendsService.Instance.RelationshipAdded -= OnRelationshipAdded;
                UgsFriendsService.Instance.RelationshipDeleted -= OnRelationshipDeleted;
                UgsFriendsService.Instance.PresenceUpdated -= OnPresenceUpdated;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[FriendsService] Failed to unsubscribe from UGS Friends events: " + e.Message);
            }
            _prefsCache.Clear();
            _locallyHandledMembers.Clear();
        }

        /// <summary>
        /// Another player is signed in now (a Play Games switch, or this phone's player back after a look at the
        /// other one): starts the Friends SDK for them and lets open screens reload.
        /// </summary>
        public async Task RestartForSignedInPlayerAsync()
        {
            OnSignedOut();
            await EnsureInitializedAsync();
            OnFriendsUpdated?.Invoke();
        }

        private void SubscribeToServiceEvents()
        {
            try
            {
                UgsFriendsService.Instance.RelationshipAdded += OnRelationshipAdded;
                UgsFriendsService.Instance.RelationshipDeleted += OnRelationshipDeleted;
                UgsFriendsService.Instance.PresenceUpdated += OnPresenceUpdated;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[FriendsService] Failed to subscribe to UGS Friends events: " + e.Message);
            }
        }

        private void OnRelationshipAdded(IRelationshipAddedEvent e)
        {
            _ = HandleRelationshipAddedAsync(e?.Relationship);
        }

        private async Task HandleRelationshipAddedAsync(Relationship eventRel)
        {
            if (eventRel == null) return;
            Debug.Log($"[FriendsService] Relationship added event: {eventRel.Type} ({eventRel.Id})");

            // The event payload's Member can be the local player rather than the other party,
            // so re-fetch and resolve the relationship from the authoritative list.
            await RefreshAsync(force: true);

            Relationship rel = FindRelationshipById(eventRel.Id) ?? eventRel;
            string myId = GetCurrentPlayerId();
            string otherId = rel.Member?.Id;
            string otherName = DisplayNameFor(rel.Member);

            if (string.IsNullOrEmpty(otherId) || otherId == myId)
            {
                // Could not resolve the other party; still refresh the UI but skip any toast.
                OnFriendsUpdated?.Invoke();
                return;
            }

            bool handledLocally = _locallyHandledMembers.Remove(otherId);

            switch (rel.Type)
            {
                case RelationshipType.FriendRequest:
                {
                    bool isIncoming = UgsFriendsService.Instance.IncomingFriendRequests?.Any(r => r.Id == rel.Id) ?? false;
                    if (!isIncoming) break; // Echo of our own outgoing request.

                    if (_save != null && !_save.AllowFriendRequests)
                    {
                        // Enforce "no friend requests" on our side regardless of the sender's client.
                        _ = AutoDeclineAsync(otherId);
                        return;
                    }

                    NotificationService.Instance?.ShowIncomingFriendRequestToast(otherName, otherId);
                    break;
                }
                case RelationshipType.Friend:
                    if (!handledLocally)
                        NotificationService.Instance?.ShowNowFriendsToast(otherName, otherId);
                    break;
            }

            OnFriendsUpdated?.Invoke();
        }

        private async Task AutoDeclineAsync(string memberId)
        {
            try
            {
                await UgsFriendsService.Instance.DeleteIncomingFriendRequestAsync(memberId);
                Debug.Log($"[FriendsService] Auto-declined friend request from {memberId} (requests disabled).");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[FriendsService] Auto-decline failed: " + e.Message);
            }
            OnFriendsUpdated?.Invoke();
        }

        private void OnRelationshipDeleted(IRelationshipDeletedEvent e)
        {
            Debug.Log("[FriendsService] Relationship deleted event received.");
            OnFriendsUpdated?.Invoke();
        }

        private void OnPresenceUpdated(IPresenceUpdatedEvent e)
        {
            OnFriendsUpdated?.Invoke();
        }

        private Relationship FindRelationshipById(string id)
        {
            if (string.IsNullOrEmpty(id) || !IsLive) return null;
            return UgsFriendsService.Instance.Relationships?.FirstOrDefault(r => r.Id == id);
        }

        // ── Identity ────────────────────────────────────────────────────────
        public string GetCurrentPlayerId()
        {
            if (_isOnline && AuthenticationService.Instance != null && AuthenticationService.Instance.IsSignedIn)
            {
                return AuthenticationService.Instance.PlayerId;
            }
            return _save != null ? "OfflineLocalPlayer" : "GuestPlayer";
        }

        /// <summary>Full UGS player name including the discriminator (Name#1234), or a fallback.</summary>
        public string GetCurrentPlayerName()
        {
            if (_isOnline && AuthenticationService.Instance != null && AuthenticationService.Instance.IsSignedIn)
            {
                string n = AuthenticationService.Instance.PlayerName;
                if (!string.IsNullOrEmpty(n)) return n;
            }
            return _save != null && !string.IsNullOrEmpty(_save.PlayerDisplayName) ? _save.PlayerDisplayName : $"A {GameInfo.Name} player";
        }

        // ── Relationship snapshot (sync, from cache) ────────────────────────
        /// <summary>Synchronous lookup against the SDK cache. Call RefreshAsync first if freshness matters.</summary>
        public FriendRelationState GetRelationState(string playerId)
        {
            if (string.IsNullOrEmpty(playerId)) return FriendRelationState.None;
            if (playerId == GetCurrentPlayerId()) return FriendRelationState.Self;

            if (!IsLive)
            {
                if (_mockBlocked.Contains(playerId)) return FriendRelationState.Blocked;
                if (_mockFriends.Any(f => f.PlayerId == playerId)) return FriendRelationState.Friend;
                var req = _mockRequests.FirstOrDefault(r => r.PlayerId == playerId);
                if (!string.IsNullOrEmpty(req.PlayerId)) return req.IsIncoming ? FriendRelationState.IncomingPending : FriendRelationState.OutgoingPending;
                return FriendRelationState.None;
            }

            var svc = UgsFriendsService.Instance;
            if (svc.Blocks?.Any(r => r.Member?.Id == playerId) ?? false) return FriendRelationState.Blocked;
            if (svc.Friends?.Any(r => r.Member?.Id == playerId) ?? false) return FriendRelationState.Friend;
            if (svc.OutgoingFriendRequests?.Any(r => r.Member?.Id == playerId) ?? false) return FriendRelationState.OutgoingPending;
            if (svc.IncomingFriendRequests?.Any(r => r.Member?.Id == playerId) ?? false) return FriendRelationState.IncomingPending;
            return FriendRelationState.None;
        }

        // ── Fetch Friends List ──────────────────────────────────────────────
        public async Task<List<FriendData>> GetFriendsAsync()
        {
            await RefreshAsync();

            if (!IsLive)
                return new List<FriendData>(_mockFriends);

            try
            {
                var friendsList = new List<FriendData>();
                IReadOnlyList<Relationship> relationships = UgsFriendsService.Instance.Friends;
                if (relationships == null) return friendsList;

                foreach (var rel in relationships)
                {
                    var member = rel.Member;
                    PresenceStatus status = PresenceStatus.Offline;
                    if (member?.Presence != null)
                        status = ParsePresenceStatus(member.Presence.Availability);

                    friendsList.Add(new FriendData
                    {
                        RelationshipId = rel.Id,
                        PlayerId = member?.Id ?? "Unknown",
                        PlayerName = DisplayNameFor(member),
                        Status = status,
                        Activity = status == PresenceStatus.Offline ? "Offline" : "Online"
                    });
                }
                return friendsList;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[FriendsService] GetFriends failed: " + e.Message);
                return new List<FriendData>();
            }
        }

        public async Task<List<string>> GetFriendPlayerIdsAsync()
        {
            var friends = await GetFriendsAsync();
            return friends.Select(f => f.PlayerId).Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList();
        }

        // ── Fetch Incoming & Outgoing Requests ──────────────────────────────
        public async Task<List<FriendRequestData>> GetIncomingRequestsAsync()
        {
            await RefreshAsync();

            if (!IsLive)
                return _mockRequests.FindAll(r => r.IsIncoming);

            try
            {
                return MapRequests(UgsFriendsService.Instance.IncomingFriendRequests, isIncoming: true);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[FriendsService] GetIncomingRequests failed: " + e.Message);
                return new List<FriendRequestData>();
            }
        }

        public async Task<List<FriendRequestData>> GetOutgoingRequestsAsync()
        {
            await RefreshAsync();

            if (!IsLive)
                return _mockRequests.FindAll(r => !r.IsIncoming);

            try
            {
                return MapRequests(UgsFriendsService.Instance.OutgoingFriendRequests, isIncoming: false);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[FriendsService] GetOutgoingRequests failed: " + e.Message);
                return new List<FriendRequestData>();
            }
        }

        private List<FriendRequestData> MapRequests(IReadOnlyList<Relationship> rels, bool isIncoming)
        {
            var list = new List<FriendRequestData>();
            if (rels == null) return list;
            foreach (var rel in rels)
            {
                list.Add(new FriendRequestData
                {
                    RelationshipId = rel.Id,
                    PlayerId = rel.Member?.Id ?? "Unknown",
                    PlayerName = DisplayNameFor(rel.Member),
                    IsIncoming = isIncoming
                });
            }
            return list;
        }

        // ── Add / Request Friend ────────────────────────────────────────────
        /// <summary>
        /// Sends a friend request to a player by full name (Name#1234) or Player ID.
        /// Honours the target's public "allow friend requests" preference.
        /// </summary>
        public async Task<FriendRequestResult> SendFriendRequestAsync(string targetInput)
        {
            if (string.IsNullOrWhiteSpace(targetInput)) return FriendRequestResult.Failed;
            // Google's pre-launch robots tap Add Friend on leaderboard rows; don't let them reach real players.
            if (PlayTestDevice.IsTestLab) return FriendRequestResult.Failed;
            string cleanInput = targetInput.Trim();

            await ReconnectIfOfflineAsync();
            await EnsureInitializedAsync();

            if (!IsLive)
            {
                if (!_useSampleData) return FriendRequestResult.Failed;
                _mockRequests.Add(new FriendRequestData
                {
                    RelationshipId = "mock_req_" + UnityEngine.Random.Range(100, 999),
                    PlayerId = cleanInput,
                    PlayerName = cleanInput,
                    IsIncoming = false
                });
                OnFriendsUpdated?.Invoke();
                return FriendRequestResult.Sent;
            }

            // Pre-checks when the input is a player ID we already know.
            switch (GetRelationState(cleanInput))
            {
                case FriendRelationState.Self:            return FriendRequestResult.Failed;
                case FriendRelationState.Friend:          return FriendRequestResult.AlreadyFriends;
                case FriendRelationState.OutgoingPending: return FriendRequestResult.AlreadyPending;
                case FriendRelationState.Blocked:         return FriendRequestResult.Blocked;
                case FriendRelationState.IncomingPending:
                    // They already asked us; accepting is the right action.
                    return await AcceptFriendRequestAsync(cleanInput) ? FriendRequestResult.Sent : FriendRequestResult.Failed;
            }

            bool looksLikePlayerId = !cleanInput.Contains('#') && cleanInput.Length > 16 && !cleanInput.Contains(' ');
            if (looksLikePlayerId && !await TargetAllowsRequestsAsync(cleanInput))
                return FriendRequestResult.TargetDisallows;

            Relationship created = null;
            try
            {
                if (cleanInput.Contains('#'))
                {
                    created = await UgsFriendsService.Instance.AddFriendByNameAsync(cleanInput);
                }
                else
                {
                    try { created = await UgsFriendsService.Instance.AddFriendAsync(cleanInput); }
                    catch when (!looksLikePlayerId)
                    {
                        // Might be a name typed without the discriminator; UGS requires the full form.
                        created = await UgsFriendsService.Instance.AddFriendByNameAsync(cleanInput);
                    }
                }
            }
            catch (Unity.Services.Friends.Exceptions.FriendsServiceException fe)
            {
                Debug.LogWarning($"[FriendsService] SendFriendRequest to '{cleanInput}' failed: {fe.ErrorCode} {fe.Message}");
                return fe.ErrorCode switch
                {
                    Unity.Services.Friends.Exceptions.FriendsErrorCode.FriendshipAlreadyExists   => FriendRequestResult.AlreadyFriends,
                    Unity.Services.Friends.Exceptions.FriendsErrorCode.RelationshipAlreadyExists  => FriendRequestResult.AlreadyPending,
                    Unity.Services.Friends.Exceptions.FriendsErrorCode.ActionUnauthorizedWhenBlocked => FriendRequestResult.Blocked,
                    Unity.Services.Friends.Exceptions.FriendsErrorCode.RelationshipNotFound       => FriendRequestResult.NotFound,
                    _ => fe.StatusCode == System.Net.HttpStatusCode.NotFound ? FriendRequestResult.NotFound : FriendRequestResult.Failed
                };
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[FriendsService] SendFriendRequest to '{cleanInput}' failed: " + e.Message);
                return FriendRequestResult.Failed;
            }

            string targetId = created?.Member?.Id;

            // If we only learned the target's ID now (added by name), check their preference and roll back if needed.
            if (!looksLikePlayerId && !string.IsNullOrEmpty(targetId) && !await TargetAllowsRequestsAsync(targetId))
            {
                try { await UgsFriendsService.Instance.DeleteOutgoingFriendRequestAsync(targetId); }
                catch (Exception e) { Debug.LogWarning("[FriendsService] Rollback of disallowed request failed: " + e.Message); }
                await RefreshAsync(force: true);
                OnFriendsUpdated?.Invoke();
                return FriendRequestResult.TargetDisallows;
            }

            // The server may have auto-accepted (they had already requested us).
            if (created != null && created.Type == RelationshipType.Friend)
            {
                _locallyHandledMembers.Add(targetId);
                NotificationService.Instance?.ShowNowFriendsToast(DisplayNameFor(created.Member), targetId);
                _ = NotificationService.Instance?.PushFriendRequestAcceptedAsync(targetId);
            }
            else if (!string.IsNullOrEmpty(targetId))
            {
                _ = NotificationService.Instance?.PushFriendRequestAsync(targetId, GetCurrentPlayerName());
            }

            Debug.Log($"[FriendsService] Friend request sent to: {cleanInput}");
            await RefreshAsync(force: true);
            OnFriendsUpdated?.Invoke();
            return FriendRequestResult.Sent;
        }

        // ── Accept Request ──────────────────────────────────────────────────
        public async Task<bool> AcceptFriendRequestAsync(string requesterPlayerId)
        {
            if (string.IsNullOrWhiteSpace(requesterPlayerId)) return false;

            await EnsureInitializedAsync();

            if (!IsLive)
            {
                int index = _mockRequests.FindIndex(r => r.RelationshipId == requesterPlayerId || r.PlayerId == requesterPlayerId);
                if (index < 0) return false;
                var req = _mockRequests[index];
                _mockRequests.RemoveAt(index);
                _mockFriends.Add(new FriendData
                {
                    RelationshipId = "mock_rel_" + UnityEngine.Random.Range(100, 999),
                    PlayerId = req.PlayerId,
                    PlayerName = req.PlayerName,
                    Status = PresenceStatus.Online,
                    Activity = "Just connected"
                });
                NotificationService.Instance?.ShowNowFriendsToast(req.PlayerName, req.PlayerId);
                OnFriendsUpdated?.Invoke();
                return true;
            }

            try
            {
                // Resolve the requester's display name before the request disappears from the cache.
                var incoming = UgsFriendsService.Instance.IncomingFriendRequests?.FirstOrDefault(r => r.Member?.Id == requesterPlayerId);
                string requesterName = DisplayNameFor(incoming?.Member) ?? FormatPlayerId(requesterPlayerId);

                _locallyHandledMembers.Add(requesterPlayerId);

                // In UGS Friends, AddFriendAsync with the requester's ID accepts their pending request.
                await UgsFriendsService.Instance.AddFriendAsync(requesterPlayerId);
                Debug.Log($"[FriendsService] Friend request accepted from: {requesterPlayerId}");

                NotificationService.Instance?.ShowNowFriendsToast(requesterName, requesterPlayerId);
                _ = NotificationService.Instance?.PushFriendRequestAcceptedAsync(requesterPlayerId);

                await RefreshAsync(force: true);
                OnFriendsUpdated?.Invoke();
                return true;
            }
            catch (Exception e)
            {
                _locallyHandledMembers.Remove(requesterPlayerId);
                Debug.LogWarning($"[FriendsService] AcceptFriendRequest '{requesterPlayerId}' failed: " + e.Message);
                return false;
            }
        }

        // ── Decline / Cancel / Remove ───────────────────────────────────────
        public async Task<bool> DeleteRelationshipAsync(string relationshipId)
        {
            if (string.IsNullOrWhiteSpace(relationshipId)) return false;

            await EnsureInitializedAsync();

            if (!IsLive)
            {
                if (!_useSampleData) return false;
                _mockFriends.RemoveAll(f => f.RelationshipId == relationshipId);
                _mockRequests.RemoveAll(r => r.RelationshipId == relationshipId);
                OnFriendsUpdated?.Invoke();
                return true;
            }

            try
            {
                await UgsFriendsService.Instance.DeleteRelationshipAsync(relationshipId);
                Debug.Log($"[FriendsService] Relationship deleted: {relationshipId}");
                await RefreshAsync(force: true);
                OnFriendsUpdated?.Invoke();
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[FriendsService] DeleteRelationship '{relationshipId}' failed: " + e.Message);
                return false;
            }
        }

        // ── Blocked Users ───────────────────────────────────────────────────
        public async Task<List<FriendData>> GetBlockedUsersAsync()
        {
            await RefreshAsync();

            if (!IsLive)
            {
                return _mockBlocked.Select(pid => new FriendData
                {
                    RelationshipId = "blocked_" + pid,
                    PlayerId = pid,
                    PlayerName = pid,
                    Status = PresenceStatus.Offline,
                    Activity = "Blocked"
                }).ToList();
            }

            try
            {
                var blockedList = new List<FriendData>();
                IReadOnlyList<Relationship> blocks = UgsFriendsService.Instance.Blocks;
                if (blocks == null) return blockedList;
                foreach (var rel in blocks)
                {
                    blockedList.Add(new FriendData
                    {
                        RelationshipId = rel.Id,
                        PlayerId = rel.Member?.Id ?? "Unknown",
                        PlayerName = DisplayNameFor(rel.Member),
                        Status = PresenceStatus.Offline,
                        Activity = "Blocked"
                    });
                }
                return blockedList;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[FriendsService] GetBlockedUsers failed: " + e.Message);
                return new List<FriendData>();
            }
        }

        public async Task<bool> BlockUserAsync(string targetPlayerId)
        {
            if (string.IsNullOrWhiteSpace(targetPlayerId)) return false;

            await EnsureInitializedAsync();

            if (!IsLive)
            {
                if (!_useSampleData) return false;
                if (!_mockBlocked.Contains(targetPlayerId))
                {
                    _mockBlocked.Add(targetPlayerId);
                    _mockFriends.RemoveAll(f => f.PlayerId == targetPlayerId);
                    _mockRequests.RemoveAll(r => r.PlayerId == targetPlayerId);
                }
                OnFriendsUpdated?.Invoke();
                return true;
            }

            try
            {
                await UgsFriendsService.Instance.AddBlockAsync(targetPlayerId);
                Debug.Log($"[FriendsService] User blocked: {targetPlayerId}");
                await RefreshAsync(force: true);
                OnFriendsUpdated?.Invoke();
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[FriendsService] BlockUser '{targetPlayerId}' failed: " + e.Message);
                return false;
            }
        }

        public async Task<bool> UnblockUserAsync(string targetPlayerId)
        {
            if (string.IsNullOrWhiteSpace(targetPlayerId)) return false;

            await EnsureInitializedAsync();

            if (!IsLive)
            {
                if (!_useSampleData) return false;
                _mockBlocked.Remove(targetPlayerId);
                OnFriendsUpdated?.Invoke();
                return true;
            }

            try
            {
                await UgsFriendsService.Instance.DeleteBlockAsync(targetPlayerId);
                Debug.Log($"[FriendsService] User unblocked: {targetPlayerId}");
                await RefreshAsync(force: true);
                OnFriendsUpdated?.Invoke();
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[FriendsService] UnblockUser '{targetPlayerId}' failed: " + e.Message);
                return false;
            }
        }

        // ── Public social preferences (Cloud Save, public access) ───────────
        // The streak values last published, so a finished game only writes again when one of them changed.
        private (int streak, long endsTicks, int longest)? _publishedStreaks;

        /// <summary>The streak values to publish now: the streak, when it runs out, and the longest ever.</summary>
        private (int streak, long endsTicks, int longest) CurrentStreaks()
        {
            int streak = Math.Max(0, _save.Streak);
            long ends = LocalProgress.StreakEndsUtc(_save)?.Ticks ?? 0L;
            int longest = Math.Max(streak, _save.Achievements != null ? _save.Achievements.BestStreak : 0);
            return (streak, ends, longest);
        }

        /// <summary>Writes the local player's social preferences, shown badge and streaks where any other player can read them.</summary>
        public async Task PublishSocialPrefsAsync()
        {
            if (!_isOnline || _save == null) return;
            if (AuthenticationService.Instance == null || !AuthenticationService.Instance.IsSignedIn) return;

            try
            {
                var streaks = CurrentStreaks();
                var prefs = new SocialPrefs
                {
                    allowFriendRequests = _save.AllowFriendRequests,
                    notifyFriendActivity = _save.NotifyFriendActivity,
                    badge = AchievementCatalog.LegacyBadge(_save.Achievements),
                    badgeStep = AchievementCatalog.PublicBadge(_save.Achievements),
                    streak = streaks.streak,
                    streakEndsUtcTicks = streaks.endsTicks,
                    longestStreak = streaks.longest,
                };
                var data = new Dictionary<string, object> { { SocialPrefsCloudSaveKey, prefs } };
                await CloudSaveService.Instance.Data.Player.SaveAsync(data, new SaveOptions(new PublicWriteAccessClassOptions()));
                _publishedStreaks = streaks;
                Debug.Log($"[FriendsService] Social prefs published (allowRequests={prefs.allowFriendRequests}, notifyFriends={prefs.notifyFriendActivity}, badge={prefs.badgeStep}, streak={prefs.streak}, longest={prefs.longestStreak}).");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[FriendsService] PublishSocialPrefs failed: " + e.Message);
            }
        }

        /// <summary>After a finished game: publishes again only if the streak, the day it runs out or the longest
        /// streak changed (in practice once a day), so friends see today's streak on the player's profile.</summary>
        public Task PublishStreaksIfChangedAsync()
        {
            if (_save == null || _publishedStreaks == CurrentStreaks()) return Task.CompletedTask;
            return PublishSocialPrefsAsync();
        }

        /// <summary>
        /// Reads another player's public social preferences. Defaults to permissive when unavailable.
        /// Only successful reads are cached, so a network blip is retried next time instead of being
        /// remembered as "allows everything".
        /// </summary>
        public async Task<SocialPrefs> GetSocialPrefsAsync(string playerId) =>
            await TryGetSocialPrefsAsync(playerId) ?? new SocialPrefs();

        /// <summary>
        /// Like <see cref="GetSocialPrefsAsync"/>, but null when they could not be read (offline or a service error)
        /// instead of the permissive defaults, for screens that should say so rather than guess.
        /// </summary>
        public async Task<SocialPrefs> TryGetSocialPrefsAsync(string playerId)
        {
            if (string.IsNullOrEmpty(playerId)) return null;

            if (_prefsCache.TryGetValue(playerId, out var cached) && DateTime.UtcNow - cached.fetchedUtc < PrefsCacheTtl)
                return cached.prefs;

            if (!_isOnline) return _useSampleData ? SamplePrefs(playerId) : null;

            var prefs = new SocialPrefs();
            try
            {
                var keys = new HashSet<string> { SocialPrefsCloudSaveKey };
                Dictionary<string, Item> result = await CloudSaveService.Instance.Data.Player.LoadAsync(keys, new LoadOptions(new PublicReadAccessClassOptions(playerId)));
                if (result != null && result.TryGetValue(SocialPrefsCloudSaveKey, out var item) && item?.Value != null)
                {
                    prefs = item.Value.GetAs<SocialPrefs>() ?? new SocialPrefs();
                }
            }
            catch (Exception e)
            {
                // Not cached: the defaults are a guess, not the player's choice.
                Debug.LogWarning($"[FriendsService] GetSocialPrefs for {playerId} failed: " + e.Message);
                return null;
            }

            _prefsCache[playerId] = (prefs, DateTime.UtcNow);
            return prefs;
        }

        /// <summary>Fetches several players' public preferences in parallel.</summary>
        public async Task<Dictionary<string, SocialPrefs>> GetSocialPrefsBatchAsync(IEnumerable<string> playerIds)
        {
            var ids = playerIds?.Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList() ?? new List<string>();
            var tasks = ids.Select(GetSocialPrefsAsync).ToArray();
            var results = await Task.WhenAll(tasks);
            var map = new Dictionary<string, SocialPrefs>();
            for (int i = 0; i < ids.Count; i++) map[ids[i]] = results[i];
            return map;
        }

        /// <summary>Screenshot builds offline: a badge for most sample players, picked from the id so it stays the same.</summary>
        private static SocialPrefs SamplePrefs(string playerId)
        {
            int hash = 0;
            foreach (char c in playerId) hash = unchecked(hash * 31 + c);
            hash &= 0x7fffffff;
            var all = AchievementCatalog.All;
            string badge = hash % 5 == 0 ? "" : $"{all[hash % all.Length].Key}@{AchievementCatalog.StepOf(1 + hash / 7 % AchievementCatalog.Tiers)}";
            var prefs = new SocialPrefs { badgeStep = badge };
            if (playerId.Contains("gamma")) return prefs; // one sample friend on an older version: no streaks published
            prefs.streak = 1 + hash / 3 % 20;
            prefs.streakEndsUtcTicks = DateTime.UtcNow.AddHours(20).Ticks;
            prefs.longestStreak = prefs.streak + hash / 11 % 40;
            return prefs;
        }

        public async Task<bool> TargetAllowsRequestsAsync(string playerId)
        {
            var prefs = await GetSocialPrefsAsync(playerId);
            return prefs == null || prefs.allowFriendRequests;
        }

        // ── Helpers ─────────────────────────────────────────────────────────
        private static PresenceStatus ParsePresenceStatus(Availability availability)
        {
            return availability switch
            {
                Availability.Online => PresenceStatus.Online,
                Availability.Busy   => PresenceStatus.Busy,
                Availability.Away   => PresenceStatus.Online,
                _                   => PresenceStatus.Offline
            };
        }

        /// <summary>UGS profile name (Name#1234) when available, else a shortened player ID.</summary>
        private static string DisplayNameFor(Member member)
        {
            if (member == null) return null;
            return !string.IsNullOrEmpty(member.Profile?.Name) ? member.Profile.Name : FormatPlayerId(member.Id);
        }

        private static string FormatPlayerId(string id)
        {
            if (string.IsNullOrEmpty(id)) return "Player";
            if (id.Length > 16 && !id.Contains(' '))
                return "player#" + id.Substring(id.Length - 5).ToUpper();
            return id;
        }

        private void InitializeMockData()
        {
            _mockFriends.Add(new FriendData { RelationshipId = "mock_rel_1", PlayerId = "player_alpha_99", PlayerName = "StackMaster#1001", Status = PresenceStatus.Online, Activity = "Online" });
            _mockFriends.Add(new FriendData { RelationshipId = "mock_rel_2", PlayerId = "player_beta_42", PlayerName = "SurgeKing#2002", Status = PresenceStatus.InGame, Activity = "Online" });
            _mockFriends.Add(new FriendData { RelationshipId = "mock_rel_3", PlayerId = "player_gamma_07", PlayerName = "BlockBuster#3003", Status = PresenceStatus.Offline, Activity = "Offline" });
            _mockRequests.Add(new FriendRequestData { RelationshipId = "mock_req_1", PlayerId = "player_delta_12", PlayerName = "ChallengerPro#4004", IsIncoming = true });
            _mockRequests.Add(new FriendRequestData { RelationshipId = "mock_req_2", PlayerId = "player_epsilon_88", PlayerName = "CasualStacker#5005", IsIncoming = false });
        }
    }
}
