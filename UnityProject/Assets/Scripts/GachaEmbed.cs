using System;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif

namespace SekaiGacha
{
    // 嵌入网页（Moesekai）时与宿主通信；协议说明见 WebGLTemplates/SekaiGacha/index.html。
    // 非嵌入运行（编辑器、桌面、直接打开网页）时不收发消息，GachaApp 照常自动播放演示十连。
    public sealed class GachaEmbed : MonoBehaviour
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")] static extern int SekaiGachaEmbedded();
        [DllImport("__Internal")] static extern string SekaiGachaPoll();
        [DllImport("__Internal")] static extern void SekaiGachaPost(string json);
        public static bool Embedded => SekaiGachaEmbedded() != 0;
#else
        public static bool Embedded => false;
        static string SekaiGachaPoll() => null;
        static void SekaiGachaPost(string json) { }
#endif
        const string Prefix = "sekai-gacha:";
        GachaApp app;
        GachaCard[] pending;
        string pendingRegion;
        string pendingAssetSource;
        ResultOptions pendingResult;
        JObject pendingStudio;
        string reported;

        void Awake()
        {
            app = GetComponent<GachaApp>();
            app.ResultAction += OnResultAction;
        }
        void OnDestroy()
        {
            if (app) app.ResultAction -= OnResultAction;
        }
        void OnResultAction(string action)
        {
            if (Embedded) SekaiGachaPost(new JObject { ["type"] = Prefix + "action", ["v"] = 1, ["action"] = action }.ToString(Formatting.None));
        }

        void Update()
        {
            // 先报上一帧协程里发生的变化（如就绪），再处理新指令。
            Report();
            for (string message = SekaiGachaPoll(); message != null; message = SekaiGachaPoll()) Handle(message);
            if (pending != null && app.CanPlay)
            {
                var cards = pending;
                var region = pendingRegion;
                var assetSource = pendingAssetSource;
                var result = pendingResult;
                pending = null;
                pendingRegion = null;
                pendingAssetSource = null;
                pendingResult = null;
                pendingStudio = null;
                Play(cards, region, assetSource, result);
            }
            else if (pendingStudio != null && app.CanPlay)
            {
                var studioMsg = pendingStudio;
                pendingStudio = null;
                HandleStudio(studioMsg);
            }
            Report();
        }

        void Handle(string json)
        {
            JObject message;
            try { message = JObject.Parse(json); }
            catch (JsonException) { Reject("invalid_message", "消息不是 JSON 对象"); return; }
            switch ((string)message["type"])
            {
                case Prefix + "play":
                    if (!TryReadCards(message["cards"], out var cards, out string problem)) { Reject("invalid_cards", problem); break; }
                    if (!TryReadRegion(message["region"], out string region)) { Reject("invalid_message", "region 无效"); break; }
                    if (!TryReadAssetSource(message["assetSource"], out string assetSource)) { Reject("invalid_message", "assetSource 无效"); break; }
                    if (!TryReadResult(message["result"], out var result)) { Reject("invalid_message", "result 无效"); break; }
                    if (message["costume"] != null && message["costume"].Type != JTokenType.Null)
                    {
                        if (!TryReadCostume(message["costume"], out var inlineCostume, out string cErr)) { Reject("invalid_costume", cErr); break; }
                        ApplyCostume(inlineCostume);
                    }
                    // 引擎还在启动时先记下，就绪后再播。
                    if (!app.Ready && app.Phase != "失败")
                    {
                        pending = cards;
                        pendingRegion = region;
                        pendingAssetSource = assetSource;
                        pendingResult = result;
                    }
                    else Play(cards, region, assetSource, result);
                    break;
                case Prefix + "costume":
                    if (!TryReadCostume(message, out var costumeSpec, out string costumeErr)) { Reject("invalid_costume", costumeErr); break; }
                    ApplyCostume(costumeSpec);
                    break;
                case Prefix + "config":
                    if (!TryReadAssetSource(message["assetSource"], out string configAssetSource)) { Reject("invalid_message", "assetSource 无效"); break; }
                    if (!TryReadResult(message["result"], out var configResult)) { Reject("invalid_message", "result 无效"); break; }
                    if (message["assetSource"]?.Type == JTokenType.String)
                    {
                        app.Bucket.AssetSource = configAssetSource;
                        if (pending != null) pendingAssetSource = configAssetSource;
                    }
                    if (configResult != null)
                    {
                        configResult.Apply(app);
                        pendingResult?.OverrideWith(configResult);
                    }
                    break;
                case Prefix + "skip":
                    app.Skip();
                    break;
                case Prefix + "finish":
                    pending = null;
                    pendingResult = null;
                    app.Finish();
                    break;
                case Prefix + "mute":
                    app.Audio.Muted = message["muted"]?.Type != JTokenType.Boolean || (bool)message["muted"];
                    break;
                case Prefix + "studio":
                    if (message["costume"] != null && message["costume"].Type != JTokenType.Null)
                    {
                        if (!TryReadCostume(message["costume"], out var studioCostume, out string scErr)) { Reject("invalid_costume", scErr); break; }
                        ApplyCostume(studioCostume);
                    }
                    if (!app.Ready && app.Phase != "失败") { pendingStudio = (JObject)message.DeepClone(); }
                    else HandleStudio(message);
                    break;
                case Prefix + "hair-tweak":
                    app.ApplyHairTweaks(ReadHairTweaks(message));
                    break;
                default:
                    Reject("invalid_message", "未知消息 " + message["type"]);
                    break;
            }
        }

