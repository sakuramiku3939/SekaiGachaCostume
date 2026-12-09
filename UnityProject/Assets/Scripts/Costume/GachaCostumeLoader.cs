using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Sekai;
using Sekai.Core;
using Sekai.Live;
using Sekai.Scripts.Live.Common;
using UTJ;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Networking;
using UnityEngine.Playables;
using UnityEngine.Timeline;

namespace SekaiGacha
{
    // 宿主通过 sekai-gacha:costume 传入的换装配置（同时支持 Route A 规范 GLB 与旧版 AssetBundle URL）。
    public sealed class GachaCostumeSpec
    {
        public string Mode = "bundle";
        public int CharacterId = 21;
        public string Unit = "piapro";
        public float HeightMeters = 1.58f;
        public Color[] SkinColors;
        public string FaceId = "";
        public string DonorFaceId = "";
        public string AccessoryPart = "Head";
        // Legacy Route B AssetBundle URLs
        public string BodyUrl = "";
        public string BodyColorUrl = "";
        public string FaceUrl = "";
        public string AccessoryUrl = "";
        public string AccessoryColorUrl = "";
        public string DonorHairUrl = "";
        public string HairFitDeltaUrl = "";
        public string DonorHairPosXMainUrl = "";
        public string DonorHairPosXShadowUrl = "";
        public string IdleMotionUrl = "";
        // Canonical Route A storage.pjsk.moe GLB + PNG + components.json + inline browser hair-swap overrides
        public GachaCanonicalPartSpec CanonicalBody;
        public GachaColorUrlsSpec BodyColorUrls;
        public GachaCanonicalPartSpec CanonicalFace;
        public GachaCanonicalPartSpec CanonicalAccessory;
        public GachaColorUrlsSpec AccessoryColorUrls;
        public string OptionalTransformUrl = "";
        public GachaCanonicalPartSpec CanonicalDonorHair;
        public string FitDeltaBase64 = "";
        public string HairMainDataUrl = "";
        public string HairShadowDataUrl = "";
        public string HairPosXMainDataUrl = "";
        public string HairPosXShadowDataUrl = "";
        public string FaceMainDataUrl = "";
        public string FaceShadowDataUrl = "";
        public bool StripExtraCurves = true;
        public bool StripDonorAcc = true;
        public GachaHairTweaks HairTweaks = GachaHairTweaks.Default;

        public bool IsCanonical => string.Equals(Mode, "canonical", StringComparison.OrdinalIgnoreCase);

        public bool IsValid => IsCanonical
            ? (CanonicalBody != null && CanonicalBody.IsValid && CanonicalFace != null && CanonicalFace.IsValid)
            : (!string.IsNullOrEmpty(BodyUrl) && !string.IsNullOrEmpty(FaceUrl));

        public bool HasDonorHair => IsCanonical
            ? (CanonicalDonorHair != null && CanonicalDonorHair.IsValid)
            : !string.IsNullOrEmpty(DonorHairUrl);

        static string FastFingerprint(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            uint hash = 2166136261u;
            for (int i = 0; i < value.Length; i++)
            {
                hash ^= value[i];
                hash *= 16777619u;
            }
            return value.Length + ":" + hash.ToString("x8");
        }

        public string BundleCacheKey => IsCanonical
            ? string.Join("|",
                "canonical",
                CanonicalBody != null ? CanonicalBody.CacheKey() : "",
                BodyColorUrls != null ? BodyColorUrls.CacheKey() : "",
                CanonicalFace != null ? CanonicalFace.CacheKey() : "",
                CanonicalAccessory != null ? CanonicalAccessory.CacheKey() : "",
                AccessoryColorUrls != null ? AccessoryColorUrls.CacheKey() : "",
                OptionalTransformUrl ?? "",
                CanonicalDonorHair != null ? CanonicalDonorHair.CacheKey() : "",
                FastFingerprint(FitDeltaBase64),
                FastFingerprint(HairMainDataUrl),
                FastFingerprint(HairShadowDataUrl),
                FastFingerprint(HairPosXMainDataUrl),
                FastFingerprint(HairPosXShadowDataUrl),
                FastFingerprint(FaceMainDataUrl),
                FastFingerprint(FaceShadowDataUrl))
            : string.Join("|",
                "bundle",
                BodyUrl ?? "",
                BodyColorUrl ?? "",
                FaceUrl ?? "",
                AccessoryUrl ?? "",
                AccessoryColorUrl ?? "",
                DonorHairUrl ?? "",
                HairFitDeltaUrl ?? "",
                DonorHairPosXMainUrl ?? "",
                DonorHairPosXShadowUrl ?? "",
                IdleMotionUrl ?? "");

        public string SpecKey =>
            $"{Mode}|{CharacterId}|{Unit}|{HeightMeters:F4}|{FaceId}|{DonorFaceId}|{AccessoryPart}|{StripExtraCurves}|{StripDonorAcc}|{BundleCacheKey}|" +
            (SkinColors != null && SkinColors.Length >= 3
                ? $"{UnityEngine.ColorUtility.ToHtmlStringRGB(SkinColors[0])},{UnityEngine.ColorUtility.ToHtmlStringRGB(SkinColors[1])},{UnityEngine.ColorUtility.ToHtmlStringRGB(SkinColors[2])}"
                : "default");
    }

    // 负责按需加载 3D 服装（支持 Route A 公开存储桶 GLB+components.json 直读与旧版 WebGL AssetBundle），
    // 按官方 ModelUtility 流程拼装并替换 MainTimeline 角色。
    public sealed class GachaCostumeLoader : IDisposable
    {
        static readonly Color[] DefaultSkinColors =
        {
            new Color32(254, 246, 236, 255),
            new Color32(228, 197, 204, 255),
            new Color32(204, 152, 163, 255),
        };

        readonly GachaResources defaultResources;
        string loadedBundleKey;
        bool loadedIsCanonical;
        // Route B AssetBundles
        AssetBundle bodyBundle;
        AssetBundle bodyColorBundle;
        AssetBundle faceBundle;
        AssetBundle accessoryBundle;
        AssetBundle accessoryColorBundle;
        AssetBundle donorHairBundle;
        AssetBundle idleMotionBundle;
        // Route A Canonical runtime assets
        GameObject canonicalHolder;
        GachaCanonicalAsset canonicalBody;
        GachaCanonicalColorSet canonicalBodyColors;
        GachaCanonicalAsset canonicalFace;
        GachaCanonicalAsset canonicalAccessory;
        GachaCanonicalColorSet canonicalAccessoryColors;
        GachaOptionalTransformDoc canonicalOptionalTransform;
        GachaCanonicalAsset canonicalDonorHair;
        Texture2D canonicalHairMainTex;
        Texture2D canonicalHairShadowTex;
        Texture2D canonicalFaceMainTex;
        Texture2D canonicalFaceShadowTex;
        // Shared hair-swap runtime overrides
        byte[] hairFitDeltaBytes;
        Texture2D donorHairPosXMainTex;
        Texture2D donorHairPosXShadowTex;

