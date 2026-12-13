using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;
using UnityEngine.UI;

namespace SekaiGacha
{
    // 结算画面常驻，按抽取顺序复用十个槽位；卡面纹理由 GachaAssetBucket 管理。
    public sealed class GachaResultScreen : MonoBehaviour
    {
        static readonly Color BaseWh = new Color(1f, 1f, 1f, 1f);
        static readonly Color BaseDbl = new Color(0.26666668f, 0.26666668f, 0.4f, 1f);
        static readonly Color BandBg = new Color(0.92156863f, 0.92156863f, 0.9490196f, 0.5019608f);
        static readonly Color CeilBarBg = new Color(0.92156863f, 0.92156863f, 0.9490196f, 0.8f);
        static readonly Color PaidPink = new Color(1f, 0.46666667f, 0.66666667f, 1f);
        static readonly Color TapGn1 = new Color(0.6313726f, 0.95686275f, 0.92156863f, 1f);
        static readonly Color OkTapTint = new Color(0.84f, 0.98f, 0.96f, 1f);
        static readonly Vector2 Center = new Vector2(0.5f, 0.5f), Left = new Vector2(0, 0.5f), Right = new Vector2(1, 0.5f);
        static readonly Vector2 Top = new Vector2(0.5f, 1), Bottom = new Vector2(0.5f, 0), TopLeft = new Vector2(0, 1), BottomRight = new Vector2(1, 0);
        static readonly Vector2 BackgroundSize = new Vector2(2338, 1440);
        static readonly float[] StarPositions = { 11.7f, 59.4f, 107f, 154.7f };
        static readonly AnimationCurve NewRotation = new AnimationCurve(new Keyframe(0f, 0.005f), new Keyframe(0.729f, 0.007f),
            new Keyframe(0.863f, 0.988f), new Keyframe(1f, 0.005f));

        sealed class CardSlot
        {
            public RectTransform Root, New;
            public RawImage Illust, Frame;
            public readonly Image[] Stars = new Image[4];
        }

        readonly CardSlot[] slots = new CardSlot[10];
        readonly List<Sprite> sprites = new List<Sprite>();
        readonly List<(RectTransform rect, float angle)> particles = new List<(RectTransform, float)>();
        readonly List<ResultButton> buttons = new List<ResultButton>();
        // 顶部「交換所」、右下「もう1度引く」/「OK」和卡片「NEW!」使用粗体 EB，其余数字与文本使用常规 DB（与官方 Prefab 一致）。
        TMP_FontAsset boldFont, regularFont, ownedRegularFont;
        CanvasGroup group;
        GridLayoutGroup grid;
        RectTransform bgResult, bgCommon, headerExtension, respinLabelRect;
        TextMeshProUGUI sealValue, paidValue, totalValue, costValue;
        Texture2D frame2, frame3, frame4, frameBd;
        Sprite normalStar, trainedStar, birthday;
        ResultButton pressed;
        float elapsed;
        public bool IsShown => gameObject.activeSelf;
        public event Action<string> ButtonClicked;

        public static GachaResultScreen Create(TMP_FontAsset font)
        {
            var root = new GameObject("GachaResultCanvas", typeof(Canvas), typeof(CanvasScaler), typeof(CanvasGroup));
            var canvas = root.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 105;
            var scaler = root.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0;
            scaler.referencePixelsPerUnit = 100f;
            DontDestroyOnLoad(root);
            var screen = root.AddComponent<GachaResultScreen>();
            screen.boldFont = font;
            var dbFont = Resources.Load<Font>("GachaResult/GachaFontDB");
            if (dbFont)
            {
                screen.ownedRegularFont = TMP_FontAsset.CreateFontAsset(dbFont, 35, 5, GlyphRenderMode.SDFAA, 512, 512, AtlasPopulationMode.Dynamic, true);
                screen.regularFont = screen.ownedRegularFont;
            }
            else
            {
                screen.regularFont = font;
            }
            screen.group = root.GetComponent<CanvasGroup>();
            screen.group.blocksRaycasts = false;
            screen.BuildBackground();
            screen.BuildCards();
            var crystal = screen.MakeSprite("icon_crystal");
            screen.BuildHeader(crystal);
            screen.BuildFooter(crystal);
            screen.Hide();
            return screen;
        }