        // cards 每项为 { id: "res001_no004", rarity: "rarity_4", prefix?, phrase? }：rarity 取主数据 cardRarityType，
        // 可选的 prefix、phrase 取主数据 prefix（卡名）和 gachaPhrase（招募台词）。
        // 只给资源名字符串的旧写法不知道稀有度，按 ★4 演出，也不显示文字。
        static bool TryReadCards(JToken token, out GachaCard[] cards, out string problem)
        {
            cards = null;
            problem = "需要 1 至 10 张卡";
            if (!(token is JArray array) || array.Count < 1 || array.Count > 10) return false;
            var read = new GachaCard[array.Count];
            for (int i = 0; i < array.Count; i++)
            {
                string id, prefix = "", phrase = "";
                GachaRarity rarity = GachaRarity.Rarity4;
                if (array[i].Type == JTokenType.String) id = (string)array[i];
                else if (array[i] is JObject item && item["id"]?.Type == JTokenType.String)
                {
                    id = (string)item["id"];
                    if (item["rarity"]?.Type != JTokenType.String || !GachaCard.TryParseRarity((string)item["rarity"], out rarity))
                    {
                        problem = "第 " + (i + 1) + " 张卡的稀有度无效";
                        return false;
                    }
                    if (!TryReadText(item["prefix"], out prefix)) { problem = "第 " + (i + 1) + " 张卡的卡名无效"; return false; }
                    if (!TryReadText(item["phrase"], out phrase)) { problem = "第 " + (i + 1) + " 张卡的招募台词无效"; return false; }
                }
                else { problem = "第 " + (i + 1) + " 张卡格式无效"; return false; }
                if (!GachaCard.IsValidId(id)) { problem = "第 " + (i + 1) + " 张卡的资源名无效"; return false; }
                read[i] = new GachaCard(id, rarity, prefix, phrase);
            }
            cards = read;
            return true;
        }

        // 卡名和台词所属的服务器，决定显示用的字体；缺省为 jp。
        static bool TryReadRegion(JToken token, out string region)
        {
            region = "jp";
            if (token == null || token.Type == JTokenType.Null) return true;
            if (token.Type != JTokenType.String) return false;
            region = (string)token;
            return region == "jp" || region == "en" || region == "tw" || region == "cn" || region == "kr";
        }

        // 卡面和语音使用的资源线路（main / backup）；缺省为 main（优先 storage.pjsk.moe）。
        static bool TryReadAssetSource(JToken token, out string assetSource)
        {
            assetSource = GachaAssetBucket.AssetSourceMain;
            if (token == null || token.Type == JTokenType.Null) return true;
            if (token.Type != JTokenType.String) return false;
            assetSource = (string)token;
            return GachaAssetBucket.IsValidAssetSource(assetSource);
        }