        readonly List<Material> runtimeClonedMaterials = new List<Material>();

        public GachaCostumeLoader(GachaResources resources = null)
        {
            defaultResources = resources;
        }

        public string LastError { get; private set; }
        public GachaHairSwapRuntime ActiveHairRuntime { get; private set; }
        public AssetBundle IdleMotionBundle => idleMotionBundle;

        public bool IsLoadedFor(GachaCostumeSpec spec)
        {
            if (spec == null || !spec.IsValid || loadedBundleKey != spec.BundleCacheKey || loadedIsCanonical != spec.IsCanonical)
                return false;
            if (spec.IsCanonical)
            {
                if (canonicalBody == null || canonicalBody.TemplateRoot == null || canonicalFace == null || canonicalFace.TemplateRoot == null)
                    return false;
                if (spec.HasDonorHair && (canonicalDonorHair == null || canonicalDonorHair.TemplateRoot == null))
                    return false;
                return true;
            }
            if (bodyBundle == null || faceBundle == null)
                return false;
            if (spec.HasDonorHair && donorHairBundle == null)
                return false;
            return true;
        }

        public bool ApplyHairTweaks(GachaHairTweaks tweaks)
        {
            if (ActiveHairRuntime == null) return false;
            ActiveHairRuntime.ApplyTweaks(tweaks);
            return true;
        }

        public void UnloadBundles()
        {
            loadedBundleKey = null;
            loadedIsCanonical = false;
            UnloadSingle(ref bodyBundle);
            UnloadSingle(ref bodyColorBundle);
            UnloadSingle(ref faceBundle);
            UnloadSingle(ref accessoryBundle);
            UnloadSingle(ref accessoryColorBundle);
            UnloadSingle(ref donorHairBundle);
            UnloadSingle(ref idleMotionBundle);
            DisposeCanonical(ref canonicalBody);
            DisposeColorSet(ref canonicalBodyColors);
            DisposeCanonical(ref canonicalFace);
            DisposeCanonical(ref canonicalAccessory);
            DisposeColorSet(ref canonicalAccessoryColors);
            canonicalOptionalTransform = null;
            DisposeCanonical(ref canonicalDonorHair);
            DestroyTexture(ref canonicalHairMainTex);
            DestroyTexture(ref canonicalHairShadowTex);
            DestroyTexture(ref canonicalFaceMainTex);
            DestroyTexture(ref canonicalFaceShadowTex);
            if (canonicalHolder != null)
            {
                UnityEngine.Object.Destroy(canonicalHolder);
                canonicalHolder = null;
            }
            hairFitDeltaBytes = null;
            DestroyTexture(ref donorHairPosXMainTex);
            DestroyTexture(ref donorHairPosXShadowTex);
        }

        static void DisposeCanonical(ref GachaCanonicalAsset asset)
        {
            if (asset != null)
            {
                asset.Dispose();
                asset = null;
            }
        }

        static void DisposeColorSet(ref GachaCanonicalColorSet set)
        {
            if (set != null)
            {
                set.Dispose();
                set = null;
            }
        }

        static void DestroyTexture(ref Texture2D tex)
        {
            if (tex != null)
            {
                UnityEngine.Object.Destroy(tex);
                tex = null;
            }
        }

        public void ReleaseRuntimeMaterials()
        {
            for (int i = 0; i < runtimeClonedMaterials.Count; i++)
            {
                if (runtimeClonedMaterials[i]) UnityEngine.Object.Destroy(runtimeClonedMaterials[i]);
            }
            runtimeClonedMaterials.Clear();
        }

        public void Dispose()
        {
            ReleaseRuntimeMaterials();
            UnloadBundles();
        }

        static void UnloadSingle(ref AssetBundle bundle)
        {
            if (bundle != null)
            {
                bundle.Unload(true);
                bundle = null;
            }
        }

        public IEnumerator EnsureLoaded(GachaCostumeSpec spec, GachaResources resources = null)
        {
            LastError = null;
            if (spec == null || !spec.IsValid)
            {
                UnloadBundles();
                yield break;
            }
            if (IsLoadedFor(spec))
            {
                yield break;
            }

            UnloadBundles();
            if (spec.IsCanonical)
            {
                yield return EnsureLoadedCanonical(spec, resources ?? defaultResources);
                yield break;
            }
            Debug.Log("GACHA_COSTUME_LOAD_START char=" + spec.CharacterId + " unit=" + spec.Unit);

            AssetBundle loadedBody = null, loadedBodyColor = null, loadedFace = null, loadedAcc = null, loadedAccColor = null, loadedDonorHair = null, loadedIdleMotion = null;
            byte[] loadedFitDelta = null;
            Texture2D loadedPosXMain = null, loadedPosXShadow = null;

            yield return DownloadBundle(spec.BodyUrl, "body", b => loadedBody = b);
            if (loadedBody == null) { LastError = LastError ?? "body bundle 加载失败"; CleanupTemp(loadedBody, loadedBodyColor, loadedFace, loadedAcc, loadedAccColor, loadedDonorHair, loadedIdleMotion); yield break; }

            if (!string.IsNullOrEmpty(spec.BodyColorUrl))
                yield return DownloadBundle(spec.BodyColorUrl, "bodyColor", b => loadedBodyColor = b);

            yield return DownloadBundle(spec.FaceUrl, "face", b => loadedFace = b);
            if (loadedFace == null) { LastError = LastError ?? "face bundle 加载失败"; CleanupTemp(loadedBody, loadedBodyColor, loadedFace, loadedAcc, loadedAccColor, loadedDonorHair, loadedIdleMotion); yield break; }

            if (!string.IsNullOrEmpty(spec.AccessoryUrl))
            {
                yield return DownloadBundle(spec.AccessoryUrl, "accessory", b => loadedAcc = b);
                if (loadedAcc != null && !string.IsNullOrEmpty(spec.AccessoryColorUrl))
                    yield return DownloadBundle(spec.AccessoryColorUrl, "accessoryColor", b => loadedAccColor = b);
            }

            if (spec.HasDonorHair)
            {
                yield return DownloadBundle(spec.DonorHairUrl, "donorHair", b => loadedDonorHair = b);
                if (loadedDonorHair == null)
                {
                    LastError = LastError ?? "donorHair bundle 加载失败";
                    CleanupTemp(loadedBody, loadedBodyColor, loadedFace, loadedAcc, loadedAccColor, loadedDonorHair, loadedIdleMotion);
                    yield break;
                }
                if (!string.IsNullOrEmpty(spec.HairFitDeltaUrl))
                    yield return DownloadBytes(spec.HairFitDeltaUrl, "hairFitDelta", d => loadedFitDelta = d);
                if (!string.IsNullOrEmpty(spec.DonorHairPosXMainUrl))
                    yield return DownloadPngTexture(spec.DonorHairPosXMainUrl, "donorHairPosXMain", t => loadedPosXMain = t);
                if (!string.IsNullOrEmpty(spec.DonorHairPosXShadowUrl))
                    yield return DownloadPngTexture(spec.DonorHairPosXShadowUrl, "donorHairPosXShadow", t => loadedPosXShadow = t);
            }

            if (!string.IsNullOrEmpty(spec.IdleMotionUrl))
            {
                string prevErr = LastError;
                yield return DownloadBundle(spec.IdleMotionUrl, "idleMotion", b => loadedIdleMotion = b);
                if (loadedIdleMotion == null)
                {
                    Debug.LogWarning("GACHA_IDLE_MOTION_OPTIONAL_FAIL " + LastError);
                    LastError = prevErr;
                }
            }

            bodyBundle = loadedBody;
            bodyColorBundle = loadedBodyColor;
            faceBundle = loadedFace;
            accessoryBundle = loadedAcc;
            accessoryColorBundle = loadedAccColor;
            donorHairBundle = loadedDonorHair;
            idleMotionBundle = loadedIdleMotion;
            hairFitDeltaBytes = loadedFitDelta;
            donorHairPosXMainTex = loadedPosXMain;
            donorHairPosXShadowTex = loadedPosXShadow;
            loadedBundleKey = spec.BundleCacheKey;
            loadedIsCanonical = false;
            Debug.Log("GACHA_COSTUME_LOAD_OK char=" + spec.CharacterId + " acc=" + (accessoryBundle != null) + " donorHair=" + (donorHairBundle != null) + " idleMotion=" + (idleMotionBundle != null));
        }

