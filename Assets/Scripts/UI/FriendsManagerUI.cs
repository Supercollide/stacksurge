using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DG.Tweening;
using StackSurge.Meta;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace StackSurge.UI
{
    public enum FriendsTab
    {
        FriendsList,
        PendingRequests,
        AddFriend,
        BlockedUsers
    }

    /// <summary>
    /// UI Manager for the Friends Panel modal.
    /// Connects user input and tab selection with FriendsService backend logic.
    /// Supports full programmatic UI generation at runtime if inspector references are not set.
    /// </summary>
    public class FriendsManagerUI : MonoBehaviour
    {
        [Header("Root & Containers")]
        [SerializeField] private GameObject _friendsRoot;
        [SerializeField] private Transform _friendsRowContainer;
        [SerializeField] private Button _friendsOpenButton;
        [SerializeField] private Button _closeButton;

        [Header("Tab Buttons")]
        [SerializeField] private Button _friendsTabButton;
        [SerializeField] private Button _requestsTabButton;
        [SerializeField] private Button _addFriendTabButton;
        [SerializeField] private Button _blockedTabButton;

        [Header("Add Friend Section")]
        [SerializeField] private GameObject _addFriendSection;
        [SerializeField] private TMP_InputField _targetPlayerIdInput;
        [SerializeField] private Button _sendRequestButton;
        [SerializeField] private TextMeshProUGUI _myPlayerIdText;
        [SerializeField] private Button _copyMyIdButton;

        [Header("Status & Assets")]
        [SerializeField] private TextMeshProUGUI _statusText;
        [SerializeField] private FriendsRowView _rowPrefab;

        private FriendsService _friendsService;
        private FriendsTab _activeTab = FriendsTab.FriendsList;
        private int _refreshGeneration = 0;
        private GameObject _cachedScrollViewObj;
        private bool _frozeClockOnOpen; // true only if WE paused the game when opening
        private FriendProfileUI _profile;
        private readonly Dictionary<string, string> _badges = new Dictionary<string, string>(); // player ID → badge their row shows

        private void Awake()
        {
            BindButtonListeners();

            if (_friendsRoot != null)
                _friendsRoot.SetActive(false);
        }

        private GameObject GetScrollViewGameObject()
        {
            if (_cachedScrollViewObj != null) return _cachedScrollViewObj;

            if (_friendsRowContainer != null)
            {
                ScrollRect sr = _friendsRowContainer.GetComponentInParent<ScrollRect>(true);
                if (sr != null)
                {
                    _cachedScrollViewObj = sr.gameObject;
                }
                else if (_friendsRowContainer.parent != null && _friendsRowContainer.parent != transform)
                {
                    _cachedScrollViewObj = _friendsRowContainer.parent.gameObject;
                }
                else
                {
                    _cachedScrollViewObj = _friendsRowContainer.gameObject;
                }
            }
            return _cachedScrollViewObj;
        }

        private void BindButtonListeners()
        {
            if (_friendsOpenButton != null)
            {
                _friendsOpenButton.onClick.RemoveAllListeners();
                _friendsOpenButton.onClick.AddListener(TogglePanel);
            }

            if (_closeButton != null)
            {
                _closeButton.onClick.RemoveAllListeners();
                _closeButton.onClick.AddListener(ClosePanel);
            }

            if (_friendsTabButton != null)
            {
                _friendsTabButton.onClick.RemoveAllListeners();
                _friendsTabButton.onClick.AddListener(() => SetTab(FriendsTab.FriendsList));
            }

            if (_requestsTabButton != null)
            {
                _requestsTabButton.onClick.RemoveAllListeners();
                _requestsTabButton.onClick.AddListener(() => SetTab(FriendsTab.PendingRequests));
            }

            if (_addFriendTabButton != null)
            {
                _addFriendTabButton.onClick.RemoveAllListeners();
                _addFriendTabButton.onClick.AddListener(() => SetTab(FriendsTab.AddFriend));
            }

            if (_blockedTabButton != null)
            {
                _blockedTabButton.onClick.RemoveAllListeners();
                _blockedTabButton.onClick.AddListener(() => SetTab(FriendsTab.BlockedUsers));
            }

            if (_sendRequestButton != null)
            {
                _sendRequestButton.onClick.RemoveAllListeners();
                _sendRequestButton.onClick.AddListener(OnSendRequestClicked);
            }

            if (_copyMyIdButton != null)
            {
                _copyMyIdButton.onClick.RemoveAllListeners();
                _copyMyIdButton.onClick.AddListener(OnCopyMyIdClicked);
            }
        }

        // Shown when the friends server can't be reached. Opening a tab, TRY AGAIN and Send each retry the sign-in.
        const string OfflineListMessage = "Couldn't load friends.\nCheck your connection and try again.";
        const string OfflineAddMessage = "You're offline. Connect to the internet to add friends.";

        string MyIdLabel() => _friendsService.HasPlayerId
            ? $"My ID: {_friendsService.GetCurrentPlayerId()}"
            : "My ID: shows when you're online";

        /// <summary>Shows the offline message with TRY AGAIN and returns true when the friends server isn't reachable.</summary>
        bool ShowOfflineIfUnavailable()
        {
            if (_friendsService.IsAvailable) return false;
            SetStatus("");
            DisplayEmptyState(OfflineListMessage);
            AddTryAgainButton();
            return true;
        }

        /// <summary>Same size and colour as the leaderboard's TRY AGAIN; the label uses this panel's button font.</summary>
        void AddTryAgainButton()
        {
            if (_friendsRowContainer == null) return;
            var holder = new GameObject("TryAgainRow", typeof(RectTransform), typeof(LayoutElement));
            holder.transform.SetParent(_friendsRowContainer, false);
            var holderLayout = holder.GetComponent<LayoutElement>();
            holderLayout.minHeight = holderLayout.preferredHeight = 80f;
            holderLayout.flexibleWidth = 1;

            var go = new GameObject("TryAgainBtn", typeof(RectTransform));
            go.transform.SetParent(holder.transform, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(260f, 68f);
            var image = go.AddComponent<Image>();
            image.color = UiSkin.Primary;
            UiSprites.ApplyRounded(image, 16f);
            var button = go.AddComponent<Button>();
            button.targetGraphic = image;
            button.onClick.AddListener(() =>
            {
                ClearContainer();
                SetStatus("Connecting...");
                _ = RefreshTabAsync(forceServerRefresh: true);
            });

            var labelGo = new GameObject("Text", typeof(RectTransform));
            labelGo.transform.SetParent(go.transform, false);
            var labelRect = (RectTransform)labelGo.transform;
            labelRect.anchorMin = Vector2.zero;
            labelRect.anchorMax = Vector2.one;
            labelRect.offsetMin = labelRect.offsetMax = Vector2.zero;
            var label = labelGo.AddComponent<TextMeshProUGUI>();
            var buttonLabel = _sendRequestButton != null ? _sendRequestButton.GetComponentInChildren<TMP_Text>(true) : null;
            if (buttonLabel != null) label.font = buttonLabel.font;
            else if (_statusText != null) label.font = _statusText.font;
            label.text = "TRY AGAIN";
            label.fontSize = 26f;
            label.color = Color.white;
            label.alignment = TextAlignmentOptions.Center;
            label.raycastTarget = false;
            UiSkin.PadLabels(button);
        }

        public void Initialize(FriendsService service)
        {
            _friendsService = service;
            if (_friendsService != null)
            {
                _friendsService.OnFriendsUpdated += OnFriendsServiceUpdated;
            }

            if (_myPlayerIdText != null && _friendsService != null)
            {
                _myPlayerIdText.text = MyIdLabel();
            }

            FitAddFriendSection();

            // The friends modal lives on its own canvas, outside the main UI skin pass.
            if (_friendsRoot != null) UiSkin.Apply(_friendsRoot.transform);
        }

        /// <summary>Tapping a friend opens their profile here. Without one, friend rows aren't tappable.</summary>
        public void SetProfileView(FriendProfileUI profile) => _profile = profile;

        private void OpenProfile(FriendData friend)
        {
            if (_profile == null || string.IsNullOrEmpty(friend.PlayerId)) return;
            _badges.TryGetValue(friend.PlayerId, out string badge);
            _profile.Show(friend.PlayerId, friend.PlayerName, badge ?? "");
        }

        // The Add Friend tab was built with 12–15pt text in 36–48 tall controls. These sizes match the row
        // buttons and tabs above it; the section is 450 tall, so the taller stack still fits with room to spare.
        const float AddFriendFieldHeight = 72f;
        const float AddFriendFieldFontSize = 26f;
        const float AddFriendGap = 16f;
        const float MyIdRowGap = 20f;
        const float MyIdRowHeight = 56f;
        const float MyIdFontSize = 22f;
        const float CopyButtonWidth = 160f;
        const float CopyButtonHeight = 52f;

        private void FitAddFriendSection()
        {
            if (_targetPlayerIdInput == null || _sendRequestButton == null) return;

            var input = (RectTransform)_targetPlayerIdInput.transform;
            float top = TopOf(input); // keep the scene's top edge, grow downwards
            top = PlaceFromTop(input, top, AddFriendFieldHeight) + AddFriendGap;
            _targetPlayerIdInput.pointSize = AddFriendFieldFontSize;

            top = PlaceFromTop((RectTransform)_sendRequestButton.transform, top, AddFriendFieldHeight) + MyIdRowGap;
            SetLabelSize(_sendRequestButton, AddFriendFieldFontSize);

            if (_myPlayerIdText == null) return;
            if (_myPlayerIdText.rectTransform.parent is RectTransform row && row != input.parent)
                PlaceFromTop(row, top, MyIdRowHeight);

            // Player IDs are one long word: shrink to fit on one line instead of breaking mid-ID.
            _myPlayerIdText.enableAutoSizing = true;
            _myPlayerIdText.fontSizeMax = MyIdFontSize;
            _myPlayerIdText.fontSizeMin = 14f;
            _myPlayerIdText.fontSize = MyIdFontSize;
            _myPlayerIdText.textWrappingMode = TextWrappingModes.NoWrap;

            if (_copyMyIdButton == null) return;
            ((RectTransform)_copyMyIdButton.transform).sizeDelta = new Vector2(CopyButtonWidth, CopyButtonHeight);
            SetLabelSize(_copyMyIdButton, MyIdFontSize);
            var idRect = _myPlayerIdText.rectTransform;
            idRect.offsetMax = new Vector2(-(CopyButtonWidth + AddFriendGap), idRect.offsetMax.y);
        }

        /// <summary>Distance from the parent's top edge to this top-anchored rect's top edge.</summary>
        private static float TopOf(RectTransform rect) =>
            -rect.anchoredPosition.y - rect.sizeDelta.y * (1f - rect.pivot.y);

        /// <summary>Puts a top-anchored rect at <paramref name="top"/> with the given height; returns its bottom edge.</summary>
        private static float PlaceFromTop(RectTransform rect, float top, float height)
        {
            rect.sizeDelta = new Vector2(rect.sizeDelta.x, height);
            rect.anchoredPosition = new Vector2(rect.anchoredPosition.x, -(top + height * (1f - rect.pivot.y)));
            return top + height;
        }

        private static void SetLabelSize(Button button, float size)
        {
            var label = button.GetComponentInChildren<TextMeshProUGUI>(true);
            if (label == null) return;
            label.fontSize = size;
            label.fontSizeMax = size;
        }

        private void OnDestroy()
        {
            if (_friendsService != null)
            {
                _friendsService.OnFriendsUpdated -= OnFriendsServiceUpdated;
            }
        }

        private void OnFriendsServiceUpdated()
        {
            if (_myPlayerIdText != null && _friendsService != null) _myPlayerIdText.text = MyIdLabel(); // real ID once online
            if (_friendsRoot != null && _friendsRoot.activeSelf)
            {
                _ = RefreshTabAsync();
            }
        }

        public bool IsOpen => _friendsRoot != null && _friendsRoot.activeSelf;

        public void TogglePanel()
        {
            if (_friendsRoot == null) return;

            bool isActive = !_friendsRoot.activeSelf;
            if (isActive)
            {
                OpenPanel();
            }
            else
            {
                ClosePanel();
            }
        }

        public void OpenPanel() => OpenPanel(_activeTab);

        /// <summary>Opens the panel on a specific tab (used when routing from a push notification).</summary>
        public void OpenPanel(FriendsTab tab)
        {
            if (_friendsRoot == null) return;

            _activeTab = tab;
            bool wasOpen = _friendsRoot.activeSelf;
            _friendsRoot.SetActive(true);

            // Freeze the game clock only if it was running (mid-run). From the main menu or pause menu, leave it alone.
            if (!wasOpen)
            {
                _frozeClockOnOpen = Time.timeScale > 0f;
                if (_frozeClockOnOpen) Time.timeScale = 0f;
            }

            if (_myPlayerIdText != null && _friendsService != null)
            {
                _myPlayerIdText.text = MyIdLabel();
            }

            // POP animation
            _friendsRoot.transform.localScale = Vector3.one * 0.95f;
            _friendsRoot.transform.DOScale(1f, 0.2f).SetEase(Ease.OutCubic).SetUpdate(true);

            _ = RefreshTabAsync(forceServerRefresh: true);
        }

        public void ClosePanel()
        {
            if (_profile != null) _profile.Hide(); // a run starting, or a push routing elsewhere, closes both
            if (_friendsRoot == null || !_friendsRoot.activeSelf) return;

            // Restore the clock only if we were the ones who stopped it.
            if (_frozeClockOnOpen) Time.timeScale = 1f;
            _frozeClockOnOpen = false;

            _friendsRoot.transform.DOScale(0.95f, 0.15f).SetEase(Ease.InCubic).SetUpdate(true).OnComplete(() =>
            {
                _friendsRoot.SetActive(false);
            });
        }

        public void SetTab(FriendsTab tab)
        {
            _activeTab = tab;
            UpdateTabVisuals();
            _ = RefreshTabAsync();
        }

        private void UpdateTabVisuals()
        {
            bool isAddFriendTab = _activeTab == FriendsTab.AddFriend;

            if (_addFriendSection != null)
            {
                _addFriendSection.SetActive(isAddFriendTab);
            }

            GameObject scrollViewObj = GetScrollViewGameObject();
            if (scrollViewObj != null)
            {
                scrollViewObj.SetActive(!isAddFriendTab);
            }

            // Highlight Active Tab Button
            SetTabButtonHighlight(_friendsTabButton,   _activeTab == FriendsTab.FriendsList);
            SetTabButtonHighlight(_requestsTabButton,  _activeTab == FriendsTab.PendingRequests);
            SetTabButtonHighlight(_addFriendTabButton, _activeTab == FriendsTab.AddFriend);
            SetTabButtonHighlight(_blockedTabButton,   _activeTab == FriendsTab.BlockedUsers);
        }

        private static void SetTabButtonHighlight(Button btn, bool isActive)
        {
            if (btn == null) return;
            Image img = btn.GetComponent<Image>();
            if (img != null)
            {
                img.color = isActive ? new Color(0.25f, 0.55f, 0.95f) : new Color(0.18f, 0.2f, 0.28f);
            }
        }

        public async Task RefreshTabAsync(bool forceServerRefresh = false)
        {
            if (_friendsService == null) return;

            int generation = ++_refreshGeneration;

            UpdateTabVisuals();

            if (forceServerRefresh)
            {
                // Pull the latest relationships from the server so changes made while the app was
                // backgrounded (accepted requests, removals) show without a restart.
                try { await _friendsService.RefreshAsync(force: true); }
                catch (Exception e) { Debug.LogWarning("[FriendsManagerUI] Refresh failed: " + e.Message); }
                if (generation != _refreshGeneration) return;
            }

            switch (_activeTab)
            {
                case FriendsTab.FriendsList:
                    await LoadFriendsListAsync(generation);
                    break;
                case FriendsTab.PendingRequests:
                    await LoadPendingRequestsAsync(generation);
                    break;
                case FriendsTab.AddFriend:
                    await _friendsService.RefreshAsync(); // signs in again first if the game is offline
                    if (generation != _refreshGeneration) return;
                    if (_myPlayerIdText != null) _myPlayerIdText.text = MyIdLabel();
                    SetStatus(_friendsService.IsAvailable
                        ? "Enter a Player ID or full name (Name#1234) to send a friend request."
                        : OfflineAddMessage);
                    break;
                case FriendsTab.BlockedUsers:
                    await LoadBlockedUsersAsync(generation);
                    break;
            }
        }

        private async Task LoadFriendsListAsync(int generation)
        {
            SetStatus("Loading friends...");
            List<FriendData> friends = null;
            try
            {
                if (_friendsService != null)
                {
                    friends = await _friendsService.GetFriendsAsync();
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[FriendsManagerUI] LoadFriendsList failed: " + e.Message);
            }

            if (generation != _refreshGeneration) return;

            ClearContainer();
            if (ShowOfflineIfUnavailable()) return;

            if (friends == null || friends.Count == 0)
            {
                SetStatus("");
                DisplayEmptyState("No friends added yet.\nGo to 'ADD FRIEND' to send requests!");
                return;
            }

            SetStatus("");

            var shown = new List<(FriendsRowView, string)>();
            for (int i = 0; i < friends.Count; i++)
            {
                if (_friendsRowContainer == null || _rowPrefab == null) break;
                FriendsRowView row = Instantiate(_rowPrefab, _friendsRowContainer);
                UiSkin.Apply(row.transform);

                FriendData friend = friends[i];
                row.SetupFriend(
                    friend,
                    onRemove: async (relId) => await RemoveFriendAsync(relId),
                    onBlock: async (playerId) => await BlockUserAsync(playerId),
                    delayIndex: i,
                    onOpen: _profile != null ? () => OpenProfile(friend) : (Action)null
                );
                row.ReserveEmblem();
                shown.Add((row, friends[i].PlayerId));
            }
            _ = ApplyBadgesAsync(shown, generation);
        }

        /// <summary>
        /// Fills in each player's emblem once their public preferences arrive (the rows don't wait): the badge they chose,
        /// or their block. When the preferences can't be loaded, everyone shows their block.
        /// </summary>
        private async Task ApplyBadgesAsync(List<(FriendsRowView row, string playerId)> rows, int generation)
        {
            if (rows.Count == 0) return;
            var ids = new List<string>();
            foreach (var (_, id) in rows) if (!string.IsNullOrEmpty(id)) ids.Add(id);

            Dictionary<string, SocialPrefs> prefs = null;
            if (_friendsService != null && ids.Count > 0)
            {
                try { prefs = await _friendsService.GetSocialPrefsBatchAsync(ids); }
                catch (Exception e) { Debug.LogWarning("[FriendsManagerUI] Loading badges failed: " + e.Message); }
            }
            if (generation != _refreshGeneration) return;

            foreach (var (row, id) in rows)
            {
                if (row == null) continue;
                string badge = prefs != null && !string.IsNullOrEmpty(id) && prefs.TryGetValue(id, out var p) && p != null ? p.ShownBadge() : "";
                row.SetEmblem(badge, id);
                if (!string.IsNullOrEmpty(id)) _badges[id] = badge;
            }
        }

        private async Task LoadPendingRequestsAsync(int generation)
        {
            SetStatus("Loading requests...");
            List<FriendRequestData> incoming = null;
            List<FriendRequestData> outgoing = null;
            try
            {
                if (_friendsService != null)
                {
                    incoming = await _friendsService.GetIncomingRequestsAsync();
                    outgoing = await _friendsService.GetOutgoingRequestsAsync();
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[FriendsManagerUI] LoadPendingRequests failed: " + e.Message);
            }

            if (generation != _refreshGeneration) return;

            ClearContainer();
            if (ShowOfflineIfUnavailable()) return;

            var allRequests = new List<FriendRequestData>();
            if (incoming != null) allRequests.AddRange(incoming);
            if (outgoing != null) allRequests.AddRange(outgoing);

            if (allRequests.Count == 0)
            {
                SetStatus("");
                DisplayEmptyState("No pending friend requests.");
                return;
            }

            SetStatus("");

            var shown = new List<(FriendsRowView, string)>();
            for (int i = 0; i < allRequests.Count; i++)
            {
                if (_friendsRowContainer == null || _rowPrefab == null) break;
                FriendsRowView row = Instantiate(_rowPrefab, _friendsRowContainer);
                UiSkin.Apply(row.transform);

                row.SetupRequest(
                    allRequests[i],
                    onAccept: async (targetId) => await AcceptRequestAsync(targetId),
                    onDecline: async (relId) => await DeclineRequestAsync(relId),
                    onBlock: async (playerId) => await BlockUserAsync(playerId),
                    delayIndex: i
                );
                row.ReserveEmblem();
                shown.Add((row, allRequests[i].PlayerId));
            }
            _ = ApplyBadgesAsync(shown, generation);
        }

        private async void OnSendRequestClicked()
        {
            if (_targetPlayerIdInput == null || string.IsNullOrWhiteSpace(_targetPlayerIdInput.text))
            {
                SetStatus("Please enter a Player ID or full name (Name#1234).");
                return;
            }

            string targetId = _targetPlayerIdInput.text.Trim();
            if (_sendRequestButton != null) _sendRequestButton.interactable = false;
            SetStatus($"Sending request to {targetId}...");

            FriendRequestResult result = await _friendsService.SendFriendRequestAsync(targetId);

            if (_sendRequestButton != null) _sendRequestButton.interactable = true;

            switch (result)
            {
                case FriendRequestResult.Sent:
                    SetStatus($"Friend request sent to {targetId}!");
                    _targetPlayerIdInput.text = "";
                    await Task.Delay(1000);
                    SetTab(FriendsTab.PendingRequests);
                    break;
                case FriendRequestResult.AlreadyFriends:
                    SetStatus("You are already friends with that player.");
                    break;
                case FriendRequestResult.AlreadyPending:
                    SetStatus("A request to that player is already pending.");
                    break;
                case FriendRequestResult.TargetDisallows:
                    SetStatus("That player isn't accepting friend requests right now.");
                    break;
                case FriendRequestResult.Blocked:
                    SetStatus("You can't send a request to that player.");
                    break;
                case FriendRequestResult.NotFound:
                    SetStatus("No player found. Use their Player ID or full name (Name#1234).");
                    break;
                default:
                    SetStatus($"Failed to send friend request to {targetId}. Check your connection.");
                    break;
            }
        }

        private void OnCopyMyIdClicked()
        {
            if (_friendsService == null) return;
            if (!_friendsService.HasPlayerId)
            {
                SetStatus(OfflineAddMessage);
                return;
            }
            string myId = _friendsService.GetCurrentPlayerId();
            GUIUtility.systemCopyBuffer = myId;
            SetStatus($"Copied My ID ({myId}) to clipboard!");
        }

        private async Task AcceptRequestAsync(string targetPlayerId)
        {
            SetStatus("Accepting request...");
            bool success = await _friendsService.AcceptFriendRequestAsync(targetPlayerId);
            if (success)
            {
                SetStatus("Friend request accepted!");
                await RefreshTabAsync();
            }
            else
            {
                SetStatus("Failed to accept request.");
            }
        }

        private async Task DeclineRequestAsync(string relationshipId)
        {
            SetStatus("Declining request...");
            bool success = await _friendsService.DeleteRelationshipAsync(relationshipId);
            if (success)
            {
                SetStatus("Request declined.");
                await RefreshTabAsync();
            }
            else
            {
                SetStatus("Failed to decline request.");
            }
        }

        private async Task RemoveFriendAsync(string relationshipId)
        {
            SetStatus("Removing friend...");
            bool success = await _friendsService.DeleteRelationshipAsync(relationshipId);
            if (success)
            {
                SetStatus("Friend removed.");
                await RefreshTabAsync();
            }
            else
            {
                SetStatus("Failed to remove friend.");
            }
        }

        private async Task BlockUserAsync(string playerId)
        {
            SetStatus("Blocking user...");
            bool success = await _friendsService.BlockUserAsync(playerId);
            if (success)
            {
                SetStatus($"User {playerId} blocked.");
                await RefreshTabAsync();
            }
            else
            {
                SetStatus("Failed to block user.");
            }
        }

        private async Task LoadBlockedUsersAsync(int generation)
        {
            SetStatus("Loading blocked users...");
            List<FriendData> blocked = null;
            try
            {
                if (_friendsService != null)
                    blocked = await _friendsService.GetBlockedUsersAsync();
            }
            catch (Exception e)
            {
                Debug.LogWarning("[FriendsManagerUI] LoadBlockedUsers failed: " + e.Message);
            }

            if (generation != _refreshGeneration) return;

            ClearContainer();
            if (ShowOfflineIfUnavailable()) return;

            if (blocked == null || blocked.Count == 0)
            {
                SetStatus("");
                DisplayEmptyState("No blocked users.");
                return;
            }

            SetStatus("");

            for (int i = 0; i < blocked.Count; i++)
            {
                if (_friendsRowContainer == null || _rowPrefab == null) break;
                FriendsRowView row = Instantiate(_rowPrefab, _friendsRowContainer);
                UiSkin.Apply(row.transform);
                row.SetupBlocked(
                    blocked[i],
                    onUnblock: async (playerId) => await UnblockUserAsync(playerId),
                    delayIndex: i
                );
            }
        }

        private async Task UnblockUserAsync(string playerId)
        {
            SetStatus("Unblocking user...");
            bool success = await _friendsService.UnblockUserAsync(playerId);
            if (success)
            {
                SetStatus($"User {playerId} unblocked.");
                await RefreshTabAsync();
            }
            else
            {
                SetStatus("Failed to unblock user.");
            }
        }

        private void ClearContainer()
        {
            if (_friendsRowContainer == null) return;
            for (int i = _friendsRowContainer.childCount - 1; i >= 0; i--)
            {
                Transform child = _friendsRowContainer.GetChild(i);
                child.SetParent(null);
                Destroy(child.gameObject);
            }
        }

        private void DisplayEmptyState(string message)
        {
            if (_friendsRowContainer == null) return;
            GameObject emptyObj = new GameObject("EmptyStateMessage", typeof(RectTransform), typeof(TextMeshProUGUI), typeof(LayoutElement));
            emptyObj.transform.SetParent(_friendsRowContainer, false);

            LayoutElement le = emptyObj.GetComponent<LayoutElement>();
            le.minHeight = 160;
            le.flexibleWidth = 1;

            // Same size and colour as the leaderboard's empty and error messages.
            TextMeshProUGUI txt = emptyObj.GetComponent<TextMeshProUGUI>();
            if (_statusText != null) txt.font = _statusText.font;
            txt.text = message;
            txt.fontSize = 26;
            txt.color = UiSkin.TextMuted;
            txt.alignment = TextAlignmentOptions.Center;
        }

        private void SetStatus(string message)
        {
            if (_statusText != null)
            {
                _statusText.text = message;
                _statusText.gameObject.SetActive(!string.IsNullOrEmpty(message));
            }
        }
    }
}