using System;
using System.Globalization;
using System.Threading.Tasks;
using DG.Tweening;
using StackSurge.Meta;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace StackSurge.UI
{
    /// <summary>
    /// A friend's profile, opened by tapping them in the friends list or their row on the leaderboard. It is the player's
    /// own profile card filled with the friend's look and numbers: badge and name, their best today, this week and all
    /// time with their rank on each board, and their streak and longest streak. Scores come from the leaderboards. The
    /// badge and streaks are what the friend's game publishes, so a friend on an older version gets a note in place of
    /// the streak tiles. Closes with Close, a tap off the card, or Android Back (StackSurgeGame.HandleBack).
    /// </summary>
    public class FriendProfileUI : MonoBehaviour
    {
        const float CardWidth = 750f; // the menu's profile card
        const float ButtonGap = 28f;
        const float ButtonHeight = 92f;

        static readonly CultureInfo Numbers = CultureInfo.InvariantCulture;
        static readonly string MutedHex = "#" + ColorUtility.ToHtmlStringRGB(UiSkin.TextMuted);

        TMP_FontAsset _font;
        FriendsService _friends;
        LeaderboardService _leaderboards;

        GameObject _overlay;
        CanvasGroup _group;
        RectTransform _content;
        ProfileCardView _card;
        TextMeshProUGUI _name, _today, _week, _allTime, _streak, _longest, _note;

        int _showId; // results for a profile that was closed, or replaced by another, are dropped

        public bool IsOpen { get; private set; }

        public void Initialize(TMP_FontAsset font, FriendsService friends, LeaderboardService leaderboards)
        {
            _font = font;
            _friends = friends;
            _leaderboards = leaderboards;
            Build();
        }

        // ── Build ───────────────────────────────────────────────────────
        void Build()
        {
            var canvas = gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 930; // over the friends panel and leaderboard (main canvas), under Achievements (940) and Settings (950)
            var scaler = gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1080, 1920);
            scaler.matchWidthOrHeight = 0.5f;
            gameObject.AddComponent<GraphicRaycaster>();

            _overlay = new GameObject("FriendProfileOverlay", typeof(RectTransform));
            _overlay.transform.SetParent(transform, false);
            Stretch((RectTransform)_overlay.transform);
            _group = _overlay.AddComponent<CanvasGroup>();

            // A tap off the card closes it. The card is the dim's sibling, not its child, so taps on the card stop there.
            var dim = NewRect("Dim", _overlay.transform);
            Stretch(dim);
            dim.gameObject.AddComponent<Image>().color = new Color(0f, 0f, 0f, 0.65f);
            var dimButton = dim.gameObject.AddComponent<Button>();
            dimButton.transition = Selectable.Transition.None;
            dimButton.onClick.AddListener(Hide);

            _content = NewRect("Content", _overlay.transform);
            _content.anchorMin = _content.anchorMax = _content.pivot = new Vector2(0.5f, 0.5f);

            var card = NewRect("Card", _content);
            card.anchorMin = card.anchorMax = card.pivot = new Vector2(0.5f, 1f);
            card.anchoredPosition = new Vector2(0f, -ProfileCardView.BadgeRise); // room for the badge standing out of its tile
            card.sizeDelta = new Vector2(CardWidth, 0f);
            card.gameObject.AddComponent<Image>().color = UiSkin.Surface;

            _name = NewText(card, "Name", Color.white);
            _today = NewText(card, "Today", Color.white);
            _week = NewText(card, "Week", Color.white);
            _allTime = NewText(card, "AllTime", Color.white);
            _streak = NewText(card, "Streak", UiSkin.Accent);
            _longest = NewText(card, "LongestStreak", UiSkin.Accent);
            _note = NewText(card, "StreakNote", UiSkin.TextMuted);
            _card = ProfileCardView.BuildPlayerCard(card, _font, _name, _today, _week, _allTime, _streak, _longest, _note);
            _name.richText = false; // a player's name is shown as typed

            float cardHeight = card.sizeDelta.y;
            _content.sizeDelta = new Vector2(CardWidth, ProfileCardView.BadgeRise + cardHeight + ButtonGap + ButtonHeight);

            var close = NewRect("CloseButton", _content);
            close.anchorMin = close.anchorMax = close.pivot = new Vector2(0.5f, 0f);
            close.sizeDelta = new Vector2(CardWidth, ButtonHeight);
            var closeImage = close.gameObject.AddComponent<Image>();
            closeImage.color = UiSkin.SurfaceRaised;
            UiSprites.ApplyRounded(closeImage, 20f);
            var closeButton = close.gameObject.AddComponent<Button>();
            closeButton.targetGraphic = closeImage;
            closeButton.onClick.AddListener(() =>
            {
                SfxPlayer.Play(Sfx.UiTap);
                Hide();
            });
            var label = NewText(close, "Text", Color.white);
            Stretch(label.rectTransform);
            label.text = "Close";
            label.fontSize = 34f;
            label.alignment = TextAlignmentOptions.Center;

            _overlay.SetActive(false);
        }

        // ── Show / hide ─────────────────────────────────────────────────
        /// <summary>Opens a friend's profile. The badge is the one the tapped row shows ("" if it hasn't loaded);
        /// the rest loads in the background.</summary>
        public void Show(string playerId, string playerName, string badge)
        {
            int id = ++_showId;
            _name.text = string.IsNullOrEmpty(playerName) ? "Player" : playerName;
            ShowPlaces(null);
            ShowStreaks(null, loading: true);

            _overlay.SetActive(true);
            IsOpen = true;
            _group.DOKill();
            _content.DOKill();
            _group.alpha = 0f;
            _group.blocksRaycasts = true;
            _content.localScale = Vector3.one * 0.92f;
            _group.DOFade(1f, 0.2f).SetUpdate(true);
            _content.DOScale(1f, 0.25f).SetEase(Ease.OutCubic).SetUpdate(true);
            _card.Present(badge, playerId);

            _ = LoadAsync(id, playerId);
        }

        public void Hide()
        {
            if (!IsOpen) return;
            IsOpen = false;
            _showId++;
            _group.DOKill();
            _content.DOKill();
            _group.blocksRaycasts = false;
            _content.DOScale(0.92f, 0.2f).SetUpdate(true);
            _group.DOFade(0f, 0.2f).SetUpdate(true).OnComplete(() => _overlay.SetActive(false));
        }

        bool Current(int id) => this != null && IsOpen && id == _showId;

        async Task LoadAsync(int id, string playerId)
        {
            // Both start at once; the published record is usually cached from the friends list, so it comes first.
            Task<SocialPrefs> prefsTask = _friends != null ? _friends.TryGetSocialPrefsAsync(playerId) : Task.FromResult<SocialPrefs>(null);
            Task<BoardPlace[]> placesTask = _leaderboards != null ? _leaderboards.GetPlayerPlacesAsync(playerId) : Task.FromResult<BoardPlace[]>(null);

            SocialPrefs prefs = null;
            try { prefs = await prefsTask; }
            catch (Exception e) { Debug.LogWarning("[FriendProfileUI] Loading the published profile failed: " + e.Message); }
            if (!Current(id)) return;
            ShowStreaks(prefs, loading: false);
            if (prefs != null) _card.SetLook(prefs.ShownBadge(), playerId, animateNow: true); // no motion if it's the same badge

            BoardPlace[] places = null;
            try { places = await placesTask; }
            catch (Exception e) { Debug.LogWarning("[FriendProfileUI] Loading scores failed: " + e.Message); }
            if (!Current(id)) return;
            ShowPlaces(places ?? new BoardPlace[3]);
        }

        /// <summary>Null while loading.</summary>
        void ShowPlaces(BoardPlace[] places)
        {
            _today.text = places == null ? Muted("...") : Place(places[0]);
            _week.text = places == null ? Muted("...") : Place(places[1]);
            _allTime.text = places == null ? Muted("...") : Place(places[2]);
        }

        /// <summary>The score with the rank before it, smaller and muted: "#4  12,345".</summary>
        static string Place(BoardPlace place)
        {
            if (!place.Loaded) return Muted("Can't load");
            if (!place.HasScore) return Muted("No score");
            string rank = "#" + place.Rank.ToString("N0", Numbers);
            return $"<size=72%>{Muted(rank)}</size>  {((long)place.Score).ToString("N0", Numbers)}";
        }

        void ShowStreaks(SocialPrefs prefs, bool loading)
        {
            bool tiles = loading || (prefs != null && prefs.SharesStreaks());
            _streak.transform.parent.gameObject.SetActive(tiles);
            _longest.transform.parent.gameObject.SetActive(tiles);
            _note.transform.parent.gameObject.SetActive(!tiles);

            if (loading)
            {
                _streak.text = _longest.text = "...";
                return;
            }
            if (!tiles)
            {
                _note.text = prefs == null ? "Couldn't load streaks." : "Streaks show here once they update the game.";
                return;
            }
            int now = prefs.StreakNow(DateTime.UtcNow);
            _streak.text = Days(now);
            _longest.text = Days(Math.Max(now, prefs.longestStreak));
        }

        static string Days(int n) => $"{n} {(n == 1 ? "Day" : "Days")}"; // as on the player's own card

        static string Muted(string text) => $"<color={MutedHex}>{text}</color>";

        // ── Helpers ─────────────────────────────────────────────────────
        static RectTransform NewRect(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            return (RectTransform)go.transform;
        }

        TextMeshProUGUI NewText(Transform parent, string name, Color color)
        {
            var t = NewRect(name, parent).gameObject.AddComponent<TextMeshProUGUI>();
            if (_font != null) t.font = _font;
            t.fontStyle = FontStyles.Bold;
            t.color = color;
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.raycastTarget = false;
            return t;
        }

        static void Stretch(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = rt.offsetMax = Vector2.zero;
        }

        void OnDestroy()
        {
            if (_group != null) _group.DOKill();
            if (_content != null) _content.DOKill();
        }
    }
}
