using System;
using DG.Tweening;
using StackSurge.Core;
using StackSurge.Meta;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace StackSurge.UI
{
    /// <summary>
    /// The profile card on the main menu. Its top band takes the colour of the badge on show (or of the player's block
    /// when there's none), and the badge stands on a raised tile over the band's edge with the name beside it; the best
    /// scores, the streak and the nickname field follow. The badge is stamped onto its tile at three moments: when the
    /// menu opens (the colour fills in first), when another badge goes on show (the old one lifts off and the card
    /// repaints), and when the badge on show goes up a tier (it lifts while the logo's bolt crosses the band, then is
    /// stamped back down as the new tier).
    /// The scores, streak, name and nickname field are the menu prefab's own components, moved into this layout.
    /// </summary>
    public class ProfileCardView : MonoBehaviour
    {
        // Layout in the card's units, from its top-left corner (the prefab card is 750 x 420).
        const float CardHeight = 466f;
        const float CardRadius = 32f;
        const float Pad = 22f;
        const float BandHeight = 194f;
        const float LipHeight = 6f;
        const float PlateTop = 36f;
        const float PlateSize = 217f;
        const float ArtBox = 370f;      // the badge's longer side: well past its tile, so it stands out of it
        const float ArtBase = 29f;      // the badge's bottom edge, above the tile's
        const float BlockSize = 130f;
        const float TextLeft = PlateSize + Pad + 25f;                  // the stat rows, beside the tile
        const float NameLeft = Pad + PlateSize * 0.5f + ArtBox * 0.5f + 16f; // the name and caption, clear of a wide badge's wings
        const float NameTop = 34f;
        const float NameHeight = 64f;
        const float CaptionTop = 104f;
        const float CaptionHeight = 32f;
        const float RowTop = 226f;
        const float RowHeight = 63f;
        const float RowStep = 76f;
        const float StreakTop = PlateTop + PlateSize + 15f;
        const float StreakHeight = 76f;      // the caption and the number, which a taller tile centres
        const float MenuStreakHeight = RowTop + RowStep + RowHeight - StreakTop; // your own tile ends level with the rows beside it
        const float StreakNoteTop = 66f;     // the countdown line, under the number
        const float StreakNoteHeight = 22f;
        const float InputTop = 384f;
        const float InputHeight = 60f;
        const float SaveWidth = 120f;
        const float BoltWidth = 140f, BoltHeight = 215f;
        // Another player's card: three score rows beside the tile, and two streak tiles under it, ending level with the last row.
        const float PlayerTileHeight = 80f;
        const float PlayerTileGap = RowTop + 2 * RowStep + RowHeight - StreakTop - 2 * PlayerTileHeight;

        /// <summary>How far the tallest badge rises above the card's top edge (the menu keeps this much room clear).</summary>
        public const float BadgeRise = ArtBox + ArtBase - PlateTop - PlateSize;

        // Motion: the badge is pressed onto its tile like a stamp.
        const float StampFrom = 1.6f;     // how big the badge starts, over its place
        const float StampSink = 33f;      // how far below its place it starts, so the big version stays centred on it
        const float StampTime = 0.22f;
        const float ImpactTime = 0.06f;   // squashing on the tile
        const float SettleTime = 0.24f;   // back to shape, with a little overshoot
        const float Shake = 8f, ShakeTierUp = 10f, ShakeTime = 0.22f;
        const float LiftScale = 1.15f, LiftRaise = 27f, LiftTilt = -6f; // a tier up lifts the badge before stamping it back
        const float LiftOffScale = 1.25f, LiftOffRaise = 36f, LiftOffTime = 0.24f; // a badge taken off the profile

        static readonly Color PlateFace = new Color32(0x26, 0x30, 0x49, 0xFF);
        static readonly Color LabelColor = new Color32(0xC9, 0xD1, 0xE0, 0xFF);
        static readonly Color RowStroke = new Color32(0x3A, 0x42, 0x58, 0xFF);
        static readonly Color StreakFill = new Color32(0x43, 0x3E, 0x2F, 0xFF);
        static readonly Color StreakStroke = new Color32(0x6E, 0x5B, 0x2E, 0xFF);

        /// <summary>The badge or block on the tile. There are two, so the old one can sink while the new one drops.</summary>
        class Look
        {
            public RectTransform Root;
            public RectTransform Stamp; // scales and tilts about the line the badge stands on
            public CanvasGroup Group;
            public Image Art;
            public Image Block;
            public Image Glyph;
        }

        RectTransform _card;
        Color _cardColor;
        TMP_FontAsset _font;
        float _width;

        RectTransform _wipe;
        Image _bandFrom, _lipFrom, _bandTo, _lipTo;
        RectTransform _bolt;
        Image _boltImage;
        RectTransform _plate;
        Image _ring;
        Look _current, _spare;
        RectTransform _identity;
        CanvasGroup _identityGroup;
        TextMeshProUGUI _caption;

        string _shownBadge, _shownId;   // what the card shows now
        string _badge = "", _playerId = ""; // what it should show
        bool _drawn;
        Sequence _motion;
        string _motionBadge, _motionId; // the look the running motion ends on

        /// <summary>Builds the card's layout over the prefab card and moves the prefab's own fields into it.</summary>
        public static ProfileCardView Build(RectTransform card, TMP_FontAsset font, TMP_Text name, TMP_Text allTime,
            TMP_Text dailyBest, TMP_Text streak, TMP_InputField nameInput, Button save, Action onEmblemTapped)
        {
            var view = card.gameObject.AddComponent<ProfileCardView>();
            view.Create(font, name, allTime, dailyBest, streak, nameInput, save, onEmblemTapped);
            return view;
        }

        void Create(TMP_FontAsset font, TMP_Text name, TMP_Text allTime, TMP_Text dailyBest, TMP_Text streak,
            TMP_InputField nameInput, Button save, Action onEmblemTapped)
        {
            _card = (RectTransform)transform;
            _font = font;
            _card.sizeDelta = new Vector2(_card.sizeDelta.x, CardHeight);
            _width = _card.sizeDelta.x;
            var cardImage = GetComponent<Image>();
            _cardColor = cardImage != null ? cardImage.color : UiSkin.Surface;
            if (cardImage != null) UiSprites.ApplyRounded(cardImage, CardRadius);

            BuildBand();
            BuildPlate(onEmblemTapped);
            BuildIdentity(name);
            StatRow("AllTimeRow", "ALL-TIME HIGH", allTime, RowTop);
            StatRow("DailyBestRow", "TODAY'S BEST", dailyBest, RowTop + RowStep);
            StreakTile("StreakTile", "STREAK", streak, StreakTop, MenuStreakHeight, withCountdown: true);
            if (nameInput != null) Place((RectTransform)nameInput.transform, Pad, InputTop, _width - 2 * Pad - SaveWidth - 12f, InputHeight, transform);
            if (save != null) Place((RectTransform)save.transform, _width - Pad - SaveWidth, InputTop, SaveWidth, InputHeight, transform);

            // The prefab's own header, stat boxes, streak row and name label give way to the layout above.
            foreach (string old in new[] { "CardHeader", "StatsText", "HighScores", "Streak", "Divider", "NameLabelTitle" })
                if (transform.Find(old) is Transform t) t.gameObject.SetActive(false);
        }

        /// <summary>
        /// Builds another player's card on an empty rect: the same band, badge and name as on yours, their best today,
        /// this week and all time beside the badge, and their streak and longest streak under it. The note shares the
        /// streak tiles' place, for players whose game doesn't publish streaks; the caller shows one or the other
        /// (each text's parent is its tile).
        /// </summary>
        public static ProfileCardView BuildPlayerCard(RectTransform card, TMP_FontAsset font, TMP_Text name,
            TMP_Text today, TMP_Text week, TMP_Text allTime, TMP_Text streak, TMP_Text longestStreak, TMP_Text streakNote)
        {
            var view = card.gameObject.AddComponent<ProfileCardView>();
            view._card = card;
            view._font = font;
            card.sizeDelta = new Vector2(card.sizeDelta.x, CardHeight);
            view._width = card.sizeDelta.x;
            var cardImage = card.GetComponent<Image>();
            view._cardColor = cardImage != null ? cardImage.color : UiSkin.Surface;
            if (cardImage != null) UiSprites.ApplyRounded(cardImage, CardRadius);

            view.BuildBand();
            view.BuildPlate(null);
            view.BuildIdentity(name);
            view.StatRow("TodayRow", "TODAY", today, RowTop);
            view.StatRow("WeekRow", "THIS WEEK", week, RowTop + RowStep);
            view.StatRow("AllTimeRow", "ALL TIME", allTime, RowTop + 2 * RowStep);
            view.StreakTile("StreakTile", "STREAK", streak, StreakTop, PlayerTileHeight);
            view.StreakTile("LongestTile", "LONGEST STREAK", longestStreak, StreakTop + PlayerTileHeight + PlayerTileGap, PlayerTileHeight);
            view.NoteTile(streakNote, StreakTop, 2 * PlayerTileHeight + PlayerTileGap);
            return view;
        }

        // ── Build ───────────────────────────────────────────────────────
        void BuildBand()
        {
            var band = Box("Band", transform, 0f, 0f, _width, BandHeight + LipHeight);
            band.gameObject.AddComponent<RectMask2D>(); // square bottom; the card's rounded top shows through the shape below
            band.SetAsFirstSibling();
            (_bandFrom, _lipFrom) = BandLayer(band);
            _wipe = Box("Wipe", band, 0f, 0f, _width, BandHeight + LipHeight);
            _wipe.gameObject.AddComponent<RectMask2D>();
            (_bandTo, _lipTo) = BandLayer(_wipe);

            _bolt = Box("Bolt", band, 0f, -13f, BoltWidth, BoltHeight);
            _boltImage = _bolt.gameObject.AddComponent<Image>();
            _boltImage.sprite = UiSprites.Bolt;
            _boltImage.raycastTarget = false;
            _bolt.gameObject.SetActive(false);
        }

        (Image band, Image lip) BandLayer(Transform parent)
        {
            // Taller than the band, so only its top corners are rounded once the mask cuts it.
            var bandImage = Box("Colour", parent, 0f, 0f, _width, BandHeight + LipHeight + 2 * CardRadius).gameObject.AddComponent<Image>();
            UiSprites.ApplyRounded(bandImage, CardRadius);
            bandImage.raycastTarget = false;
            var lip = Box("Lip", parent, 0f, BandHeight, _width, LipHeight).gameObject.AddComponent<Image>();
            lip.raycastTarget = false;
            return (bandImage, lip);
        }

        void BuildPlate(Action onTapped)
        {
            _plate = Box("Emblem", transform, Pad, PlateTop, PlateSize, PlateSize);
            _plate.pivot = new Vector2(0.5f, 0f); // squashes onto its bottom edge when the badge lands
            _plate.anchoredPosition = new Vector2(Pad + PlateSize * 0.5f, -(PlateTop + PlateSize));
            var tile = _plate.gameObject.AddComponent<Image>();
            tile.sprite = UiSprites.Tile;
            tile.color = PlateFace;
            var button = _plate.gameObject.AddComponent<Button>();
            button.transition = Selectable.Transition.None;
            button.onClick.AddListener(() => onTapped?.Invoke());

            _ring = Stretch("Ring", _plate).gameObject.AddComponent<Image>();
            UiSprites.ApplyRoundedOutline(_ring, PlateSize * 22f / 128f); // the tile sprite's corner radius at this size
            _ring.raycastTarget = false;

            _current = BuildLook(_plate);
            _spare = BuildLook(_plate);
            _spare.Group.alpha = 0f;
        }

        Look BuildLook(Transform parent)
        {
            var root = Stretch("Look", parent);
            var look = new Look { Root = root, Group = root.gameObject.AddComponent<CanvasGroup>() };
            look.Group.blocksRaycasts = false;
            look.Stamp = Stretch("Stamp", root);
            look.Stamp.pivot = new Vector2(0.5f, ArtBase / PlateSize);
            root = look.Stamp;
            float lift = PlateSize * PlayerEmblem.FaceLift;
            look.Art = Centered("Badge", root, ArtBox, lift);
            look.Art.sprite = UiSprites.Circle; // replaced in Fill; a sprite-less image would get rounded by UiSkin
            var art = look.Art.rectTransform; // stands on a line near the tile's bottom; sized to the art in Fill
            art.anchorMin = art.anchorMax = art.pivot = new Vector2(0.5f, 0f);
            art.anchoredPosition = new Vector2(0f, ArtBase);
            look.Block = Centered("Block", root, BlockSize, lift);
            look.Block.sprite = UiSprites.Tile;
            look.Glyph = Centered("Glyph", look.Block.transform, BlockSize * PlayerEmblem.GlyphFill, BlockSize * PlayerEmblem.FaceLift);
            look.Glyph.sprite = UiSprites.Circle;
            look.Glyph.preserveAspect = true;
            return look;
        }

        void BuildIdentity(TMP_Text name)
        {
            float width = _width - NameLeft - Pad;
            _identity = Box("Identity", transform, NameLeft, NameTop, width, CaptionTop + CaptionHeight - NameTop);
            _identityGroup = _identity.gameObject.AddComponent<CanvasGroup>();
            _identityGroup.blocksRaycasts = false;
            if (name != null)
            {
                Place(name.rectTransform, 0f, 0f, width, NameHeight, _identity);
                name.font = _font;
                name.fontStyle = FontStyles.Bold;
                name.color = Color.white;
                name.alignment = TextAlignmentOptions.MidlineLeft;
                name.textWrappingMode = TextWrappingModes.NoWrap;
                name.overflowMode = TextOverflowModes.Ellipsis;
                name.enableAutoSizing = true;
                name.fontSizeMax = 52f;
                name.fontSizeMin = 28f;
            }
            _caption = AddText(_identity, "Caption", 22f, new Color(1f, 1f, 1f, 0.82f));
            Place(_caption.rectTransform, 0f, CaptionTop - NameTop, width, CaptionHeight, _identity);
            _caption.rectTransform.pivot = new Vector2(0f, 0.5f); // grows from its left edge on a tier up
            _caption.rectTransform.anchoredPosition = new Vector2(0f, -(CaptionTop - NameTop) - CaptionHeight * 0.5f);
            _caption.alignment = TextAlignmentOptions.MidlineLeft;
        }

        void StatRow(string name, string label, TMP_Text score, float top)
        {
            float width = _width - TextLeft - Pad;
            var row = Box(name, transform, TextLeft, top, width, RowHeight);
            var frame = row.gameObject.AddComponent<Image>();
            UiSprites.ApplyRoundedOutline(frame, 14f);
            frame.color = RowStroke;
            frame.raycastTarget = false;

            var caption = AddText(row, "Label", 19f, LabelColor);
            Place(caption.rectTransform, 20f, 0f, width * 0.55f, RowHeight, row);
            caption.text = label;
            caption.characterSpacing = 4f;
            caption.alignment = TextAlignmentOptions.MidlineLeft;

            if (score == null) return;
            Place(score.rectTransform, width * 0.4f, 0f, width * 0.6f - 20f, RowHeight, row);
            score.alignment = TextAlignmentOptions.MidlineRight;
            score.textWrappingMode = TextWrappingModes.NoWrap;
            score.enableAutoSizing = true;
            score.fontSizeMax = 30f;
            score.fontSizeMin = 20f;
            if (score.TryGetComponent(out LayoutElement element)) element.ignoreLayout = true;
        }

        void StreakTile(string name, string label, TMP_Text streak, float top, float height, bool withCountdown = false)
        {
            var tile = StreakTileFrame(name, top, height);
            float inset = (height - StreakHeight) * 0.5f; // a taller tile keeps the caption and number centred in it

            var caption = AddText(tile, "Label", 16f, LabelColor);
            Place(caption.rectTransform, 0f, inset + 8f, PlateSize, 22f, tile);
            caption.text = label;
            caption.characterSpacing = 4f;
            caption.alignment = TextAlignmentOptions.Center;

            if (streak == null) return;
            Place(streak.rectTransform, 8f, inset + 30f, PlateSize - 16f, 36f, tile);
            streak.alignment = TextAlignmentOptions.Center;
            streak.textWrappingMode = TextWrappingModes.NoWrap;
            streak.enableAutoSizing = true;
            streak.fontSizeMax = 28f;
            streak.fontSizeMin = 18f;
            streak.color = UiSkin.Accent;
            if (streak.TryGetComponent(out LayoutElement element)) element.ignoreLayout = true;

            if (!withCountdown) return;
            _streakCaption = caption.rectTransform;
            _streakNumber = streak.rectTransform;
            _streakInset = inset;
            _streakNote = AddText(tile, "Countdown", 17f, LabelColor);
            Place(_streakNote.rectTransform, 6f, StreakNoteTop, PlateSize - 12f, StreakNoteHeight, tile);
            _streakNote.alignment = TextAlignmentOptions.Center;
            _streakNote.gameObject.SetActive(false);
        }

        // ── Streak countdown (your own card) ────────────────────────────
        RectTransform _streakCaption, _streakNumber;
        TextMeshProUGUI _streakNote;
        float _streakInset;
        DateTime? _streakEndsUtc, _reportedPassed;
        Action _onStreakPassed;
        float _nextNoteTime;

        /// <summary>"Resets in 5h 12m": how long a streak has left. Minutes alone under an hour.</summary>
        public static string ResetsIn(TimeSpan left)
        {
            if (left.TotalMinutes < 1) return "Resets in under 1m";
            int hours = (int)left.TotalHours;
            return hours > 0 ? $"Resets in {hours}h {left.Minutes}m" : $"Resets in {left.Minutes}m";
        }

        /// <summary>
        /// Shows how long the streak has before it runs out (null: no streak, no line), counting down while the card is
        /// on screen. <paramref name="onPassed"/> is called once when that moment goes by with the card open.
        /// </summary>
        public void SetStreakDeadline(DateTime? endsUtc, Action onPassed)
        {
            _streakEndsUtc = endsUtc;
            _onStreakPassed = onPassed;
            RefreshStreakNote();
        }

        void Update()
        {
            if (_streakNote != null && _streakEndsUtc.HasValue && Time.unscaledTime >= _nextNoteTime) RefreshStreakNote();
        }

        void RefreshStreakNote()
        {
            _nextNoteTime = Time.unscaledTime + 1f;
            if (_streakNote == null) return;

            TimeSpan left = _streakEndsUtc.HasValue ? _streakEndsUtc.Value - DateTime.UtcNow : TimeSpan.Zero;
            if (left <= TimeSpan.Zero)
            {
                ShowStreakNote(null);
                // Told once per deadline: the handler redraws the card, which sets the deadline again.
                if (_streakEndsUtc.HasValue && _reportedPassed != _streakEndsUtc)
                {
                    _reportedPassed = _streakEndsUtc;
                    _onStreakPassed?.Invoke();
                }
                return;
            }
            // A streak lasts to the end of the day after the last finished game, so right after today's game it has
            // over a day left. A countdown that long reads as wrong, so until midnight the line says today is done.
            bool playedToday = LocalClock.FromUtc(_streakEndsUtc.Value).Date >= LocalClock.Today.AddDays(2);
            ShowStreakNote(playedToday ? PlayedTodayText : ResetsIn(left));
        }

        const string PlayedTodayText = "Played today";

        void ShowStreakNote(string text)
        {
            bool show = !string.IsNullOrEmpty(text);
            if (show)
            {
                _streakNote.text = text;
                _streakNote.color = UiSkin.TextMuted; // the same grey as "Resets in" on the leaderboard (4.8:1 on the tile)
            }
            if (_streakNote.gameObject.activeSelf == show) return;
            _streakNote.gameObject.SetActive(show);
            // With the line, the caption and number move up to make room; without it they sit centred as before.
            float y = show ? -1f : _streakInset;
            Transform tile = _streakNote.transform.parent;
            Place(_streakCaption, 0f, y + 8f, PlateSize, 22f, tile);
            Place(_streakNumber, 8f, y + 28f + (show ? 0f : 2f), PlateSize - 16f, 36f, tile);
        }

        /// <summary>A streak-coloured tile holding a short wrapped message, in place of the streak tiles.</summary>
        void NoteTile(TMP_Text note, float top, float height)
        {
            var tile = StreakTileFrame("StreakNoteTile", top, height);
            if (note == null) return;
            Place(note.rectTransform, 18f, 14f, PlateSize - 36f, height - 28f, tile);
            note.font = _font;
            note.fontSize = 22f;
            note.fontStyle = FontStyles.Normal;
            note.color = LabelColor;
            note.alignment = TextAlignmentOptions.Center;
            note.textWrappingMode = TextWrappingModes.Normal;
            note.raycastTarget = false;
        }

        RectTransform StreakTileFrame(string name, float top, float height)
        {
            var tile = Box(name, transform, Pad, top, PlateSize, height);
            var fill = tile.gameObject.AddComponent<Image>();
            UiSprites.ApplyRounded(fill, 14f);
            fill.color = StreakFill;
            fill.raycastTarget = false;
            var frame = Stretch("Frame", tile).gameObject.AddComponent<Image>();
            UiSprites.ApplyRoundedOutline(frame, 14f);
            frame.color = StreakStroke;
            frame.raycastTarget = false;
            return tile;
        }

        // ── State ───────────────────────────────────────────────────────
        /// <summary>
        /// Sets what the card shows: a badge ("chain@6", or "" for none) and the player ID that picks the block.
        /// The first call draws it at once. After that a change waits for <see cref="PlayChanges"/> or
        /// <see cref="PlayEntrance"/>, unless animateNow is true (the menu is in view).
        /// </summary>
        public void SetLook(string badge, string playerId, bool animateNow)
        {
            badge ??= "";
            playerId ??= "";
            if (_drawn && badge == _badge && playerId == _playerId) return; // the menu refreshes often; don't cut a motion short
            StopMotion(); // a motion still running ends on the look it was heading for
            _badge = badge;
            _playerId = playerId;
            if (!_drawn)
            {
                _drawn = true;
                Finish();
                return;
            }
            if (animateNow) PlayChanges();
        }

        /// <summary>Shows a player's look as if the card had just been built, then plays the entrance: for a card that
        /// shows different players in turn, so a new one never reads as the last one changing badge.</summary>
        public void Present(string badge, string playerId)
        {
            StopMotion();
            _badge = badge ?? "";
            _playerId = playerId ?? "";
            _drawn = true;
            Finish();
            PlayEntrance();
        }

        bool Pending => _badge != _shownBadge || (!HasBadge(_badge) && _playerId != _shownId);

        /// <summary>The achievements list changed (Remote Config): draws the badge on show again with its current art,
        /// colour and name. Skipped while a change is on its way: that draws them anyway.</summary>
        public void RedrawBadgeArt()
        {
            if (!_drawn || Pending || (_motion != null && _motion.IsActive())) return;
            Finish();
        }

        /// <summary>A motion is already on its way to the look the card should show.</summary>
        bool Heading => _motion != null && _motion.IsActive() && _motionBadge == _badge && _motionId == _playerId;

        /// <summary>The menu just opened: the colour fills in and the badge lands (or a change waiting since the last run plays).</summary>
        public void PlayEntrance()
        {
            if (!_drawn || Heading) return;
            StopMotion();
            if (Pending)
            {
                PlayChanges();
                return;
            }
            Color colour = PlayerEmblem.LookColor(_badge, _playerId);
            SetBand(_bandFrom, _lipFrom, _cardColor, _cardColor);
            SetBand(_bandTo, _lipTo, Band(colour), Lip(colour));
            _wipe.sizeDelta = new Vector2(0f, _wipe.sizeDelta.y);
            _identityGroup.alpha = 0f;
            _identity.anchoredPosition = new Vector2(NameLeft + 36f, _identity.anchoredPosition.y);
            ReadyToStamp(_current);

            StartMotion();
            _motion.Insert(0.05f, Wipe());
            _motion.Insert(0.2f, _identityGroup.DOFade(1f, 0.3f));
            _motion.Insert(0.2f, _identity.DOAnchorPosX(NameLeft, 0.35f).SetEase(Ease.OutCubic));
            Stamp(_current, 0.3f);
            _motion.OnComplete(Finish);
        }

        /// <summary>Plays a change that waited (a badge picked in Achievements, a tier earned during a run).</summary>
        public void PlayChanges()
        {
            if (!_drawn || Heading) return;
            StopMotion();
            if (!Pending) return;
            bool tierUp = AchievementCatalog.TryParseBadge(_shownBadge, out var was, out int wasTier)
                && AchievementCatalog.TryParseBadge(_badge, out var now, out int nowTier)
                && was.Key == now.Key && nowTier > wasTier;
            if (tierUp) PlayTierUp();
            else PlayRepaint();
        }

        /// <summary>The old badge lifts off and fades, the new colour paints across, and the new badge is stamped on.</summary>
        void PlayRepaint()
        {
            Color from = PlayerEmblem.LookColor(_shownBadge, _shownId), to = PlayerEmblem.LookColor(_badge, _playerId);
            SetBand(_bandFrom, _lipFrom, Band(from), Lip(from));
            SetBand(_bandTo, _lipTo, Band(to), Lip(to));
            _wipe.sizeDelta = new Vector2(0f, _wipe.sizeDelta.y);

            Look old = _current, next = _spare;
            _current = next;
            _spare = old;
            Rest(next, 0f);
            Fill(next);
            next.Root.SetAsLastSibling();
            ReadyToStamp(next);

            StartMotion();
            _motion.Insert(0f, old.Stamp.DOScale(LiftOffScale, LiftOffTime).SetEase(Ease.OutQuad));
            _motion.Insert(0f, old.Stamp.DOAnchorPosY(LiftOffRaise, LiftOffTime).SetEase(Ease.OutQuad));
            _motion.Insert(0f, old.Group.DOFade(0f, LiftOffTime).SetEase(Ease.OutQuad));
            _motion.Insert(0.15f, Wipe());
            _motion.InsertCallback(0.25f, () =>
            {
                _caption.text = Caption(_badge);
                _ring.color = Lip(to);
            });
            Stamp(next, 0.25f);
            _motion.OnComplete(Finish);
        }

        /// <summary>The badge lifts and tilts while the logo's bolt crosses the band, then is stamped back down as the new tier.</summary>
        void PlayTierUp()
        {
            Color colour = PlayerEmblem.LookColor(_badge, _playerId);
            _bolt.gameObject.SetActive(true);
            Color bolt = Color.Lerp(Band(colour), Color.white, 0.35f);
            bolt.a = 0.85f;
            _boltImage.color = bolt;
            _bolt.anchoredPosition = new Vector2(-BoltWidth - 20f, _bolt.anchoredPosition.y);

            var stamp = _current.Stamp;
            const float down = 0.4f, hit = down + 0.18f;
            StartMotion();
            _motion.Insert(0.15f, _bolt.DOAnchorPosX(_width + 20f, 0.45f).SetEase(Ease.Linear));
            _motion.Insert(0f, stamp.DOScale(LiftScale, 0.25f).SetEase(Ease.OutCubic));
            _motion.Insert(0f, stamp.DOAnchorPosY(LiftRaise, 0.25f).SetEase(Ease.OutCubic));
            _motion.Insert(0f, stamp.DOLocalRotate(new Vector3(0f, 0f, LiftTilt), 0.25f).SetEase(Ease.OutCubic));
            _motion.InsertCallback(down, () =>
            {
                Fill(_current);
                _caption.text = Caption(_badge);
            });
            _motion.Insert(down, stamp.DOScale(1f, hit - down).SetEase(Ease.InQuad));
            _motion.Insert(down, stamp.DOAnchorPosY(0f, hit - down).SetEase(Ease.InQuad));
            _motion.Insert(down, stamp.DOLocalRotate(Vector3.zero, hit - down).SetEase(Ease.InQuad));
            _motion.InsertCallback(hit, () => _caption.rectTransform.localScale = Vector3.one * 1.18f);
            _motion.Insert(hit, _caption.rectTransform.DOScale(1f, 0.3f).SetEase(Ease.OutCubic));
            Impact(_current, hit, ShakeTierUp, tierUp: true);
            _motion.OnComplete(Finish);
        }

        Tween Wipe() => _wipe.DOSizeDelta(new Vector2(_width, _wipe.sizeDelta.y), 0.4f).SetEase(Ease.OutCubic);

        /// <summary>Hides a look, big and a little low, ready to be stamped on.</summary>
        static void ReadyToStamp(Look look)
        {
            look.Group.alpha = 0f;
            look.Stamp.localScale = Vector3.one * StampFrom;
            look.Stamp.anchoredPosition = new Vector2(0f, -StampSink);
        }

        /// <summary>Presses a look onto its tile: it shrinks from big and faint down onto the line it stands on.</summary>
        void Stamp(Look look, float at)
        {
            _motion.Insert(at, look.Group.DOFade(1f, 0.1f));
            _motion.Insert(at, look.Stamp.DOScale(1f, StampTime).SetEase(Ease.InQuad));
            _motion.Insert(at, look.Stamp.DOAnchorPosY(0f, StampTime).SetEase(Ease.InQuad));
            Impact(look, at + StampTime, Shake, tierUp: false);
        }

        /// <summary>The moment it lands: the badge squashes and settles, the tile dips, the card shakes, a sound and a buzz.</summary>
        void Impact(Look look, float at, float shake, bool tierUp)
        {
            _motion.Insert(at, look.Stamp.DOScale(new Vector3(1.08f, 0.9f, 1f), ImpactTime).SetEase(Ease.Linear));
            _motion.Insert(at + ImpactTime, look.Stamp.DOScale(Vector3.one, SettleTime).SetEase(Ease.OutBack));
            _motion.Insert(at, _plate.DOScaleY(0.93f, ImpactTime).SetEase(Ease.Linear));
            _motion.Insert(at + ImpactTime, _plate.DOScaleY(1f, SettleTime).SetEase(Ease.OutQuad));
            _motion.Insert(at, _card.DOPunchAnchorPos(new Vector2(shake, 0f), ShakeTime, 12, 0.6f));
            _motion.InsertCallback(at, () =>
            {
                SfxPlayer.Play(tierUp ? Sfx.NewBest : Sfx.Drop);
                if (tierUp) Haptics.Medium();
                else Haptics.Light();
            });
        }

        void StartMotion()
        {
            _motion = DOTween.Sequence().SetUpdate(true);
            _motionBadge = _badge;
            _motionId = _playerId;
        }

        void StopMotion()
        {
            if (_motion != null && _motion.IsActive()) _motion.Kill(true);
            _motion = null;
        }

        /// <summary>Draws the card at rest for the look it should show.</summary>
        void Finish()
        {
            _shownBadge = _badge;
            _shownId = _playerId;
            Color colour = PlayerEmblem.LookColor(_badge, _playerId);
            SetBand(_bandFrom, _lipFrom, Band(colour), Lip(colour));
            SetBand(_bandTo, _lipTo, Band(colour), Lip(colour));
            _wipe.sizeDelta = new Vector2(_width, _wipe.sizeDelta.y);
            _ring.color = Lip(colour);
            _bolt.gameObject.SetActive(false);
            _plate.localScale = Vector3.one;
            _identityGroup.alpha = 1f;
            _identity.anchoredPosition = new Vector2(NameLeft, _identity.anchoredPosition.y);
            _caption.text = Caption(_badge);
            _caption.rectTransform.localScale = Vector3.one;

            Rest(_spare, 0f);
            Fill(_current);
            Rest(_current, 1f);
        }

        void Rest(Look look, float alpha)
        {
            if (look.Root.parent != _plate) look.Root.SetParent(_plate, false);
            look.Root.anchorMin = Vector2.zero;
            look.Root.anchorMax = Vector2.one;
            look.Root.offsetMin = look.Root.offsetMax = Vector2.zero;
            look.Stamp.localScale = Vector3.one;
            look.Stamp.localRotation = Quaternion.identity;
            look.Stamp.anchoredPosition = Vector2.zero;
            look.Group.alpha = alpha;
        }

        void Fill(Look look)
        {
            Sprite badge = BadgeArt.TrimmedForBadge(_badge);
            look.Art.enabled = badge != null;
            look.Art.sprite = badge;
            if (badge != null)
            {
                // The longer side gets the full box, so wide and tall badges come out the same size.
                Vector2 art = badge.rect.size;
                float scale = ArtBox / Mathf.Max(art.x, art.y);
                look.Art.rectTransform.sizeDelta = art * scale;
            }
            look.Block.enabled = badge == null;
            look.Glyph.enabled = badge == null;
            if (badge != null) return;
            TileKind kind = PlayerEmblem.BlockFor(_playerId);
            look.Block.color = PlayerEmblem.BlockColor(kind);
            look.Glyph.sprite = UiSprites.GlyphFor(kind);
            look.Glyph.color = PlayerEmblem.GlyphColor(kind);
        }

        static bool HasBadge(string badge) => AchievementCatalog.TryParseBadge(badge, out _, out _);

        static string Caption(string badge) =>
            AchievementCatalog.TryParseBadge(badge, out var def, out int tier) ? $"{def.Name}, tier {tier}" : "No badge yet";

        static Color Band(Color c) => Shade(c, 0.6f);
        static Color Lip(Color c) => Shade(c, 0.42f);
        static Color Shade(Color c, float k) => new Color(c.r * k, c.g * k, c.b * k, 1f);

        static void SetBand(Image band, Image lip, Color bandColor, Color lipColor)
        {
            band.color = bandColor;
            lip.color = lipColor;
        }

        void OnDestroy() => StopMotion();

        // ── Helpers ─────────────────────────────────────────────────────
        /// <summary>A child rect at (x, y) from the parent's top-left corner.</summary>
        static RectTransform Box(string name, Transform parent, float x, float y, float w, float h)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            Size(rt, x, y, w, h);
            return rt;
        }

        /// <summary>Moves an existing rect (one of the prefab's) under parent, at (x, y) from its top-left corner.</summary>
        static void Place(RectTransform rt, float x, float y, float w, float h, Transform parent)
        {
            if (rt.parent != parent) rt.SetParent(parent, false);
            Size(rt, x, y, w, h);
        }

        static void Size(RectTransform rt, float x, float y, float w, float h)
        {
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.localScale = Vector3.one;
            rt.localRotation = Quaternion.identity;
            rt.anchoredPosition = new Vector2(x, -y);
            rt.sizeDelta = new Vector2(w, h);
        }

        static RectTransform Stretch(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = rt.offsetMax = Vector2.zero;
            return rt;
        }

        static Image Centered(string name, Transform parent, float size, float lift)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(size, size);
            rt.anchoredPosition = new Vector2(0f, lift);
            var image = go.AddComponent<Image>();
            image.raycastTarget = false;
            return image;
        }

        TextMeshProUGUI AddText(Transform parent, string name, float size, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var t = go.AddComponent<TextMeshProUGUI>();
            if (_font != null) t.font = _font;
            t.fontSize = size;
            t.fontStyle = FontStyles.Bold;
            t.color = color;
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.raycastTarget = false;
            return t;
        }
    }
}