        IEnumerator EnsureLoadedCanonical(GachaCostumeSpec spec, GachaResources resources)
        {
            Debug.Log("GACHA_CANONICAL_LOAD_START char=" + spec.CharacterId + " unit=" + spec.Unit);

            var holder = new GameObject("__CanonicalTemplates__");
            holder.SetActive(false);

            GachaCanonicalAsset loadedBody = null, loadedFace = null, loadedAcc = null, loadedDonor = null;
            GachaCanonicalColorSet loadedBodyColors = null, loadedAccColors = null;
            GachaOptionalTransformDoc loadedOptTransform = null;
            string partErr = null;

            yield return GachaCanonicalGlbLoader.LoadPart(spec.CanonicalBody, "body", holder.transform, resources, a => loadedBody = a, e => partErr = e);
            if (loadedBody == null)
            {
                LastError = partErr ?? "canonical body 加载失败";
                CleanupCanonicalTemp(holder, loadedBody, loadedFace, loadedAcc, loadedDonor, loadedBodyColors, loadedAccColors);
                yield break;
            }

            if (spec.BodyColorUrls != null && spec.BodyColorUrls.Any)
            {
                yield return GachaCanonicalGlbLoader.LoadColorUrls(spec.BodyColorUrls, "bodyColor", c => loadedBodyColors = c);
            }

            yield return GachaCanonicalGlbLoader.LoadPart(spec.CanonicalFace, "face", holder.transform, resources, a => loadedFace = a, e => partErr = e);
            if (loadedFace == null)
            {
                LastError = partErr ?? "canonical face 加载失败";
                CleanupCanonicalTemp(holder, loadedBody, loadedFace, loadedAcc, loadedDonor, loadedBodyColors, loadedAccColors);
                yield break;
            }

            if (spec.CanonicalAccessory != null && spec.CanonicalAccessory.IsValid)
            {
                yield return GachaCanonicalGlbLoader.LoadPart(spec.CanonicalAccessory, "accessory", holder.transform, resources, a => loadedAcc = a, e => Debug.LogWarning("GACHA_CANONICAL_ACC_WARN " + e));
                if (loadedAcc != null && spec.AccessoryColorUrls != null && spec.AccessoryColorUrls.Any)
                {
                    yield return GachaCanonicalGlbLoader.LoadColorUrls(spec.AccessoryColorUrls, "accColor", c => loadedAccColors = c);
                }
                if (loadedAcc != null && !string.IsNullOrEmpty(spec.OptionalTransformUrl))
                {
                    yield return GachaCanonicalGlbLoader.LoadOptionalTransform(spec.OptionalTransformUrl, doc => loadedOptTransform = doc);
                }
            }

            byte[] loadedFitDelta = null;
            Texture2D loadedHairMain = null, loadedHairShadow = null, loadedPosXMain = null, loadedPosXShadow = null, loadedFaceMain = null, loadedFaceShadow = null;

            if (spec.HasDonorHair)
            {
                yield return GachaCanonicalGlbLoader.LoadPart(spec.CanonicalDonorHair, "donorHair", holder.transform, resources, a => loadedDonor = a, e => partErr = e);
                if (loadedDonor == null)
                {
                    LastError = partErr ?? "canonical donorHair 加载失败";
                    CleanupCanonicalTemp(holder, loadedBody, loadedFace, loadedAcc, loadedDonor, loadedBodyColors, loadedAccColors);
                    yield break;
                }
                loadedFitDelta = GachaCanonicalGlbLoader.DecodeBase64Bytes(spec.FitDeltaBase64);
                loadedHairMain = GachaCanonicalGlbLoader.DecodeDataUrlTexture(spec.HairMainDataUrl, "canonicalHairMain", linear: false);
                loadedHairShadow = GachaCanonicalGlbLoader.DecodeDataUrlTexture(spec.HairShadowDataUrl, "canonicalHairShadow", linear: false);
                loadedPosXMain = GachaCanonicalGlbLoader.DecodeDataUrlTexture(spec.HairPosXMainDataUrl, "canonicalHairPosXMain", linear: false);
                loadedPosXShadow = GachaCanonicalGlbLoader.DecodeDataUrlTexture(spec.HairPosXShadowDataUrl, "canonicalHairPosXShadow", linear: false);
                loadedFaceMain = GachaCanonicalGlbLoader.DecodeDataUrlTexture(spec.FaceMainDataUrl, "canonicalFaceMain", linear: false);
                loadedFaceShadow = GachaCanonicalGlbLoader.DecodeDataUrlTexture(spec.FaceShadowDataUrl, "canonicalFaceShadow", linear: false);
            }

            canonicalHolder = holder;
            canonicalBody = loadedBody;
            canonicalBodyColors = loadedBodyColors;
            canonicalFace = loadedFace;
            canonicalAccessory = loadedAcc;
            canonicalAccessoryColors = loadedAccColors;
            canonicalOptionalTransform = loadedOptTransform;
            canonicalDonorHair = loadedDonor;
            hairFitDeltaBytes = loadedFitDelta;
            canonicalHairMainTex = loadedHairMain;
            canonicalHairShadowTex = loadedHairShadow;
            donorHairPosXMainTex = loadedPosXMain;
            donorHairPosXShadowTex = loadedPosXShadow;
            canonicalFaceMainTex = loadedFaceMain;
            canonicalFaceShadowTex = loadedFaceShadow;
            loadedBundleKey = spec.BundleCacheKey;
            loadedIsCanonical = true;
            Debug.Log("GACHA_CANONICAL_LOAD_OK char=" + spec.CharacterId + " acc=" + (canonicalAccessory != null) + " donorHair=" + (canonicalDonorHair != null) + " optTransform=" + (canonicalOptionalTransform != null));
        }