        // 只暂存明确给出的数字，未指定项以真正开始播放时的值为准。
        sealed class ResultOptions
        {
            public long? SealCount, PaidCrystals, FreeCrystals, RespinCost;
            public void Apply(GachaApp app) => app.SetResultDisplay(SealCount, PaidCrystals, FreeCrystals, RespinCost);
            public void OverrideWith(ResultOptions newer)
            {
                SealCount = newer.SealCount ?? SealCount;
                PaidCrystals = newer.PaidCrystals ?? PaidCrystals;
                FreeCrystals = newer.FreeCrystals ?? FreeCrystals;
                RespinCost = newer.RespinCost ?? RespinCost;
            }
        }
        static bool TryReadResult(JToken token, out ResultOptions result)
        {
            result = null;
            if (token == null || token.Type == JTokenType.Null) return true;
            if (!(token is JObject values)) return false;
            result = new ResultOptions();
            foreach (var field in values.Properties())
            {
                if (field.Value.Type == JTokenType.Null) continue;
                // 超出 Int64 的 JSON 整数也是 Integer，不能直接强转。
                if (field.Value.Type != JTokenType.Integer || !long.TryParse(field.Value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) || value < 0) return false;
                switch (field.Name)
                {
                    case "sealCount": result.SealCount = value; break;
                    case "paidCrystals": result.PaidCrystals = value; break;
                    case "freeCrystals": result.FreeCrystals = value; break;
                    case "respinCost": result.RespinCost = value; break;
                    default: return false;
                }
            }
            return true;
        }

        // 缺省或 null 视为空；否则须是不超长、不含控制字符的字符串。
        static bool TryReadText(JToken token, out string text)
        {
            text = "";
            if (token == null || token.Type == JTokenType.Null) return true;
            if (token.Type != JTokenType.String) return false;
            text = (string)token;
            return GachaCard.IsValidText(text);
        }

