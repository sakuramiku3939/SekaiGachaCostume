using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using Sekai;
using Sekai.Core;
using Sekai.Rendering;
using UTJ;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Networking;
using UnityEngine.Rendering;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif

namespace SekaiGacha
{
    // Canonical Route A: 一个 `costume-model` 部件在 storage.pjsk.moe 上的直接地址集合。
    public sealed class GachaCanonicalPartSpec
    {
        public string ModelUrl = "";
        public string ComponentsUrl = "";
        public Dictionary<int, string> Textures = new Dictionary<int, string>();

        public bool IsValid => !string.IsNullOrEmpty(ModelUrl);

        public string CacheKey()
        {
            if (!IsValid) return "";
            var sb = new StringBuilder();
            sb.Append(ModelUrl).Append('|').Append(ComponentsUrl ?? "");
            if (Textures != null && Textures.Count > 0)
            {
                foreach (var kv in Textures.OrderBy(p => p.Key))
                {
                    sb.Append('|').Append(kv.Key).Append('=').Append(kv.Value ?? "");
                }
            }
            return sb.ToString();
        }
    }

    // 颜色变体贴图地址（_C / _S / _H，其中 _H 必须按线性空间解码）。
    public sealed class GachaColorUrlsSpec
    {
        public string ColorUrl = "";
        public string ShadowUrl = "";
        public string ValueUrl = "";

        public bool Any => !string.IsNullOrEmpty(ColorUrl)
            || !string.IsNullOrEmpty(ShadowUrl)
            || !string.IsNullOrEmpty(ValueUrl);

        public string CacheKey() => $"{ColorUrl ?? ""}|{ShadowUrl ?? ""}|{ValueUrl ?? ""}";
    }

    public sealed class GachaCanonicalColorSet : IDisposable
    {
        public Texture2D ColorTex;
        public Texture2D ShadowTex;
        public Texture2D ValueTex;

        public void Dispose()
        {
            DestroyTex(ref ColorTex);
            DestroyTex(ref ShadowTex);
            DestroyTex(ref ValueTex);
        }

        static void DestroyTex(ref Texture2D tex)
        {
            if (tex != null)
            {
                UnityEngine.Object.Destroy(tex);
                tex = null;
            }
        }
    }

    // 运行时从 GLB + components.json + 贴图拼装出的离线模板（挂在隐藏 inactive 容器下，供 Instantiate 复用）。
    public sealed class GachaCanonicalAsset : IDisposable
    {
        public GameObject TemplateRoot;
        public readonly List<Mesh> OwnedMeshes = new List<Mesh>();
        public readonly List<Material> OwnedMaterials = new List<Material>();
        public readonly List<Texture2D> OwnedTextures = new List<Texture2D>();

        public void Dispose()
        {
            if (TemplateRoot != null)
            {
                TemplateRoot.SetActive(false);
                TemplateRoot.transform.SetParent(null);
                UnityEngine.Object.Destroy(TemplateRoot);
                TemplateRoot = null;
            }
            for (int i = 0; i < OwnedMaterials.Count; i++)
            {
                if (OwnedMaterials[i] != null) UnityEngine.Object.Destroy(OwnedMaterials[i]);
            }
            OwnedMaterials.Clear();
            for (int i = 0; i < OwnedMeshes.Count; i++)
            {
                if (OwnedMeshes[i] != null) UnityEngine.Object.Destroy(OwnedMeshes[i]);
            }
            OwnedMeshes.Clear();
            for (int i = 0; i < OwnedTextures.Count; i++)
            {
                if (OwnedTextures[i] != null) UnityEngine.Object.Destroy(OwnedTextures[i]);
            }
            OwnedTextures.Clear();
        }
    }

    // 解析 `costume-optional-transform` 文档，按有效 faceId 对 head_optional 头饰施加精确局部位姿。
    public sealed class GachaOptionalTransformDoc
    {
        public sealed class ControllerEntry
        {
            public string NodePath = "";
            public bool Enabled = true;
            public Dictionary<string, AccessoryTransform> Transforms =
                new Dictionary<string, AccessoryTransform>(StringComparer.Ordinal);
        }

        public readonly List<ControllerEntry> Controllers = new List<ControllerEntry>();

        public static GachaOptionalTransformDoc Parse(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                var root = JObject.Parse(json);
                if (!string.Equals((string)root["format"], "costume-optional-transform", StringComparison.Ordinal))
                    return null;
                var arr = root["controllers"] as JArray;
                if (arr == null || arr.Count == 0) return null;

                var doc = new GachaOptionalTransformDoc();
                for (int i = 0; i < arr.Count; i++)
                {
                    var obj = arr[i] as JObject;
                    if (obj == null) continue;
                    var entry = new ControllerEntry
                    {
                        NodePath = (string)obj["node"] ?? "",
                        Enabled = obj["enabled"] == null || obj["enabled"].Type != JTokenType.Boolean || (bool)obj["enabled"],
                    };
                    var map = obj["transforms"] as JObject;
                    if (map != null)
                    {
                        foreach (var prop in map.Properties())
                        {
                            if (!(prop.Value is JObject tObj)) continue;
                            Vector3 pos = ReadVec3Array(tObj["pos"], Vector3.zero);
                            Vector3 rot = ReadVec3Array(tObj["rot"], Vector3.zero);
                            Vector3 scale = ReadVec3Array(tObj["scale"], Vector3.one);
                            entry.Transforms[prop.Name] = new AccessoryTransform(pos, rot, scale);
                        }
                    }
                    if (entry.Transforms.Count > 0) doc.Controllers.Add(entry);
                }
                return doc.Controllers.Count > 0 ? doc : null;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("GACHA_OPTIONAL_TRANSFORM_PARSE_ERR " + ex.Message);
                return null;
            }
        }

        public bool ApplyTo(GameObject accRoot, string faceId)
        {
            if (accRoot == null || string.IsNullOrEmpty(faceId) || Controllers.Count == 0) return false;
            bool applied = false;
            for (int i = 0; i < Controllers.Count; i++)
            {
                var c = Controllers[i];
                if (!c.Enabled) continue;
                if (!c.Transforms.TryGetValue(faceId, out var t)) continue;
                Transform target = GachaCanonicalGlbLoader.FindNodeByPath(accRoot.transform, c.NodePath);
                if (target == null) continue;
                target.localPosition = t.pos;
                target.localRotation = Quaternion.Euler(t.rot.x, t.rot.y, t.rot.z);
                target.localScale = new Vector3(Mathf.Abs(t.scale.x), Mathf.Abs(t.scale.y), Mathf.Abs(t.scale.z));
                applied = true;
            }
            return applied;
        }

        static Vector3 ReadVec3Array(JToken tok, Vector3 fallback)
        {
            if (tok is JArray arr && arr.Count >= 3)
            {
                return new Vector3((float)arr[0], (float)arr[1], (float)arr[2]);
            }
            return fallback;
        }
    }

    // 零后端 Route A 规范 GLB 加载器：
    // 直接下载 Moesekai 公开存储桶（storage.pjsk.moe）的 model.glb + texture/<n>.(png|webp) + components.json，
    // 按 sekai-exporter 坐标变换规则逆向还原 Unity 左手系 Prefab、BlendShape、Toon-v3 材质、UTJ SpringBone 与约束。
    public static class GachaCanonicalGlbLoader
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")] static extern int SekaiGachaStartUrlImageLoad(string url);
        [DllImport("__Internal")] static extern int SekaiGachaPollImageLoad(int handle, out int width, out int height, out int status, out IntPtr pixelsPtr, out int pixelsLen);
        [DllImport("__Internal")] static extern string SekaiGachaGetImageError(int handle);
        [DllImport("__Internal")] static extern void SekaiGachaReleaseImageLoad(int handle);