        public void Show(GachaCard[] cards, IReadOnlyDictionary<string, GachaAssetBucket.Card> media, GachaResultConfig config)
        {
            if (cards == null || cards.Length < 1 || cards.Length > slots.Length) throw new ArgumentException("需要 1 至 10 张卡", nameof(cards));
            bool twoRows = cards.Length > 5;
            grid.padding = twoRows ? new RectOffset(28, 36, 42, 0) : new RectOffset(0, 0, 0, 0);
            grid.childAlignment = twoRows ? TextAnchor.UpperLeft : TextAnchor.MiddleCenter;
            grid.constraintCount = twoRows ? 5 : Mathf.Max(1, cards.Length);
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i];
                slot.Root.gameObject.SetActive(i < cards.Length);
                if (i < cards.Length) SetCard(slot, cards[i].Rarity, media[cards[i].Id]);
                else slot.Illust.texture = null;
            }
            elapsed = 0;
            Animate();
            gameObject.SetActive(true);
            FitBackground();
            RefreshDisplay(config);
        }

        public void RefreshDisplay(GachaResultConfig config)
        {
            config = config.Sanitized();
            sealValue.text = config.SealCount.ToString();
            totalValue.text = config.TotalCrystals.ToString();
            paidValue.text = config.PaidCrystals.ToString();
            costValue.text = config.RespinCost.ToString();
            // 先让 TMP 与 ContentSizeFitter 重算新数字宽度，再让父布局把它和水晶一起居中。
            LayoutRebuilder.ForceRebuildLayoutImmediate(costValue.rectTransform);
            LayoutRebuilder.ForceRebuildLayoutImmediate(respinLabelRect);
        }

        public void Hide()
        {
            if (!IsShown) return;
            gameObject.SetActive(false);
            pressed = null;
            foreach (var button in buttons) button.Reset();
            foreach (var slot in slots) slot.Illust.texture = null;
        }

        void OnDestroy()
        {
            foreach (var sprite in sprites) Destroy(sprite);
            if (ownedRegularFont) Destroy(ownedRegularFont);
        }

        // 普通节点的锚点固定，传入 anchorMax 时按两端拉伸。坐标均为原版画布单位。
        static RectTransform Box(Transform parent, string name, Vector2 anchor, float x, float y, float width, float height,
            Vector2? pivot = null, Vector2? anchorMax = null)
        {
            var rect = (RectTransform)new GameObject(name, typeof(RectTransform)).transform;
            rect.SetParent(parent, false);
            rect.anchorMin = anchor;
            rect.anchorMax = anchorMax ?? anchor;
            rect.pivot = pivot ?? Center;
            rect.anchoredPosition = new Vector2(x, y);
            rect.sizeDelta = new Vector2(width, height);
            return rect;
        }
        static RectTransform Fill(Transform parent, string name, float x = 0, float y = 0, float width = 0, float height = 0, Vector2? pivot = null) =>
            Box(parent, name, Vector2.zero, x, y, width, height, pivot, Vector2.one);
        static Texture2D Load(string name) => Resources.Load<Texture2D>("GachaResult/" + name);
        static RawImage Raw(RectTransform rect, Texture2D texture, Color? tint = null)
        {
            var image = rect.gameObject.AddComponent<RawImage>();
            image.raycastTarget = false;
            image.texture = texture;
            image.color = tint ?? BaseWh;
            return image;
        }
        // Sprite 和 Canvas 都使用 100 PPU，九宫格边距不随按钮宽度缩放。
        Sprite MakeSprite(string name, float borderX = 0, float borderY = 0)
        {
            var texture = Load(name);
            var sprite = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), Center, pixelsPerUnit: 100f,
                extrude: 0, meshType: SpriteMeshType.FullRect, border: new Vector4(borderX, borderY, borderX, borderY));
            sprites.Add(sprite);
            return sprite;
        }
        static Image Picture(RectTransform rect, Sprite sprite, Color? tint = null)
        {
            var image = rect.gameObject.AddComponent<Image>();
            image.raycastTarget = false;
            image.sprite = sprite;
            image.color = tint ?? BaseWh;
            bool sliced = sprite.border != Vector4.zero;
            image.type = sliced ? Image.Type.Sliced : Image.Type.Simple;
            image.pixelsPerUnitMultiplier = 1f;
            image.preserveAspect = !sliced;
            return image;
        }
        TextMeshProUGUI Text(RectTransform rect, string value, float size, Color color,
            TextAlignmentOptions alignment = TextAlignmentOptions.Center, float min = 0, float max = 0, bool bold = false)
        {
            var useFont = bold ? boldFont : regularFont;
            var text = rect.gameObject.AddComponent<TextMeshProUGUI>();
            text.raycastTarget = false;
            text.font = useFont;
            text.fontSharedMaterial = useFont.material;
            text.richText = false;
            text.enableWordWrapping = false;
            text.fontSize = size;
            text.color = color;
            text.alignment = alignment;
            text.enableAutoSizing = min > 0;
            if (text.enableAutoSizing)
            {
                text.fontSizeMin = min;
                text.fontSizeMax = max;
            }
            text.text = value;
            return text;
        }
        static void Horizontal(RectTransform rect, TextAnchor alignment, float spacing)
        {
            var layout = rect.gameObject.AddComponent<HorizontalLayoutGroup>();
            layout.childAlignment = alignment;
            layout.spacing = spacing;
            layout.childControlWidth = layout.childControlHeight = false;
            layout.childForceExpandWidth = layout.childForceExpandHeight = false;
        }

        // 按原版 2338×1440 居中，保留地板圆环的位置。画布按宽匹配，仅更高的窗口需要放大。
        void OnRectTransformDimensionsChange()
        {
            if (bgResult) FitBackground();
        }
        void FitBackground()
        {
            var canvasSize = ((RectTransform)transform).rect.size;
            bgResult.sizeDelta = BackgroundSize * Mathf.Max(1f, canvasSize.y / BackgroundSize.y);
            if (bgCommon)
            {
                float scale = Mathf.Max(canvasSize.x / 2048f, canvasSize.y / 1261f);
                bgCommon.sizeDelta = new Vector2(2048f, 1261f) * Mathf.Max(1f, scale);
            }
        }
        void BuildBackground()
        {
            var background = Fill(transform, "BackgroundRoot");
            bgResult = Box(background, "BgResult", Center, 0, 0, BackgroundSize.x, BackgroundSize.y);
            Raw(bgResult, Load("bg_gacha_result"));
            bgCommon = Box(background, "BgCommonOverlay", Center, 0, 0, 2048, 1261);
            Raw(bgCommon, Load("bg_common_3"), new Color(1f, 1f, 1f, 0.46f));
            var root = Fill(background, "BgParticles");
            var atlas = Load("eff_bgcommon_circle_triangle");
            var whiteRing = new Rect(0f, 0.5f, 0.5f, 0.5f);
            var pinkRing = new Rect(0.5f, 0.5f, 0.5f, 0.5f);
            var pinkTriangle = new Rect(0f, 0f, 0.5f, 0.5f);
            var greenTriangle = new Rect(0.5f, 0f, 0.5f, 0.5f);
            void Particle(Rect uv, float x, float y, float size, float alpha, float angle = 0)
            {
                var rect = Box(root, "Particle", new Vector2(x, y), 0, 0, size, size);
                Raw(rect, atlas, new Color(1, 1, 1, alpha)).uvRect = uv;
                particles.Add((rect, angle));
            }
            Particle(pinkRing, 0.247f, 0.886f, 148, 0.44f);
            Particle(whiteRing, 0.854f, 0.93f, 112, 0.50f);
            Particle(greenTriangle, 0.875f, 0.86f, 68, 0.42f, 23);
            Particle(greenTriangle, 0.75f, 1.035f, 58, 0.34f, -12);
            Particle(greenTriangle, 0.995f, 0.74f, 88, 0.46f, 34);
            Particle(whiteRing, 0.62f, 0.78f, 60, 0.28f);
            Particle(pinkRing, -0.015f, 0.39f, 116, 0.40f);
            Particle(pinkTriangle, 0.96f, 0.32f, 54, 0.31f, -22);
            Particle(pinkRing, 0.168f, 0.166f, 100, 0.40f);
            Particle(whiteRing, 0.106f, -0.015f, 140, 0.44f);
            Particle(greenTriangle, 0.49f, -0.01f, 48, 0.32f, 55);
        }

        void BuildCards()
        {
            var band = Box(transform, "Base", Left, 0, 0, 0, 660, Center, Right);
            Raw(band, Load("bg_base_wh"), BandBg);
            var root = Box(band, "CardRoot", Center, 0, 2, 1720, 504);
            grid = root.gameObject.AddComponent<GridLayoutGroup>();
            grid.cellSize = new Vector2(320, 180);
            grid.spacing = new Vector2(16, 64);
            grid.startCorner = GridLayoutGroup.Corner.UpperLeft;
            grid.startAxis = GridLayoutGroup.Axis.Horizontal;
            grid.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
            frame2 = Load("cardFrame_L_2");
            frame3 = Load("cardFrame_L_3");
            frame4 = Load("cardFrame_L_4");
            frameBd = Load("cardFrame_L_bd");
            normalStar = MakeSprite("rarity_star_normal");
            trainedStar = MakeSprite("rarity_star_afterTraining");
            birthday = MakeSprite("rarity_birthday");
            var badge = MakeSprite("badge_h46_pk", 32);
            var triangle = Load("badge_direction_h46_pk");
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i] = new CardSlot();
                slot.Root = Box(root, "UIPartsCardThumbnailXL", Center, 0, 0, 320, 180);
                var illust = Box(slot.Root, "Illust", Center, 0, 0, 940, 530);
                illust.localScale = new Vector3(0.34f, 0.34f, 1);
                slot.Illust = Raw(Fill(illust, "IllustSmall"), null);
                slot.Frame = Raw(Fill(illust, "Frame"), null);
                var rarity = Box(illust, "Rarity", Vector2.zero, 16, 17, 58, 208, Vector2.zero);
                for (int j = 0; j < slot.Stars.Length; j++)
                    slot.Stars[j] = Picture(Box(rarity, "Img" + (j + 1), Vector2.zero, 8.7f, StarPositions[j], 55.3f, 55.3f, Vector2.zero), normalStar);
                // NEW 属于卡槽，不是卡面的一部分，不随 Illust 缩放；重复抽到也始终显示。
                slot.New = Box(slot.Root, "UIPartsNew", Vector2.one, -55.7f, -41.8f, 0, 0, Top);
                var label = Box(slot.New, "Base", Bottom, 0, 3.5f, 144, 62, Bottom);
                Picture(label, badge);
                Text(Box(label, "N", Center, -36f, -4.5f, 36, 40), "N", 32, BaseWh, bold: true);
                Text(Box(label, "E", Center, -12.2f, 1.6f, 36, 40), "E", 32, BaseWh, bold: true);
                Text(Box(label, "W", Center, 14.5f, -3.7f, 36, 40), "W", 32, BaseWh, bold: true);
                Text(Box(label, "！", Center, 38.6f, 1f, 36, 40), "！", 32, BaseWh, bold: true);
                Raw(Box(slot.New, "triangle", Top, 0, 12.4f, 38, 20, Top), triangle);
            }
        }
        void SetCard(CardSlot slot, GachaRarity rarity, GachaAssetBucket.Card media)
        {
            slot.Illust.texture = media.Thumbnail ? media.Thumbnail : media.Art;
            slot.Illust.uvRect = media.Thumbnail ? new Rect(0, 0, 1, 1) : CenterCrop(media.Art);
            Texture2D frame;
            switch (rarity)
            {
                case GachaRarity.Rarity2: frame = frame2; break;
                case GachaRarity.Rarity3: frame = frame3; break;
                case GachaRarity.Rarity4: frame = frame4; break;
                default: frame = frameBd; break;
            }
            slot.Frame.texture = frame;
            bool trained = media.AfterTrainingOnly && (rarity == GachaRarity.Rarity3 || rarity == GachaRarity.Rarity4);
            var icon = rarity == GachaRarity.Birthday ? birthday : trained ? trainedStar : normalStar;
            int count = rarity == GachaRarity.Birthday ? 1 : (int)rarity;
            for (int i = 0; i < slot.Stars.Length; i++)
            {
                slot.Stars[i].gameObject.SetActive(i < count);
                slot.Stars[i].sprite = icon;
            }
        }
        static Rect CenterCrop(Texture2D art)
        {
            if (!art || art.width <= 0 || art.height <= 0) return new Rect(0, 0, 1, 1);
            float ratio = art.width * 530f / (art.height * 940f);
            float width = Mathf.Min(1f, 1f / ratio), height = Mathf.Min(1f, ratio);
            return new Rect((1f - width) / 2, (1f - height) / 2, width, height);
        }

        void BuildHeader(Sprite crystal)
        {
            var header = Fill(transform, "HeaderRoot");
            var circle = Load("btn_circle80_wh");
            var back = Raw(Box(header, "BackButton", TopLeft, 16, -16, 96, 96, TopLeft), circle);
            var backIcon = Picture(Box(back.transform, "Icon", Center, 0, 0, 42, 42), MakeSprite("icon_back_wh"), BaseDbl);
            buttons.Add(new ResultButton("back", back, backIcon));
            var menu = Raw(Box(header, "MenuButton", Vector2.one, -16, -16, 96, 96, Vector2.one), circle);
            var menuIcon = Picture(Box(menu.transform, "MenuIcon", Center, 0, 0, 40, 34), MakeSprite("icon_menu_wh"), BaseDbl);
            buttons.Add(new ResultButton("menu", menu, menuIcon));

            headerExtension = Fill(header, "HeaderExtensionRoot");
            var gauge = MakeSprite("gauge_base_h48_dbl", 36);
            var seal = Box(headerExtension, "SealBar", Vector2.one, -913, -64, 256, 64, Left);
            Picture(seal, gauge);
            Raw(Box(seal, "CeilItemIcon", Left, 12, 0, 42, 42, Left), Load("ceil_item_limited"));
            sealValue = Text(Fill(seal, "CeilItemNumText", 14, 0, -85, -16), "", 28, BaseWh, TextAlignmentOptions.MidlineRight, 22, 28);
            var exchange = Picture(Box(headerExtension, "ExchangeButton", Vector2.one, -552, -64, 176, 72), MakeSprite("btn_round_h56_wh", 39));
            var exchangeText = Text(Fill(exchange.transform, "Text", 0, 0, -48), "交換所", 28, BaseDbl, TextAlignmentOptions.Center, 1, 32, bold: true);
            buttons.Add(new ResultButton("exchange", exchange, exchangeText));

            var currency = Box(headerExtension, "Currency", Vector2.one, -188, -64, 244, 64, Right);
            Picture(currency, gauge);
            totalValue = Text(Fill(currency, "TotalValue", 56, 0, -103.4f, -16, Left), "", 28, BaseWh, TextAlignmentOptions.MidlineRight, 22, 28);
            totalValue.characterSpacing = 1.5f;
            Picture(Box(currency, "Icon", Left, 15.4f, -0.7f, 42, 42, Left), crystal);
            var paid = Box(currency, "UIPartsPaidLabel", Center, 5.9f, 33.1f, 176, 32);
            Picture(paid, MakeSprite("bg_base_r8_wh", 11, 11), PaidPink);
            Text(Box(paid, "PaidTitle", Vector2.zero, 7.9f, 0, 45.5f, 0, Left, TopLeft), "有償", 22, BaseWh, TextAlignmentOptions.MidlineLeft);
            paidValue = Text(Box(paid, "PaidValue", BottomRight, -9.2f, 0, 112.3f, 0, Right, Vector2.one), "", 22, BaseWh, TextAlignmentOptions.MidlineRight, 18, 22);
            // 加号最后创建，压在有償标签前面。
            var plus = Raw(Box(currency, "UIPartsPlusButton", Right, -8, 0, 72, 72), Load("btn_circle_h56_wh"));
            var plusIcon = Picture(Box(plus.transform, "Icon", Center, 0, 0, 24, 24), MakeSprite("icon_plus_wh"), BaseDbl);
            buttons.Add(new ResultButton("crystal", plus, plusIcon));
        }

        void BuildFooter(Sprite crystal)
        {
            var left = Fill(transform, "LeftBottom");
            var bar = Box(left, "CeilItemBar", Vector2.zero, 64.9f, 80, 532, 64, Left);
            Picture(bar, MakeSprite("bg_base_round_h64_wh", 36), CeilBarBg);
            Text(Fill(bar, "CustomText", 20.6f, -0.2f, -195, -2.3f, Left), "獲得ガチャシール", 28, BaseDbl, TextAlignmentOptions.MidlineLeft);
            var label = Box(bar, "Label", Right, -8.9f, 0, 264, 48, Right);
            Picture(label, MakeSprite("bg_base_round_h48_wh", 25), BaseDbl);
            Raw(Box(label, "CeilItemIcon", Left, 4, 0, 42, 42, Left), Load("ceil_item_limited"));
            Text(Fill(label, "CeilItemNumText", 14, 0, -66), GachaResultConfig.FixedGainedSealCount.ToString(), 28, BaseWh, TextAlignmentOptions.MidlineRight, 22, 28);

            var right = Fill(transform, "RightBottom");
            var row = Box(right, "LayoutGroup", BottomRight, -55.6f, 80, 560, 96, Right);
            Horizontal(row, TextAnchor.MiddleRight, 0);
            var respin = Picture(Box(row, "ReSpinButton", Center, 0, 0, 280, 96), MakeSprite("btn_round_h80_wh", 51));
            var title = Text(Box(respin.transform, "Text", Left, 0, 16.4f, -32, 36, Center, Right), "もう1度引く", 32, BaseDbl, bold: true);
            buttons.Add(new ResultButton("respin", respin, title));
            respinLabelRect = Box(respin.transform, "label", Center, 0, -20.3f, 144, 32);
            Picture(respinLabelRect, MakeSprite("bg_base_round_h32_wh", 17), BaseDbl);
            Horizontal(respinLabelRect, TextAnchor.MiddleCenter, 2);
            Picture(Box(respinLabelRect, "Icon", Center, 0, 0, 28, 28), crystal);
            costValue = Text(Box(respinLabelRect, "PaidCostValue", Center, 0, 0, 0, 32), "", 22, BaseWh, TextAlignmentOptions.MidlineLeft);
            costValue.gameObject.AddComponent<ContentSizeFitter>().horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
            var ok = Picture(Box(row, "OKButton", Center, 0, 0, 280, 96), MakeSprite("btn_round_h80_gn", 51));
            var okText = Text(Fill(ok.transform, "Text", 0, 0, -48), "OK", 32, BaseDbl, TextAlignmentOptions.Center, 1, 32, bold: true);
            buttons.Add(new ResultButton("ok", ok, okText, OkTapTint));
        }

        void Update()
        {
            float dt = Time.unscaledDeltaTime;
            elapsed += dt;
            Animate();
            foreach (var button in buttons) button.Step(dt);
        }
        void Animate()
        {
            group.alpha = Mathf.Clamp01(elapsed / 0.25f);
            float slide = 1f - Mathf.Clamp01(elapsed / 0.2f);
            headerExtension.anchoredPosition = new Vector2(0, 24f * slide * slide);
            // 所有 NEW 共用原版 TweenRotation 的曲线和同一个时钟。
            var rotation = Quaternion.Euler(0, 0, -5f * NewRotation.Evaluate(Mathf.PingPong(elapsed, 1f)));
            foreach (var slot in slots) if (slot.Root.gameObject.activeSelf) slot.New.localRotation = rotation;
            for (int i = 0; i < particles.Count; i++)
            {
                var (rect, angle) = particles[i];
                float phase = elapsed * (0.22f + i * 0.012f) + i * 2.4f;
                rect.anchoredPosition = new Vector2(12 * Mathf.Sin(phase), 18 * Mathf.Cos(phase));
                rect.localRotation = Quaternion.Euler(0, 0, angle + elapsed * (i % 2 == 0 ? 3f : -4f));
            }
        }

        // 与演出共享点击间隔。滑出即取消，即使移回原处松开也不会触发。
        public void HandleInput(Vector2 pointerPosition, bool pointerDown, bool pointerUp, Func<bool> intervalBlocked, Action playDecideSe)
        {
            if (!IsShown) return;
            if (pointerDown)
            {
                pressed?.Fade(false);
                pressed = null;
                foreach (var button in buttons)
                {
                    if (!button.Contains(pointerPosition)) continue;
                    pressed = button;
                    pressed.Fade(true);
                    break;
                }
            }
            if (pressed == null) return;
            bool inside = pressed.Contains(pointerPosition);
            if (inside && !pointerUp) return;
            var target = pressed;
            pressed = null;
            target.Fade(false);
            if (!inside || intervalBlocked()) return;
            playDecideSe();
            ButtonClicked?.Invoke(target.Action);
        }

        // 底图和前景共用一个 OutQuad 进度；快速松手时从当前颜色反向渐变。
        sealed class ResultButton
        {
            public readonly string Action;
            readonly Graphic background, foreground;
            readonly Color tap;
            float value, from, to, time, duration;

            public ResultButton(string action, Graphic background, Graphic foreground, Color? tint = null)
            {
                Action = action;
                this.background = background;
                this.foreground = foreground;
                tap = tint ?? TapGn1;
            }
            public bool Contains(Vector2 point) => RectTransformUtility.RectangleContainsScreenPoint(background.rectTransform, point, null);
            public void Reset()
            {
                duration = 0;
                Apply(0);
            }
            public void Fade(bool down)
            {
                from = value;
                to = down ? 1 : 0;
                time = 0;
                duration = down ? 0.1f : 0.4f;
            }
            public void Step(float dt)
            {
                if (duration == 0) return;
                time += dt;
                float t = Mathf.Clamp01(time / duration);
                Apply(Mathf.Lerp(from, to, t * (2 - t)));
                if (t >= 1) duration = 0;
            }
            void Apply(float amount)
            {
                value = amount;
                background.color = Color.Lerp(BaseWh, tap, amount);
                foreground.color = Color.Lerp(BaseDbl, BaseWh, amount);
            }
        }
    }
}