        static bool TryReadCostume(JToken token, out GachaCostumeSpec spec, out string problem)
        {
            spec = null;
            problem = null;
            if (!(token is JObject obj))
            {
                problem = "costume 必须是 JSON 对象";
                return false;
            }
            if (obj["enabled"] != null && obj["enabled"].Type == JTokenType.Boolean && !(bool)obj["enabled"])
            {
                spec = null;
                return true;
            }

            Color[] skinColors = null;
            if (obj["skinColors"] is JArray skinArr && skinArr.Count >= 3)
            {
                var parsed = new Color[3];
                bool allOk = true;
                for (int i = 0; i < 3; i++)
                {
                    string hex = (string)skinArr[i] ?? "";
                    if (!hex.StartsWith("#", StringComparison.Ordinal)) hex = "#" + hex;
                    if (!UnityEngine.ColorUtility.TryParseHtmlString(hex, out parsed[i]))
                    {
                        allOk = false;
                        break;
                    }
                }
                if (allOk) skinColors = parsed;
            }

            float height = 1.58f;
            bool normalizeHeight = obj["normalizeHeight"] != null && obj["normalizeHeight"].Type == JTokenType.Boolean && (bool)obj["normalizeHeight"];
            if (obj["heightMeters"] != null && (obj["heightMeters"].Type == JTokenType.Float || obj["heightMeters"].Type == JTokenType.Integer))
            {
                float h = (float)obj["heightMeters"];
                if (h >= 0.8f && h <= 2.5f) height = h;
            }
            else if (obj["heightCm"] != null && (obj["heightCm"].Type == JTokenType.Float || obj["heightCm"].Type == JTokenType.Integer))
            {
                float cm = (float)obj["heightCm"];
                if (cm >= 80f && cm <= 250f) height = normalizeHeight ? 1.58f : (cm / 100f);
            }

            int charId = 21;
            if (obj["characterId"] != null && obj["characterId"].Type == JTokenType.Integer)
            {
                int cid = (int)obj["characterId"];
                if (cid >= 1 && cid <= 99) charId = cid;
            }

            bool stripExtra = true;
            if (obj["stripExtraCurves"] != null && obj["stripExtraCurves"].Type == JTokenType.Boolean)
            {
                stripExtra = (bool)obj["stripExtraCurves"];
            }

            string mode = (string)obj["mode"] ?? "";
            bool isCanonical = string.Equals(mode, "canonical", StringComparison.OrdinalIgnoreCase)
                || (obj["bundleUrls"] == null && obj["body"] is JObject && obj["face"] is JObject);

            if (isCanonical)
            {
                var bodyPart = ReadCanonicalPart(obj["body"] as JObject);
                var facePart = ReadCanonicalPart(obj["face"] as JObject);
                if (bodyPart == null || !bodyPart.IsValid || facePart == null || !facePart.IsValid)
                {
                    spec = null;
                    return true;
                }

                var accObj = obj["accessory"] as JObject;
                var accPart = ReadCanonicalPart(accObj);
                string attachPoint = (string)accObj?["attachPoint"] ?? (string)obj["attachPoint"] ?? (string)obj["accessoryPart"] ?? "Head";
                string optTransformUrl = (string)accObj?["optionalTransformUrl"] ?? "";

                var hsObj = obj["hairSwap"] as JObject;
                bool hsEnabled = hsObj != null && hsObj["enabled"]?.Type == JTokenType.Boolean && (bool)hsObj["enabled"];
                var donorHairPart = hsEnabled ? ReadCanonicalPart(hsObj["donorHair"] as JObject) : null;

                bool stripDonorAcc = true;
                if (hsObj != null && hsObj["stripDonorAcc"]?.Type == JTokenType.Boolean)
                    stripDonorAcc = (bool)hsObj["stripDonorAcc"];
                else if (obj["stripDonorAcc"]?.Type == JTokenType.Boolean)
                    stripDonorAcc = (bool)obj["stripDonorAcc"];

                var tweaks = ReadHairTweaks((hsObj?["tweaks"] as JObject) ?? (obj["hairTweaks"] as JObject));

                spec = new GachaCostumeSpec
                {
                    Mode = "canonical",
                    CharacterId = charId,
                    Unit = (string)obj["unit"] ?? "piapro",
                    HeightMeters = height,
                    SkinColors = skinColors,
                    FaceId = (string)obj["faceId"] ?? "",
                    DonorFaceId = (string)obj["donorFaceId"] ?? "",
                    AccessoryPart = attachPoint,
                    CanonicalBody = bodyPart,
                    BodyColorUrls = ReadColorUrls(obj["bodyColors"] as JObject),
                    CanonicalFace = facePart,
                    CanonicalAccessory = accPart,
                    AccessoryColorUrls = ReadColorUrls(obj["accessoryColors"] as JObject),
                    OptionalTransformUrl = optTransformUrl,
                    CanonicalDonorHair = donorHairPart,
                    FitDeltaBase64 = hsEnabled ? ((string)hsObj["fitDeltaBase64"] ?? "") : "",
                    HairMainDataUrl = hsEnabled ? ((string)hsObj["hairMainDataUrl"] ?? "") : "",
                    HairShadowDataUrl = hsEnabled ? ((string)hsObj["hairShadowDataUrl"] ?? "") : "",
                    HairPosXMainDataUrl = hsEnabled ? ((string)hsObj["hairPosXMainDataUrl"] ?? "") : "",
                    HairPosXShadowDataUrl = hsEnabled ? ((string)hsObj["hairPosXShadowDataUrl"] ?? "") : "",
                    FaceMainDataUrl = hsEnabled ? ((string)hsObj["faceMainDataUrl"] ?? "") : "",
                    FaceShadowDataUrl = hsEnabled ? ((string)hsObj["faceShadowDataUrl"] ?? "") : "",
                    StripExtraCurves = stripExtra,
                    StripDonorAcc = stripDonorAcc,
                    HairTweaks = tweaks,
                };
                return true;
            }

            var urls = obj["bundleUrls"] as JObject;
            if (urls == null)
            {
                spec = null;
                return true;
            }
            string bodyUrl = (string)urls["body"] ?? "";
            string faceUrl = (string)urls["face"] ?? "";
            if (string.IsNullOrEmpty(bodyUrl) || string.IsNullOrEmpty(faceUrl))
            {
                spec = null;
                return true;
            }

            bool legacyStripDonorAcc = true;
            if (obj["stripDonorAcc"] != null && obj["stripDonorAcc"].Type == JTokenType.Boolean)
            {
                legacyStripDonorAcc = (bool)obj["stripDonorAcc"];
            }

            var legacyTweaks = ReadHairTweaks(obj["hairTweaks"] as JObject);

            spec = new GachaCostumeSpec
            {
                Mode = "bundle",
                CharacterId = charId,
                Unit = (string)obj["unit"] ?? "piapro",
                HeightMeters = height,
                SkinColors = skinColors,
                FaceId = (string)obj["faceId"] ?? "",
                DonorFaceId = (string)obj["donorFaceId"] ?? "",
                AccessoryPart = (string)obj["accessoryPart"] ?? (string)obj["attachPoint"] ?? "Head",
                BodyUrl = bodyUrl,
                BodyColorUrl = (string)urls["bodyColor"] ?? "",
                FaceUrl = faceUrl,
                AccessoryUrl = (string)urls["accessory"] ?? "",
                AccessoryColorUrl = (string)urls["accessoryColor"] ?? "",
                DonorHairUrl = (string)urls["donorHair"] ?? "",
                HairFitDeltaUrl = (string)urls["hairFitDelta"] ?? "",
                DonorHairPosXMainUrl = (string)urls["donorHairPosXMain"] ?? "",
                DonorHairPosXShadowUrl = (string)urls["donorHairPosXShadow"] ?? "",
                IdleMotionUrl = (string)urls["idleMotion"] ?? "",
                StripExtraCurves = stripExtra,
                StripDonorAcc = legacyStripDonorAcc,
                HairTweaks = legacyTweaks,
            };
            return true;
        }

