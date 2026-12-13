using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.Playables;
using UnityEngine.Rendering.Universal;
using UnityEngine.TextCore.LowLevel;
using UnityEngine.Timeline;
using UnityEngine.UI;

namespace SekaiGacha
{
    public sealed class GachaApp : MonoBehaviour
    {
        // 原版 GachaDisplayState.WaitTime，真机只读核对为 2 秒。
        const double CardEndWaitSeconds = 2;
        public static GachaApp Instance { get; private set; }
        public string Phase { get; private set; } = "加载";
        public string Error { get; private set; }
        // 初始化完成后为 true；之后可多次播放，单次播放失败也可以重试。
        public bool Ready { get; private set; }
        public bool CanPlay => Ready && !busy;
        public int RevealedCount { get; private set; }
        public int DrawCount { get; private set; }
        public string[] CurrentResults { get; private set; }
        public PlayableDirector CurrentDirector { get; private set; }
        public GachaAudio Audio { get; private set; }
        public GachaResources Assets { get; private set; }
        public GachaAssetBucket Bucket { get; private set; }
        public float MaximumFrameMs { get; private set; }
        public int SlowFrames { get; private set; }
        public event Action PlaybackCompleted;
        [SerializeField, Min(0)] long resultSealCount = GachaResultConfig.DefaultSealCount;
        [SerializeField, Min(0)] long resultPaidCrystals = GachaResultConfig.DefaultPaidCrystals;
        [SerializeField, Min(0)] long resultFreeCrystals = GachaResultConfig.DefaultFreeCrystals;
        [SerializeField, Min(0)] long resultRespinCost = GachaResultConfig.DefaultRespinCost;
        public long ResultSealCount => resultSealCount;
        public long ResultPaidCrystals => resultPaidCrystals;
        public long ResultFreeCrystals => resultFreeCrystals;
        public long ResultRespinCost => resultRespinCost;
        public GachaResultConfig ResultConfig => new GachaResultConfig(resultSealCount, resultPaidCrystals, resultFreeCrystals, resultRespinCost).Sanitized();
        public bool ResultShown => resultScreen && resultScreen.IsShown;
        public event Action<string> ResultAction;
        GachaResultScreen resultScreen;
        GachaCard[] demoCatalog;
        Func<bool> checkInterval;
        Action playDecideSe;
#if UNITY_EDITOR
        // Inspector 改值时只标记，等主线程更新布局。
        bool resultDirty;
        void OnValidate() => resultDirty = true;
#endif
        TMP_FontAsset tmpFont;
        // 原版 ScreenLayerGachaAnimation.LoadedMaterial：卡名用 Gacha，招募台词用 Gacha2。
        Material unitNameMaterial, phraseMaterial;
        Camera fallbackCamera;
        // 原版 ScreenLayerGachaAnimation.tapToStartObj。
        GameObject tapToStart;
        // 原版铺满画面的 screenButton 的一次点击，交给当前状态的 Click 处理。
        bool clickRequested;
        // 原版 ScreenLayerGachaAnimation.skipButton。
        GachaSkipButton skipButton;
        // 按下时落在哪个按钮上：画面（ScreenClickArea）或跳过按钮。
        enum PressTarget { None, Screen, Skip }
        PressTarget pressTarget;
        // 原版 InputManager.intervalStartTime。
        float intervalStartTime = -1;
        // 原版 ScreenLayerGachaAnimation 画面是否在显示：从开场等待点击到最后一张卡结束。
        bool stageShown;
        GameObject main, reveal;
        readonly List<GameObject> effects = new List<GameObject>();
        // 每个槽位预置 ★2/★3/★4 三种特效，按本次结果启用其一。
        readonly List<GameObject[]> prizeSlots = new List<GameObject[]>();
        // 揭卡演出按稀有度选用，与原版 ScreenLayerGachaAnimation.Effects 相同，每次演出开始时全部实例化。
        readonly Dictionary<string, GameObject> reveals = new Dictionary<string, GameObject>();
        // 当前实例还没有用来演出过（初始化时刚建好）。
        bool stageFresh;
        // MainTimeline 资源在首次演出前的片段、标记和轨道状态。原版每次演出后卸载资源包、下次重新加载；
        // 这里资源常驻，而 LoopBehaviour 触发时直接改资源上的片段（其 Reset 只在编辑器非运行时还原），所以每次演出前改回。
        readonly List<(TimelineClip clip, double start, double duration, double blendIn, double blendOut, AnimationCurve mixIn, AnimationCurve mixOut)> mainClips =
            new List<(TimelineClip, double, double, double, double, AnimationCurve, AnimationCurve)>();
        readonly List<(Marker marker, double time)> mainMarkers = new List<(Marker, double)>();
        readonly List<(TrackAsset track, bool muted)> mainTracks = new List<(TrackAsset, bool)>();
        readonly List<(AnimationPlayableAsset playable, AnimationClip clip)> mainAnimClips = new List<(AnimationPlayableAsset, AnimationClip)>();
        GachaCostumeLoader costumeLoader;
        GachaCostumeSpec activeCostume;
        string appliedCostumeKey = "";
        GachaStudioCamera studioCamera;
        GachaIdleShowcase activeIdleShowcase;
        bool studioActive;
        bool studioPaused;
        bool studioShowEffects;
        string studioMode = "idle";          // "idle" (换装间待机动作) | "gacha_loop" (抽卡祈祷循环)
        string studioBackdrop = "costume_shop"; // "costume_shop" (#7f8d95) | "dark" (#1b2230) | "stage" (星空舞台)
        bool appliedFlattened = true;
        public bool StudioActive => studioActive;
        // 宿主所在的服务器（jp / en / tw / cn / kr）。日服字体 FOT-RodinNTLGPro-EB 几乎没有简体字和韩文；
        // 台服客户端在这个字体的位置换成了思源黑体 SC Bold，所以 tw、cn、kr 的卡名和台词改用它的常用字子集
        // SekaiGacha CJK（tools/make-cjk-font.py），第一次用到时从 StreamingAssets 下载。
        const string CjkFontBundle = "GachaFonts/gacha-cjk-font.bundle", CjkFontName = "SekaiGachaCJK-Bold";
        string textRegion = "jp";
        TMP_FontAsset cjkFont;
        Material cjkUnitNameMaterial, cjkPhraseMaterial;
        AssetBundle cjkFontBundle;
        GachaCard[] currentCards;
        GachaRarity maxRarity = GachaRarity.Rarity4;
        readonly Dictionary<string, Sprite> cards = new Dictionary<string, Sprite>();
        readonly Dictionary<string, GachaAssetBucket.Card> cardMedia = new Dictionary<string, GachaAssetBucket.Card>();
        bool busy;
        // 原版 ScreenLayerGachaAnimation.triggerSkip：按下跳过后直到演出结束都保持，DequeueNext 据此跳过可跳的状态。
        bool triggerSkip;
        // 一次跳过（原版 OnClickSkipButton 里的 NextState）：立即结束当前状态。
        bool skipPressed;
        // 宿主要求立即结束（关闭页面等）；原版没有，嵌入专用。
        bool finishRequested;
        // 每张卡都按新获得处理：root/new 始终显示，★3 也因此不可跳过（原版 GachaDisplayState.IsEnableSkip）。
        const bool NewCard = true;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Boot() { if (!FindObjectOfType<GachaApp>()) new GameObject("SekaiGacha").AddComponent<GachaApp>(); }
        void Awake()
        {
            Instance = this;
            Application.runInBackground = true;
#if UNITY_WEBGL && !UNITY_EDITOR
            // 浏览器按 requestAnimationFrame 驱动；设定帧率会改用定时器，容易卡顿。
            Application.targetFrameRate = -1;
#else
            Application.targetFrameRate = 60;
#endif
            QualitySettings.vSyncCount = 0;
            // GachaFont 即原版 FOT-RodinNTLG Pro EB；包内的 SDF_Base 只是占位，按原版生成参数（35pt、padding 5）
            // 动态生成图集，原版材质的描边和粗细才能原样使用。
            tmpFont = TMP_FontAsset.CreateFontAsset(Resources.Load<Font>("GachaFont"), 35, 5, GlyphRenderMode.SDFAA, 1024, 1024, AtlasPopulationMode.Dynamic, true);
            fallbackCamera = new GameObject("Loading Camera").AddComponent<Camera>();
            fallbackCamera.clearFlags = CameraClearFlags.SolidColor;
            fallbackCamera.backgroundColor = Color.black;
            fallbackCamera.cullingMask = 0;
            fallbackCamera.GetUniversalAdditionalCameraData().SetRenderer(1);
            fallbackCamera.gameObject.AddComponent<AudioListener>();
            CreateStageUi();
            Audio = gameObject.AddComponent<GachaAudio>();
            studioCamera = gameObject.AddComponent<GachaStudioCamera>();
            gameObject.AddComponent<GachaEmbed>();
            Assets = new GachaResources();
            Bucket = new GachaAssetBucket(this);
            costumeLoader = new GachaCostumeLoader(Assets);
            Debug.Log("GACHA_CLIENT " + GachaAssetBucket.UserAgent);
            StartCoroutine(Guard(Initialize()));
        }
        IEnumerator Initialize()
        {
            demoCatalog = JObject.Parse(Resources.Load<TextAsset>("CardCatalog").text)["cards"]
                .Select(c => new GachaCard((string)c["id"], (GachaRarity)(int)c["rarity"], (string)c["prefix"] ?? "", (string)c["phrase"] ?? "")).ToArray();
            yield return Assets.Initialize();
            unitNameMaterial = TextMaterial("FOT-RodinNTLGPro-EB SDF_Base Gacha", tmpFont);
            phraseMaterial = TextMaterial("FOT-RodinNTLGPro-EB SDF_Base Gacha2", tmpFont);
            Audio.Initialize();
            Audio.Load(Assets, "gacha/sound/se/se_gacha");
            Audio.LoadSheet("MenuCommon_Built_in");
            Audio.LoadSheet("BGM_GACHA_SCENE_3RD_ANV");
            if (!GachaEmbed.Embedded) yield return LoadCards(demoCatalog);
            SnapshotMainTimeline();
            CreateStage();
            // 预先走一遍揭卡的文字和材质设置，再按原版 Exit 收起。
            // 嵌入模式下此时尚未收到宿主的 assetSource，不提前下载远程演示卡牌，改用占位纹理预热并立即释放。
            if (GachaEmbed.Embedded)
            {
                WarmupReveal(demoCatalog[0]);
            }
            else
            {
                SetupReveal(demoCatalog[0]);
                ExitReveal();
            }
            // 装载结束后跨过当前帧，避免初始化耗时进入演出的首帧时钟。
            yield return null;
            yield return new WaitForEndOfFrame();
            Phase = "就绪";
            Ready = true;
            Debug.Log("GACHA_READY");
            // 嵌入网页时等宿主指定卡牌，否则自动播放演示十连。
            if (!GachaEmbed.Embedded) PlayDemo();
        }
        void PlayDemo() => PlayCards(Enumerable.Range(0, 10).Select(_ => demoCatalog[UnityEngine.Random.Range(0, demoCatalog.Length)]).ToArray());
        void OnResultButtonClicked(string action)
        {
            ResultAction?.Invoke(action);
            if (!GachaEmbed.Embedded && action == "respin" && CanPlay && demoCatalog != null && demoCatalog.Length > 0) PlayDemo();
        }
        // 未传的项保留当前值，整组通过校验后再更新，避免只改了一半。
        public void SetResultDisplay(long? sealCount = null, long? paidCrystals = null, long? freeCrystals = null, long? respinCost = null)
        {
            if (sealCount < 0) throw new ArgumentOutOfRangeException(nameof(sealCount));
            if (paidCrystals < 0) throw new ArgumentOutOfRangeException(nameof(paidCrystals));
            if (freeCrystals < 0) throw new ArgumentOutOfRangeException(nameof(freeCrystals));
            if (respinCost < 0) throw new ArgumentOutOfRangeException(nameof(respinCost));
            resultSealCount = sealCount ?? resultSealCount;
            resultPaidCrystals = paidCrystals ?? resultPaidCrystals;
            resultFreeCrystals = freeCrystals ?? resultFreeCrystals;
            resultRespinCost = respinCost ?? resultRespinCost;
            if (ResultShown) resultScreen.RefreshDisplay(ResultConfig);
        }
        static GameObject InstantiateForSetup(GameObject prefab)
        {
            // 先完成管理器和轨道绑定，再由外壳启动原版 Timeline。
            foreach (var director in prefab.GetComponentsInChildren<PlayableDirector>(true)) director.playOnAwake = false;
            return Instantiate(prefab);
        }
        // 原版每次进入抽卡演出时重新实例化 MainTimeline 和各揭卡特效（ScreenLayerGachaAnimation 的加载流程），
        // 离开时 Release 全部销毁。这里每次抽卡前销毁上一次的实例并重新实例化，相机等都从 prefab 的初始状态开始。
        void DestroyMainSafely()
        {
            if (activeIdleShowcase != null)
            {
                activeIdleShowcase.DisposeGraph();
                activeIdleShowcase = null;
            }
            if (!main) return;
            foreach (var dir in main.GetComponentsInChildren<PlayableDirector>(true))
            {
                if (dir)
                {
                    SetDirectorSpeed(dir, 1.0);
                    dir.Stop();
                }
            }
            main.SetActive(false);
            Destroy(main);
            main = null;
        }
        void CreateStage(bool flattenPositionOffset = true)
        {
            DestroyMainSafely();
            foreach (var effect in effects) if (effect) Destroy(effect);
            effects.Clear();
            reveals.Clear();
            prizeSlots.Clear();
            reveal = null;
            CurrentDirector = null;
            RestoreMainTimeline();
            main = InstantiateForSetup(Assets.Get<GameObject>("live_pv/sp/gacha/main", "MainTimeline"));
            main.name = "OriginalGachaTimeline";
            PrepareMain(main, flattenPositionOffset);
            appliedFlattened = flattenPositionOffset;
            SetCameras(main, false);
            foreach (string name in RevealEffects)
            {
                var effect = InstantiateForSetup(Assets.Get<GameObject>("effect_asset/gacha_obtain_prize", name));
                effect.name = name;
                reveals.Add(name, effect);
                effects.Add(effect);
                SetupCameras(effect);
                SetCameras(effect, false);
                effect.SetActive(false);
            }
            stageFresh = true;
        }
        void SnapshotMainTimeline()
        {
            var director = Assets.Get<GameObject>("live_pv/sp/gacha/main", "MainTimeline").transform.Find("Timeline").GetComponent<PlayableDirector>();
            foreach (var track in ((TimelineAsset)director.playableAsset).GetOutputTracks())
            {
                mainTracks.Add((track, track.muted));
                foreach (var clip in track.GetClips())
                {
                    mainClips.Add((clip, clip.start, clip.duration, clip.blendInDuration, clip.blendOutDuration, CopyCurve(clip.mixInCurve), CopyCurve(clip.mixOutCurve)));
                    if (clip.asset is AnimationPlayableAsset apa) mainAnimClips.Add((apa, apa.clip));
                }
                foreach (var marker in track.GetMarkers())
                    if (marker is Marker timed) mainMarkers.Add((timed, timed.time));
            }
        }
        // LoopBehaviour.OnTrigger 改动的就是这些：片段的 start、duration、blendIn/Out、mixIn/OutCurve，标记的 time，LoopTrack 的 muted。
        void RestoreMainTimeline()
        {
            foreach (var (track, muted) in mainTracks) track.muted = muted;
            foreach (var (playable, clip) in mainAnimClips) playable.clip = clip;
            foreach (var saved in mainClips)
            {
                saved.clip.start = saved.start;
                saved.clip.duration = saved.duration;
                saved.clip.blendInDuration = saved.blendIn;
                saved.clip.blendOutDuration = saved.blendOut;
                saved.clip.mixInCurve = CopyCurve(saved.mixIn);
                saved.clip.mixOutCurve = CopyCurve(saved.mixOut);
            }
            foreach (var (marker, time) in mainMarkers) marker.time = time;
        }
        public void SetCostume(GachaCostumeSpec spec)
        {
            if (spec == null || !spec.IsValid) { ClearCostume(); return; }
            string newKey = spec.SpecKey;
            activeCostume = spec;
            if (newKey != appliedCostumeKey) stageFresh = false;
            Debug.Log("GACHA_COSTUME_SET char=" + spec.CharacterId + " unit=" + spec.Unit + " height=" + spec.HeightMeters.ToString("F2"));
        }
        public void ClearCostume()
        {
            activeCostume = null;
            if (!string.IsNullOrEmpty(appliedCostumeKey)) stageFresh = false;
            Debug.Log("GACHA_COSTUME_CLEARED");
        }
        public void ApplyHairTweaks(GachaHairTweaks tweaks)
        {
            if (activeCostume != null) activeCostume.HairTweaks = tweaks;
            costumeLoader?.ApplyHairTweaks(tweaks);
        }
        public void EnterStudioPreview(
            string cameraPreset = null,
            bool? paused = null,
            bool? turntable = null,
            bool? showEffects = null,
            bool forceReload = false,
            string mode = null,
            string backdrop = null,
            bool? playIntro = null)
        {
            if (!CanPlay) return;
            resultScreen?.Hide();
            Error = null;
            StartCoroutine(Guard(EnterStudioCoroutine(cameraPreset, paused, turntable, showEffects, forceReload, mode, backdrop, playIntro)));
        }
        public void ExitStudioPreview(bool returnToIdle = true)
        {
            if (!studioActive) return;
            studioActive = false;
            studioPaused = false;
            studioCamera?.Deactivate();
            if (activeIdleShowcase != null)
            {
                activeIdleShowcase.DisposeGraph();
                activeIdleShowcase = null;
            }
            if (main)
            {
                var director = main.transform.Find("Timeline")?.GetComponent<PlayableDirector>();
                if (director)
                {
                    SetDirectorSpeed(director, 1.0);
                    director.Stop();
                }
                var postEffect = main.GetComponentInChildren<Sekai.Core.Graphics.PostEffectV2>(true);
                if (postEffect != null) postEffect.enabled = true;
                var cam = (postEffect != null ? postEffect.GetComponentInChildren<Camera>(true) : null) ?? main.GetComponentInChildren<Camera>(true);
                if (cam != null) cam.clearFlags = CameraClearFlags.Skybox;
                SetCameras(main, false);
                main.SetActive(false);
                stageFresh = false;
            }
            if (returnToIdle)
            {
                if (fallbackCamera) fallbackCamera.enabled = true;
                if (Ready && !busy) Phase = "就绪";
            }
            Debug.Log("GACHA_STUDIO_EXIT");
        }
        public void SetStudioCamera(string preset)
        {
            if (studioActive && studioCamera != null && !string.IsNullOrEmpty(preset))
                studioCamera.ApplyPreset(preset, instant: false);
        }
        public void SetStudioOrbit(float? yaw, float? pitch, float? distance, bool instant = false)
        {
            if (studioActive && studioCamera != null)
                studioCamera.SetOrbit(yaw, pitch, distance, instant);
        }
        public void SetStudioPaused(bool paused)
        {
            studioPaused = paused;
            if (!studioActive) return;
            if (studioMode == "idle" && activeIdleShowcase != null)
                activeIdleShowcase.SetPaused(paused);
            else if (CurrentDirector != null)
                SetDirectorSpeed(CurrentDirector, paused ? 0.0 : 1.0);
        }
        public void SetStudioTurntable(bool enabled)
        {
            if (studioCamera != null) studioCamera.Turntable = enabled;
        }
        public void SetStudioShowEffects(bool show)
        {
            studioShowEffects = show;
            if (studioActive && main != null && studioMode != "idle")
                ApplyStudioSceneVisibility(main, show);
        }
        public void SetStudioBackdrop(string backdrop)
        {
            if (string.IsNullOrEmpty(backdrop)) return;
            studioBackdrop = backdrop;
            if (studioActive && main != null)
                ApplyStudioBackdrop(main, studioBackdrop);
        }
        public void ReplayIdleIntro()
        {
            if (studioActive && studioMode == "idle" && activeIdleShowcase != null)
            {
                studioPaused = false;
                activeIdleShowcase.SetPaused(false);
                activeIdleShowcase.ReplayIntro();
            }
        }
        public void JumpIdleLoop()
        {
            if (studioActive && studioMode == "idle" && activeIdleShowcase != null)
            {
                activeIdleShowcase.JumpToLoop();
            }
        }
        static void SetDirectorSpeed(PlayableDirector director, double speed)
        {
            if (director == null) return;
            var graph = director.playableGraph;
            if (!graph.IsValid()) return;
            int count = graph.GetRootPlayableCount();
            for (int i = 0; i < count; i++)
            {
                graph.GetRootPlayable(i).SetSpeed(speed);
            }
        }
        static void ApplyStudioSceneVisibility(GameObject root, bool showEffects)
        {
            var effectRoot = root.transform.Find("Effect");
            if (effectRoot) effectRoot.gameObject.SetActive(showEffects);
            var gatyaRoot = root.transform.Find("gatya/root");
            if (gatyaRoot) gatyaRoot.gameObject.SetActive(showEffects);
        }
        void ApplyStudioBackdrop(GameObject root, string backdrop)
        {
            if (root == null) return;
            string b = (backdrop ?? "costume_shop").Trim().ToLowerInvariant();
            bool showStage = b == "stage";
            var stageNode = root.transform.Find("Stage");
            if (stageNode) stageNode.gameObject.SetActive(showStage);
            if (showStage)
            {
                var sphere = root.transform.Find("Stage/stage/stage_9200/Root/stage_9200/pSphere1");
                if (sphere) sphere.GetComponent<Renderer>().material.mainTexture = Assets.Get<Texture>("live_pv/sp/gacha/model/stage", "stage_tex_02");
            }

            var postEffect = root.GetComponentInChildren<Sekai.Core.Graphics.PostEffectV2>(true);
            var cam = (postEffect != null ? postEffect.GetComponentInChildren<Camera>(true) : null) ?? root.GetComponentInChildren<Camera>(true);
            if (cam != null)
            {
                if (showStage)
                {
                    cam.clearFlags = CameraClearFlags.Skybox;
                }
                else
                {
                    cam.clearFlags = CameraClearFlags.SolidColor;
                    if (b == "dark")
                        cam.backgroundColor = new Color32(27, 34, 48, 255);     // #1b2230 棚拍暗灰
                    else
                        cam.backgroundColor = new Color32(127, 141, 149, 255);  // #7f8d95 Haruki-3D 换装间灰蓝
                }
            }
        }
        static Transform FindDeepTransform(Transform root, string targetName)
        {
            if (root == null || string.IsNullOrEmpty(targetName)) return null;
            if (root.name == targetName) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                var found = FindDeepTransform(root.GetChild(i), targetName);
                if (found != null) return found;
            }
            return null;
        }
        void SetupStudioStage(GameObject root)
        {
            for (int i = 0; i < prizeSlots.Count; i++)
            {
                for (int v = 0; v < prizeSlots[i].Length; v++) prizeSlots[i][v].SetActive(false);
            }
            var director = root.transform.Find("Timeline").GetComponent<PlayableDirector>();
            var effectRoot = root.transform.Find("Effect");
            if (effectRoot)
            {
                foreach (Transform child in effectRoot) child.gameObject.SetActive(false);
            }
            var omoiObj = effectRoot ? effectRoot.Find("eff_9200_omoi_r04")?.gameObject : null;
            foreach (var track in ((TimelineAsset)director.playableAsset).GetOutputTracks())
            {
                if (omoiObj != null && track.name == "OmoiEffect") director.SetGenericBinding(track, omoiObj);
                if (omoiObj != null && track.name == "OmoiAnimation") director.SetGenericBinding(track, omoiObj.GetComponent<Animator>());
                if (track.name == "Light")
                    foreach (var clip in track.GetClips())
                        if (clip.displayName == "gatya_light" && clip.asset is AnimationPlayableAsset animation)
                            animation.clip = Assets.Get<AnimationClip>("live_pv/sp/gacha/timeline", "gatya_light_9100_p");
            }
            var sphere = root.transform.Find("Stage/stage/stage_9200/Root/stage_9200/pSphere1");
            if (sphere) sphere.GetComponent<Renderer>().material.mainTexture = Assets.Get<Texture>("live_pv/sp/gacha/model/stage", "stage_tex_02");
            ApplyStudioSceneVisibility(root, studioShowEffects);
        }
        IEnumerator EnterStudioCoroutine(
            string cameraPreset,
            bool? paused,
            bool? turntable,
            bool? showEffects,
            bool forceReload,
            string mode,
            string backdrop,
            bool? playIntro)
        {
            bool wasStudio = studioActive;
            string prevMode = studioMode;
            if (!string.IsNullOrEmpty(mode))
                studioMode = mode.Equals("gacha_loop", StringComparison.OrdinalIgnoreCase) ? "gacha_loop" : "idle";
            if (!string.IsNullOrEmpty(backdrop))
                studioBackdrop = backdrop;
            else if (!wasStudio || prevMode != studioMode)
                studioBackdrop = studioMode == "idle" ? "costume_shop" : "stage";

            bool useIdleMode = studioMode == "idle";
            bool wantFlat = !useIdleMode;

            busy = true;
            Phase = "加载";
            ExitReveal();
            ShowStage(false);
            Audio.StopBgm();
            Audio.StopSe();
            if (!wasStudio && fallbackCamera) fallbackCamera.enabled = true;

            if (activeCostume != null && activeCostume.IsValid)
            {
                if (!costumeLoader.IsLoadedFor(activeCostume))
                {
                    studioActive = false;
                    studioCamera.Deactivate();
                    if (main) { DestroyMainSafely(); yield return null; }
                    stageFresh = false;
                    yield return costumeLoader.EnsureLoaded(activeCostume);
                    if (!string.IsNullOrEmpty(costumeLoader.LastError))
                        Debug.LogError("GACHA_COSTUME_FALLBACK_DEFAULT " + costumeLoader.LastError);
                }
            }
            else if (costumeLoader != null)
            {
                if (main && !string.IsNullOrEmpty(appliedCostumeKey))
                {
                    studioActive = false;
                    studioCamera.Deactivate();
                    DestroyMainSafely(); stageFresh = false; yield return null;
                }
                costumeLoader.UnloadBundles();
            }

            // 若选了待机展示但未加载到对应动作包，自动回退到抽卡祈祷循环以免卡住
            if (useIdleMode && (costumeLoader == null || costumeLoader.IdleMotionBundle == null))
            {
                Debug.LogWarning("GACHA_IDLE_FALLBACK_TO_GACHA_LOOP 缺少待机动作包，自动回退到抽卡祈祷循环");
                useIdleMode = false;
                studioMode = "gacha_loop";
                studioBackdrop = "stage";
                wantFlat = true;
            }

            string desiredKey = (activeCostume != null && activeCostume.IsValid) ? activeCostume.SpecKey : "";
            bool needRebuild = main == null || forceReload || desiredKey != appliedCostumeKey || appliedFlattened != wantFlat || (!wasStudio && !stageFresh) || prevMode != studioMode;
            if (needRebuild)
            {
                studioActive = false;
                studioCamera.Deactivate();
                CreateStage(flattenPositionOffset: wantFlat);
                stageFresh = false;
                yield return Resources.UnloadUnusedAssets();
            }

            if (showEffects.HasValue) studioShowEffects = showEffects.Value;
            if (fallbackCamera) fallbackCamera.enabled = false;
            main.SetActive(true);
            SetCameras(main, true);

            var director = main.transform.Find("Timeline").GetComponent<PlayableDirector>();
            CurrentDirector = director;
            var postEffect = main.GetComponentInChildren<Sekai.Core.Graphics.PostEffectV2>(true);
            var cam = (postEffect != null ? postEffect.GetComponentInChildren<Camera>(true) : null) ?? main.GetComponentInChildren<Camera>(true);

            if (useIdleMode)
            {
                // 换装间待机展示模式（Haruki-3D 风格）：停用抽卡 Timeline 与蓝雾 PostEffect，使用清爽棚拍主光 + PlayableGraph 播放官方待机动作
                director.Stop();
                if (postEffect != null) postEffect.enabled = false;
                if (cam != null) cam.enabled = true;
                ApplyStudioSceneVisibility(main, false);
                ApplyStudioBackdrop(main, studioBackdrop);

                var dirLight = main.GetComponentInChildren<Sekai.SekaiDirectionalLight>(true);
                if (dirLight != null)
                    dirLight.transform.rotation = Quaternion.Euler(-25f, 22f, 0f);
                // Sekai Toon-v3 角色环境光使用 Overlay 混合模式，0.5 灰才是 1:1 恒等原色；
                // MainTimeline 默认未动画状态为 1.0 白会把浅色皮肤与白衬衫直接过曝成纯白。
                var neutralOverlay = new Color(0.5f, 0.5f, 0.5f, 1f);
                foreach (var amb in main.GetComponentsInChildren<Sekai.SekaiAmbientLight>(true))
                {
                    amb.AmbientColor = neutralOverlay;
                    amb.Intensity = 1f;
                }
                foreach (var camb in main.GetComponentsInChildren<Sekai.Core.SekaiCharacterAmbientLight>(true))
                {
                    camb.Color = neutralOverlay;
                    camb.Intensity = 1f;
                }
                foreach (var rim in main.GetComponentsInChildren<Sekai.Core.SekaiCharacterRimLight>(true))
                {
                    rim.Color = new Color(0.18f, 0.18f, 0.18f, 0.35f);
                }

                var idleCharModel = main.GetComponentInChildren<Sekai.Core.CharacterModel>(true);
                if (idleCharModel != null)
                {
                    GachaCostumeLoader.EnsurePositionOffset(idleCharModel.gameObject);
                    var anim = idleCharModel.GetComponent<Animator>() ?? idleCharModel.gameObject.AddComponent<Animator>();
                    activeIdleShowcase = idleCharModel.GetComponent<GachaIdleShowcase>() ?? idleCharModel.gameObject.AddComponent<GachaIdleShowcase>();
                    if (needRebuild || !activeIdleShowcase.IsInitialized)
                    {
                        activeIdleShowcase.Initialize(anim, costumeLoader.IdleMotionBundle, playIntroFirst: playIntro ?? true);
                    }
                    else if (playIntro == true)
                    {
                        activeIdleShowcase.ReplayIntro();
                    }
                }
            }
            else
            {
                if (activeIdleShowcase != null)
                {
                    activeIdleShowcase.DisposeGraph();
                    activeIdleShowcase = null;
                }
                if (postEffect != null) postEffect.enabled = true;
                SetupStudioStage(main);
                ApplyStudioBackdrop(main, studioBackdrop);
                var loopWait = director.GetComponent<CP.Timeline.LoopWaitTimeline>();
                if (loopWait) loopWait.Trigger = false;

                if (needRebuild || director.state != PlayState.Playing)
                {
                    director.Stop();
                    director.extrapolationMode = DirectorWrapMode.Hold;
                    director.time = 0;
                    director.Play();
                    director.Evaluate();
                }
                ApplyStudioSceneVisibility(main, studioShowEffects);
            }

            // 等待一帧让首帧骨骼位姿与 SpringBone 完成求值
            yield return null;

            var charModel = main.GetComponentInChildren<Sekai.Core.CharacterModel>(true);
            Transform charRoot = charModel != null ? charModel.transform : main.transform.Find("Character");
            Transform headNode = (charModel != null && charModel.HeadJoint != null)
                ? charModel.HeadJoint.transform
                : FindDeepTransform(charRoot, "Head");
            Transform hipNode = (charModel != null && charModel.Hip != null)
                ? charModel.Hip.transform
                : FindDeepTransform(charRoot, "Hip");
            Debug.Log(
                $"GACHA_STUDIO_ANCHOR mode={studioMode} backdrop={studioBackdrop} " +
                $"head={(headNode != null ? headNode.position.ToString("F2") : "null")} " +
                $"hip={(hipNode != null ? hipNode.position.ToString("F2") : "null")} " +
                $"fwd={(headNode != null ? headNode.forward.ToString("F2") : "null")}"
            );

            bool preserveAngle = wasStudio && prevMode == studioMode && string.IsNullOrEmpty(cameraPreset);
            studioCamera.Activate(cam, headNode, hipNode, preserveAngle, frontRef: useIdleMode ? charRoot : null);
            string targetPreset = cameraPreset ?? (preserveAngle ? null : (useIdleMode ? "bust" : "face_front"));
            if (!string.IsNullOrEmpty(targetPreset))
                studioCamera.ApplyPreset(targetPreset, instant: !wasStudio || prevMode != studioMode);

            if (turntable.HasValue) studioCamera.Turntable = turntable.Value;
            if (paused.HasValue) studioPaused = paused.Value;
            if (useIdleMode && activeIdleShowcase != null)
                activeIdleShowcase.SetPaused(studioPaused);
            else
                SetDirectorSpeed(director, studioPaused ? 0.0 : 1.0);

            studioActive = true;
            Phase = "检视";
            busy = false;
            Debug.Log("GACHA_STUDIO_READY mode=" + studioMode + " preset=" + (targetPreset ?? "(keep)") + " rebuilt=" + needRebuild);
        }
        static AnimationCurve CopyCurve(AnimationCurve curve) =>
            curve == null ? null : new AnimationCurve(curve.keys) { preWrapMode = curve.preWrapMode, postWrapMode = curve.postWrapMode };
        static bool UsesCjkFont(string region) => region == "tw" || region == "cn" || region == "kr";
        IEnumerator LoadCjkFont()
        {
            if (cjkFont) yield break;
            using (var request = UnityWebRequestAssetBundle.GetAssetBundle(Application.streamingAssetsPath + "/" + CjkFontBundle))
            {
                yield return request.SendWebRequest();
                // 下载失败时沿用日服字体（缺的字显示为方框），演出照常。
                if (request.result != UnityWebRequest.Result.Success) { Debug.LogWarning("GACHA_CJK_FONT_FAILED " + request.error); yield break; }
                cjkFontBundle = DownloadHandlerAssetBundle.GetContent(request);
            }
            var font = cjkFontBundle ? cjkFontBundle.LoadAsset<Font>(CjkFontName) : null;
            if (!font) { Debug.LogWarning("GACHA_CJK_FONT_FAILED " + CjkFontName + " 不在资源包里"); yield break; }
            // 与日服字体相同的动态图集参数；子集里没有的字退回日服字体。资源包不卸载，动态生成字形要用字体数据。
            cjkFont = TMP_FontAsset.CreateFontAsset(font, 35, 5, GlyphRenderMode.SDFAA, 1024, 1024, AtlasPopulationMode.Dynamic, true);
            cjkFont.fallbackFontAssetTable = new List<TMP_FontAsset> { tmpFont };
            cjkUnitNameMaterial = TextMaterial("FOT-RodinNTLGPro-EB SDF_Base Gacha", cjkFont);
            cjkPhraseMaterial = TextMaterial("FOT-RodinNTLGPro-EB SDF_Base Gacha2", cjkFont);
            Debug.Log("GACHA_CJK_FONT ready");
        }
        IEnumerator LoadCards(GachaCard[] draw)
        {
            yield return Bucket.Load(draw, cardMedia);
            var results = draw.Select(card => card.Id).ToArray();
            foreach (string id in results.Distinct())
            {
                if (cards.ContainsKey(id)) continue;
                var texture = cardMedia[id].Art;
                cards.Add(id, Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(.5f, .5f), 100, 0, SpriteMeshType.FullRect));
            }
            // 只保留本次结果用到的卡，避免浏览器里纹理随抽卡次数累积。
            foreach (string id in cards.Keys.Except(results).ToArray()) ReleaseCard(id);
        }
        void ReleaseCard(string id)
        {
            if (cards.TryGetValue(id, out var sprite)) Destroy(sprite);
            if (cardMedia.TryGetValue(id, out var media)) media.Release();
            cards.Remove(id);
            cardMedia.Remove(id);
        }
        // 嵌入模式下不提前下载远程卡面，用临时 4x4 占位纹理完成揭卡着色器/字体预热，随后立即销毁并清空缓存项。
        void WarmupReveal(GachaCard sample)
        {
            var placeholder = new Texture2D(4, 4, TextureFormat.RGBA32, false, false);
            placeholder.wrapMode = TextureWrapMode.Clamp;
            placeholder.Apply(false, true);
            cardMedia[sample.Id] = new GachaAssetBucket.Card { Art = placeholder };
            cards[sample.Id] = Sprite.Create(placeholder, new Rect(0, 0, placeholder.width, placeholder.height), new Vector2(.5f, .5f), 100, 0, SpriteMeshType.FullRect);
            try
            {
                SetupReveal(sample);
                ExitReveal();
            }
            finally
            {
                ReleaseCard(sample.Id);
            }
        }
        // 只给资源名的旧调用：不知道稀有度，按 ★4 演出播放。
        public void PlayCards(string[] results)
        {
            if (results == null || results.Any(id => !GachaCard.IsValidId(id)))
                throw new ArgumentException("需要 1 至 10 个有效卡牌资源名", nameof(results));
            PlayCards(results.Select(id => new GachaCard(id, GachaRarity.Rarity4)).ToArray());
        }
        // 接收上层给出的结果，按每张卡的稀有度演出；不执行账号或真实抽卡请求。region 为卡名和台词所属的服务器。
        public void PlayCards(GachaCard[] draw, string region = "jp")
        {
            if (!CanPlay) throw new InvalidOperationException("演出正在进行");
            if (draw == null || draw.Length < 1 || draw.Length > 10 || draw.Any(card => card.Id == null))
                throw new ArgumentException("需要 1 至 10 个有效卡牌资源名", nameof(draw));
            if (studioActive) ExitStudioPreview(returnToIdle: false);
            currentCards = (GachaCard[])draw.Clone();
            textRegion = region ?? "jp";
            CurrentResults = currentCards.Select(card => card.Id).ToArray();
            Error = null;
            triggerSkip = skipPressed = finishRequested = false;
            clickRequested = false;
            busy = true;
            StartCoroutine(Guard(Play()));
        }
        IEnumerator Play()
        {
            resultScreen.Hide();
            DrawCount = CurrentResults.Length;
            RevealedCount = 0;
            Phase = "加载";
            // 收起上一次演出停留的画面，换上新实例（原版此时也是新进入演出画面）。
            fallbackCamera.enabled = true;
            if (activeCostume != null && activeCostume.IsValid)
            {
                if (!costumeLoader.IsLoadedFor(activeCostume))
                {
                    if (main) { DestroyMainSafely(); yield return null; }
                    stageFresh = false;
                    yield return costumeLoader.EnsureLoaded(activeCostume);
                    if (!string.IsNullOrEmpty(costumeLoader.LastError))
                        Debug.LogError("GACHA_COSTUME_FALLBACK_DEFAULT " + costumeLoader.LastError);
                }
            }
            else if (costumeLoader != null)
            {
                if (main && !string.IsNullOrEmpty(appliedCostumeKey)) { DestroyMainSafely(); stageFresh = false; yield return null; }
                costumeLoader.UnloadBundles();
            }
            if (!stageFresh || !appliedFlattened) CreateStage(flattenPositionOffset: true);
            stageFresh = false;
            yield return LoadCards(currentCards);
            if (UsesCjkFont(textRegion)) yield return LoadCjkFont();
            // 原版离开演出画面时 Unload 卸载资源；这里释放上一次实例留下的材质等。
            yield return Resources.UnloadUnusedAssets();
            MaximumFrameMs = 0;
            SlowFrames = 0;
            SetupMain(currentCards);
            fallbackCamera.enabled = false;
            main.SetActive(true);
            SetCameras(main, true);
            ShowStage(true);
            Phase = "3D演出";
            // 原版 CreateState：GachaTapWaitState、GachaSpawnAnimationState，再每张卡一个 GachaDisplayState。
            // 开场两段 IsEnableSkip 都为 true，已在跳过模式（下载卡牌期间按了跳过）时由 DequeueNext 直接跳过。
            if (!triggerSkip && !finishRequested) yield return PlayTimeline(main, true);
            skipPressed = false;
            if (triggerSkip || finishRequested) main.transform.Find("Timeline").GetComponent<PlayableDirector>().Stop();
            main.SetActive(false);
            // 最后一张演出的卡是否正常结束（播完或点击进入下一张）。
            bool holding = false;
            for (int i = 0; i < currentCards.Length && !finishRequested; i++)
            {
                var card = currentCards[i];
                RevealedCount = i + 1;
                // 原版 DequeueNext：triggerSkip 后跳过 IsEnableSkip 的 GachaDisplayState。
                if (triggerSkip && IsEnableSkip(card))
                {
                    Debug.Log("GACHA_SKIP_CARD " + RevealedCount + "/" + DrawCount + " " + card.Id + " " + card.Rarity);
                    continue;
                }
                SetupReveal(card);
                SetCameras(main, false);
                SetCameras(reveal, true);
                Phase = "揭卡";
                // 原版 ★2 不播获得语音（GachaDisplayState 只对 ★3 以上调用 SetupVoice）。
                if (card.Rarity != GachaRarity.Rarity2) Audio.PlayVoice(card.Id, cardMedia[card.Id].Voice);
                Debug.Log("GACHA_REVEAL " + RevealedCount + "/" + DrawCount + " " + card.Id + " " + card.Rarity + " " + reveal.name);
                yield return PlayTimeline(reveal, false);
                // 跳过（原版 OnClickSkipButton → NextState）或宿主结束时，当前卡立即按 GachaDisplayState.Exit 收起。
                // 正常结束的卡由下一张的 SetupReveal 接替（同一特效时重设文字，不同特效时隐藏旧的）。
                holding = !skipPressed && !finishRequested;
                if (!holding) ExitReveal();
                skipPressed = false;
            }
            RevealedCount = DrawCount;
            ExitReveal();
            SetCameras(main, false);
            ShowStage(false);
            Audio.StopBgm();
            if (triggerSkip || finishRequested) Audio.Stop();
            fallbackCamera.enabled = true;
            if (!holding) Debug.Log("GACHA_SKIPPED");
            if (finishRequested) resultScreen.Hide();
            else
            {
                resultScreen.Show(currentCards, cardMedia, ResultConfig);
                Debug.Log("GACHA_RESULT count=" + DrawCount);
            }
            Phase = "完成";
            busy = false;
            Debug.Log("GACHA_COMPLETE count=" + DrawCount + " voices=" + Audio.VoiceCount + " peak=" + Audio.VoicePeak + " maximumFrameMs=" + MaximumFrameMs + " framesOver100ms=" + SlowFrames);
            PlaybackCompleted?.Invoke();
        }
        void Update()
        {
#if UNITY_EDITOR
            if (resultDirty)
            {
                resultDirty = false;
                if (ResultShown) resultScreen.RefreshDisplay(ResultConfig);
            }
#endif
            HandleInput();
            if (Phase != "3D演出" && Phase != "揭卡") return;
            float ms = Time.unscaledDeltaTime * 1000;
            MaximumFrameMs = Mathf.Max(MaximumFrameMs, ms);
            if (ms > 100)
            {
                SlowFrames++;
                Debug.Log("GACHA_SLOW_FRAME ms=" + ms + " phase=" + Phase + " time=" + (CurrentDirector ? CurrentDirector.time : 0));
            }
        }
        IEnumerator Guard(IEnumerator routine)
        {
            var stack = new Stack<IEnumerator>();
            stack.Push(routine);
            while (stack.Count > 0)
            {
                object value;
                bool next;
                try { next = stack.Peek().MoveNext(); value = next ? stack.Peek().Current : null; }
                catch (Exception error)
                {
                    Error = error.ToString();
                    studioActive = false;
                    studioCamera?.Deactivate();
                    resultScreen?.Hide();
                    ShowStage(false);
                    Audio?.StopBgm();
                    Phase = "失败";
                    busy = false;
                    Debug.LogException(error);
                    yield break;
                }
                if (!next) { stack.Pop(); continue; }
                if (value is IEnumerator child) stack.Push(child);
                else yield return value;
            }
        }
        void PrepareMain(GameObject root, bool flattenPositionOffset = true)
        {
            var director = root.transform.Find("Timeline").GetComponent<PlayableDirector>();
            director.Stop();
            director.playOnAwake = false;
            var timeline = (TimelineAsset)director.playableAsset;
            string[] slots = { "rot_10/10", "rot_g/rot_move/pos_rot_09/sub_rot/09", "rot_g/rot_move/pos_rot_08/sub_rot/08", "rot_g/rot_move/pos_rot_07/sub_rot/07", "rot_g/rot_move/pos_rot_06/sub_rot/06", "rot_g/rot_move/pos_rot_05/sub_rot/05", "rot_g/rot_move/pos_rot_04/sub_rot/04", "rot_g/rot_move/pos_rot_03/sub_rot/03", "rot_g/rot_move/pos_rot_02/sub_rot/02", "rot_g/rot_move/pos_rot_01/sub_rot/01" };
            var prizeRoot = root.transform.Find("gatya/root");
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = prizeRoot.Find(slots[i]);
                foreach (Transform child in slot) Destroy(child.gameObject);
                prizeSlots.Add(SlotEffects.Select(name =>
                {
                    var effect = Instantiate(Assets.Get<GameObject>("live_pv/sp/gacha/effect", name), slot, false);
                    effect.name = name;
                    effect.SetActive(false);
                    return effect;
                }).ToArray());
            }
            // 预告特效的动画轨道绑定 Animator；先补齐，再由 SetupCameras 统一设置。
            foreach (string name in new[] { "eff_9200_omoi_r02", "eff_9200_omoi_r03", "eff_9200_omoi_r04" })
            {
                var omoi = root.transform.Find("Effect/" + name).gameObject;
                if (!omoi.GetComponent<Animator>()) omoi.AddComponent<Animator>();
            }
            foreach (var track in timeline.GetOutputTracks())
                if (track is CP.Timeline.LoopTrack) track.muted = false;
            bool customApplied = false;
            if (activeCostume != null && activeCostume.IsValid && costumeLoader != null && costumeLoader.IsLoadedFor(activeCostume))
            {
                customApplied = costumeLoader.ApplyToMainTimeline(root, activeCostume, Assets, flattenPositionOffset);
                appliedCostumeKey = customApplied ? activeCostume.SpecKey : "";
            }
            else
            {
                appliedCostumeKey = "";
            }
            SetupCameras(root);
            if (!customApplied)
            {
                foreach (var model in root.GetComponentsInChildren<Sekai.Core.CharacterModel>(true)) model.Setup(21, new Sekai.Live.CharacterSetupSignals(false), 1.58f, new Sekai.Scripts.Live.Common.CharacterLightData(root.GetComponentInChildren<Sekai.SekaiDirectionalLight>(true)), new Color[] { new Color32(254,246,236,255), new Color32(228,197,204,255), new Color32(204,152,163,255) });
            }
            foreach (var flare in root.GetComponentsInChildren<Sekai.Core.MeshFlareParaController>(true))
                flare.Setup(root.GetComponentInChildren<Sekai.Core.Graphics.PostEffectV2>(true).GetComponent<Camera>(), Assets.Get<Sekai.Core.MeshFlareParaTexData>("live_pv/model/mesh_flare_para/textures/9200", "MeshFlareParaTexData").Texture2Ds);
            foreach (var signalTrack in root.GetComponentsInChildren<PlayableDirector>(true))
            {
                var effectManager = signalTrack.gameObject.GetComponent<Sekai.Live.LiveEffectTimelineManager>() ?? signalTrack.gameObject.AddComponent<Sekai.Live.LiveEffectTimelineManager>();
                effectManager.Setup(false, -1);
                var receiver = signalTrack.gameObject.GetComponent<SignalReceiver>() ?? signalTrack.gameObject.AddComponent<SignalReceiver>();
                var signal = Assets.Get<SignalAsset>("live_pv/sp/gacha/signal", "GachaSESignal");
                if (receiver.GetReaction(signal) == null)
                {
                    var reaction = new UnityEngine.Events.UnityEvent();
                    // 原版 ScreenLayerGachaAnimation.OnPlayTimelineSE：按本次最高稀有度分支。
                    reaction.AddListener(() => Audio.PlaySe(GachaCard.IsTopRarity(maxRarity) ? "SE_GACHA_BRANCH_2_3RD_ANV" : "SE_GACHA_BRANCH_1_3RD_ANV"));
                    receiver.AddReaction(signal, reaction);
                }
                // 原版 OnChangeTimelineBGM：时间轴 SignalTrackBGM 上的 SettingAisacBGMValueSignal 把 BGM 的 AISAC 设为 1。
                var bgmSignal = Assets.Get<SignalAsset>("live_pv/sp/gacha/signal", "SettingAisacBGMValueSignal");
                if (receiver.GetReaction(bgmSignal) == null)
                {
                    var reaction = new UnityEngine.Events.UnityEvent();
                    reaction.AddListener(() => Audio.SetBgmAisac("BGM_GACHA_SCENE", 1f));
                    receiver.AddReaction(bgmSignal, reaction);
                }
                if (signalTrack.playableAsset is TimelineAsset childTimeline)
                    foreach (var track in childTimeline.GetOutputTracks())
                        if (track is SignalTrack) signalTrack.SetGenericBinding(track, receiver);
            }
        }
        void SetupCameras(GameObject root)
        {
            foreach (var node in root.GetComponentsInChildren<Transform>(true)) node.gameObject.layer = root == main ? 8 : 9;
            foreach (var camera in root.GetComponentsInChildren<Camera>(true))
            {
                camera.targetTexture = null;
                camera.cullingMask = (1 << (root == main ? 8 : 9)) | (1 << Sekai.LayerID.LiveMV);
                var data = camera.GetComponent<UnityEngine.Rendering.Universal.UniversalAdditionalCameraData>();
                if (data) { data.SetRenderer(0); data.renderPostProcessing = false; data.volumeLayerMask = 1 << camera.gameObject.layer; }
                var listener = camera.GetComponent<AudioListener>();
                if (listener) Destroy(listener);
            }
            foreach(var post in root.GetComponentsInChildren<Sekai.Core.Graphics.PostEffectV2>(true)) post.Setup();
            foreach (var animator in root.GetComponentsInChildren<Animator>(true)) animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            foreach (var se in root.GetComponentsInChildren<Sekai.AnimationClipSoundEvent>(true)) se.OnPlaySeAction = Audio.PlaySe;
            foreach (var director in root.GetComponentsInChildren<PlayableDirector>(true))
            {
                if (!(director.playableAsset is TimelineAsset timeline)) continue;
                var post = root.GetComponentInChildren<Sekai.Core.Graphics.PostEffectV2>(true);
                foreach (var track in timeline.GetOutputTracks())
                    if (track is Sekai.Core.Live.PostEffectTrackAsset || track is Sekai.Core.Live.LutTrack) director.SetGenericBinding(track, post);
                    else if (track is Sekai.Core.Live.MeshFlareParaTrack) director.SetGenericBinding(track, root.GetComponentInChildren<Sekai.Core.MeshFlareParaController>(true));
            }
        }
        // 开场按本次结果设置（原版 GachaTapWaitState.SetupPrize 与 SetupRaritySuggestion）：
        // 槽位特效按每张卡的稀有度，预告、舞台贴图、反射光与灯光按最高稀有度。
        void SetupMain(GachaCard[] draw)
        {
            maxRarity = GachaRarity.Rarity2;
            for (int i = 0; i < prizeSlots.Count; i++)
            {
                int variant = i < draw.Length ? SlotVariant(draw[i].Rarity) : -1;
                for (int v = 0; v < prizeSlots[i].Length; v++) prizeSlots[i][v].SetActive(v == variant);
                if (i < draw.Length && draw[i].Rarity > maxRarity) maxRarity = draw[i].Rarity;
            }
            string omoi, stage, hansya, light;
            if (GachaCard.IsTopRarity(maxRarity))
            {
                // 最高档有 32% 先以 ★3 的预告出场，中途再翻成 ★4。
                bool feint = UnityEngine.Random.Range(0, 10000) > 6799;
                omoi = feint ? "eff_9200_omoi_r03" : "eff_9200_omoi_r04";
                stage = feint ? "stage_tex_01" : "stage_tex_02";
                hansya = feint ? "eff_9200_hansya_gosen_r03_r04" : "eff_9200_hansya_gosen_r04";
                light = feint ? "gatya_light_9100_g_p" : "gatya_light_9100_p";
            }
            else if (maxRarity == GachaRarity.Rarity3)
            {
                omoi = "eff_9200_omoi_r03";
                stage = "stage_tex_01";
                hansya = "eff_9200_hansya_gosen_r03";
                light = "gatya_light_9100_g";
            }
            else
            {
                omoi = "eff_9200_omoi_r02";
                stage = "stage_tex_01";
                hansya = "eff_9200_hansya_gosen_r02";
                light = "gatya_light_9100";
            }
            var director = main.transform.Find("Timeline").GetComponent<PlayableDirector>();
            var effectRoot = main.transform.Find("Effect");
            foreach (Transform child in effectRoot) child.gameObject.SetActive(false);
            var omoiObject = effectRoot.Find(omoi).gameObject;
            // 改动在下一次 Play 重建 PlayableGraph 时生效（PlayTimeline 先 Stop 再 Play）。
            foreach (var track in ((TimelineAsset)director.playableAsset).GetOutputTracks())
            {
                if (track.name == "OmoiEffect") director.SetGenericBinding(track, omoiObject);
                if (track.name == "OmoiAnimation") director.SetGenericBinding(track, omoiObject.GetComponent<Animator>());
                if (track.name == "Light")
                    foreach (var clip in track.GetClips())
                        if (clip.displayName == "gatya_light" && clip.asset is AnimationPlayableAsset animation) animation.clip = Assets.Get<AnimationClip>("live_pv/sp/gacha/timeline", light);
                if (track.name == "eff_9200_hansya_gosen_r02")
                    foreach (var clip in track.GetClips())
                        if (clip.displayName == "eff_9200_hansya_gosen_r02" && clip.asset is LiveEffectClip effect) effect.template.prefab = Assets.Get<GameObject>("live_pv/sp/gacha/effect", hansya);
            }
            var sphere = main.transform.Find("Stage/stage/stage_9200/Root/stage_9200/pSphere1");
            if (sphere) sphere.GetComponent<Renderer>().material.mainTexture = Assets.Get<Texture>("live_pv/sp/gacha/model/stage", stage);
            Debug.Log("GACHA_MAIN max=" + maxRarity + " omoi=" + omoi + " light=" + light);
        }
        static int SlotVariant(GachaRarity rarity) => GachaCard.IsTopRarity(rarity) ? 2 : rarity == GachaRarity.Rarity3 ? 1 : 0;

        // 原版 GachaDisplayState.Init：按稀有度（及是否只有特训后卡面）选择演出，并填入卡面、角色色和名牌。
        void SetupReveal(GachaCard card)
        {
            string name;
            string[] cardNodes, colorNodes;
            bool afterTraining = cardMedia[card.Id].AfterTrainingOnly;
            switch (card.Rarity)
            {
                case GachaRarity.Rarity2:
                    name = "fx_gacha_card_r2_01"; cardNodes = Rarity2CardNodes; colorNodes = Rarity2ColorNodes; break;
                case GachaRarity.Rarity3:
                    name = afterTraining ? "fx_gacha_card_r3_afterTraining_01" : "fx_gacha_card_r3_01"; cardNodes = Rarity3CardNodes; colorNodes = LineColorNodes; break;
                case GachaRarity.Rarity4:
                    name = afterTraining ? "fx_gacha_card_r4_afterTraining_01" : "fx_gacha_card_r4_01"; cardNodes = Rarity4CardNodes; colorNodes = LineColorNodes; break;
                default:
                    name = "fx_gacha_card_birthday_01"; cardNodes = Rarity4CardNodes; colorNodes = LineColorNodes; break;
            }
            var root = reveals[name];
            if (reveal && reveal != root)
            {
                SetCameras(reveal, false);
                reveal.SetActive(false);
            }
            reveal = root;
            root.SetActive(true);
            var sprite = cards[card.Id];
            foreach (string node in cardNodes)
            {
                var target = root.transform.Find(node);
                var renderer = target.GetComponent<SpriteRenderer>();
                if (renderer)
                {
                    Vector2 size = renderer.size;
                    renderer.sprite = sprite;
                    renderer.size = size;
                }
                else target.GetComponent<SpriteMask>().sprite = sprite;
            }
            Color color = CharacterColor(card.CharacterId);
            foreach (string node in colorNodes)
            {
                var renderer = root.transform.Find(node).GetComponent<SpriteRenderer>();
                if (!renderer) continue;
                var material = renderer.sharedMaterial;
                if (material && material.shader && material.shader.name == "Shader Forge/TintShader")
                {
                    material.SetColor("_BlackColor", color);
                    material.SetColor("_WhiteColor", color);
                }
                else renderer.color = new Color(color.r, color.g, color.b, renderer.color.a);
            }
            if (card.Rarity == GachaRarity.Rarity2)
                root.transform.Find("root/MainCamera/Main_card_BG").GetComponent<SpriteRenderer>().sprite = Assets.Get<Sprite>("unit_background", UnitBackground(card.CharacterId));
            var label = root.transform.Find("root/member_name").GetComponent<SpriteRenderer>();
            label.sprite = Assets.Get<Sprite>("character/label", "chr_name_h_" + card.CharacterId);
            root.transform.Find("root/new").GetComponent<SpriteRenderer>().enabled = NewCard;
            // 原版 SetupCharacter 在 unit_name 显示卡名，SetupVoice（★3 以上）在 MainCamera/Text 显示招募台词。
            // prefab 里的文字是占位，先全部清空。
            bool cjk = UsesCjkFont(textRegion) && cjkFont;
            var font = cjk ? cjkFont : tmpFont;
            foreach (var text in root.GetComponentsInChildren<TMP_Text>(true)) { text.font = font; text.text = ""; }
            SetText(root.transform.Find("root/unit_name"), cjk ? cjkUnitNameMaterial : unitNameMaterial, card.Prefix);
            if (card.Rarity != GachaRarity.Rarity2) SetText(root.transform.Find("root/MainCamera/Text"), cjk ? cjkPhraseMaterial : phraseMaterial, card.Phrase);
            SetupCameras(root);
        }
        // 原版 GachaDisplayState.Exit：卸载本卡的资源包，把文字的字体材质置空，隐藏特效。
        // 这里资源不按卡卸载，清空文字后隐藏特效。
        void ExitReveal()
        {
            if (!reveal) return;
            foreach (var text in reveal.GetComponentsInChildren<TMP_Text>(true)) text.text = "";
            SetCameras(reveal, false);
            reveal.SetActive(false);
        }
        // 文字来自宿主，按纯文本显示。
        static void SetText(Transform node, Material material, string value)
        {
            var text = node.GetComponent<TMP_Text>();
            text.fontSharedMaterial = material;
            text.richText = false;
            text.text = value;
        }
        // 复制原版材质，换成动态图集；着色器在当前平台不可用时改用字体的默认着色器。
        Material TextMaterial(string name, TMP_FontAsset font)
        {
            var material = new Material(Assets.Get<Material>("effect_asset/gacha_obtain_prize", name)) { name = name + " (" + font.name + ")" };
            if (!material.shader || !material.shader.isSupported) material.shader = font.material.shader;
            material.SetTexture(ShaderUtilities.ID_MainTex, font.atlasTexture);
            material.SetFloat(ShaderUtilities.ID_TextureWidth, font.atlasWidth);
            material.SetFloat(ShaderUtilities.ID_TextureHeight, font.atlasHeight);
            material.SetFloat(ShaderUtilities.ID_GradientScale, font.atlasPadding + 1);
            Debug.Log("GACHA_TEXT_MATERIAL " + name + " shader=" + material.shader.name);
            return material;
        }
        static readonly string[] RevealEffects = { "fx_gacha_card_r2_01", "fx_gacha_card_r3_01", "fx_gacha_card_r3_afterTraining_01", "fx_gacha_card_r4_01", "fx_gacha_card_r4_afterTraining_01", "fx_gacha_card_birthday_01" };
        static readonly string[] SlotEffects = { "eff_9200_gatya_r02", "eff_9200_gatya_r03", "eff_9200_gatya_r04" };
        static readonly string[] Rarity2CardNodes = { "root/MainCamera/Card/Main_card", "root/MainCamera/Card_shadow/mask", "root/MainCamera/Card/mask" };
        static readonly string[] Rarity3CardNodes = { "root/MainCamera/Main_card", "root/MainCamera/Main_card_blur" };
        static readonly string[] Rarity4CardNodes = { "root/MainCamera/Main_card", "root/MainCamera/Main_card_blur", "root/MainCamera/Main_card_add" };
        static readonly string[] Rarity2ColorNodes = { "root/line_base_pos_center/line_base_pos/line_member", "root/MainCamera/Card_shadow/Main_card_shadow", "root/MainCamera/Card/Main_card_color", "root/MainCamera/color" };
        static readonly string[] LineColorNodes = { "root/line_base_pos_center/line_base_pos/line_member" };
        // 原版 ColorUtility.CHARACTER_COLORS，按角色 ID 1–26。
        static readonly string[] CharacterColors = { "#33aaee", "#ffdd44", "#ee6666", "#bbdd22", "#ffccaa", "#99ccff", "#ffaacc", "#99eedd", "#ff6699", "#00bbdd", "#ff7722", "#0077dd", "#ffbb00", "#ff66bb", "#33dd99", "#bb88ee", "#bb6688", "#8888cc", "#ccaa88", "#ddaacc", "#33ccbb", "#ffcc11", "#ffee11", "#ffbbcc", "#dd4444", "#3366cc" };
        static Color CharacterColor(int character) =>
            character >= 1 && character <= CharacterColors.Length && UnityEngine.ColorUtility.TryParseHtmlString(CharacterColors[character - 1], out var color) ? color : new Color(1, 1, 1, 0);
        // 原版 AssetBundleNames.GetUnitBackgroundFileName；角色 ID 每 4 人一个团，21–26 为虚拟歌手。
        static string UnitBackground(int character) =>
            character <= 4 ? "bg_light_sound" : character <= 8 ? "bg_idol" : character <= 12 ? "bg_street" : character <= 16 ? "bg_theme_park" : character <= 20 ? "bg_school_refusal" : "bg_virtual_singer";
        IEnumerator PlayTimeline(GameObject root, bool intro)
        {
            var director = intro ? root.transform.Find("Timeline").GetComponent<PlayableDirector>() : root.GetComponent<PlayableDirector>();
            CurrentDirector = director;
            director.Stop();
            director.extrapolationMode = intro ? DirectorWrapMode.Hold : DirectorWrapMode.None;
            director.time = 0;
            director.Play();
            Debug.Log("GACHA_TIMELINE " + root.name + " duration=" + director.duration);
            if (intro)
            {
                // 原版 GachaTapWaitState：Init 显示 TapToStart，时间轴在 Loop Track 上循环；Execute 什么也不做。
                // Click：隐藏提示，触发 LoopWaitTimeline，NextState，再播放点击音效。
                tapToStart.SetActive(true);
                // Init 末尾：PlayBgm(Gacha3rd)，再把 AISAC 设为 0。
                Audio.PlayBgm("BGM_GACHA_SCENE_3RD_ANV");
                Audio.SetBgmAisac("BGM_GACHA_SCENE", 0f);
                Phase = "等待点击";
                Debug.Log("GACHA_TAP_WAIT");
                while (!skipPressed && !finishRequested && !TakeClick()) yield return null;
                // 原版 OnClickSkipButton 同样先隐藏提示。
                tapToStart.SetActive(false);
                if (skipPressed || finishRequested) yield break;
                Phase = "3D演出";
                Debug.Log("GACHA_TAP time=" + director.time.ToString("F3"));
                director.GetComponent<CP.Timeline.LoopWaitTimeline>().Trigger = true;
                var state = new GachaSpawnPlayback(root);
                Audio.PlaySe("SE_GACHA_TAP_3RD_ANV");
                Audio.SetBgmAisac("BGM_GACHA_SCENE", 0.5f);
                // 原版 GachaSpawnAnimationState：Execute 判定时间轴将到末尾（减去 deltaTime）即 NextState；
                // Click 停掉音效并 NextState。两者都在同一帧隐藏开场、开始揭卡，否则白闪之后会露出一帧 3D 场景。
                while (!skipPressed && !finishRequested)
                {
                    if (TakeClick())
                    {
                        Audio.StopSe();
                        Debug.Log("GACHA_SPAWN_CLICK time=" + director.time.ToString("F3"));
                        yield break;
                    }
                    bool next = false;
                    state.Execute(() => next = true, Audio.PlaySe);
                    if (next)
                    {
                        double end = director.duration - director.GetComponent<CP.Timeline.LoopWaitTimeline>().TriggerInvokedOffesetTime;
                        Debug.Log("GACHA_INTRO_END time=" + director.time.ToString("F3") + " step=" + Time.deltaTime.ToString("F3") + " end=" + end.ToString("F3"));
                        yield break;
                    }
                    yield return null;
                }
            }
            else
            {
                // 原版 GachaDisplayState：Execute 在时间轴停止后 NextState；
                // Click 在末尾展示段（duration - WaitTime）之前跳到该段并立即求值，已在该段则 NextState。
                while (!skipPressed && !finishRequested)
                {
                    if (TakeClick())
                    {
                        if (director.time < director.duration - CardEndWaitSeconds)
                        {
                            director.time = director.duration - CardEndWaitSeconds;
                            director.Evaluate();
                            Debug.Log("GACHA_DISPLAY_CLICK jump");
                        }
                        else
                        {
                            Debug.Log("GACHA_DISPLAY_CLICK next");
                            yield break;
                        }
                    }
                    if (director.state != PlayState.Playing) yield break;
                    yield return null;
                }
            }
        }
        // 原版 ScreenClickArea（铺满画面）和 UIPartsSkipButton 都是 CustomButton（se: Decide，interval: Use）。
        // 按下时显示按下效果；按住移出按钮（OnPointerExit）就取消这次点击；在同一按钮上松开算一次点击：
        // CheckPointerClickAction 先过 InputManager 的 0.2 秒间隔检查，通过后 PlaySEOneShot("SE_DECIDE1")，
        // 再执行 onClick（OnClickScreenButton → currentState.Click，或 OnClickSkipButton）。
        // 跳过按钮压在 ScreenClickArea 之上，按在它上面不算点画面。
        void HandleInput()
        {
            if (studioActive) return;
            Vector2 point = Input.mousePosition;
            if (!stageShown)
            {
                if (ResultShown) resultScreen.HandleInput(point, Input.GetMouseButtonDown(0), Input.GetMouseButtonUp(0), checkInterval, playDecideSe);
                return;
            }
            if (Input.GetMouseButtonDown(0))
            {
                pressTarget = skipButton.Contains(point) ? PressTarget.Skip : PressTarget.Screen;
                if (pressTarget == PressTarget.Skip) skipButton.Press();
            }
            if (pressTarget == PressTarget.Skip && !skipButton.Contains(point))
            {
                skipButton.Release();
                pressTarget = PressTarget.None;
            }
            if (Input.GetMouseButtonUp(0) && pressTarget != PressTarget.None)
            {
                var target = pressTarget;
                pressTarget = PressTarget.None;
                if (target == PressTarget.Skip) skipButton.Release();
                if (!IntervalBlocked())
                {
                    playDecideSe();
                    if (target == PressTarget.Skip) Skip();
                    else clickRequested = true;
                }
            }
            // 原版 ScreenLayerGachaAnimation.Update：按 Esc 直接调 OnClickSkipButton。
            if (Input.GetKeyDown(KeyCode.Escape)) Skip();
        }
        // 原版 InputManager.CheckAndResetIntervalTime（IntervalUseType.Use）：距上次点击不足 0.2 秒则忽略。
        bool IntervalBlocked()
        {
            if (Time.realtimeSinceStartup - intervalStartTime < 0.2f) return true;
            intervalStartTime = Time.realtimeSinceStartup;
            return false;
        }
        void ShowStage(bool shown)
        {
            stageShown = shown;
            skipButton.gameObject.SetActive(shown);
            if (shown) return;
            tapToStart.SetActive(false);
            pressTarget = PressTarget.None;
            clickRequested = false;
        }
        bool TakeClick()
        {
            bool click = clickRequested;
            clickRequested = false;
            return click;
        }
        // 原版 ScreenLayerGachaAnimation/ComponentRoot/SafeArea 下的两个界面元素，按原版顺序先跳过按钮、后 TapToStart。
        // TapToStart：1920×1080 画布底部居中上移 200，486×56 的 txt_taptostart，带 TweenAlpha。
        // 贴图都从原版图集（GachaAtlas、CommonAtlas）按精灵矩形裁出。
        void CreateStageUi()
        {
            var canvas = new GameObject("GachaStageCanvas", typeof(Canvas), typeof(CanvasScaler)).GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 100;
            var scaler = canvas.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0;
            DontDestroyOnLoad(canvas.gameObject);
            skipButton = GachaSkipButton.Create(canvas.transform);
            skipButton.gameObject.SetActive(false);
            tapToStart = new GameObject("TapToStart", typeof(RectTransform), typeof(RawImage));
            var rect = (RectTransform)tapToStart.transform;
            rect.SetParent(canvas.transform, false);
            rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.anchoredPosition = new Vector2(0, 200);
            rect.sizeDelta = new Vector2(486, 56);
            var image = tapToStart.GetComponent<RawImage>();
            image.texture = Resources.Load<Texture2D>("GachaTapToStart");
            image.raycastTarget = false;
            tapToStart.AddComponent<GachaTapToStartTween>();
            tapToStart.SetActive(false);
            resultScreen = GachaResultScreen.Create(tmpFont);
            resultScreen.ButtonClicked += OnResultButtonClicked;
            checkInterval = IntervalBlocked;
            playDecideSe = () => Audio.PlaySe("SE_DECIDE1");
        }
        // 播放中（含下载卡牌时）请求跳过，演出在下一帧停到结束画面。
        // 原版 OnClickSkipButton：PlaySEOneShot("SE_DECIDE1")，隐藏 TapToStart，triggerSkip，StopSEAll，NextState。
        // 顺序照原版：确认音刚开始就被 StopSEAll 停掉，原版也是如此。下载卡牌期间按下时，开场开始前就进入跳过模式。
        public void Skip()
        {
            if (!busy) return;
            Audio.PlaySe("SE_DECIDE1");
            tapToStart.SetActive(false);
            triggerSkip = true;
            Audio.StopSe();
            skipPressed = true;
            Debug.Log("GACHA_SKIP");
        }
        // 宿主专用：立即结束演出、收起结算画面或退出 360° 动态检视。
        public void Finish()
        {
            if (studioActive) { ExitStudioPreview(returnToIdle: true); return; }
            if (busy) finishRequested = true;
            else if (ResultShown) resultScreen.Hide();
        }
        // 原版 GachaDisplayState.IsEnableSkip。
        static bool IsEnableSkip(GachaCard card) => !(GachaCard.IsTopRarity(card.Rarity) || (card.Rarity == GachaRarity.Rarity3 && NewCard));
        static void SetCameras(GameObject root, bool enabled)
        {
            foreach (var post in root.GetComponentsInChildren<Sekai.Core.Graphics.PostEffectV2>(true)) post.enabled = enabled;
            foreach (var camera in root.GetComponentsInChildren<Camera>(true)) camera.enabled = enabled;
        }

        void OnDestroy()
        {
            if (resultScreen)
            {
                resultScreen.ButtonClicked -= OnResultButtonClicked;
                Destroy(resultScreen.gameObject);
            }
            if (main) foreach (var director in main.GetComponentsInChildren<PlayableDirector>(true)) director.Stop();
            foreach (var effect in effects) if (effect) foreach (var director in effect.GetComponentsInChildren<PlayableDirector>(true)) director.Stop();
            if (main) Destroy(main);
            foreach (var effect in effects) if (effect) Destroy(effect);
            costumeLoader?.Dispose();
            foreach (string id in cards.Keys.ToArray()) ReleaseCard(id);
            if (Instance == this) Instance = null;
        }
    }
}