        static void CleanupCanonicalTemp(
            GameObject holder,
            GachaCanonicalAsset body,
            GachaCanonicalAsset face,
            GachaCanonicalAsset acc,
            GachaCanonicalAsset donor,
            GachaCanonicalColorSet bodyColors,
            GachaCanonicalColorSet accColors)
        {
            body?.Dispose();
            face?.Dispose();
            acc?.Dispose();
            donor?.Dispose();
            bodyColors?.Dispose();
            accColors?.Dispose();
            if (holder != null) UnityEngine.Object.Destroy(holder);
        }

        IEnumerator DownloadBytes(string url, string label, Action<byte[]> onLoaded)
        {
            if (string.IsNullOrEmpty(url)) { onLoaded(null); yield break; }
            using (var req = UnityWebRequest.Get(url))
            {
                req.timeout = 120;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogWarning($"GACHA_COSTUME_BYTES_ERR part={label} code={req.responseCode} err={req.error}");
                    onLoaded(null);
                    yield break;
                }
                byte[] data = req.downloadHandler.data;
                Debug.Log($"GACHA_COSTUME_BYTES_OK part={label} bytes={(data != null ? data.Length : 0)}");
                onLoaded(data);
            }
        }

        IEnumerator DownloadPngTexture(string url, string label, Action<Texture2D> onLoaded)
        {
            if (string.IsNullOrEmpty(url)) { onLoaded(null); yield break; }
            using (var req = UnityWebRequest.Get(url))
            {
                req.timeout = 120;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogWarning($"GACHA_COSTUME_TEX_ERR part={label} code={req.responseCode} err={req.error}");
                    onLoaded(null);
                    yield break;
                }
                byte[] data = req.downloadHandler.data;
                if (data == null || data.Length == 0)
                {
                    onLoaded(null);
                    yield break;
                }
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, false);
                tex.name = label;
                if (!ImageConversion.LoadImage(tex, data, false))
                {
                    UnityEngine.Object.Destroy(tex);
                    Debug.LogWarning($"GACHA_COSTUME_TEX_DECODE_FAIL part={label}");
                    onLoaded(null);
                    yield break;
                }
                tex.wrapMode = TextureWrapMode.Repeat;
                tex.filterMode = FilterMode.Bilinear;
                tex.Apply(true, true);
                Debug.Log($"GACHA_COSTUME_TEX_OK part={label} size={tex.width}x{tex.height}");
                onLoaded(tex);
            }
        }

        static void CleanupTemp(params AssetBundle[] bundles)
        {
            foreach (var b in bundles)
            {
                if (b != null) b.Unload(true);
            }
        }

        IEnumerator DownloadBundle(string url, string label, Action<AssetBundle> onLoaded)
        {
            if (string.IsNullOrEmpty(url)) { onLoaded(null); yield break; }

            for (int attempt = 0; attempt < 2; attempt++)
            {
                string reqUrl = url;
                if (attempt == 1)
                {
                    if (url.IndexOf("stamp=1", StringComparison.OrdinalIgnoreCase) >= 0) break;
                    reqUrl = url + (url.Contains("?") ? "&stamp=1" : "?stamp=1");
                    Debug.LogWarning("GACHA_COSTUME_RETRY_STAMP part=" + label + " url=" + reqUrl);
                }

                using (var req = UnityWebRequest.Get(reqUrl))
                {
                    req.timeout = 180;
                    yield return req.SendWebRequest();
                    if (req.result != UnityWebRequest.Result.Success)
                    {
                        LastError = $"下载 {label} 失败: {req.responseCode} {req.error}";
                        Debug.LogError("GACHA_COSTUME_HTTP_ERR " + LastError + " url=" + reqUrl);
                        onLoaded(null);
                        yield break;
                    }
                    byte[] bytes = req.downloadHandler.data;
                    if (bytes == null || bytes.Length == 0)
                    {
                        LastError = $"下载 {label} 为空";
                        Debug.LogError("GACHA_COSTUME_EMPTY " + label);
                        onLoaded(null);
                        yield break;
                    }
                    AssetBundle bundle = AssetBundle.LoadFromMemory(bytes);
                    if (bundle != null)
                    {
                        Debug.Log("GACHA_COSTUME_BUNDLE_OK part=" + label + " bytes=" + bytes.Length + " attempt=" + attempt);
                        onLoaded(bundle);
                        yield break;
                    }
                    LastError = $"AssetBundle.LoadFromMemory 解析 {label} 失败 ({bytes.Length} bytes)";
                    Debug.LogWarning("GACHA_COSTUME_PARSE_FAIL " + LastError);
                }
            }
            onLoaded(null);
        }

        public bool ApplyToMainTimeline(GameObject mainRoot, GachaCostumeSpec spec, GachaResources resources, bool flattenPositionOffset = true)
        {
            if (!mainRoot || !IsLoadedFor(spec) || resources == null) return false;

            ReleaseRuntimeMaterials();

            var characterContainer = mainRoot.transform.Find("Character");
            if (!characterContainer)
            {
                Debug.LogError("GACHA_COSTUME_NO_CHAR_ROOT MainTimeline 缺少 Character 节点");
                return false;
            }
            var oldBodyTransform = characterContainer.Find("body");
            if (!oldBodyTransform)
            {
                Debug.LogError("GACHA_COSTUME_NO_OLD_BODY MainTimeline/Character 缺少 body 节点");
                return false;
            }
            var oldBody = oldBodyTransform.gameObject;
            var oldAnimator = oldBody.GetComponent<Animator>();

            var bodyPrefab = spec.IsCanonical
                ? canonicalBody?.TemplateRoot
                : LoadPrefab(bodyBundle, new[] { "body" }, skipNames: new[] { "sit_body", "guitar_body" });
            var facePrefab = spec.IsCanonical
                ? canonicalFace?.TemplateRoot
                : LoadPrefab(faceBundle, new[] { "face" }, skipNames: null);
            if (!bodyPrefab || !facePrefab)
            {
                Debug.LogError("GACHA_COSTUME_MISSING_PREFAB body=" + (bodyPrefab != null) + " face=" + (facePrefab != null));
                return false;
            }

            GameObject newBody = null;
            GameObject tempFace = null;
            GameObject tempDonorFace = null;
            ActiveHairRuntime = null;
            try
            {
                newBody = UnityEngine.Object.Instantiate(bodyPrefab, characterContainer, false);
                newBody.name = "body";
                newBody.transform.localPosition = oldBodyTransform.localPosition;
                newBody.transform.localRotation = oldBodyTransform.localRotation;
                newBody.transform.localScale = oldBodyTransform.localScale;

                tempFace = UnityEngine.Object.Instantiate(facePrefab, characterContainer, false);
                tempFace.name = "__temp_face__";

                var clonedMap = new Dictionary<Material, Material>();
                CloneAndRebindMaterials(newBody, resources, clonedMap);
                CloneAndRebindMaterials(tempFace, resources, clonedMap);

                if (spec.IsCanonical && (canonicalFaceMainTex != null || canonicalFaceShadowTex != null))
                {
                    GachaCanonicalGlbLoader.ApplyTextureOverrides(
                        tempFace,
                        "Face",
                        m =>
                        {
                            string ln = (m.name ?? "").ToLowerInvariant();
                            return ln == "mtl_chr_00" || (!ln.Contains("eye") && !ln.Contains("ehl") && !ln.Contains("eyebrow") && !ln.Contains("eyelash") && !ln.Contains("hair"));
                        },
                        canonicalFaceMainTex,
                        canonicalFaceShadowTex);
                }

                var bodyRenderer = FindPrimaryBodyRenderer(newBody);
                SkinnedMeshRenderer[] faceRenderers;
                SkinnedMeshRenderer faceMain;

                bool hasDonorTemplate = spec.HasDonorHair && (spec.IsCanonical ? (canonicalDonorHair != null && canonicalDonorHair.TemplateRoot != null) : donorHairBundle != null);
                if (hasDonorTemplate)
                {
                    var donorFacePrefab = spec.IsCanonical
                        ? canonicalDonorHair.TemplateRoot
                        : LoadPrefab(donorHairBundle, new[] { "face" }, skipNames: null);
                    if (donorFacePrefab == null)
                        throw new InvalidOperationException("来源发型缺少 face prefab");

                    tempDonorFace = UnityEngine.Object.Instantiate(donorFacePrefab, characterContainer, false);
                    tempDonorFace.name = "__temp_donor_face__";
                    CloneAndRebindMaterials(tempDonorFace, resources, clonedMap);

                    if (spec.IsCanonical && (canonicalHairMainTex != null || canonicalHairShadowTex != null))
                    {
                        GachaCanonicalGlbLoader.ApplyTextureOverrides(
                            tempDonorFace,
                            "Hair",
                            null,
                            canonicalHairMainTex,
                            canonicalHairShadowTex);
                    }

                    faceRenderers = GachaHairSwapper.GraftDonorHair(
                        tempFace,
                        tempDonorFace,
                        newBody,
                        hairFitDeltaBytes,
                        donorHairPosXMainTex,
                        donorHairPosXShadowTex,
                        spec.StripDonorAcc,
                        spec.HairTweaks,
                        runtimeClonedMaterials,
                        out faceMain,
                        out var hairRuntime);
                    ActiveHairRuntime = hairRuntime;
                }
                else
                {
                    faceRenderers = tempFace.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                    faceMain = faceRenderers.FirstOrDefault(r => r.name == "Face") ?? faceRenderers.FirstOrDefault();
                }

                if (!bodyRenderer || !faceMain)
                {
                    throw new InvalidOperationException($"缺少 SkinnedMeshRenderer: body={bodyRenderer != null}, face={faceMain != null}");
                }

                // 身体染色贴图
                if (spec.IsCanonical)
                {
                    if (canonicalBodyColors != null)
                        GachaCanonicalGlbLoader.ApplyColorSet(canonicalBodyColors, new[] { (Renderer)bodyRenderer });
                }
                else if (bodyColorBundle != null)
                {
                    ApplyColorBundle(bodyColorBundle, new[] { (Renderer)bodyRenderer }, "tex_body_C", "tex_body_S", "tex_body_H");
                }

                // 官方 ModelUtility 拼装链路
                ModelCombineSetup(faceRenderers, faceMain, bodyRenderer);
                if (flattenPositionOffset)
                    FlattenPositionOffset(newBody);
                else
                    EnsurePositionOffset(newBody);
                SpringBoneSetup(newBody);
                ConstraintSetup(newBody, spec.HeightMeters);

                // 可选 head_optional 头饰
                GameObject accPrefab = spec.IsCanonical
                    ? canonicalAccessory?.TemplateRoot
                    : (accessoryBundle != null ? LoadPrefab(accessoryBundle, new[] { "optional" }, skipNames: null) : null);
                if (accPrefab != null)
                {
                    string part = string.IsNullOrEmpty(spec.AccessoryPart) ? "Head" : spec.AccessoryPart;
                    Transform attachBone = FindDeep(bodyRenderer.rootBone, part) ?? FindDeep(bodyRenderer.rootBone, "Head");
                    if (attachBone != null)
                    {
                        var accObj = UnityEngine.Object.Instantiate(accPrefab, attachBone, false);
                        CloneAndRebindMaterials(accObj, resources, clonedMap);

                        string effectiveFaceId = (spec.HasDonorHair && !string.IsNullOrEmpty(spec.DonorFaceId))
                            ? spec.DonorFaceId
                            : spec.FaceId;

                        var accCtrl = accObj.GetComponentInChildren<CharacterAccessoryTransformController>(true);
                        if (accCtrl != null)
                        {
                            accCtrl.ApplyCharacterAccessoryTransformData(effectiveFaceId);
                        }
                        else if (spec.IsCanonical && canonicalOptionalTransform != null && canonicalOptionalTransform.ApplyTo(accObj, effectiveFaceId))
                        {
                            // 已按 costume-optional-transform 文档精确落位
                        }
                        else
                        {
                            accObj.transform.localPosition = Vector3.zero;
                            accObj.transform.localEulerAngles = Vector3.zero;
                        }

                        if (ActiveHairRuntime != null)
                        {
                            ActiveHairRuntime.RegisterOptionalAccessory(accObj.transform, attachBone.name);
                        }

                        if (spec.IsCanonical)
                        {
                            if (canonicalAccessoryColors != null)
                            {
                                var accRenderers = accObj.GetComponentsInChildren<Renderer>(true);
                                GachaCanonicalGlbLoader.ApplyColorSet(canonicalAccessoryColors, accRenderers);
                            }
                        }
                        else if (accessoryColorBundle != null)
                        {
                            var accRenderers = accObj.GetComponentsInChildren<Renderer>(true);
                            ApplyColorBundle(accessoryColorBundle, accRenderers, "tex_acc_C", "tex_acc_S", "tex_acc_H");
                        }
                    }
                }

                // 清理临时 face 容器
                tempFace.SetActive(false);
                tempFace.transform.SetParent(null);
                UnityEngine.Object.Destroy(tempFace);
                tempFace = null;

                if (tempDonorFace != null)
                {
                    tempDonorFace.SetActive(false);
                    tempDonorFace.transform.SetParent(null);
                    UnityEngine.Object.Destroy(tempDonorFace);
                    tempDonorFace = null;
                }

                // 配置 CharacterModel（角色材质、肤色、眼睛/头发阴影、SpringBone、身高）
                var characterModel = newBody.GetComponent<CharacterModel>() ?? newBody.AddComponent<CharacterModel>();
                var dirLight = mainRoot.GetComponentInChildren<SekaiDirectionalLight>(true);
                var lightData = dirLight != null ? new CharacterLightData(dirLight) : null;
                var skinColors = (spec.SkinColors != null && spec.SkinColors.Length >= 3) ? spec.SkinColors : DefaultSkinColors;
                characterModel.Setup(spec.CharacterId, new CharacterSetupSignals(false), spec.HeightMeters, lightData, skinColors);
                characterModel.SetupHairShadow(true);

                // 配置 Animator，清除仅匹配原 body 骨骼的 Generic Avatar，让 Generic AnimationClip 按完整层级路径驱动新骨骼与 Face BlendShape
                var newAnimator = newBody.GetComponent<Animator>() ?? newBody.AddComponent<Animator>();
                newAnimator.avatar = null;
                newAnimator.applyRootMotion = false;
                newAnimator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                newAnimator.Rebind();

                // 绑定 MainTimeline 角色轨道并替换剥离后的动作片段
                RebindTimelineCharacterTracks(mainRoot, oldAnimator, newAnimator, spec.StripExtraCurves);

                // 卸载原版初音模型
                oldBody.SetActive(false);
                oldBody.transform.SetParent(null);
                UnityEngine.Object.Destroy(oldBody);

                Debug.Log("GACHA_COSTUME_APPLIED char=" + spec.CharacterId + " height=" + spec.HeightMeters.ToString("F2") + " strip=" + spec.StripExtraCurves);
                return true;
            }
            catch (Exception ex)
            {
                LastError = "角色拼装异常: " + ex.Message;
                Debug.LogException(ex);
                ActiveHairRuntime = null;
                if (tempDonorFace) { tempDonorFace.SetActive(false); tempDonorFace.transform.SetParent(null); UnityEngine.Object.Destroy(tempDonorFace); }
                if (tempFace) { tempFace.SetActive(false); tempFace.transform.SetParent(null); UnityEngine.Object.Destroy(tempFace); }
                if (newBody) { newBody.SetActive(false); newBody.transform.SetParent(null); UnityEngine.Object.Destroy(newBody); }
                return false;
            }
        }

        static GameObject LoadPrefab(AssetBundle bundle, string[] preferredNames, string[] skipNames)
        {
            if (bundle == null) return null;
            if (preferredNames != null)
            {
                foreach (var n in preferredNames)
                {
                    var exact = bundle.LoadAsset<GameObject>(n);
                    if (exact != null) return exact;
                }
            }
            var all = bundle.LoadAllAssets<GameObject>();
            if (all == null || all.Length == 0) return null;
            if (preferredNames != null)
            {
                foreach (var n in preferredNames)
                {
                    var match = all.FirstOrDefault(g => g != null && g.name.Equals(n, StringComparison.OrdinalIgnoreCase));
                    if (match != null) return match;
                }
            }
            var filtered = all.Where(g => g != null && (skipNames == null || !skipNames.Any(s => g.name.Equals(s, StringComparison.OrdinalIgnoreCase)))).ToArray();
            return filtered.FirstOrDefault(g => g.GetComponentInChildren<Renderer>(true) != null) ?? filtered.FirstOrDefault() ?? all[0];
        }

        static SkinnedMeshRenderer FindPrimaryBodyRenderer(GameObject bodyRoot)
        {
            var renderers = bodyRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            return renderers.FirstOrDefault(r => r.name.Equals("Body", StringComparison.OrdinalIgnoreCase)) ?? renderers.FirstOrDefault();
        }

        void CloneAndRebindMaterials(GameObject root, GachaResources resources, Dictionary<Material, Material> clonedMap)
        {
            var toonV3 = resources.FindShader("Sekai/Live/Character/Toon-v3") ?? resources.FindShader("Sekai/Live/Character/Toon");
            var eyeBase = resources.FindShader("Sekai/Live/Character/Eye-Base");
            var eyeHighlight = resources.FindShader("Sekai/Live/Character/Eye-Highlight");

            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                var shared = renderer.sharedMaterials;
                if (shared == null || shared.Length == 0) continue;
                bool changed = false;
                for (int i = 0; i < shared.Length; i++)
                {
                    var src = shared[i];
                    if (src == null) continue;
                    if (!clonedMap.TryGetValue(src, out var copy))
                    {
                        copy = new Material(src) { name = src.name };
                        RebindCharacterShader(copy, resources, toonV3, eyeBase, eyeHighlight);
                        clonedMap[src] = copy;
                        runtimeClonedMaterials.Add(copy);
                    }
                    shared[i] = copy;
                    changed = true;
                }
                if (changed) renderer.sharedMaterials = shared;
            }
        }

        static void RebindCharacterShader(Material mat, GachaResources resources, Shader toonV3, Shader eyeBase, Shader eyeHighlight)
        {
            string lower = (mat.name ?? "").ToLowerInvariant();
            if (lower.EndsWith(" (instance)")) lower = lower.Substring(0, lower.Length - " (instance)".Length);

            Shader target = null;
            if (lower.StartsWith("mtl_chr_eye_") || lower == "mtl_chr_eye")
                target = eyeBase;
            else if (lower.StartsWith("mtl_chr_ehl_") || lower == "mtl_chr_ehl")
                target = eyeHighlight;
            else if (lower.StartsWith("mtl_bdy_") || lower.StartsWith("mtl_chr_") || lower.StartsWith("mtl_acc_"))
                target = toonV3;
            else if (mat.shader != null && !string.IsNullOrEmpty(mat.shader.name) && mat.shader.name != "Hidden/InternalErrorShader")
                target = resources.FindShader(mat.shader.name) ?? toonV3;
            else
                target = toonV3;

            if (target == null)
            {
                Debug.LogWarning("GACHA_COSTUME_SHADER_MISSING mat=" + mat.name);
                return;
            }

            if (mat.shader != target)
            {
                int oldQueue = mat.renderQueue;
                string[] oldKeywords = mat.shaderKeywords;
                mat.shader = target;
                if (oldKeywords != null)
                {
                    for (int i = 0; i < oldKeywords.Length; i++)
                    {
                        if (!string.IsNullOrEmpty(oldKeywords[i])) mat.EnableKeyword(oldKeywords[i]);
                    }
                }
                if (oldQueue >= 0) mat.renderQueue = oldQueue;
            }
        }

        static void ApplyColorBundle(AssetBundle colorBundle, Renderer[] renderers, string cName, string sName, string hName)
        {
            if (colorBundle == null || renderers == null || renderers.Length == 0) return;
            var allTex = colorBundle.LoadAllAssets<Texture2D>();
            var texC = colorBundle.LoadAsset<Texture2D>(cName) ?? FindTextureBySuffix(allTex, cName, "_C");
            var texS = colorBundle.LoadAsset<Texture2D>(sName) ?? FindTextureBySuffix(allTex, sName, "_S");
            var texH = colorBundle.LoadAsset<Texture2D>(hName) ?? FindTextureBySuffix(allTex, hName, "_H");

            foreach (var r in renderers)
            {
                if (r == null) continue;
                var mats = r.sharedMaterials;
                if (mats == null) continue;
                for (int i = 0; i < mats.Length; i++)
                {
                    var m = mats[i];
                    if (m == null) continue;
                    if (texC != null) m.SetTexture(ShaderPropertyID.MAIN_TEX_ID, texC);
                    if (texS != null) m.SetTexture(ShaderPropertyID.SHADOW_TEX_ID, texS);
                    if (texH != null) m.SetTexture(ShaderPropertyID.VALUE_TEX_ID, texH);
                }
            }
        }

        static Texture2D FindTextureBySuffix(Texture2D[] all, string exact, string suffix)
        {
            if (all == null || all.Length == 0) return null;
            return all.FirstOrDefault(t => t != null && t.name.Equals(exact, StringComparison.OrdinalIgnoreCase))
                ?? all.FirstOrDefault(t => t != null && t.name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        }

        static void ModelCombineSetup(SkinnedMeshRenderer[] faceRenderers, SkinnedMeshRenderer faceMain, SkinnedMeshRenderer bodyRenderer)
        {
            Transform bodyNeck = FindDeep(bodyRenderer.rootBone, "Neck");
            Transform bodyHead = FindDeep(bodyRenderer.rootBone, "Head");
            Transform faceNeck = FindDeep(faceMain.rootBone, "Neck");
            Transform faceHead = FindDeep(faceMain.rootBone, "Head");
            if (bodyNeck == null || bodyHead == null || faceNeck == null || faceHead == null)
            {
                throw new InvalidOperationException($"骨骼缺失: bodyNeck={bodyNeck != null}, bodyHead={bodyHead != null}, faceNeck={faceNeck != null}, faceHead={faceHead != null}");
            }

            // 将身体 Head 下的子节点迁移到新 face Head 下
            while (bodyHead.childCount > 0)
            {
                Transform child = bodyHead.GetChild(0);
                Vector3 lp = child.localPosition;
                Vector3 le = child.localEulerAngles;
                child.SetParent(faceHead);
                child.localPosition = lp;
                child.localEulerAngles = le;
            }

            // 迁移 faceNeck 下的 *_target 节点到 bodyNeck 的父节点（Chest）
            var targets = new List<Transform>();
            for (int i = 0; i < faceNeck.childCount; i++)
            {
                Transform c = faceNeck.GetChild(i);
                if (c.name.EndsWith("_target", StringComparison.Ordinal)) targets.Add(c);
            }
            for (int i = 0; i < targets.Count; i++)
            {
                targets[i].SetParent(bodyNeck.parent);
            }

            // 将 Face / Hair 等所有面部渲染器挂到 body 根节点下
            Transform bodyMeshParent = bodyRenderer.transform.parent;
            for (int i = 0; i < faceRenderers.Length; i++)
            {
                faceRenderers[i].transform.SetParent(bodyMeshParent, false);
            }

            // 用新 faceNeck 替换 bodyNeck 挂入 Chest 下
            Transform faceRootToAttach = faceMain.rootBone != null ? faceMain.rootBone : faceNeck;
            faceRootToAttach.SetParent(bodyNeck.parent, false);
            faceNeck.localPosition = bodyNeck.localPosition;
            faceNeck.localEulerAngles = bodyNeck.localEulerAngles;
            faceHead.localPosition = bodyHead.localPosition;
            faceHead.localEulerAngles = bodyHead.localEulerAngles;

            // 重绑 bodyRenderer 蒙皮骨骼数组中的 Neck / Head
            Transform[] bones = bodyRenderer.bones;
            if (bones != null)
            {
                for (int i = 0; i < bones.Length; i++)
                {
                    if (bones[i] == null) continue;
                    if (bones[i].name == bodyNeck.name) bones[i] = faceNeck;
                    else if (bones[i].name == bodyHead.name) bones[i] = faceHead;
                }
                bodyRenderer.bones = bones;
            }

            // 卸载旧身体自带的 Neck / Head 占位骨骼
            bodyHead.SetParent(null);
            UnityEngine.Object.Destroy(bodyHead.gameObject);
            bodyNeck.SetParent(null);
            UnityEngine.Object.Destroy(bodyNeck.gameObject);

            // 统一面部渲染器 rootBone 为身体 rootBone（Position/Hip）
            for (int i = 0; i < faceRenderers.Length; i++)
            {
                faceRenderers[i].rootBone = bodyRenderer.rootBone;
            }
        }

        // 官方 characterv2 身体骨骼在 Position 下多了一层 PositionOffset（Position/PositionOffset/Hip），
        // 而原版抽卡动画曲线路径是 Position/Hip/...；把 Hip 直接挂回 Position 下（保持局部位姿），68 根核心骨骼即可 100% 命中动画轨道。
        static void FlattenPositionOffset(GameObject bodyRoot)
        {
            if (bodyRoot == null) return;
            Transform position = bodyRoot.transform.Find("Position");
            if (position == null || position.Find("Hip") != null) return;
            Transform posOffset = position.Find("PositionOffset");
            if (posOffset == null) return;
            Transform hip = posOffset.Find("Hip");
            if (hip == null) return;
            Vector3 lp = hip.localPosition;
            Quaternion lr = hip.localRotation;
            Vector3 ls = hip.localScale;
            hip.SetParent(position, false);
            hip.localPosition = lp;
            hip.localRotation = lr;
            hip.localScale = ls;
            Debug.Log("GACHA_COSTUME_FLATTENED_POSITION_OFFSET");
        }

        // 官方换装间待机动画（character/motion/costume_setting/*）绑定的骨骼路径为 Position/PositionOffset/Hip/...；
        // 对旧版无 PositionOffset 的身体补建一层 PositionOffset，确保 171 条骨骼曲线 100% 命中。
        public static void EnsurePositionOffset(GameObject bodyRoot)
        {
            if (bodyRoot == null) return;
            Transform position = bodyRoot.transform.Find("Position");
            if (position == null) return;
            Transform posOffset = position.Find("PositionOffset");
            Transform directHip = position.Find("Hip");
            if (posOffset != null)
            {
                if (directHip != null && posOffset.Find("Hip") == null)
                {
                    Vector3 lp = directHip.localPosition;
                    Quaternion lr = directHip.localRotation;
                    Vector3 ls = directHip.localScale;
                    directHip.SetParent(posOffset, false);
                    directHip.localPosition = lp;
                    directHip.localRotation = lr;
                    directHip.localScale = ls;
                }
                return;
            }
            if (directHip == null) return;
            var offsetGo = new GameObject("PositionOffset");
            Transform offsetTr = offsetGo.transform;
            offsetTr.SetParent(position, false);
            offsetTr.localPosition = Vector3.zero;
            offsetTr.localRotation = Quaternion.identity;
            offsetTr.localScale = Vector3.one;
            Vector3 hlp = directHip.localPosition;
            Quaternion hlr = directHip.localRotation;
            Vector3 hls = directHip.localScale;
            directHip.SetParent(offsetTr, false);
            directHip.localPosition = hlp;
            directHip.localRotation = hlr;
            directHip.localScale = hls;
            Debug.Log("GACHA_COSTUME_ENSURED_POSITION_OFFSET");
        }

        static void SpringBoneSetup(GameObject model)
        {
            var capsules = model.GetComponentsInChildren<SpringCapsuleCollider>(true);
            var capHip = capsules.Where(x => x.name.StartsWith("CL_Hip", StringComparison.Ordinal)).ToArray();
            var capChest = capsules.Where(x => x.name.StartsWith("CL_Chest", StringComparison.Ordinal)).ToArray();
            var capLArm = capsules.Where(x => x.name.StartsWith("CL_Left_Arm", StringComparison.Ordinal)).ToArray();
            var capRArm = capsules.Where(x => x.name.StartsWith("CL_Right_Arm", StringComparison.Ordinal)).ToArray();
            var capLElbow = capsules.Where(x => x.name.StartsWith("CL_Left_Elbow", StringComparison.Ordinal)).ToArray();
            var capRElbow = capsules.Where(x => x.name.StartsWith("CL_Right_Elbow", StringComparison.Ordinal)).ToArray();

            var spheres = model.GetComponentsInChildren<SpringSphereCollider>(true);
            var sphHip = spheres.Where(x => x.name.StartsWith("CL_Hip", StringComparison.Ordinal)).ToArray();
            var sphChest = spheres.Where(x => x.name.StartsWith("CL_Chest", StringComparison.Ordinal)).ToArray();
            var sphLArm = spheres.Where(x => x.name.StartsWith("CL_Left_Arm", StringComparison.Ordinal)).ToArray();
            var sphRArm = spheres.Where(x => x.name.StartsWith("CL_Right_Arm", StringComparison.Ordinal)).ToArray();
            var sphLElbow = spheres.Where(x => x.name.StartsWith("CL_Left_Elbow", StringComparison.Ordinal)).ToArray();
            var sphRElbow = spheres.Where(x => x.name.StartsWith("CL_Right_Elbow", StringComparison.Ordinal)).ToArray();

            foreach (var bone in model.GetComponentsInChildren<SekaiSpringBone>(true))
            {
                var caps = new List<SpringCapsuleCollider>(bone.capsuleColliders ?? Array.Empty<SpringCapsuleCollider>());
                var sphs = new List<SpringSphereCollider>(bone.sphereColliders ?? Array.Empty<SpringSphereCollider>());
                var flag = bone.colliderFlag;

                if ((flag & SekaiSpringBone.ColliderFlag.Hip) != 0) { caps.AddRange(capHip); sphs.AddRange(sphHip); }
                if ((flag & SekaiSpringBone.ColliderFlag.Chest) != 0) { caps.AddRange(capChest); sphs.AddRange(sphChest); }
                if ((flag & SekaiSpringBone.ColliderFlag.L_Arm) != 0) { caps.AddRange(capLArm); sphs.AddRange(sphLArm); }
                if ((flag & SekaiSpringBone.ColliderFlag.R_Arm) != 0) { caps.AddRange(capRArm); sphs.AddRange(sphRArm); }
                if ((flag & SekaiSpringBone.ColliderFlag.L_Elbow) != 0) { caps.AddRange(capLElbow); sphs.AddRange(sphLElbow); }
                if ((flag & SekaiSpringBone.ColliderFlag.R_Elbow) != 0) { caps.AddRange(capRElbow); sphs.AddRange(sphRElbow); }

                bone.capsuleColliders = caps.Where(c => c != null).Distinct().ToArray();
                bone.sphereColliders = sphs.Where(s => s != null).Distinct().ToArray();
            }
        }

        static void ConstraintSetup(GameObject model, float height)
        {
            var allTransforms = model.GetComponentsInChildren<Transform>(true);

            foreach (var rc in model.GetComponentsInChildren<RotationConstraint>(true))
            {
                for (int i = 0; i < rc.sourceCount; i++)
                {
                    var src = rc.GetSource(i);
                    if (src.sourceTransform == null) continue;
                    string targetName = src.sourceTransform.name;
                    var mapped = allTransforms.FirstOrDefault(t => t.name == targetName);
                    if (mapped != null)
                    {
                        src.sourceTransform = mapped;
                        rc.SetSource(i, src);
                    }
                }
            }

            foreach (var pc in model.GetComponentsInChildren<ParentConstraint>(true))
            {
                for (int i = 0; i < pc.sourceCount; i++)
                {
                    var src = pc.GetSource(i);
                    if (src.sourceTransform == null) continue;
                    string targetName = src.sourceTransform.name;
                    var mapped = allTransforms.FirstOrDefault(t => t.name == targetName);
                    if (mapped != null)
                    {
                        src.sourceTransform = mapped;
                        pc.SetSource(i, src);
                        pc.SetTranslationOffset(i, pc.GetTranslationOffset(i) * height);
                    }
                }
            }

            foreach (var ac in model.GetComponentsInChildren<AimConstraint>(true))
            {
                for (int i = 0; i < ac.sourceCount; i++)
                {
                    var src = ac.GetSource(i);
                    if (src.sourceTransform == null) continue;
                    string targetName = src.sourceTransform.name;
                    var mapped = allTransforms.FirstOrDefault(t => t.name == targetName);
                    if (mapped != null)
                    {
                        src.sourceTransform = mapped;
                        ac.SetSource(i, src);
                    }
                }
            }
        }

        static void RebindTimelineCharacterTracks(GameObject mainRoot, Animator oldAnimator, Animator newAnimator, bool stripExtraCurves)
        {
            var timelineObj = mainRoot.transform.Find("Timeline");
            if (!timelineObj) return;
            var director = timelineObj.GetComponent<PlayableDirector>();
            if (!director || !(director.playableAsset is TimelineAsset timeline)) return;

            int reboundTracks = 0;
            int swappedClips = 0;
            foreach (var track in timeline.GetOutputTracks())
            {
                if (!(track is AnimationTrack)) continue;
                var bound = director.GetGenericBinding(track);
                bool isCharTrack = (oldAnimator != null && bound == oldAnimator)
                    || (track.parent != null && track.parent.name == "Chara");
                if (!isCharTrack) continue;

                director.SetGenericBinding(track, newAnimator);
                reboundTracks++;

                if (!stripExtraCurves) continue;
                foreach (var tc in track.GetClips())
                {
                    if (tc.asset is AnimationPlayableAsset apa && apa.clip != null)
                    {
                        var stripped = Resources.Load<AnimationClip>("GachaStrippedClips/" + apa.clip.name);
                        if (stripped != null)
                        {
                            apa.clip = stripped;
                            swappedClips++;
                        }
                    }
                }
            }
            Debug.Log("GACHA_COSTUME_TIMELINE tracks=" + reboundTracks + " strippedClips=" + swappedClips);
        }

        static Transform FindDeep(Transform root, string targetName)
        {
            if (root == null || string.IsNullOrEmpty(targetName)) return null;
            if (root.name == targetName) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                var found = FindDeep(root.GetChild(i), targetName);
                if (found != null) return found;
            }
            return null;
        }
    }
}