        static GachaCanonicalPartSpec ReadCanonicalPart(JObject obj)
        {
            if (obj == null) return null;
            string modelUrl = (string)obj["modelUrl"] ?? "";
            if (string.IsNullOrEmpty(modelUrl)) return null;
            var part = new GachaCanonicalPartSpec
            {
                ModelUrl = modelUrl,
                ComponentsUrl = (string)obj["componentsUrl"] ?? "",
            };
            if (obj["textures"] is JObject texMap)
            {
                foreach (var prop in texMap.Properties())
                {
                    if (int.TryParse(prop.Name, out int idx) && prop.Value.Type == JTokenType.String)
                    {
                        string url = (string)prop.Value;
                        if (!string.IsNullOrEmpty(url)) part.Textures[idx] = url;
                    }
                }
            }
            return part;
        }

        static GachaColorUrlsSpec ReadColorUrls(JObject obj)
        {
            if (obj == null) return null;
            var spec = new GachaColorUrlsSpec
            {
                ColorUrl = (string)obj["colorUrl"] ?? "",
                ShadowUrl = (string)obj["shadowUrl"] ?? "",
                ValueUrl = (string)obj["valueUrl"] ?? "",
            };
            return spec.Any ? spec : null;
        }

        static GachaHairTweaks ReadHairTweaks(JObject obj)
        {
            var t = GachaHairTweaks.Default;
            if (obj == null) return t;
            t.FitBlend = ReadFloat(obj["fitBlend"], t.FitBlend);
            t.ScaleX = ReadFloat(obj["scaleX"], t.ScaleX);
            t.ScaleY = ReadFloat(obj["scaleY"], t.ScaleY);
            t.ScaleZ = ReadFloat(obj["scaleZ"], t.ScaleZ);
            t.OffsetYMm = ReadFloat(obj["offsetYMm"], t.OffsetYMm);
            t.OffsetZMm = ReadFloat(obj["offsetZMm"], t.OffsetZMm);
            t.TipProtect = ReadFloat(obj["tipProtect"], t.TipProtect);
            t.BangOffsetYMm = ReadFloat(obj["bangOffsetYMm"], t.BangOffsetYMm);
            t.BangOffsetZMm = ReadFloat(obj["bangOffsetZMm"], t.BangOffsetZMm);
            return t;
        }

        static float ReadFloat(JToken token, float fallback)
        {
            if (token != null && (token.Type == JTokenType.Float || token.Type == JTokenType.Integer))
                return (float)token;
            return fallback;
        }