#endif

        const uint GlbMagic = 0x46546C67;       // "glTF"
        const uint ChunkTypeJson = 0x4E4F534A;  // "JSON"
        const uint ChunkTypeBin = 0x004E4942;   // "BIN\0"

        sealed class PendingTextureJob
        {
            public int ImageIndex;
            public string Url;
            public bool Linear;
            public TextureWrapMode WrapU = TextureWrapMode.Repeat;
            public TextureWrapMode WrapV = TextureWrapMode.Repeat;
            public FilterMode Filter = FilterMode.Bilinear;
            public string Label;
            public Texture2D Result;
            public string Error;
#if UNITY_WEBGL && !UNITY_EDITOR
            public int JsHandle;
            public bool Done;
#else
            public UnityWebRequest Request;
#endif
        }

        public static IEnumerator LoadPart(
            GachaCanonicalPartSpec spec,
            string label,
            Transform inactiveHolder,
            GachaResources resources,
            Action<GachaCanonicalAsset> onSuccess,
            Action<string> onError)
        {
            if (spec == null || !spec.IsValid)
            {
                onError?.Invoke($"规范部件 {label} 缺少 modelUrl");
                yield break;
            }

            // 第 1 阶段：并行拉取 model.glb 与可选 components.json
            byte[] glbBytes = null;
            string componentsJson = null;
            string glbErr = null;

            using (var glbReq = UnityWebRequest.Get(spec.ModelUrl))
            {
                glbReq.timeout = 120;
                UnityWebRequest compReq = !string.IsNullOrEmpty(spec.ComponentsUrl)
                    ? UnityWebRequest.Get(spec.ComponentsUrl)
                    : null;
                if (compReq != null) compReq.timeout = 120;

                try
                {
                    var glbOp = glbReq.SendWebRequest();
                    var compOp = compReq != null ? compReq.SendWebRequest() : null;
                    while (!glbOp.isDone || (compOp != null && !compOp.isDone))
                    {
                        yield return null;
                    }

                    if (glbReq.result != UnityWebRequest.Result.Success)
                    {
                        glbErr = $"下载 {label} GLB 失败: HTTP {glbReq.responseCode} {glbReq.error}";
                    }
                    else
                    {
                        glbBytes = glbReq.downloadHandler.data;
                        if (glbBytes == null || glbBytes.Length < 20)
                            glbErr = $"{label} GLB 内容为空";
                    }

                    if (compReq != null)
                    {
                        if (compReq.result == UnityWebRequest.Result.Success)
                        {
                            componentsJson = compReq.downloadHandler.text;
                        }
                        else if (compReq.responseCode != 404)
                        {
                            Debug.LogWarning($"GACHA_CANONICAL_COMP_WARN part={label} code={compReq.responseCode} err={compReq.error}");
                        }
                    }
                }
                finally
                {
                    compReq?.Dispose();
                }
            }

            if (glbErr != null)
            {
                onError?.Invoke(glbErr);
                yield break;
            }

            // 第 2 阶段：解析 GLB 头部，识别引用的贴图及线性空间标记（_ValueTex 必须 linear=true）
            if (!TrySplitGlb(glbBytes, out var gltf, out var binChunk, out int binOffset, out int binLength, out string parseErr))
            {
                onError?.Invoke($"{label} GLB 解析失败: {parseErr}");
                yield break;
            }

            var texturesArr = gltf["textures"] as JArray;
            var samplersArr = gltf["samplers"] as JArray;
            var imagesArr = gltf["images"] as JArray;
            var materialsArr = gltf["materials"] as JArray;

            var linearImages = new HashSet<int>();
            var usedImages = new HashSet<int>();
            var imageSamplerInfo = new Dictionary<int, (TextureWrapMode wu, TextureWrapMode wv, FilterMode fm)>();

            if (materialsArr != null && texturesArr != null)
            {
                for (int mi = 0; mi < materialsArr.Count; mi++)
                {
                    var matObj = materialsArr[mi] as JObject;
                    if (matObj == null) continue;
                    var unityTex = matObj["extras"]?["unity"]?["textures"] as JObject;
                    if (unityTex != null)
                    {
                        foreach (var prop in unityTex.Properties())
                        {
                            if (!(prop.Value is JObject slotObj)) continue;
                            int texIdx = ReadInt(slotObj["texture"], -1);
                            if (texIdx < 0 || texIdx >= texturesArr.Count) continue;
                            int imgIdx = ReadInt(texturesArr[texIdx]?["source"], -1);
                            if (imgIdx < 0) continue;
                            usedImages.Add(imgIdx);
                            if (string.Equals(prop.Name, "_ValueTex", StringComparison.Ordinal))
                                linearImages.Add(imgIdx);
                            RecordSampler(texturesArr[texIdx], samplersArr, imgIdx, imageSamplerInfo);
                        }
                    }
                    int baseTexIdx = ReadInt(matObj["pbrMetallicRoughness"]?["baseColorTexture"]?["index"], -1);
                    if (baseTexIdx >= 0 && baseTexIdx < texturesArr.Count)
                    {
                        int imgIdx = ReadInt(texturesArr[baseTexIdx]?["source"], -1);
                        if (imgIdx >= 0)
                        {
                            usedImages.Add(imgIdx);
                            RecordSampler(texturesArr[baseTexIdx], samplersArr, imgIdx, imageSamplerInfo);
                        }
                    }
                }
            }

            // 将 glTF images[i] 映射到 spec.Textures[n]（uri 为 "texture/<n>.png" 或直接按序号匹配）
            var texJobs = new List<PendingTextureJob>();
            if (imagesArr != null && spec.Textures != null)
            {
                foreach (int imgIdx in usedImages)
                {
                    if (imgIdx < 0 || imgIdx >= imagesArr.Count) continue;
                    string uri = (string)imagesArr[imgIdx]?["uri"] ?? "";
                    int slotNum = ParseImageUriNumber(uri, imgIdx);
                    if (!spec.Textures.TryGetValue(slotNum, out string texUrl) || string.IsNullOrEmpty(texUrl))
                    {
                        if (!spec.Textures.TryGetValue(imgIdx, out texUrl) || string.IsNullOrEmpty(texUrl))
                            continue;
                    }
                    var job = new PendingTextureJob
                    {
                        ImageIndex = imgIdx,
                        Url = texUrl,
                        Linear = linearImages.Contains(imgIdx),
                        Label = $"{label}_tex_{imgIdx}",
                    };
                    if (imageSamplerInfo.TryGetValue(imgIdx, out var smp))
                    {
                        job.WrapU = smp.wu;
                        job.WrapV = smp.wv;
                        job.Filter = smp.fm;
                    }
                    texJobs.Add(job);
                }
            }

            // 第 3 阶段：并行拉取所有引用的贴图（WebGL 走浏览器原生解码支持 PNG/WebP，编辑器走 UnityWebRequest）
            yield return RunTextureJobs(texJobs);

            var loadedTextures = new Dictionary<int, Texture2D>();
            var asset = new GachaCanonicalAsset();
            for (int i = 0; i < texJobs.Count; i++)
            {
                var job = texJobs[i];
                if (job.Result != null)
                {
                    loadedTextures[job.ImageIndex] = job.Result;
                    asset.OwnedTextures.Add(job.Result);
                }
                else if (!string.IsNullOrEmpty(job.Error))
                {
                    Debug.LogWarning($"GACHA_CANONICAL_TEX_WARN part={label} img={job.ImageIndex} err={job.Error}");
                }
            }

            // 第 4 阶段：构建 Unity 节点树、Mesh/BlendShape/Skin、Toon-v3 材质与组件
            try
            {
                BuildUnityPrefab(
                    gltf,
                    binChunk,
                    binOffset,
                    binLength,
                    loadedTextures,
                    componentsJson,
                    label,
                    inactiveHolder,
                    resources,
                    asset);
            }
            catch (Exception ex)
            {
                asset.Dispose();
                Debug.LogException(ex);
                onError?.Invoke($"构建 {label} 模型失败: {ex.Message}");
                yield break;
            }

            Debug.Log($"GACHA_CANONICAL_PART_OK part={label} meshes={asset.OwnedMeshes.Count} mats={asset.OwnedMaterials.Count} tex={asset.OwnedTextures.Count}");
            onSuccess?.Invoke(asset);
        }

        public static IEnumerator LoadColorUrls(
            GachaColorUrlsSpec spec,
            string label,
            Action<GachaCanonicalColorSet> onSuccess)
        {
            if (spec == null || !spec.Any)
            {
                onSuccess?.Invoke(null);
                yield break;
            }

            var jobs = new List<PendingTextureJob>();
            if (!string.IsNullOrEmpty(spec.ColorUrl))
                jobs.Add(new PendingTextureJob { ImageIndex = 0, Url = spec.ColorUrl, Linear = false, Label = label + "_C" });
            if (!string.IsNullOrEmpty(spec.ShadowUrl))
                jobs.Add(new PendingTextureJob { ImageIndex = 1, Url = spec.ShadowUrl, Linear = false, Label = label + "_S" });
            if (!string.IsNullOrEmpty(spec.ValueUrl))
                jobs.Add(new PendingTextureJob { ImageIndex = 2, Url = spec.ValueUrl, Linear = true, Label = label + "_H" });

            yield return RunTextureJobs(jobs);

            var set = new GachaCanonicalColorSet();
            for (int i = 0; i < jobs.Count; i++)
            {
                if (jobs[i].ImageIndex == 0) set.ColorTex = jobs[i].Result;
                else if (jobs[i].ImageIndex == 1) set.ShadowTex = jobs[i].Result;
                else if (jobs[i].ImageIndex == 2) set.ValueTex = jobs[i].Result;
            }
            if (set.ColorTex == null && set.ShadowTex == null && set.ValueTex == null)
            {
                set.Dispose();
                onSuccess?.Invoke(null);
                yield break;
            }
            onSuccess?.Invoke(set);
        }

        public static IEnumerator LoadOptionalTransform(string url, Action<GachaOptionalTransformDoc> onLoaded)
        {
            if (string.IsNullOrEmpty(url))
            {
                onLoaded?.Invoke(null);
                yield break;
            }
            using (var req = UnityWebRequest.Get(url))
            {
                req.timeout = 60;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    if (req.responseCode != 404)
                        Debug.LogWarning($"GACHA_OPTIONAL_TRANSFORM_HTTP code={req.responseCode} err={req.error}");
                    onLoaded?.Invoke(null);
                    yield break;
                }
                onLoaded?.Invoke(GachaOptionalTransformDoc.Parse(req.downloadHandler.text));
            }
        }

        public static byte[] DecodeBase64Bytes(string b64)
        {
            if (string.IsNullOrEmpty(b64)) return null;
            try
            {
                return Convert.FromBase64String(b64);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("GACHA_CANONICAL_B64_ERR " + ex.Message);
                return null;
            }
        }

        public static Texture2D DecodeDataUrlTexture(string dataUrl, string label, bool linear = false)
        {
            if (string.IsNullOrEmpty(dataUrl)) return null;
            int comma = dataUrl.IndexOf(',');
            string b64 = comma >= 0 ? dataUrl.Substring(comma + 1) : dataUrl;
            byte[] bytes = DecodeBase64Bytes(b64);
            if (bytes == null || bytes.Length == 0) return null;

            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, linear) { name = label };
            if (!ImageConversion.LoadImage(tex, bytes, false))
            {
                UnityEngine.Object.Destroy(tex);
                Debug.LogWarning("GACHA_CANONICAL_DATAURL_DECODE_FAIL " + label);
                return null;
            }
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.filterMode = FilterMode.Bilinear;
            tex.Apply(true, true);
            return tex;
        }

        public static void ApplyColorSet(GachaCanonicalColorSet colors, Renderer[] renderers)
        {
            if (colors == null || renderers == null || renderers.Length == 0) return;
            foreach (var r in renderers)
            {
                if (r == null) continue;
                var mats = r.sharedMaterials;
                if (mats == null) continue;
                for (int i = 0; i < mats.Length; i++)
                {
                    var m = mats[i];
                    if (m == null) continue;
                    // 只对本来持有 _MainTex 的材质替换颜色变体，保留透明/无贴图占位槽位。
                    if (m.HasProperty(ShaderPropertyID.MAIN_TEX_ID) && m.GetTexture(ShaderPropertyID.MAIN_TEX_ID) == null)
                        continue;
                    if (colors.ColorTex != null) m.SetTexture(ShaderPropertyID.MAIN_TEX_ID, colors.ColorTex);
                    if (colors.ShadowTex != null) m.SetTexture(ShaderPropertyID.SHADOW_TEX_ID, colors.ShadowTex);
                    if (colors.ValueTex != null) m.SetTexture(ShaderPropertyID.VALUE_TEX_ID, colors.ValueTex);
                }
            }
        }

        public static void ApplyTextureOverrides(
            GameObject root,
            string rendererNamePrefix,
            Func<Material, bool> materialPredicate,
            Texture2D mainTex,
            Texture2D shadowTex)
        {
            if (root == null || (mainTex == null && shadowTex == null)) return;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                if (!string.IsNullOrEmpty(rendererNamePrefix) &&
                    !r.name.StartsWith(rendererNamePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                var mats = r.sharedMaterials;
                if (mats == null) continue;
                for (int i = 0; i < mats.Length; i++)
                {
                    var m = mats[i];
                    if (m == null) continue;
                    if (materialPredicate != null && !materialPredicate(m)) continue;
                    if (mainTex != null) m.SetTexture(ShaderPropertyID.MAIN_TEX_ID, mainTex);
                    if (shadowTex != null) m.SetTexture(ShaderPropertyID.SHADOW_TEX_ID, shadowTex);
                }
            }
        }

        public static Transform FindNodeByPath(Transform root, string path)
        {
            if (root == null) return null;
            if (string.IsNullOrEmpty(path)) return root;
            Transform cur = root;
            var segments = path.Split('/');
            for (int s = 0; s < segments.Length; s++)
            {
                string seg = segments[s];
                if (string.IsNullOrEmpty(seg)) continue;
                Transform next = null;
                for (int i = 0; i < cur.childCount; i++)
                {
                    var child = cur.GetChild(i);
                    if (child.name == seg)
                    {
                        next = child;
                        break;
                    }
                }
                if (next == null) return null;
                cur = next;
            }
            return cur;
        }

        static IEnumerator RunTextureJobs(List<PendingTextureJob> jobs)
        {
            if (jobs == null || jobs.Count == 0) yield break;

#if UNITY_WEBGL && !UNITY_EDITOR
            for (int i = 0; i < jobs.Count; i++)
            {
                jobs[i].JsHandle = SekaiGachaStartUrlImageLoad(jobs[i].Url);
                if (jobs[i].JsHandle <= 0)
                {
                    jobs[i].Error = "js_image_loader_unavailable";
                    jobs[i].Done = true;
                }
            }
            try
            {
                while (true)
                {
                    bool anyPending = false;
                    for (int i = 0; i < jobs.Count; i++)
                    {
                        var job = jobs[i];
                        if (job.Done) continue;
                        int state = SekaiGachaPollImageLoad(
                            job.JsHandle,
                            out int width,
                            out int height,
                            out int status,
                            out IntPtr pixelsPtr,
                            out int pixelsLen);
                        if (state == 0)
                        {
                            anyPending = true;
                            continue;
                        }
                        job.Done = true;
                        if (state > 0 && pixelsPtr != IntPtr.Zero && width > 0 && height > 0 && (long)width * height * 4L == pixelsLen)
                        {
                            var tex = new Texture2D(width, height, TextureFormat.RGBA32, true, job.Linear)
                            {
                                name = job.Label,
                                wrapModeU = job.WrapU,
                                wrapModeV = job.WrapV,
                                filterMode = job.Filter,
                            };
                            try
                            {
                                tex.LoadRawTextureData(pixelsPtr, pixelsLen);
                                tex.Apply(true, true);
                                job.Result = tex;
                            }
                            catch (Exception ex)
                            {
                                UnityEngine.Object.Destroy(tex);
                                job.Error = ex.Message;
                            }
                        }
                        else
                        {
                            job.Error = SekaiGachaGetImageError(job.JsHandle);
                        }
                        SekaiGachaReleaseImageLoad(job.JsHandle);
                        job.JsHandle = 0;
                    }
                    if (!anyPending) break;
                    yield return null;
                }
            }
            finally
            {
                for (int i = 0; i < jobs.Count; i++)
                {
                    if (jobs[i].JsHandle > 0)
                    {
                        SekaiGachaReleaseImageLoad(jobs[i].JsHandle);
                        jobs[i].JsHandle = 0;
                    }
                }
            }
#else
            var ops = new UnityWebRequestAsyncOperation[jobs.Count];
            for (int i = 0; i < jobs.Count; i++)
            {
                var req = UnityWebRequest.Get(jobs[i].Url);
                req.timeout = 120;
                jobs[i].Request = req;
                ops[i] = req.SendWebRequest();
            }
            try
            {
                while (true)
                {
                    bool anyPending = false;
                    for (int i = 0; i < ops.Length; i++)
                    {
                        if (!ops[i].isDone) { anyPending = true; break; }
                    }
                    if (!anyPending) break;
                    yield return null;
                }

                for (int i = 0; i < jobs.Count; i++)
                {
                    var job = jobs[i];
                    var req = job.Request;
                    if (req.result != UnityWebRequest.Result.Success)
                    {
                        job.Error = $"HTTP {req.responseCode} {req.error}";
                        continue;
                    }
                    byte[] data = req.downloadHandler.data;
                    if (data == null || data.Length == 0)
                    {
                        job.Error = "empty_image_data";
                        continue;
                    }
                    var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, job.Linear)
                    {
                        name = job.Label,
                        wrapModeU = job.WrapU,
                        wrapModeV = job.WrapV,
                        filterMode = job.Filter,
                    };
                    if (!ImageConversion.LoadImage(tex, data, false))
                    {
                        UnityEngine.Object.Destroy(tex);
                        job.Error = "decode_failed";
                        continue;
                    }
                    tex.Apply(true, true);
                    job.Result = tex;
                }
            }
            finally
            {
                for (int i = 0; i < jobs.Count; i++)
                {
                    jobs[i].Request?.Dispose();
                    jobs[i].Request = null;
                }
            }
#endif
        }

        static bool TrySplitGlb(
            byte[] data,
            out JObject gltf,
            out byte[] binChunk,
            out int binOffset,
            out int binLength,
            out string error)
        {
            gltf = null;
            binChunk = null;
            binOffset = 0;
            binLength = 0;
            error = null;

            if (data == null || data.Length < 20)
            {
                error = "buffer_too_short";
                return false;
            }
            uint magic = BitConverter.ToUInt32(data, 0);
            uint version = BitConverter.ToUInt32(data, 4);
            uint totalLength = BitConverter.ToUInt32(data, 8);
            if (magic != GlbMagic || version != 2 || totalLength > data.Length)
            {
                error = $"invalid_header magic=0x{magic:X8} ver={version}";
                return false;
            }

            int pos = 12;
            while (pos + 8 <= (int)totalLength)
            {
                int chunkLen = (int)BitConverter.ToUInt32(data, pos);
                uint chunkType = BitConverter.ToUInt32(data, pos + 4);
                pos += 8;
                if (chunkLen < 0 || pos + chunkLen > data.Length)
                {
                    error = "chunk_out_of_bounds";
                    return false;
                }
                if (chunkType == ChunkTypeJson && gltf == null)
                {
                    string jsonText = Encoding.UTF8.GetString(data, pos, chunkLen).TrimEnd('\0', ' ');
                    try
                    {
                        gltf = JObject.Parse(jsonText);
                    }
                    catch (Exception ex)
                    {
                        error = "json_parse: " + ex.Message;
                        return false;
                    }
                }
                else if (chunkType == ChunkTypeBin && binChunk == null)
                {
                    binChunk = data;
                    binOffset = pos;
                    binLength = chunkLen;
                }
                pos += chunkLen;
            }

            if (gltf == null)
            {
                error = "missing_json_chunk";
                return false;
            }
            return true;
        }

        static void BuildUnityPrefab(
            JObject gltf,
            byte[] bin,
            int binOffset,
            int binLength,
            Dictionary<int, Texture2D> loadedTextures,
            string componentsJson,
            string label,
            Transform inactiveHolder,
            GachaResources resources,
            GachaCanonicalAsset asset)
        {
            var nodesArr = gltf["nodes"] as JArray;
            if (nodesArr == null || nodesArr.Count == 0)
                throw new InvalidOperationException("GLB 缺少 nodes");

            var meshesArr = gltf["meshes"] as JArray;
            var skinsArr = gltf["skins"] as JArray;
            var materialsArr = gltf["materials"] as JArray;
            var texturesArr = gltf["textures"] as JArray;
            var accessorsArr = gltf["accessors"] as JArray;
            var bufferViewsArr = gltf["bufferViews"] as JArray;

            // 1. 构造材质列表
            var builtMaterials = new Material[materialsArr != null ? materialsArr.Count : 0];
            var toonV3 = resources?.FindShader("Sekai/Live/Character/Toon-v3") ?? resources?.FindShader("Sekai/Live/Character/Toon") ?? Shader.Find("Sekai/Live/Character/Toon-v3");
            var eyeBase = resources?.FindShader("Sekai/Live/Character/Eye-Base") ?? Shader.Find("Sekai/Live/Character/Eye-Base");
            var eyeHighlight = resources?.FindShader("Sekai/Live/Character/Eye-Highlight") ?? Shader.Find("Sekai/Live/Character/Eye-Highlight");

            for (int mi = 0; mi < builtMaterials.Length; mi++)
            {
                var matObj = materialsArr[mi] as JObject;
                var mat = BuildMaterial(matObj, mi, texturesArr, loadedTextures, resources, toonV3, eyeBase, eyeHighlight);
                builtMaterials[mi] = mat;
                asset.OwnedMaterials.Add(mat);
            }

            // 2. 构造全部节点 GameObject 与父子层级（全部放在 inactiveHolder 下避免提前触发 Awake/Update）
            var nodeObjs = new GameObject[nodesArr.Count];
            var nodeActive = new bool[nodesArr.Count];
            for (int ni = 0; ni < nodesArr.Count; ni++)
            {
                var nObj = nodesArr[ni] as JObject;
                string nName = (string)nObj?["name"];
                if (string.IsNullOrEmpty(nName)) nName = $"node_{ni}";
                var go = new GameObject(nName);
                go.transform.SetParent(inactiveHolder, false);
                nodeObjs[ni] = go;
                nodeActive[ni] = ReadBool(nObj?["extras"]?["active"], true);
            }

            // 确定场景根节点
            int sceneIdx = ReadInt(gltf["scene"], 0);
            var scenesArr = gltf["scenes"] as JArray;
            var sceneRoots = new List<int>();
            if (scenesArr != null && sceneIdx >= 0 && sceneIdx < scenesArr.Count)
            {
                var rootsArr = scenesArr[sceneIdx]?["nodes"] as JArray;
                if (rootsArr != null)
                {
                    for (int i = 0; i < rootsArr.Count; i++)
                    {
                        int r = ReadInt(rootsArr[i], -1);
                        if (r >= 0 && r < nodeObjs.Length) sceneRoots.Add(r);
                    }
                }
            }
            if (sceneRoots.Count == 0) sceneRoots.Add(0);

            // 建立父子关系
            for (int ni = 0; ni < nodesArr.Count; ni++)
            {
                var children = nodesArr[ni]?["children"] as JArray;
                if (children == null) continue;
                var parentTr = nodeObjs[ni].transform;
                for (int ci = 0; ci < children.Count; ci++)
                {
                    int childIdx = ReadInt(children[ci], -1);
                    if (childIdx >= 0 && childIdx < nodeObjs.Length)
                    {
                        nodeObjs[childIdx].transform.SetParent(parentTr, false);
                    }
                }
            }

            GameObject templateRoot;
            if (sceneRoots.Count == 1)
            {
                templateRoot = nodeObjs[sceneRoots[0]];
            }
            else
            {
                templateRoot = new GameObject(label);
                templateRoot.transform.SetParent(inactiveHolder, false);
                for (int i = 0; i < sceneRoots.Count; i++)
                {
                    nodeObjs[sceneRoots[i]].transform.SetParent(templateRoot.transform, false);
                }
            }
            asset.TemplateRoot = templateRoot;

            // 应用每个节点的局部变换（glTF 右手系 → Unity 左手系）
            for (int ni = 0; ni < nodesArr.Count; ni++)
            {
                ApplyNodeTransform(nodeObjs[ni].transform, nodesArr[ni] as JObject);
            }

            // 3. 构建每个 mesh 节点（SkinnedMeshRenderer 或 MeshFilter + MeshRenderer）
            var meshCache = new Dictionary<int, (Mesh mesh, Material[] mats, float[] fullWeights)>();
            var meshUsedForSkin = new HashSet<int>();

            for (int ni = 0; ni < nodesArr.Count; ni++)
            {
                var nObj = nodesArr[ni] as JObject;
                if (nObj == null) continue;
                int meshIdx = ReadInt(nObj["mesh"], -1);
                if (meshIdx < 0 || meshesArr == null || meshIdx >= meshesArr.Count) continue;

                if (!meshCache.TryGetValue(meshIdx, out var built))
                {
                    built = BuildMesh(
                        meshesArr[meshIdx] as JObject,
                        meshIdx,
                        accessorsArr,
                        bufferViewsArr,
                        bin,
                        binOffset,
                        binLength,
                        builtMaterials);
                    if (built.mesh == null) continue;
                    asset.OwnedMeshes.Add(built.mesh);
                    meshCache[meshIdx] = built;
                }

                int skinIdx = ReadInt(nObj["skin"], -1);
                bool rendererEnabled = ReadBool(nObj["extras"]?["enabled"], true);
                var go = nodeObjs[ni];

                if (skinIdx >= 0 && skinsArr != null && skinIdx < skinsArr.Count)
                {
                    var skinObj = skinsArr[skinIdx] as JObject;
                    Mesh targetMesh = built.mesh;
                    if (!meshUsedForSkin.Add(meshIdx))
                    {
                        targetMesh = UnityEngine.Object.Instantiate(built.mesh);
                        targetMesh.name = built.mesh.name + "_Skin" + skinIdx;
                        asset.OwnedMeshes.Add(targetMesh);
                    }

                    var jointsArr = skinObj?["joints"] as JArray;
                    var bones = new Transform[jointsArr != null ? jointsArr.Count : 0];
                    for (int ji = 0; ji < bones.Length; ji++)
                    {
                        int jointNode = ReadInt(jointsArr[ji], -1);
                        bones[ji] = (jointNode >= 0 && jointNode < nodeObjs.Length)
                            ? nodeObjs[jointNode].transform
                            : templateRoot.transform;
                    }

                    int ibmAcc = ReadInt(skinObj?["inverseBindMatrices"], -1);
                    if (ibmAcc >= 0 && accessorsArr != null && ibmAcc < accessorsArr.Count)
                    {
                        var bindPoses = ReadAccessorMatrices(accessorsArr[ibmAcc] as JObject, bufferViewsArr, bin, binOffset, binLength);
                        if (bindPoses != null && bindPoses.Length == bones.Length)
                        {
                            targetMesh.bindposes = bindPoses;
                        }
                    }

                    var smr = go.AddComponent<SkinnedMeshRenderer>();
                    smr.sharedMesh = targetMesh;
                    smr.sharedMaterials = built.mats;
                    smr.bones = bones;
                    smr.rootBone = ResolveSkinRootBone(skinObj, nodeObjs, bones, templateRoot.transform);
                    smr.localBounds = targetMesh.bounds;
                    smr.enabled = rendererEnabled;

                    var weightsArr = nObj["weights"] as JArray;
                    if (weightsArr != null && built.fullWeights != null)
                    {
                        int nW = Mathf.Min(weightsArr.Count, targetMesh.blendShapeCount);
                        for (int wi = 0; wi < nW; wi++)
                        {
                            float fw = wi < built.fullWeights.Length ? built.fullWeights[wi] : 100f;
                            smr.SetBlendShapeWeight(wi, ReadFloat(weightsArr[wi], 0f) * fw);
                        }
                    }

                    // 补齐官方渲染组件：Face 挂 SekaiCharacterEye，Hair 挂 SekaiCharacterHair
                    AttachSekaiRenderingComponents(go, smr);
                }
                else
                {
                    var mf = go.AddComponent<MeshFilter>();
                    mf.sharedMesh = built.mesh;
                    var mr = go.AddComponent<MeshRenderer>();
                    mr.sharedMaterials = built.mats;
                    mr.enabled = rendererEnabled;
                }
            }

            // 4. 应用节点的 active 状态（放在组件挂载前或后均可；父对象已在 inactiveHolder 下）
            for (int ni = 0; ni < nodeObjs.Length; ni++)
            {
                if (!nodeActive[ni]) nodeObjs[ni].SetActive(false);
            }

            // 5. 挂载 components.json 中的 UTJ SpringBone / Collider / SpringManager 与 Unity Constraints
            if (!string.IsNullOrEmpty(componentsJson))
            {
                AttachComponentsDocument(templateRoot.transform, componentsJson);
            }
        }

        static void AttachSekaiRenderingComponents(GameObject go, SkinnedMeshRenderer smr)
        {
            if (go == null || smr == null) return;
            if (go.name.Equals("Face", StringComparison.OrdinalIgnoreCase))
            {
                // SekaiCharacterEye.Update() 要求同时具备 Eye-Base / Eye-Highlight / 含 "Eyelash" 的睫毛材质。
                var mats = smr.sharedMaterials;
                bool hasBase = false, hasHighlight = false, hasEyelash = false;
                if (mats != null)
                {
                    for (int i = 0; i < mats.Length; i++)
                    {
                        var m = mats[i];
                        if (m == null) continue;
                        if (m.name.IndexOf("eyelash", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            if (!m.name.Contains("Eyelash"))
                                m.name = m.name.Replace("eyelash", "Eyelash");
                            hasEyelash = true;
                        }
                        string sh = m.shader != null ? m.shader.name : "";
                        if (sh == "Sekai/Live/Character/Eye-Base") hasBase = true;
                        else if (sh == "Sekai/Live/Character/Eye-Highlight") hasHighlight = true;
                    }
                }
                if (hasBase && hasHighlight && hasEyelash && go.GetComponent<SekaiCharacterEye>() == null)
                {
                    go.AddComponent<SekaiCharacterEye>();
                }
            }
            else if (go.name.Equals("Hair", StringComparison.OrdinalIgnoreCase))
            {
                if (go.GetComponent<SekaiCharacterHair>() == null)
                {
                    go.AddComponent<SekaiCharacterHair>();
                }
            }
        }

        static Transform ResolveSkinRootBone(JObject skinObj, GameObject[] nodeObjs, Transform[] bones, Transform fallbackRoot)
        {
            int rootIdx = ReadInt(skinObj?["extras"]?["rootBone"], -1);
            if (rootIdx >= 0 && rootIdx < nodeObjs.Length) return nodeObjs[rootIdx].transform;
            int skelIdx = ReadInt(skinObj?["skeleton"], -1);
            if (skelIdx >= 0 && skelIdx < nodeObjs.Length) return nodeObjs[skelIdx].transform;
            return FindDeep(fallbackRoot, "Hip")
                ?? FindDeep(fallbackRoot, "Neck")
                ?? FindDeep(fallbackRoot, "Head")
                ?? (bones != null && bones.Length > 0 ? bones[0] : fallbackRoot);
        }

        static Material BuildMaterial(
            JObject matObj,
            int index,
            JArray texturesArr,
            Dictionary<int, Texture2D> loadedTextures,
            GachaResources resources,
            Shader toonV3,
            Shader eyeBase,
            Shader eyeHighlight)
        {
            string matName = (string)matObj?["name"];
            if (string.IsNullOrEmpty(matName)) matName = $"mat_{index}";

            var unity = matObj?["extras"]?["unity"] as JObject;
            string shaderName = (string)unity?["shader"] ?? "";
            Shader shader = ResolveShader(matName, shaderName, resources, toonV3, eyeBase, eyeHighlight);
            if (shader == null)
            {
                shader = Shader.Find("Unlit/Texture") ?? Shader.Find("Standard");
            }

            var mat = new Material(shader) { name = matName };

            if (unity != null)
            {
                var validKeywords = unity["keywords"]?["valid"] as JArray;
                if (validKeywords != null)
                {
                    for (int i = 0; i < validKeywords.Count; i++)
                    {
                        string kw = (string)validKeywords[i];
                        if (!string.IsNullOrEmpty(kw)) mat.EnableKeyword(kw);
                    }
                }

                var floatsObj = unity["floats"] as JObject;
                if (floatsObj != null)
                {
                    foreach (var prop in floatsObj.Properties())
                    {
                        if (TryReadFiniteFloat(prop.Value, out float fv))
                        {
                            mat.SetFloat(prop.Name, fv);
                        }
                    }
                }

                var intsObj = unity["ints"] as JObject;
                if (intsObj != null)
                {
                    foreach (var prop in intsObj.Properties())
                    {
                        if (prop.Value.Type == JTokenType.Integer)
                        {
                            mat.SetInt(prop.Name, (int)prop.Value);
                        }
                    }
                }

                var colorsObj = unity["colors"] as JObject;
                if (colorsObj != null)
                {
                    foreach (var prop in colorsObj.Properties())
                    {
                        if (prop.Value is JArray ca && ca.Count >= 3)
                        {
                            float r = ReadFloat(ca[0], 1f);
                            float g = ReadFloat(ca[1], 1f);
                            float b = ReadFloat(ca[2], 1f);
                            float a = ca.Count >= 4 ? ReadFloat(ca[3], 1f) : 1f;
                            mat.SetColor(prop.Name, new Color(r, g, b, a));
                        }
                    }
                }

                var texsObj = unity["textures"] as JObject;
                if (texsObj != null)
                {
                    foreach (var prop in texsObj.Properties())
                    {
                        if (!(prop.Value is JObject slotObj)) continue;
                        int texIdx = ReadInt(slotObj["texture"], -1);
                        if (texIdx >= 0 && texturesArr != null && texIdx < texturesArr.Count)
                        {
                            int imgIdx = ReadInt(texturesArr[texIdx]?["source"], -1);
                            if (imgIdx >= 0 && loadedTextures.TryGetValue(imgIdx, out var tex2d) && tex2d != null)
                            {
                                mat.SetTexture(prop.Name, tex2d);
                            }
                        }
                        if (slotObj["scale"] is JArray sc && sc.Count >= 2)
                        {
                            mat.SetTextureScale(prop.Name, new Vector2(ReadFloat(sc[0], 1f), ReadFloat(sc[1], 1f)));
                        }
                        if (slotObj["offset"] is JArray off && off.Count >= 2)
                        {
                            mat.SetTextureOffset(prop.Name, new Vector2(ReadFloat(off[0], 0f), ReadFloat(off[1], 0f)));
                        }
                    }
                }

                int rq = ReadInt(unity["renderQueue"], -1);
                if (rq >= 0) mat.renderQueue = rq;
            }
            else if (texturesArr != null)
            {
                int baseTexIdx = ReadInt(matObj?["pbrMetallicRoughness"]?["baseColorTexture"]?["index"], -1);
                if (baseTexIdx >= 0 && baseTexIdx < texturesArr.Count)
                {
                    int imgIdx = ReadInt(texturesArr[baseTexIdx]?["source"], -1);
                    if (imgIdx >= 0 && loadedTextures.TryGetValue(imgIdx, out var tex2d) && tex2d != null)
                    {
                        mat.SetTexture(ShaderPropertyID.MAIN_TEX_ID, tex2d);
                    }
                }
            }

            return mat;
        }

        static Shader ResolveShader(
            string matName,
            string shaderName,
            GachaResources resources,
            Shader toonV3,
            Shader eyeBase,
            Shader eyeHighlight)
        {
            string lower = (matName ?? "").ToLowerInvariant();
            if (lower.StartsWith("mtl_chr_eye_") || lower == "mtl_chr_eye")
                return eyeBase ?? resources?.FindShader(shaderName) ?? toonV3;
            if (lower.StartsWith("mtl_chr_ehl_") || lower == "mtl_chr_ehl")
                return eyeHighlight ?? resources?.FindShader(shaderName) ?? toonV3;
            if (!string.IsNullOrEmpty(shaderName))
            {
                if (shaderName.IndexOf("Eye-Base", StringComparison.OrdinalIgnoreCase) >= 0 && eyeBase != null)
                    return eyeBase;
                if (shaderName.IndexOf("Eye-Highlight", StringComparison.OrdinalIgnoreCase) >= 0 && eyeHighlight != null)
                    return eyeHighlight;
                if (shaderName.IndexOf("Character/Toon", StringComparison.OrdinalIgnoreCase) >= 0 && toonV3 != null)
                    return toonV3;
                var direct = resources != null ? resources.FindShader(shaderName) : Shader.Find(shaderName);
                if (direct != null) return direct;
            }
            return toonV3;
        }

        static (Mesh mesh, Material[] mats, float[] fullWeights) BuildMesh(
            JObject meshObj,
            int meshIndex,
            JArray accessors,
            JArray bufferViews,
            byte[] bin,
            int binOffset,
            int binLength,
            Material[] builtMaterials)
        {
            var prims = meshObj?["primitives"] as JArray;
            if (prims == null || prims.Count == 0 || accessors == null)
                return (null, Array.Empty<Material>(), Array.Empty<float>());

            // sekai-exporter 导出的同一 Mesh 的多子网格共享完全相同的 POSITION accessor；
            // 保持顶点缓冲 1:1 零重排，确保与前端 SHFD 顶点位移场索引严格一致。
            int firstPosAcc = ReadInt(prims[0]?["attributes"]?["POSITION"], -1);
            if (firstPosAcc < 0 || firstPosAcc >= accessors.Count)
                return (null, Array.Empty<Material>(), Array.Empty<float>());

            bool sharedBuffer = true;
            for (int p = 1; p < prims.Count; p++)
            {
                if (ReadInt(prims[p]?["attributes"]?["POSITION"], -1) != firstPosAcc)
                {
                    sharedBuffer = false;
                    break;
                }
            }

            var mesh = new Mesh
            {
                name = (string)meshObj["name"] ?? $"mesh_{meshIndex}",
            };

            var targetNamesArr = meshObj["extras"]?["targetNames"] as JArray;
            var fullWeightsArr = meshObj["extras"]?["fullWeights"] as JArray;
            var fullWeights = Array.Empty<float>();
            var submeshMats = new List<Material>(prims.Count);
            var submeshTris = new List<int[]>(prims.Count);

            if (sharedBuffer)
            {
                var attrs = prims[0]["attributes"] as JObject;
                Vector3[] positions = ReadAccessorVec3(accessors[firstPosAcc] as JObject, bufferViews, bin, binOffset, binLength, flipX: true);
                int vCount = positions.Length;
                mesh.indexFormat = vCount > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
                mesh.vertices = positions;

                int normAcc = ReadInt(attrs["NORMAL"], ReadInt(attrs["_NORMAL"], -1));
                bool hasNormals = false;
                if (normAcc >= 0 && normAcc < accessors.Count)
                {
                    var norms = ReadAccessorVec3(accessors[normAcc] as JObject, bufferViews, bin, binOffset, binLength, flipX: true);
                    if (norms.Length == vCount) { mesh.normals = norms; hasNormals = true; }
                }

                int tanAcc = ReadInt(attrs["TANGENT"], -1);
                if (tanAcc >= 0 && tanAcc < accessors.Count)
                {
                    var tans = ReadAccessorTangents(accessors[tanAcc] as JObject, bufferViews, bin, binOffset, binLength);
                    if (tans.Length == vCount) mesh.tangents = tans;
                }

                int colAcc = ReadInt(attrs["COLOR_0"], -1);
                if (colAcc >= 0 && colAcc < accessors.Count)
                {
                    var cols = ReadAccessorColors(accessors[colAcc] as JObject, bufferViews, bin, binOffset, binLength);
                    if (cols.Length == vCount) mesh.colors = cols;
                }

                int uv0Acc = ReadInt(attrs["TEXCOORD_0"], -1);
                if (uv0Acc >= 0 && uv0Acc < accessors.Count)
                {
                    var uv0 = ReadAccessorUv(accessors[uv0Acc] as JObject, bufferViews, bin, binOffset, binLength);
                    if (uv0.Length == vCount) mesh.uv = uv0;
                }

                int uv1Acc = ReadInt(attrs["TEXCOORD_1"], -1);
                if (uv1Acc >= 0 && uv1Acc < accessors.Count)
                {
                    var uv1 = ReadAccessorUv(accessors[uv1Acc] as JObject, bufferViews, bin, binOffset, binLength);
                    if (uv1.Length == vCount) mesh.uv2 = uv1;
                }

                int jointsAcc = ReadInt(attrs["JOINTS_0"], -1);
                int weightsAcc = ReadInt(attrs["WEIGHTS_0"], -1);
                if (jointsAcc >= 0 && jointsAcc < accessors.Count && weightsAcc >= 0 && weightsAcc < accessors.Count)
                {
                    var bws = ReadBoneWeights(
                        accessors[jointsAcc] as JObject,
                        accessors[weightsAcc] as JObject,
                        bufferViews,
                        bin,
                        binOffset,
                        binLength);
                    if (bws.Length == vCount) mesh.boneWeights = bws;
                }

                for (int p = 0; p < prims.Count; p++)
                {
                    var prim = prims[p] as JObject;
                    int[] tris = ReadPrimitiveTriangles(prim, vCount, accessors, bufferViews, bin, binOffset, binLength, vertexOffset: 0);
                    submeshTris.Add(tris);
                    int matIdx = ReadInt(prim?["material"], -1);
                    submeshMats.Add((matIdx >= 0 && matIdx < builtMaterials.Length) ? builtMaterials[matIdx] : null);
                }

                mesh.subMeshCount = submeshTris.Count;
                for (int s = 0; s < submeshTris.Count; s++)
                {
                    mesh.SetTriangles(submeshTris[s], s, calculateBounds: false);
                }
                if (!hasNormals) mesh.RecalculateNormals();

                var targets = prims[0]["targets"] as JArray;
                if (targets != null && targets.Count > 0)
                {
                    fullWeights = new float[targets.Count];
                    for (int ti = 0; ti < targets.Count; ti++)
                    {
                        var targetObj = targets[ti] as JObject;
                        string shapeName = (targetNamesArr != null && ti < targetNamesArr.Count && !string.IsNullOrEmpty((string)targetNamesArr[ti]))
                            ? (string)targetNamesArr[ti]
                            : $"BlendShape_{ti}";
                        float fw = (fullWeightsArr != null && ti < fullWeightsArr.Count)
                            ? ReadFloat(fullWeightsArr[ti], 100f)
                            : 100f;
                        if (fw <= 0f) fw = 100f;
                        fullWeights[ti] = fw;

                        int dpAcc = ReadInt(targetObj?["POSITION"], -1);
                        Vector3[] dPos = (dpAcc >= 0 && dpAcc < accessors.Count)
                            ? ReadAccessorVec3(accessors[dpAcc] as JObject, bufferViews, bin, binOffset, binLength, flipX: true)
                            : new Vector3[vCount];
                        int dnAcc = ReadInt(targetObj?["NORMAL"], ReadInt(targetObj?["_NORMAL"], -1));
                        Vector3[] dNorm = (dnAcc >= 0 && dnAcc < accessors.Count)
                            ? ReadAccessorVec3(accessors[dnAcc] as JObject, bufferViews, bin, binOffset, binLength, flipX: true)
                            : null;
                        int dtAcc = ReadInt(targetObj?["TANGENT"], -1);
                        Vector3[] dTan = (dtAcc >= 0 && dtAcc < accessors.Count)
                            ? ReadAccessorVec3(accessors[dtAcc] as JObject, bufferViews, bin, binOffset, binLength, flipX: true)
                            : null;

                        if (dPos.Length == vCount)
                        {
                            mesh.AddBlendShapeFrame(
                                shapeName,
                                fw,
                                dPos,
                                (dNorm != null && dNorm.Length == vCount) ? dNorm : null,
                                (dTan != null && dTan.Length == vCount) ? dTan : null);
                        }
                    }
                }
            }
            else
            {
                // 通用多缓冲回退路径：合并不同 primitive 的顶点属性
                var allPos = new List<Vector3>();
                var allNorm = new List<Vector3>();
                var allTan = new List<Vector4>();
                var allCol = new List<Color>();
                var allUv0 = new List<Vector2>();
                var allUv1 = new List<Vector2>();
                var allBw = new List<BoneWeight>();
                bool anyNorm = false, anyTan = false, anyCol = false, anyUv0 = false, anyUv1 = false, anyBw = false;

                for (int p = 0; p < prims.Count; p++)
                {
                    var prim = prims[p] as JObject;
                    var attrs = prim?["attributes"] as JObject;
                    int posAcc = ReadInt(attrs?["POSITION"], -1);
                    if (posAcc < 0 || posAcc >= accessors.Count) continue;

                    int baseVertex = allPos.Count;
                    var pos = ReadAccessorVec3(accessors[posAcc] as JObject, bufferViews, bin, binOffset, binLength, flipX: true);
                    int n = pos.Length;
                    allPos.AddRange(pos);

                    int normAcc = ReadInt(attrs["NORMAL"], ReadInt(attrs["_NORMAL"], -1));
                    if (normAcc >= 0 && normAcc < accessors.Count) { anyNorm = true; allNorm.AddRange(ReadAccessorVec3(accessors[normAcc] as JObject, bufferViews, bin, binOffset, binLength, flipX: true)); }
                    else allNorm.AddRange(new Vector3[n]);

                    int tanAcc = ReadInt(attrs["TANGENT"], -1);
                    if (tanAcc >= 0 && tanAcc < accessors.Count) { anyTan = true; allTan.AddRange(ReadAccessorTangents(accessors[tanAcc] as JObject, bufferViews, bin, binOffset, binLength)); }
                    else allTan.AddRange(new Vector4[n]);

                    int colAcc = ReadInt(attrs["COLOR_0"], -1);
                    if (colAcc >= 0 && colAcc < accessors.Count) { anyCol = true; allCol.AddRange(ReadAccessorColors(accessors[colAcc] as JObject, bufferViews, bin, binOffset, binLength)); }
                    else { for (int k = 0; k < n; k++) allCol.Add(Color.white); }

                    int uv0Acc = ReadInt(attrs["TEXCOORD_0"], -1);
                    if (uv0Acc >= 0 && uv0Acc < accessors.Count) { anyUv0 = true; allUv0.AddRange(ReadAccessorUv(accessors[uv0Acc] as JObject, bufferViews, bin, binOffset, binLength)); }
                    else allUv0.AddRange(new Vector2[n]);

                    int uv1Acc = ReadInt(attrs["TEXCOORD_1"], -1);
                    if (uv1Acc >= 0 && uv1Acc < accessors.Count) { anyUv1 = true; allUv1.AddRange(ReadAccessorUv(accessors[uv1Acc] as JObject, bufferViews, bin, binOffset, binLength)); }
                    else allUv1.AddRange(new Vector2[n]);

                    int jAcc = ReadInt(attrs["JOINTS_0"], -1);
                    int wAcc = ReadInt(attrs["WEIGHTS_0"], -1);
                    if (jAcc >= 0 && jAcc < accessors.Count && wAcc >= 0 && wAcc < accessors.Count)
                    {
                        anyBw = true;
                        allBw.AddRange(ReadBoneWeights(accessors[jAcc] as JObject, accessors[wAcc] as JObject, bufferViews, bin, binOffset, binLength));
                    }
                    else allBw.AddRange(new BoneWeight[n]);

                    submeshTris.Add(ReadPrimitiveTriangles(prim, n, accessors, bufferViews, bin, binOffset, binLength, baseVertex));
                    int matIdx = ReadInt(prim["material"], -1);
                    submeshMats.Add((matIdx >= 0 && matIdx < builtMaterials.Length) ? builtMaterials[matIdx] : null);
                }

                mesh.indexFormat = allPos.Count > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
                mesh.vertices = allPos.ToArray();
                if (anyNorm) mesh.normals = allNorm.ToArray();
                if (anyTan) mesh.tangents = allTan.ToArray();
                if (anyCol) mesh.colors = allCol.ToArray();
                if (anyUv0) mesh.uv = allUv0.ToArray();
                if (anyUv1) mesh.uv2 = allUv1.ToArray();
                if (anyBw) mesh.boneWeights = allBw.ToArray();

                mesh.subMeshCount = submeshTris.Count;
                for (int s = 0; s < submeshTris.Count; s++)
                    mesh.SetTriangles(submeshTris[s], s, calculateBounds: false);
                if (!anyNorm) mesh.RecalculateNormals();
            }

            mesh.RecalculateBounds();
            return (mesh, submeshMats.ToArray(), fullWeights);
        }

        static void ApplyNodeTransform(Transform tr, JObject nodeObj)
        {
            if (tr == null || nodeObj == null) return;
            var matArr = nodeObj["matrix"] as JArray;
            if (matArr != null && matArr.Count == 16)
            {
                var a = new float[16];
                for (int i = 0; i < 16; i++) a[i] = ReadFloat(matArr[i], 0f);
                Matrix4x4 m = GltfMatrixToUnity(a);
                tr.localPosition = new Vector3(m.m03, m.m13, m.m23);
                Vector3 c0 = new Vector3(m.m00, m.m10, m.m20);
                Vector3 c1 = new Vector3(m.m01, m.m11, m.m21);
                Vector3 c2 = new Vector3(m.m02, m.m12, m.m22);
                float sx = c0.magnitude;
                float sy = c1.magnitude;
                float sz = c2.magnitude;
                if (Vector3.Dot(Vector3.Cross(c0, c1), c2) < 0f) sx = -sx;
                tr.localScale = new Vector3(sx, sy, sz);
                if (Mathf.Abs(sx) > 1e-6f && Mathf.Abs(sy) > 1e-6f && Mathf.Abs(sz) > 1e-6f)
                {
                    Vector3 up = c1 / sy;
                    Vector3 fwd = c2 / sz;
                    if (fwd.sqrMagnitude > 1e-6f && up.sqrMagnitude > 1e-6f)
                        tr.localRotation = Quaternion.LookRotation(fwd, up);
                }
                return;
            }

            var tArr = nodeObj["translation"] as JArray;
            if (tArr != null && tArr.Count >= 3)
            {
                tr.localPosition = new Vector3(-ReadFloat(tArr[0], 0f), ReadFloat(tArr[1], 0f), ReadFloat(tArr[2], 0f));
            }
            var rArr = nodeObj["rotation"] as JArray;
            if (rArr != null && rArr.Count >= 4)
            {
                tr.localRotation = new Quaternion(
                    ReadFloat(rArr[0], 0f),
                    -ReadFloat(rArr[1], 0f),
                    -ReadFloat(rArr[2], 0f),
                    ReadFloat(rArr[3], 1f));
            }
            var sArr = nodeObj["scale"] as JArray;
            if (sArr != null && sArr.Count >= 3)
            {
                tr.localScale = new Vector3(ReadFloat(sArr[0], 1f), ReadFloat(sArr[1], 1f), ReadFloat(sArr[2], 1f));
            }
        }

        // 逆变换 glTF 列主序矩阵 M → Unity 左手系 S * M * S（S = diag(-1, 1, 1, 1)）。
        static Matrix4x4 GltfMatrixToUnity(float[] a)
        {
            var m = new Matrix4x4
            {
                m00 = a[0],  m10 = -a[1], m20 = -a[2], m30 = -a[3],
                m01 = -a[4], m11 = a[5],  m21 = a[6],  m31 = a[7],
                m02 = -a[8], m12 = a[9],  m22 = a[10], m32 = a[11],
                m03 = -a[12], m13 = a[13], m23 = a[14], m33 = a[15],
            };
            return m;
        }

        // ---------------- glTF Accessor Readers ----------------

        static bool TryGetViewSlice(
            JObject accessor,
            JArray bufferViews,
            int binOffset,
            int binLength,
            int defaultStride,
            out int start,
            out int stride,
            out int count,
            out int compType)
        {
            start = 0;
            stride = defaultStride;
            count = ReadInt(accessor?["count"], 0);
            compType = ReadInt(accessor?["componentType"], 5126);
            int bvIdx = ReadInt(accessor?["bufferView"], -1);
            if (bvIdx < 0 || bufferViews == null || bvIdx >= bufferViews.Count) return false;

            var bv = bufferViews[bvIdx] as JObject;
            int bvOffset = ReadInt(bv?["byteOffset"], 0);
            int accOffset = ReadInt(accessor["byteOffset"], 0);
            int bvStride = ReadInt(bv?["byteStride"], 0);
            stride = bvStride > 0 ? bvStride : defaultStride;
            start = binOffset + bvOffset + accOffset;
            return start >= binOffset && start <= binOffset + binLength;
        }

        static Vector3[] ReadAccessorVec3(
            JObject accessor,
            JArray bufferViews,
            byte[] bin,
            int binOffset,
            int binLength,
            bool flipX)
        {
            int count = ReadInt(accessor?["count"], 0);
            if (count <= 0) return Array.Empty<Vector3>();
            var result = new Vector3[count];

            if (bin != null && TryGetViewSlice(accessor, bufferViews, binOffset, binLength, 12, out int start, out int stride, out _, out _))
            {
                int limit = binOffset + binLength;
                for (int i = 0; i < count; i++)
                {
                    int off = start + i * stride;
                    if (off + 12 > limit) break;
                    float x = BitConverter.ToSingle(bin, off);
                    float y = BitConverter.ToSingle(bin, off + 4);
                    float z = BitConverter.ToSingle(bin, off + 8);
                    result[i] = new Vector3(flipX ? -x : x, y, z);
                }
            }

            // 支持稀疏 accessor（sekai-exporter 导出的所有 BlendShape morph targets 均采用无 bufferView 的 sparse 格式）。
            var sparse = accessor?["sparse"] as JObject;
            if (sparse != null && bin != null && bufferViews != null)
            {
                int sCount = ReadInt(sparse["count"], 0);
                var sIdxObj = sparse["indices"] as JObject;
                var sValObj = sparse["values"] as JObject;
                if (sCount > 0 && sIdxObj != null && sValObj != null)
                {
                    int idxBv = ReadInt(sIdxObj["bufferView"], -1);
                    int valBv = ReadInt(sValObj["bufferView"], -1);
                    if (idxBv >= 0 && idxBv < bufferViews.Count && valBv >= 0 && valBv < bufferViews.Count)
                    {
                        int idxComp = ReadInt(sIdxObj["componentType"], 5125);
                        int idxElemSize = ComponentSize(idxComp);
                        int idxStart = binOffset + ReadInt(bufferViews[idxBv]?["byteOffset"], 0) + ReadInt(sIdxObj["byteOffset"], 0);
                        int valStart = binOffset + ReadInt(bufferViews[valBv]?["byteOffset"], 0) + ReadInt(sValObj["byteOffset"], 0);
                        int limit = binOffset + binLength;

                        for (int k = 0; k < sCount; k++)
                        {
                            int iOff = idxStart + k * idxElemSize;
                            int vOff = valStart + k * 12;
                            if (iOff + idxElemSize > limit || vOff + 12 > limit) break;
                            int vIdx = ReadUIntComponent(bin, iOff, idxComp);
                            if (vIdx < 0 || vIdx >= count) continue;
                            float x = BitConverter.ToSingle(bin, vOff);
                            float y = BitConverter.ToSingle(bin, vOff + 4);
                            float z = BitConverter.ToSingle(bin, vOff + 8);
                            result[vIdx] = new Vector3(flipX ? -x : x, y, z);
                        }
                    }
                }
            }

            return result;
        }

        static Vector4[] ReadAccessorTangents(JObject accessor, JArray bufferViews, byte[] bin, int binOffset, int binLength)
        {
            int count = ReadInt(accessor?["count"], 0);
            if (count <= 0) return Array.Empty<Vector4>();
            var result = new Vector4[count];
            if (bin == null || !TryGetViewSlice(accessor, bufferViews, binOffset, binLength, 16, out int start, out int stride, out _, out _))
                return result;
            int limit = binOffset + binLength;
            for (int i = 0; i < count; i++)
            {
                int off = start + i * stride;
                if (off + 16 > limit) break;
                float x = BitConverter.ToSingle(bin, off);
                float y = BitConverter.ToSingle(bin, off + 4);
                float z = BitConverter.ToSingle(bin, off + 8);
                float w = BitConverter.ToSingle(bin, off + 12);
                result[i] = new Vector4(-x, y, z, -w);
            }
            return result;
        }

        static Vector2[] ReadAccessorUv(JObject accessor, JArray bufferViews, byte[] bin, int binOffset, int binLength)
        {
            int count = ReadInt(accessor?["count"], 0);
            if (count <= 0) return Array.Empty<Vector2>();
            var result = new Vector2[count];
            if (bin == null || !TryGetViewSlice(accessor, bufferViews, binOffset, binLength, 8, out int start, out int stride, out _, out _))
                return result;
            int limit = binOffset + binLength;
            for (int i = 0; i < count; i++)
            {
                int off = start + i * stride;
                if (off + 8 > limit) break;
                float u = BitConverter.ToSingle(bin, off);
                float v = BitConverter.ToSingle(bin, off + 4);
                result[i] = new Vector2(u, 1f - v);
            }
            return result;
        }

        static Color[] ReadAccessorColors(JObject accessor, JArray bufferViews, byte[] bin, int binOffset, int binLength)
        {
            int count = ReadInt(accessor?["count"], 0);
            if (count <= 0) return Array.Empty<Color>();
            var result = new Color[count];
            string typeStr = (string)accessor?["type"] ?? "VEC4";
            int comps = typeStr == "VEC3" ? 3 : 4;
            int compType = ReadInt(accessor?["componentType"], 5126);
            int elemSize = ComponentSize(compType);
            int defaultStride = comps * elemSize;

            if (bin == null || !TryGetViewSlice(accessor, bufferViews, binOffset, binLength, defaultStride, out int start, out int stride, out _, out _))
                return result;

            int limit = binOffset + binLength;
            for (int i = 0; i < count; i++)
            {
                int off = start + i * stride;
                if (off + defaultStride > limit) break;
                float r = ReadNormalizedComponent(bin, off, compType);
                float g = ReadNormalizedComponent(bin, off + elemSize, compType);
                float b = ReadNormalizedComponent(bin, off + elemSize * 2, compType);
                float a = comps >= 4 ? ReadNormalizedComponent(bin, off + elemSize * 3, compType) : 1f;
                result[i] = new Color(r, g, b, a);
            }
            return result;
        }

        static BoneWeight[] ReadBoneWeights(
            JObject jointsAcc,
            JObject weightsAcc,
            JArray bufferViews,
            byte[] bin,
            int binOffset,
            int binLength)
        {
            int count = ReadInt(jointsAcc?["count"], 0);
            if (count <= 0 || bin == null) return Array.Empty<BoneWeight>();
            var result = new BoneWeight[count];

            int jComp = ReadInt(jointsAcc["componentType"], 5123);
            int jElem = ComponentSize(jComp);
            int wComp = ReadInt(weightsAcc["componentType"], 5126);
            int wElem = ComponentSize(wComp);

            if (!TryGetViewSlice(jointsAcc, bufferViews, binOffset, binLength, jElem * 4, out int jStart, out int jStride, out _, out _))
                return result;
            if (!TryGetViewSlice(weightsAcc, bufferViews, binOffset, binLength, wElem * 4, out int wStart, out int wStride, out _, out _))
                return result;

            int limit = binOffset + binLength;
            for (int i = 0; i < count; i++)
            {
                int jOff = jStart + i * jStride;
                int wOff = wStart + i * wStride;
                if (jOff + jElem * 4 > limit || wOff + wElem * 4 > limit) break;

                int j0 = ReadUIntComponent(bin, jOff, jComp);
                int j1 = ReadUIntComponent(bin, jOff + jElem, jComp);
                int j2 = ReadUIntComponent(bin, jOff + jElem * 2, jComp);
                int j3 = ReadUIntComponent(bin, jOff + jElem * 3, jComp);

                float w0 = Mathf.Max(0f, ReadNormalizedComponent(bin, wOff, wComp));
                float w1 = Mathf.Max(0f, ReadNormalizedComponent(bin, wOff + wElem, wComp));
                float w2 = Mathf.Max(0f, ReadNormalizedComponent(bin, wOff + wElem * 2, wComp));
                float w3 = Mathf.Max(0f, ReadNormalizedComponent(bin, wOff + wElem * 3, wComp));
                float sum = w0 + w1 + w2 + w3;
                if (sum > 1e-6f)
                {
                    float inv = 1f / sum;
                    w0 *= inv; w1 *= inv; w2 *= inv; w3 *= inv;
                }
                else
                {
                    w0 = 1f; w1 = w2 = w3 = 0f;
                }

                result[i] = new BoneWeight
                {
                    boneIndex0 = j0, boneIndex1 = j1, boneIndex2 = j2, boneIndex3 = j3,
                    weight0 = w0, weight1 = w1, weight2 = w2, weight3 = w3,
                };
            }
            return result;
        }

        static Matrix4x4[] ReadAccessorMatrices(JObject accessor, JArray bufferViews, byte[] bin, int binOffset, int binLength)
        {
            int count = ReadInt(accessor?["count"], 0);
            if (count <= 0) return Array.Empty<Matrix4x4>();
            var result = new Matrix4x4[count];
            if (bin == null || !TryGetViewSlice(accessor, bufferViews, binOffset, binLength, 64, out int start, out int stride, out _, out _))
                return result;

            int limit = binOffset + binLength;
            var a = new float[16];
            for (int i = 0; i < count; i++)
            {
                int off = start + i * stride;
                if (off + 64 > limit) break;
                for (int k = 0; k < 16; k++)
                    a[k] = BitConverter.ToSingle(bin, off + k * 4);
                result[i] = GltfMatrixToUnity(a);
            }
            return result;
        }

        static int[] ReadPrimitiveTriangles(
            JObject prim,
            int vertexCount,
            JArray accessors,
            JArray bufferViews,
            byte[] bin,
            int binOffset,
            int binLength,
            int vertexOffset)
        {
            int idxAcc = ReadInt(prim?["indices"], -1);
            int[] raw;
            if (idxAcc >= 0 && idxAcc < accessors.Count && bin != null)
            {
                var acc = accessors[idxAcc] as JObject;
                int count = ReadInt(acc?["count"], 0);
                int compType = ReadInt(acc?["componentType"], 5123);
                int elem = ComponentSize(compType);
                raw = new int[count];
                if (TryGetViewSlice(acc, bufferViews, binOffset, binLength, elem, out int start, out int stride, out _, out _))
                {
                    int limit = binOffset + binLength;
                    for (int i = 0; i < count; i++)
                    {
                        int off = start + i * stride;
                        if (off + elem > limit) break;
                        raw[i] = ReadUIntComponent(bin, off, compType) + vertexOffset;
                    }
                }
            }
            else
            {
                raw = new int[vertexCount];
                for (int i = 0; i < vertexCount; i++) raw[i] = i + vertexOffset;
            }

            // glTF → Unity 左手系反转三角形绕序 (a, b, c) → (a, c, b)。
            for (int i = 0; i + 2 < raw.Length; i += 3)
            {
                int tmp = raw[i + 1];
                raw[i + 1] = raw[i + 2];
                raw[i + 2] = tmp;
            }
            return raw;
        }

        static int ComponentSize(int compType)
        {
            switch (compType)
            {
                case 5120:
                case 5121: return 1;
                case 5122:
                case 5123: return 2;
                case 5125:
                case 5126: return 4;
                default: return 4;
            }
        }

        static int ReadUIntComponent(byte[] data, int off, int compType)
        {
            switch (compType)
            {
                case 5121: return data[off];
                case 5123: return BitConverter.ToUInt16(data, off);
                case 5125: return (int)BitConverter.ToUInt32(data, off);
                default: return 0;
            }
        }

        static float ReadNormalizedComponent(byte[] data, int off, int compType)
        {
            switch (compType)
            {
                case 5126: return BitConverter.ToSingle(data, off);
                case 5121: return data[off] / 255f;
                case 5123: return BitConverter.ToUInt16(data, off) / 65535f;
                default: return 0f;
            }
        }

        // ---------------- components.json Attachment ----------------

        static void AttachComponentsDocument(Transform root, string componentsJson)
        {
            JObject doc;
            try { doc = JObject.Parse(componentsJson); }
            catch (Exception ex)
            {
                Debug.LogWarning("GACHA_CANONICAL_COMP_PARSE_ERR " + ex.Message);
                return;
            }
            if (!string.Equals((string)doc["format"], "components", StringComparison.Ordinal))
                return;
            var compsArr = doc["components"] as JArray;
            if (compsArr == null || compsArr.Count == 0) return;

            var created = new Component[compsArr.Count];

            // Pass 1: 实例化所有组件（保持下标与 components[] 对齐，便于 $ref.component 解析）
            for (int i = 0; i < compsArr.Count; i++)
            {
                var entry = compsArr[i] as JObject;
                if (entry == null) continue;
                Transform target = FindNodeByPath(root, (string)entry["node"] ?? "");
                if (target == null) continue;

                string cls = (string)entry["class"] ?? "";
                string script = (string)entry["script"] ?? "";
                GameObject go = target.gameObject;

                if (cls == "MonoBehaviour")
                {
                    if (script.EndsWith("UTJ.SpringSphereCollider", StringComparison.Ordinal))
                    {
                        created[i] = go.AddComponent<SpringSphereCollider>();
                    }
                    else if (script.EndsWith("UTJ.SpringCapsuleCollider", StringComparison.Ordinal))
                    {
                        created[i] = go.AddComponent<SpringCapsuleCollider>();
                    }
                    else if (script.EndsWith("Sekai.SekaiSpringBone", StringComparison.Ordinal))
                    {
                        var sb = go.AddComponent<SekaiSpringBone>();
                        sb.sphereColliders = Array.Empty<SpringSphereCollider>();
                        sb.capsuleColliders = Array.Empty<SpringCapsuleCollider>();
                        sb.panelColliders = Array.Empty<SpringPanelCollider>();
                        sb.lengthLimitTargets = Array.Empty<Transform>();
                        sb.yAngleLimits = new AngleLimits();
                        sb.zAngleLimits = new AngleLimits();
                        created[i] = sb;
                    }
                    else if (script.EndsWith("UTJ.SpringManager", StringComparison.Ordinal))
                    {
                        var sm = go.AddComponent<SpringManager>();
                        sm.springBones = Array.Empty<SpringBone>();
                        created[i] = sm;
                    }
                }
                else if (cls == "PositionConstraint")
                {
                    created[i] = go.AddComponent<PositionConstraint>();
                }
                else if (cls == "RotationConstraint")
                {
                    created[i] = go.AddComponent<RotationConstraint>();
                }
                else if (cls == "ParentConstraint")
                {
                    created[i] = go.AddComponent<ParentConstraint>();
                }
                else if (cls == "AimConstraint")
                {
                    created[i] = go.AddComponent<AimConstraint>();
                }
            }

            // Pass 2: 填充字段与内部引用（components.json 字段均为 Unity 原始左手系数值，直接赋值）
            for (int i = 0; i < compsArr.Count; i++)
            {
                var comp = created[i];
                if (comp == null) continue;
                var entry = compsArr[i] as JObject;
                bool enabled = ReadBool(entry?["enabled"], true);
                var f = entry?["fields"] as JObject;

                if (comp is SpringSphereCollider sc)
                {
                    if (f != null) sc.radius = ReadFloat(f["radius"], sc.radius);
                    sc.enabled = enabled;
                }
                else if (comp is SpringCapsuleCollider cc)
                {
                    if (f != null)
                    {
                        cc.radius = ReadFloat(f["radius"], cc.radius);
                        cc.height = ReadFloat(f["height"], cc.height);
                    }
                    cc.enabled = enabled;
                }
                else if (comp is SekaiSpringBone sb)
                {
                    if (f != null)
                    {
                        sb.stiffnessForce = ReadFloat(f["stiffnessForce"], sb.stiffnessForce);
                        sb.dragForce = ReadFloat(f["dragForce"], sb.dragForce);
                        sb.springForce = ReadVec3Obj(f["springForce"], sb.springForce);
                        sb.windInfluence = ReadFloat(f["windInfluence"], sb.windInfluence);
                        sb.SpringConstant = ReadFloat(f["SpringConstant"], sb.SpringConstant);
                        sb.pivotNode = ResolveNodeRef(root, f["pivotNode"]);
                        sb.angularStiffness = ReadFloat(f["angularStiffness"], sb.angularStiffness);
                        sb.yAngleLimits = ReadAngleLimits(f["yAngleLimits"]);
                        sb.zAngleLimits = ReadAngleLimits(f["zAngleLimits"]);
                        sb.lengthLimitTargets = ResolveNodeRefArray(root, f["lengthLimitTargets"]);
                        sb.radius = ReadFloat(f["radius"], sb.radius);
                        sb.sphereColliders = ResolveComponentRefArray<SpringSphereCollider>(created, f["sphereColliders"]);
                        sb.capsuleColliders = ResolveComponentRefArray<SpringCapsuleCollider>(created, f["capsuleColliders"]);
                        sb.panelColliders = Array.Empty<SpringPanelCollider>();
                        sb.colliderFlag = (SekaiSpringBone.ColliderFlag)ReadInt(f["colliderFlag"], 0);
                    }
                    sb.enabled = enabled;
                }
                else if (comp is SpringManager sm)
                {
                    if (f != null)
                    {
                        sm.automaticUpdates = ReadBool(f["automaticUpdates"], sm.automaticUpdates);
                        sm.isPaused = ReadBool(f["isPaused"], sm.isPaused);
                        sm.simulationFrameRate = ReadInt(f["simulationFrameRate"], sm.simulationFrameRate);
                        sm.dynamicRatio = ReadFloat(f["dynamicRatio"], sm.dynamicRatio);
                        sm.gravity = ReadVec3Obj(f["gravity"], sm.gravity);
                        sm.bounce = ReadFloat(f["bounce"], sm.bounce);
                        sm.friction = ReadFloat(f["friction"], sm.friction);
                        sm.enableAngleLimits = ReadBool(f["enableAngleLimits"], sm.enableAngleLimits);
                        sm.enableCollision = ReadBool(f["enableCollision"], sm.enableCollision);
                        sm.enableLengthLimits = ReadBool(f["enableLengthLimits"], sm.enableLengthLimits);
                        sm.collideWithGround = ReadBool(f["collideWithGround"], sm.collideWithGround);
                        sm.groundHeight = ReadFloat(f["groundHeight"], sm.groundHeight);
                        sm.springBones = ResolveComponentRefArray<SpringBone>(created, f["springBones"]);
                    }
                    sm.enabled = enabled;
                }
                else if (comp is PositionConstraint posC)
                {
                    if (f != null)
                    {
                        posC.weight = ReadFloat(f["m_Weight"], 1f);
                        posC.translationAtRest = ReadVec3Obj(f["m_TranslationAtRest"], posC.transform.localPosition);
                        posC.translationOffset = ReadVec3Obj(f["m_TranslationOffset"], Vector3.zero);
                        posC.translationAxis = ReadAxes(f, "m_AffectTranslationX", "m_AffectTranslationY", "m_AffectTranslationZ");
                        AddConstraintSources(root, f["m_Sources"], src => posC.AddSource(src));
                        posC.locked = ReadBool(f["m_IsLocked"], true);
                        posC.constraintActive = ReadBool(f["m_Active"], true);
                    }
                    posC.enabled = enabled;
                }
                else if (comp is RotationConstraint rotC)
                {
                    if (f != null)
                    {
                        rotC.weight = ReadFloat(f["m_Weight"], 1f);
                        rotC.rotationAtRest = ReadVec3Obj(f["m_RotationAtRest"], rotC.transform.localEulerAngles);
                        rotC.rotationOffset = ReadVec3Obj(f["m_RotationOffset"], Vector3.zero);
                        rotC.rotationAxis = ReadAxes(f, "m_AffectRotationX", "m_AffectRotationY", "m_AffectRotationZ");
                        AddConstraintSources(root, f["m_Sources"], src => rotC.AddSource(src));
                        rotC.locked = ReadBool(f["m_IsLocked"], true);
                        rotC.constraintActive = ReadBool(f["m_Active"], true);
                    }
                    rotC.enabled = enabled;
                }
                else if (comp is ParentConstraint parC)
                {
                    if (f != null)
                    {
                        parC.weight = ReadFloat(f["m_Weight"], 1f);
                        parC.translationAtRest = ReadVec3Obj(f["m_TranslationAtRest"], parC.transform.localPosition);
                        parC.rotationAtRest = ReadVec3Obj(f["m_RotationAtRest"], parC.transform.localEulerAngles);
                        parC.translationAxis = ReadAxes(f, "m_AffectTranslationX", "m_AffectTranslationY", "m_AffectTranslationZ");
                        parC.rotationAxis = ReadAxes(f, "m_AffectRotationX", "m_AffectRotationY", "m_AffectRotationZ");

                        var tOffsets = f["m_TranslationOffsets"] as JArray;
                        var rOffsets = f["m_RotationOffsets"] as JArray;
                        var srcArr = f["m_Sources"] as JArray;
                        if (srcArr != null)
                        {
                            for (int si = 0; si < srcArr.Count; si++)
                            {
                                var sObj = srcArr[si] as JObject;
                                if (sObj == null) continue;
                                var tr = ResolveNodeRef(root, sObj["sourceTransform"]);
                                int addedIdx = parC.AddSource(new ConstraintSource
                                {
                                    sourceTransform = tr,
                                    weight = ReadFloat(sObj["weight"], 1f),
                                });
                                if (tOffsets != null && si < tOffsets.Count)
                                    parC.SetTranslationOffset(addedIdx, ReadVec3Obj(tOffsets[si], Vector3.zero));
                                if (rOffsets != null && si < rOffsets.Count)
                                    parC.SetRotationOffset(addedIdx, ReadVec3Obj(rOffsets[si], Vector3.zero));
                            }
                        }
                        parC.locked = ReadBool(f["m_IsLocked"], true);
                        parC.constraintActive = ReadBool(f["m_Active"], true);
                    }
                    parC.enabled = enabled;
                }
                else if (comp is AimConstraint aimC)
                {
                    if (f != null)
                    {
                        aimC.weight = ReadFloat(f["m_Weight"], 1f);
                        aimC.rotationAtRest = ReadVec3Obj(f["m_RotationAtRest"], aimC.transform.localEulerAngles);
                        aimC.rotationOffset = ReadVec3Obj(f["m_RotationOffset"], Vector3.zero);
                        aimC.aimVector = ReadVec3Obj(f["m_AimVector"], Vector3.forward);
                        aimC.upVector = ReadVec3Obj(f["m_UpVector"], Vector3.up);
                        aimC.worldUpVector = ReadVec3Obj(f["m_WorldUpVector"], Vector3.up);
                        aimC.worldUpObject = ResolveNodeRef(root, f["m_WorldUpObject"]);
                        int upType = ReadInt(f["m_UpType"], 0);
                        if (upType >= 0 && upType <= 4) aimC.worldUpType = (AimConstraint.WorldUpType)upType;
                        aimC.rotationAxis = ReadAxes(f, "m_AffectRotationX", "m_AffectRotationY", "m_AffectRotationZ");
                        AddConstraintSources(root, f["m_Sources"], src => aimC.AddSource(src));
                        aimC.locked = ReadBool(f["m_IsLocked"], true);
                        aimC.constraintActive = ReadBool(f["m_Active"], true);
                    }
                    aimC.enabled = enabled;
                }
            }
        }

        static void AddConstraintSources(Transform root, JToken sourcesTok, Action<ConstraintSource> addFn)
        {
            if (!(sourcesTok is JArray arr)) return;
            for (int i = 0; i < arr.Count; i++)
            {
                var sObj = arr[i] as JObject;
                if (sObj == null) continue;
                addFn(new ConstraintSource
                {
                    sourceTransform = ResolveNodeRef(root, sObj["sourceTransform"]),
                    weight = ReadFloat(sObj["weight"], 1f),
                });
            }
        }

        static Axis ReadAxes(JObject f, string xKey, string yKey, string zKey)
        {
            Axis a = Axis.None;
            if (ReadBool(f[xKey], true)) a |= Axis.X;
            if (ReadBool(f[yKey], true)) a |= Axis.Y;
            if (ReadBool(f[zKey], true)) a |= Axis.Z;
            return a;
        }

        static AngleLimits ReadAngleLimits(JToken tok)
        {
            var al = new AngleLimits();
            if (tok is JObject obj)
            {
                al.active = ReadBool(obj["active"], false);
                al.min = ReadFloat(obj["min"], 0f);
                al.max = ReadFloat(obj["max"], 0f);
            }
            return al;
        }

        static Transform ResolveNodeRef(Transform root, JToken tok)
        {
            var refObj = tok?["$ref"] as JObject;
            if (refObj == null || refObj["node"] == null) return null;
            return FindNodeByPath(root, (string)refObj["node"] ?? "");
        }

        static Transform[] ResolveNodeRefArray(Transform root, JToken tok)
        {
            if (!(tok is JArray arr) || arr.Count == 0) return Array.Empty<Transform>();
            var list = new List<Transform>(arr.Count);
            for (int i = 0; i < arr.Count; i++)
            {
                var tr = ResolveNodeRef(root, arr[i]);
                if (tr != null) list.Add(tr);
            }
            return list.ToArray();
        }

        static T[] ResolveComponentRefArray<T>(Component[] created, JToken tok) where T : Component
        {
            if (!(tok is JArray arr) || arr.Count == 0) return Array.Empty<T>();
            var list = new List<T>(arr.Count);
            for (int i = 0; i < arr.Count; i++)
            {
                int idx = ReadInt(arr[i]?["$ref"]?["component"], -1);
                if (idx >= 0 && idx < created.Length && created[idx] is T typed)
                {
                    list.Add(typed);
                }
            }
            return list.ToArray();
        }

        // ---------------- Small Parsing Helpers ----------------

        static void RecordSampler(
            JToken texObj,
            JArray samplersArr,
            int imgIdx,
            Dictionary<int, (TextureWrapMode wu, TextureWrapMode wv, FilterMode fm)> map)
        {
            if (map.ContainsKey(imgIdx)) return;
            TextureWrapMode wu = TextureWrapMode.Repeat;
            TextureWrapMode wv = TextureWrapMode.Repeat;
            FilterMode fm = FilterMode.Bilinear;
            int smpIdx = ReadInt(texObj?["sampler"], -1);
            if (smpIdx >= 0 && samplersArr != null && smpIdx < samplersArr.Count)
            {
                var smp = samplersArr[smpIdx] as JObject;
                wu = MapWrap(ReadInt(smp?["wrapS"], 10497));
                wv = MapWrap(ReadInt(smp?["wrapT"], 10497));
                fm = MapFilter(ReadInt(smp?["minFilter"], 9985), ReadInt(smp?["magFilter"], 9729));
            }
            map[imgIdx] = (wu, wv, fm);
        }

        static TextureWrapMode MapWrap(int glWrap)
        {
            switch (glWrap)
            {
                case 33071: return TextureWrapMode.Clamp;
                case 33648: return TextureWrapMode.Mirror;
                default: return TextureWrapMode.Repeat;
            }
        }

        static FilterMode MapFilter(int minF, int magF)
        {
            if (magF == 9728 && (minF == 9728 || minF == 9984)) return FilterMode.Point;
            if (minF == 9987) return FilterMode.Trilinear;
            return FilterMode.Bilinear;
        }

        static int ParseImageUriNumber(string uri, int fallback)
        {
            if (string.IsNullOrEmpty(uri)) return fallback;
            const string prefix = "texture/";
            int idx = uri.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return fallback;
            int start = idx + prefix.Length;
            int end = start;
            while (end < uri.Length && char.IsDigit(uri[end])) end++;
            if (end > start && int.TryParse(uri.Substring(start, end - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out int num))
                return num;
            return fallback;
        }

        static Vector3 ReadVec3Obj(JToken tok, Vector3 fallback)
        {
            if (tok is JObject obj)
            {
                return new Vector3(
                    ReadFloat(obj["x"], fallback.x),
                    ReadFloat(obj["y"], fallback.y),
                    ReadFloat(obj["z"], fallback.z));
            }
            return fallback;
        }

        static int ReadInt(JToken tok, int fallback)
        {
            if (tok == null || tok.Type == JTokenType.Null) return fallback;
            if (tok.Type == JTokenType.Integer) return (int)tok;
            if (tok.Type == JTokenType.Float) return (int)(float)tok;
            return fallback;
        }

        static float ReadFloat(JToken tok, float fallback)
        {
            return TryReadFiniteFloat(tok, out float v) ? v : fallback;
        }

        static bool TryReadFiniteFloat(JToken tok, out float val)
        {
            val = 0f;
            if (tok == null || tok.Type == JTokenType.Null) return false;
            if (tok.Type == JTokenType.Float || tok.Type == JTokenType.Integer)
            {
                float f = (float)tok;
                if (float.IsNaN(f) || float.IsInfinity(f)) return false;
                val = f;
                return true;
            }
            return false;
        }

        static bool ReadBool(JToken tok, bool fallback)
        {
            if (tok == null || tok.Type == JTokenType.Null) return fallback;
            if (tok.Type == JTokenType.Boolean) return (bool)tok;
            if (tok.Type == JTokenType.Integer) return (int)tok != 0;
            return fallback;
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