        void HandleStudio(JObject message)
        {
            bool? active = message["active"]?.Type == JTokenType.Boolean ? (bool?)message["active"] : null;
            string mode = message["mode"]?.Type == JTokenType.String ? (string)message["mode"] : null;
            string backdrop = message["backdrop"]?.Type == JTokenType.String ? (string)message["backdrop"] : null;
            string cameraPreset = message["camera"]?.Type == JTokenType.String ? (string)message["camera"] : null;
            bool? paused = message["paused"]?.Type == JTokenType.Boolean ? (bool?)message["paused"] : null;
            bool? turntable = message["turntable"]?.Type == JTokenType.Boolean ? (bool?)message["turntable"] : null;
            bool? showEffects = message["showEffects"]?.Type == JTokenType.Boolean ? (bool?)message["showEffects"] : null;
            bool? playIntro = message["playIntro"]?.Type == JTokenType.Boolean ? (bool?)message["playIntro"] : null;
            bool replayIntro = message["replayIntro"]?.Type == JTokenType.Boolean && (bool)message["replayIntro"];
            bool jumpLoop = message["jumpLoop"]?.Type == JTokenType.Boolean && (bool)message["jumpLoop"];
            bool forceReload = message["reload"]?.Type == JTokenType.Boolean && (bool)message["reload"];

            if (active == false)
            {
                app.ExitStudioPreview(returnToIdle: true);
                return;
            }

            if (active == true || !app.StudioActive)
            {
                if (!app.CanPlay) { Reject("busy", "演出正在进行"); return; }
                app.EnterStudioPreview(cameraPreset, paused, turntable, showEffects, forceReload, mode, backdrop, playIntro);
                return;
            }

            if (!string.IsNullOrEmpty(mode))
            {
                if (!app.CanPlay) { Reject("busy", "演出正在进行"); return; }
                app.EnterStudioPreview(cameraPreset, paused, turntable, showEffects, forceReload, mode, backdrop, playIntro);
                return;
            }

            if (!string.IsNullOrEmpty(backdrop)) app.SetStudioBackdrop(backdrop);
            if (!string.IsNullOrEmpty(cameraPreset)) app.SetStudioCamera(cameraPreset);
            float? yaw = ReadOptionalFloat(message["yaw"]);
            float? pitch = ReadOptionalFloat(message["pitch"]);
            float? dist = ReadOptionalFloat(message["distance"]);
            bool instant = message["instant"]?.Type == JTokenType.Boolean && (bool)message["instant"];
            if (yaw.HasValue || pitch.HasValue || dist.HasValue) app.SetStudioOrbit(yaw, pitch, dist, instant);
            if (paused.HasValue) app.SetStudioPaused(paused.Value);
            if (turntable.HasValue) app.SetStudioTurntable(turntable.Value);
            if (showEffects.HasValue) app.SetStudioShowEffects(showEffects.Value);
            if (replayIntro) app.ReplayIdleIntro();
            else if (jumpLoop) app.JumpIdleLoop();
        }

        static float? ReadOptionalFloat(JToken token)
        {
            if (token != null && (token.Type == JTokenType.Float || token.Type == JTokenType.Integer))
                return (float)token;
            return null;
        }

        void ApplyCostume(GachaCostumeSpec spec)
        {
            if (spec == null || !spec.IsValid) app.ClearCostume();
            else app.SetCostume(spec);
        }

        void Play(GachaCard[] cards, string region, string assetSource, ResultOptions result)
        {
            if (!app.CanPlay) { Reject("busy", "演出正在进行"); return; }
            app.Bucket.AssetSource = assetSource ?? GachaAssetBucket.AssetSourceMain;
            result?.Apply(app);
            try { app.PlayCards(cards, region); }
            catch (ArgumentException error) { Reject("invalid_cards", error.Message.Split('\n')[0].Trim()); }
        }

        void Reject(string code, string message)
        {
            Debug.LogWarning("GACHA_EMBED_REJECT " + code + " " + message);
            SekaiGachaPost(new JObject { ["type"] = Prefix + "error", ["v"] = 1, ["code"] = code, ["message"] = message }.ToString(Formatting.None));
        }

        // 阶段或揭卡进度变化时上报一次。
        void Report()
        {
            string phase = PhaseCode();
            string key = phase + "|" + app.RevealedCount + "|" + app.DrawCount;
            if (key == reported) return;
            reported = key;
            var state = new JObject { ["type"] = Prefix + "state", ["v"] = 1, ["phase"] = phase, ["revealed"] = app.RevealedCount, ["total"] = app.DrawCount };
            if (phase == "reveal" && app.RevealedCount > 0) state["card"] = app.CurrentResults[app.RevealedCount - 1];
            if (phase == "ready")
            {
                state["client"] = GachaAssetBucket.UserAgent;
                state["regionalHairTweaks"] = true;
            }
            if (phase == "error") state["error"] = app.Error?.Split('\n')[0].Trim();
            SekaiGachaPost(state.ToString(Formatting.None));
        }

        string PhaseCode()
        {
            switch (app.Phase)
            {
                case "就绪": return "ready";
                case "加载": return app.Ready ? "loading" : "booting";
                case "等待点击": return "tap";
                case "3D演出": return "intro";
                case "检视": return "studio";
                case "揭卡": return "reveal";
                case "完成": return "complete";
                case "失败": return "error";
                default: return "booting";
            }
        }
    }
}
