using System;
using System.Collections.Generic;
using System.Linq;
using Sekai;
using UnityEngine;

namespace SekaiGacha
{
    // 实时发型微调参数（通过 sekai-gacha:hair-tweak 热更新，不重建角色舞台）。
    public struct GachaHairTweaks
    {
        public float FitBlend;
        public float ScaleX;
        public float ScaleY;
        public float ScaleZ;
        public float OffsetYMm;
        public float OffsetZMm;
        public float TipProtect;
        public float BangOffsetYMm;
        public float BangOffsetZMm;

        public static GachaHairTweaks Default => new GachaHairTweaks
        {
            FitBlend = 1f,
            ScaleX = 1f,
            ScaleY = 1f,
            ScaleZ = 1f,
            OffsetYMm = 0f,
            OffsetZMm = 0f,
            TipProtect = 1f,
        };
    }

    // 挂在组装后的角色根节点上，支持 60fps 实时调节贴合强度/缩放/偏移，
    // 同时自动驱动通用 head_optional 头饰（a01..a10）与来源专有 Acc 网格随拟合后的头发表面精确同步贴合。
    public sealed class GachaHairSwapRuntime : MonoBehaviour
    {
        struct AnchorBinding
        {
            public Quaternion MeshToBoneRot;
            public int[] SampleIndices;
            public float[] SampleWeights;
        }

        struct OptionalAccEntry
        {
            public Transform Target;
            public Vector3 BaseLocalPos;
            public string BoneName;
        }

        struct DonorAccMeshEntry
        {
            public Mesh ClonedMesh;
            public Vector3[] BaseVerts;
            public Vector3[] WorkVerts;
            public int[] SampleIndices;    // flat [v * K + k]
            public float[] SampleWeights;  // flat [v * K + k]
            public int K;
        }

        Mesh clonedMesh;
        Vector3[] baseVertices;
        Vector3[] fitDeltas;
        Vector3[] workVertices;
        Vector3 skullPivot;
        Vector2[] regionWeights;

        readonly Dictionary<string, AnchorBinding> anchorBindings = new Dictionary<string, AnchorBinding>(StringComparer.Ordinal);
        readonly List<OptionalAccEntry> optionalAccessories = new List<OptionalAccEntry>();
        readonly List<DonorAccMeshEntry> donorAccMeshes = new List<DonorAccMeshEntry>();

        public void Initialize(Mesh mesh, Vector3[] rawVertices, Vector3[] deltas, Vector3 pivot, Transform[] bones = null)
        {
            clonedMesh = mesh;
            baseVertices = rawVertices;
            fitDeltas = deltas;
            skullPivot = pivot;
            workVertices = rawVertices != null ? new Vector3[rawVertices.Length] : null;
            if (rawVertices != null && mesh != null) BuildRegionWeights(bones ?? Array.Empty<Transform>());
        }

        // 在供体 bind pose 中一次性计算区域权重，拖动滑杆时不再读取骨骼或重建数组。
        void BuildRegionWeights(Transform[] bones)
        {
            var weights = clonedMesh.boneWeights;
            var headBone = new bool[bones.Length];
            for (int i = 0; i < bones.Length; i++)
                headBone[i] = bones[i] != null && (bones[i].name == "Head" || bones[i].name == "Neck");
            bool hasWeights = weights.Length == baseVertices.Length && Array.IndexOf(headBone, true) >= 0;
            bool IsHead(int index) => (uint)index < (uint)headBone.Length && headBone[index];

            regionWeights = new Vector2[baseVertices.Length];
            for (int i = 0; i < baseVertices.Length; i++)
            {
                float head = 0f;
                if (hasWeights)
                {
                    BoneWeight bw = weights[i];
                    if (IsHead(bw.boneIndex0)) head += bw.weight0;
                    if (IsHead(bw.boneIndex1)) head += bw.weight1;
                    if (IsHead(bw.boneIndex2)) head += bw.weight2;
                    if (IsHead(bw.boneIndex3)) head += bw.weight3;
                }
                regionWeights[i] = RegionWeights(baseVertices[i], head);
            }
        }

        static float Ramp(float lo, float hi, float v) => Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(lo, hi, v));

        // x: 发梢保护，y: 刘海。缺少蒙皮数据时按高度衰减，头顶和耳际保持全量调整。
        internal static Vector2 RegionWeights(Vector3 p, float headWeight)
        {
            float tip = 1f - Ramp(-0.10f, Mathf.Lerp(0.045f, -0.025f, headWeight), p.y);
            float fringe = Ramp(0.022f, 0.052f, p.z) * (1f - Ramp(0.036f, 0.060f, Mathf.Abs(p.x)))
                * Ramp(0.025f, 0.060f, p.y) * (1f - Ramp(0.110f, 0.145f, p.y));
            return new Vector2(tip, fringe);
        }

        // 在 ModelCombineSetup 挪动 Head 之前，趁 donorFaceRoot 仍在原始 bindpose 坐标系内，
        // 预先采样 Head 及 a01..a10 头饰挂载点周围最近的 24 个头发顶点权重，供后续头饰零浮空跟踪。
        public void CaptureBoneAnchors(SkinnedMeshRenderer donorHairSmr, Transform donorHead)
        {
            anchorBindings.Clear();
            if (donorHairSmr == null || donorHead == null || baseVertices == null || baseVertices.Length == 0) return;

            var candidates = new List<Transform> { donorHead };
            foreach (var tr in donorHead.GetComponentsInChildren<Transform>(true))
            {
                if (tr == null || tr == donorHead) continue;
                if (tr.name.Length >= 2 && tr.name[0] == 'a' && char.IsDigit(tr.name[1]))
                {
                    candidates.Add(tr);
                }
            }

            Transform hairTr = donorHairSmr.transform;
            for (int c = 0; c < candidates.Count; c++)
            {
                Transform bone = candidates[c];
                if (anchorBindings.ContainsKey(bone.name)) continue;

                Vector3 boneMeshPos = hairTr.InverseTransformPoint(bone.position);
                Quaternion meshToBoneRot = Quaternion.Inverse(bone.rotation) * hairTr.rotation;

                // a01/Head 位于颈根中心（y < 75mm），改采头顶冠区作为参考，避免误采样垂落发尾。
                bool isCenterAnchor = boneMeshPos.y < 0.075f;
                Vector3 queryPos = isCenterAnchor ? new Vector3(0f, 0.145f, 0.005f) : boneMeshPos;
                float minY = isCenterAnchor ? 0.095f : 0.065f;
                float sigma = isCenterAnchor ? 0.045f : 0.032f;

                BuildNearestSamples(baseVertices, queryPos, minY, 24, sigma, out var idxs, out var wts);
                if (idxs != null && idxs.Length > 0)
                {
                    anchorBindings[bone.name] = new AnchorBinding
                    {
                        MeshToBoneRot = meshToBoneRot,
                        SampleIndices = idxs,
                        SampleWeights = wts,
                    };
                }
            }
        }

        // 为保留的来源发型专有 Acc（head_and_hair）克隆可读网格，并以宽核平滑权重跟随头发位移，
        // 既避免硬质头饰扭曲变形，又能与拟合后的头发及 60fps 微调严格贴合。
        public void RegisterDonorAccRenderer(SkinnedMeshRenderer accSmr)
        {
            if (accSmr == null || accSmr.sharedMesh == null || baseVertices == null || baseVertices.Length == 0) return;
            Mesh cloned = UnityEngine.Object.Instantiate(accSmr.sharedMesh);
            cloned.name = accSmr.sharedMesh.name + "_SwappedAcc";
            if (!cloned.isReadable)
            {
                UnityEngine.Object.Destroy(cloned);
                return;
            }

            Vector3[] accRaw = cloned.vertices;
            int nAcc = accRaw.Length;
            const int K = 6;
            const float invTwoSigma2 = 1f / (2f * 0.045f * 0.045f);
            var flatIdx = new int[nAcc * K];
            var flatW = new float[nAcc * K];
            var bestIdx = new int[K];
            var bestD2 = new float[K];

            for (int vi = 0; vi < nAcc; vi++)
            {
                Vector3 ap = accRaw[vi];
                for (int k = 0; k < K; k++) { bestIdx[k] = 0; bestD2[k] = float.MaxValue; }

                for (int hi = 0; hi < baseVertices.Length; hi++)
                {
                    Vector3 hp = baseVertices[hi];
                    float dx = hp.x - ap.x;
                    float dy = hp.y - ap.y;
                    float dz = hp.z - ap.z;
                    float d2 = dx * dx + dy * dy + dz * dz;
                    if (d2 >= bestD2[K - 1]) continue;

                    int pos = K - 1;
                    while (pos > 0 && d2 < bestD2[pos - 1])
                    {
                        bestD2[pos] = bestD2[pos - 1];
                        bestIdx[pos] = bestIdx[pos - 1];
                        pos--;
                    }
                    bestD2[pos] = d2;
                    bestIdx[pos] = hi;
                }

                float wSum = 0f;
                int rowOff = vi * K;
                for (int k = 0; k < K; k++)
                {
                    float w = Mathf.Exp(-bestD2[k] * invTwoSigma2);
                    flatIdx[rowOff + k] = bestIdx[k];
                    flatW[rowOff + k] = w;
                    wSum += w;
                }
                if (wSum > 1e-6f)
                {
                    float inv = 1f / wSum;
                    for (int k = 0; k < K; k++) flatW[rowOff + k] *= inv;
                }
                else
                {
                    flatW[rowOff] = 1f;
                }
            }

            accSmr.sharedMesh = cloned;
            donorAccMeshes.Add(new DonorAccMeshEntry
            {
                ClonedMesh = cloned,
                BaseVerts = accRaw,
                WorkVerts = new Vector3[nAcc],
                SampleIndices = flatIdx,
                SampleWeights = flatW,
                K = K,
            });
        }

        // 注册通用 head_optional 头饰（挂载在 a01..a10 或 Head 下），立刻并持续同步拟合后的头发表面位移。
        public void RegisterOptionalAccessory(Transform accTransform, string attachBoneName)
        {
            if (accTransform == null || string.IsNullOrEmpty(attachBoneName)) return;
            optionalAccessories.Add(new OptionalAccEntry
            {
                Target = accTransform,
                BaseLocalPos = accTransform.localPosition,
                BoneName = attachBoneName,
            });
            UpdateOptionalAccessories(logFirst: true);
        }

        public void ApplyTweaks(GachaHairTweaks tweaks)
        {
            if (clonedMesh == null || baseVertices == null || workVertices == null) return;

            float fitBlend = Mathf.Clamp(tweaks.FitBlend, 0f, 1.5f);
            float sx = Mathf.Clamp(tweaks.ScaleX <= 0f ? 1f : tweaks.ScaleX, 0.72f, 1.38f);
            float sy = Mathf.Clamp(tweaks.ScaleY <= 0f ? 1f : tweaks.ScaleY, 0.72f, 1.38f);
            float sz = Mathf.Clamp(tweaks.ScaleZ <= 0f ? 1f : tweaks.ScaleZ, 0.72f, 1.38f);
            float oy = Mathf.Clamp(tweaks.OffsetYMm, -60f, 60f) * 0.001f;
            float oz = Mathf.Clamp(tweaks.OffsetZMm, -60f, 60f) * 0.001f;
            float protect = Mathf.Clamp01(tweaks.TipProtect);
            float bangY = Mathf.Clamp(tweaks.BangOffsetYMm, -10f, 10f) * 0.001f;
            float bangZ = Mathf.Clamp(tweaks.BangOffsetZMm, -8f, 8f) * 0.001f;

            bool hasDeltas = fitDeltas != null && fitDeltas.Length == baseVertices.Length;
            float px = skullPivot.x;
            float py = skullPivot.y;
            float pz = skullPivot.z;

            for (int i = 0; i < baseVertices.Length; i++)
            {
                Vector3 p = baseVertices[i];
                if (hasDeltas)
                {
                    Vector3 d = fitDeltas[i];
                    p.x += d.x * fitBlend;
                    p.y += d.y * fitBlend;
                    p.z += d.z * fitBlend;
                }
                // 保护只作用于手动缩放和偏移，不削弱自动拟合，也不改变原始蒙皮权重。
                Vector2 region = regionWeights[i];
                float follow = 1f - protect * region.x;
                p.x += (p.x - px) * (sx - 1f) * follow;
                p.y += ((p.y - py) * (sy - 1f) + oy) * follow + bangY * region.y;
                p.z += ((p.z - pz) * (sz - 1f) + oz) * follow + bangZ * region.y;
                workVertices[i] = p;
            }

            clonedMesh.vertices = workVertices;
            clonedMesh.RecalculateBounds();

            UpdateDonorAccMeshes();
            UpdateOptionalAccessories(logFirst: false);
        }

        void UpdateDonorAccMeshes()
        {
            if (donorAccMeshes.Count == 0 || baseVertices == null || workVertices == null) return;
            for (int e = 0; e < donorAccMeshes.Count; e++)
            {
                var entry = donorAccMeshes[e];
                if (entry.ClonedMesh == null) continue;
                int n = entry.BaseVerts.Length;
                int K = entry.K;
                for (int vi = 0; vi < n; vi++)
                {
                    Vector3 accDelta = Vector3.zero;
                    int rowOff = vi * K;
                    for (int k = 0; k < K; k++)
                    {
                        int hi = entry.SampleIndices[rowOff + k];
                        float w = entry.SampleWeights[rowOff + k];
                        accDelta += (workVertices[hi] - baseVertices[hi]) * w;
                    }
                    entry.WorkVerts[vi] = entry.BaseVerts[vi] + accDelta;
                }
                entry.ClonedMesh.vertices = entry.WorkVerts;
                entry.ClonedMesh.RecalculateBounds();
            }
        }

        void UpdateOptionalAccessories(bool logFirst)
        {
            if (optionalAccessories.Count == 0 || baseVertices == null || workVertices == null) return;
            for (int i = 0; i < optionalAccessories.Count; i++)
            {
                var entry = optionalAccessories[i];
                if (entry.Target == null) continue;
                if (!anchorBindings.TryGetValue(entry.BoneName, out var binding))
                {
                    if (!anchorBindings.TryGetValue("Head", out binding)) continue;
                }
                Vector3 meanMeshDelta = Vector3.zero;
                for (int s = 0; s < binding.SampleIndices.Length; s++)
                {
                    int hi = binding.SampleIndices[s];
                    meanMeshDelta += (workVertices[hi] - baseVertices[hi]) * binding.SampleWeights[s];
                }
                Vector3 localDelta = binding.MeshToBoneRot * meanMeshDelta;
                entry.Target.localPosition = entry.BaseLocalPos + localDelta;
                if (logFirst && i == optionalAccessories.Count - 1)
                {
                    Debug.Log(
                        $"GACHA_ACC_FOLLOW bone={entry.BoneName} " +
                        $"meshDeltaMm=({meanMeshDelta.x * 1000f:F2},{meanMeshDelta.y * 1000f:F2},{meanMeshDelta.z * 1000f:F2}) " +
                        $"localDeltaMm=({localDelta.x * 1000f:F2},{localDelta.y * 1000f:F2},{localDelta.z * 1000f:F2})"
                    );
                }
            }
        }

        static void BuildNearestSamples(Vector3[] verts, Vector3 queryPos, float minY, int maxK, float sigma, out int[] outIdx, out float[] outW)
        {
            int kCount = Mathf.Min(maxK, verts.Length);
            var bestIdx = new int[kCount];
            var bestD2 = new float[kCount];
            for (int k = 0; k < kCount; k++) { bestIdx[k] = -1; bestD2[k] = float.MaxValue; }

            int found = 0;
            for (int i = 0; i < verts.Length; i++)
            {
                Vector3 v = verts[i];
                if (v.y < minY) continue;
                float dx = v.x - queryPos.x;
                float dy = v.y - queryPos.y;
                float dz = v.z - queryPos.z;
                float d2 = dx * dx + dy * dy + dz * dz;
                if (d2 >= bestD2[kCount - 1]) continue;

                int pos = kCount - 1;
                while (pos > 0 && d2 < bestD2[pos - 1])
                {
                    bestD2[pos] = bestD2[pos - 1];
                    bestIdx[pos] = bestIdx[pos - 1];
                    pos--;
                }
                bestD2[pos] = d2;
                bestIdx[pos] = i;
                if (found < kCount) found++;
            }

            if (found == 0)
            {
                outIdx = Array.Empty<int>();
                outW = Array.Empty<float>();
                return;
            }

            outIdx = new int[found];
            outW = new float[found];
            float invTwoSigma2 = 1f / (2f * sigma * sigma);
            float wSum = 0f;
            for (int k = 0; k < found; k++)
            {
                outIdx[k] = bestIdx[k];
                float w = Mathf.Exp(-bestD2[k] * invTwoSigma2);
                outW[k] = w;
                wSum += w;
            }
            if (wSum > 1e-6f)
            {
                float inv = 1f / wSum;
                for (int k = 0; k < found; k++) outW[k] *= inv;
            }
            else
            {
                outW[0] = 1f;
            }
        }

        void OnDestroy()
        {
            if (clonedMesh != null)
            {
                UnityEngine.Object.Destroy(clonedMesh);
                clonedMesh = null;
            }
            for (int i = 0; i < donorAccMeshes.Count; i++)
            {
                if (donorAccMeshes[i].ClonedMesh != null)
                    UnityEngine.Object.Destroy(donorAccMeshes[i].ClonedMesh);
            }
            donorAccMeshes.Clear();
            optionalAccessories.Clear();
            anchorBindings.Clear();
        }
    }

    // 跨角色 3D 发型嫁接器：
    // 保留供体角色 A 完整的 Neck -> Head -> EX_*_hair_* 骨骼与 UTJ SpringBone 物理链路，
    // 将目标角色 B 的 Face 网格（含完整 59 个 BlendShape 与 5 套面部材质）重绑到供体 Head/Neck 上，
    // 同时对供体 Hair 网格应用 Python 计算的颅骨+眼高贴合位移场（保留原始 bindposes/权重以维持原版物理）。
    public static class GachaHairSwapper
    {
        const uint MagicShfd = 0x44464853; // ASCII "SHFD" little-endian
        const int HeaderBytes = 24;

        public static bool TryParseFitDelta(byte[] bytes, int expectedVertexCount, out Vector3 skullPivot, out Vector3[] deltas)
        {
            skullPivot = new Vector3(0f, 0.085f, 0.005f);
            deltas = null;
            if (bytes == null || bytes.Length < HeaderBytes || expectedVertexCount <= 0) return false;

            uint magic = BitConverter.ToUInt32(bytes, 0);
            uint version = BitConverter.ToUInt32(bytes, 4);
            int count = (int)BitConverter.ToUInt32(bytes, 8);
            if (magic != MagicShfd || version != 1 || count != expectedVertexCount)
            {
                Debug.LogWarning($"GACHA_HAIR_DELTA_MISMATCH magic=0x{magic:X8} ver={version} count={count} expected={expectedVertexCount}");
                return false;
            }

            int requiredBytes = HeaderBytes + count * 12;
            if (bytes.Length < requiredBytes)
            {
                Debug.LogWarning($"GACHA_HAIR_DELTA_TRUNCATED bytes={bytes.Length} required={requiredBytes}");
                return false;
            }

            float px = BitConverter.ToSingle(bytes, 12);
            float py = BitConverter.ToSingle(bytes, 16);
            float pz = BitConverter.ToSingle(bytes, 20);
            if (float.IsNaN(px) || float.IsNaN(py) || float.IsNaN(pz)) return false;
            skullPivot = new Vector3(px, py, pz);

            var arr = new Vector3[count];
            int offset = HeaderBytes;
            for (int i = 0; i < count; i++)
            {
                float dx = BitConverter.ToSingle(bytes, offset);
                float dy = BitConverter.ToSingle(bytes, offset + 4);
                float dz = BitConverter.ToSingle(bytes, offset + 8);
                offset += 12;
                if (float.IsNaN(dx) || float.IsNaN(dy) || float.IsNaN(dz) ||
                    float.IsInfinity(dx) || float.IsInfinity(dy) || float.IsInfinity(dz))
                {
                    arr[i] = Vector3.zero;
                }
                else
                {
                    arr[i] = new Vector3(dx, dy, dz);
                }
            }

            deltas = arr;
            return true;
        }

        public static SkinnedMeshRenderer[] GraftDonorHair(
            GameObject targetFaceRoot,
            GameObject donorFaceRoot,
            GameObject newBody,
            byte[] fitDeltaBytes,
            Texture2D posXMainTex,
            Texture2D posXShadowTex,
            bool stripDonorAcc,
            GachaHairTweaks initialTweaks,
            List<Material> runtimeClonedMaterials,
            out SkinnedMeshRenderer faceMain,
            out GachaHairSwapRuntime runtime)
        {
            faceMain = null;
            runtime = null;

            var targetRenderers = targetFaceRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            var targetFaceSmr = targetRenderers.FirstOrDefault(r => r.name.Equals("Face", StringComparison.OrdinalIgnoreCase))
                ?? targetRenderers.FirstOrDefault();

            var donorRenderers = donorFaceRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            var donorHairSmr = donorRenderers.FirstOrDefault(r => r.name.Equals("Hair", StringComparison.OrdinalIgnoreCase))
                ?? donorRenderers.FirstOrDefault(r => r.name.StartsWith("Hair", StringComparison.OrdinalIgnoreCase));

            if (targetFaceSmr == null || donorHairSmr == null)
            {
                throw new InvalidOperationException(
                    $"跨角色发型嫁接失败：targetFace={targetFaceSmr != null}, donorHair={donorHairSmr != null}");
            }

            Transform donorBoneRoot = donorHairSmr.rootBone != null ? donorHairSmr.rootBone : donorFaceRoot.transform;
            Transform donorNeck = FindDeep(donorBoneRoot, "Neck") ?? FindDeep(donorFaceRoot.transform, "Neck");
            Transform donorHead = FindDeep(donorBoneRoot, "Head") ?? FindDeep(donorFaceRoot.transform, "Head");
            if (donorNeck == null || donorHead == null)
            {
                throw new InvalidOperationException(
                    $"供体发型骨骼缺失：donorNeck={donorNeck != null}, donorHead={donorHead != null}");
            }

            // 建立供体完整骨骼字典，把目标 Face 的 bones 数组逐槽位重绑到供体骨架上（保持数组长度与 bindposes 一致）。
            var donorBoneMap = new Dictionary<string, Transform>(StringComparer.Ordinal);
            foreach (var t in donorFaceRoot.GetComponentsInChildren<Transform>(true))
            {
                if (!donorBoneMap.ContainsKey(t.name)) donorBoneMap[t.name] = t;
            }

            var targetBones = targetFaceSmr.bones;
            if (targetBones != null && targetBones.Length > 0)
            {
                var remapped = new Transform[targetBones.Length];
                for (int i = 0; i < targetBones.Length; i++)
                {
                    var b = targetBones[i];
                    if (b != null && donorBoneMap.TryGetValue(b.name, out var mapped))
                    {
                        remapped[i] = mapped;
                    }
                    else
                    {
                        // Face 蒙皮权重只落在 Neck/Head；FBX 导出的其余零权重占位槽位指向 donorHead 以保持数组有效。
                        remapped[i] = donorHead;
                    }
                }
                targetFaceSmr.bones = remapped;
            }
            // 供体 Hair 的 rootBone 往往是 Head，而 ModelCombineSetup 需要从 rootBone 向下找到 Neck 与 Head；
            // 因此优先复用供体原 Face 的 rootBone（含 Neck -> Head），否则直接指向 donorNeck。
            var donorFaceSmr = donorRenderers.FirstOrDefault(r => r.name.Equals("Face", StringComparison.OrdinalIgnoreCase));
            Transform donorRootForFace = (donorFaceSmr != null && donorFaceSmr.rootBone != null && FindDeep(donorFaceSmr.rootBone, "Neck") != null)
                ? donorFaceSmr.rootBone
                : donorNeck;
            targetFaceSmr.rootBone = donorRootForFace;

            // 将目标 Face 节点迁入供体根下，保持与供体原 Face 相同的局部变换。
            Vector3 refPos = donorFaceSmr != null ? donorFaceSmr.transform.localPosition : Vector3.zero;
            Quaternion refRot = donorFaceSmr != null ? donorFaceSmr.transform.localRotation : Quaternion.identity;
            Vector3 refScale = donorFaceSmr != null ? donorFaceSmr.transform.localScale : Vector3.one;

            targetFaceSmr.transform.SetParent(donorFaceRoot.transform, false);
            targetFaceSmr.transform.localPosition = refPos;
            targetFaceSmr.transform.localRotation = refRot;
            targetFaceSmr.transform.localScale = refScale;
            targetFaceSmr.name = "Face";

            // 筛选最终保留的渲染器列表（目标 Face + 供体 Hair；若不剥离发饰则同时保留供体 Acc）。
            var kept = new List<SkinnedMeshRenderer> { targetFaceSmr };
            for (int i = 0; i < donorRenderers.Length; i++)
            {
                var r = donorRenderers[i];
                if (r == null) continue;
                bool isFace = r.name.Equals("Face", StringComparison.OrdinalIgnoreCase);
                bool isHair = r.name.Equals("Hair", StringComparison.OrdinalIgnoreCase)
                    || r.name.StartsWith("Hair", StringComparison.OrdinalIgnoreCase);
                if (isFace)
                {
                    RemoveRendererSafely(r);
                    continue;
                }
                if (!isHair && stripDonorAcc)
                {
                    RemoveRendererSafely(r);
                    continue;
                }
                kept.Add(r);
            }

            // 剥离供体骨骼下可能存在的静态 MeshRenderer 发饰（部分发型在 Head 子节点挂静态饰品）。
            if (stripDonorAcc)
            {
                foreach (var mr in donorFaceRoot.GetComponentsInChildren<MeshRenderer>(true))
                {
                    if (mr == null) continue;
                    mr.enabled = false;
                }
            }

            // 克隆供体主 Hair 网格并应用 Python 计算的 3D 贴合位移（以及可选的左右分色双子网格切分）。
            if (donorHairSmr.sharedMesh != null)
            {
                Mesh cloned = UnityEngine.Object.Instantiate(donorHairSmr.sharedMesh);
                cloned.name = donorHairSmr.sharedMesh.name + "_Swapped";

                if (cloned.isReadable)
                {
                    Vector3[] rawVerts = cloned.vertices;
                    Vector3 pivot = ComputeDefaultSkullPivot(rawVerts);
                    Vector3[] deltas = null;
                    if (fitDeltaBytes != null && fitDeltaBytes.Length >= HeaderBytes)
                    {
                        if (TryParseFitDelta(fitDeltaBytes, rawVerts.Length, out var parsedPivot, out var parsedDeltas))
                        {
                            pivot = parsedPivot;
                            deltas = parsedDeltas;
                        }
                    }

                    // 可选左右分色双子网格切分（x < 0 用原染色贴图，x >= 0 用 posXMainTex / posXShadowTex）。
                    if (posXMainTex != null)
                    {
                        ApplySplitPosXSubmesh(donorHairSmr, cloned, rawVerts, posXMainTex, posXShadowTex, runtimeClonedMaterials);
                    }

                    donorHairSmr.sharedMesh = cloned;
                    runtime = newBody.GetComponent<GachaHairSwapRuntime>() ?? newBody.AddComponent<GachaHairSwapRuntime>();
                    runtime.Initialize(cloned, rawVerts, deltas, pivot, donorHairSmr.bones);
                    runtime.CaptureBoneAnchors(donorHairSmr, donorHead);
                    if (!stripDonorAcc)
                    {
                        for (int k = 0; k < kept.Count; k++)
                        {
                            var kr = kept[k];
                            if (kr == null || kr == targetFaceSmr || kr == donorHairSmr) continue;
                            runtime.RegisterDonorAccRenderer(kr);
                        }
                    }
                    runtime.ApplyTweaks(initialTweaks);

                    Debug.Log(
                        $"GACHA_HAIR_SWAP_APPLIED verts={rawVerts.Length} hasDelta={deltas != null} " +
                        $"splitPosX={posXMainTex != null} stripAcc={stripDonorAcc} keptRenderers={kept.Count}"
                    );
                }
                else
                {
                    Debug.LogWarning("GACHA_HAIR_MESH_NOT_READABLE mesh=" + cloned.name + "（跳过顶点贴合，保持原供体形状）");
                    UnityEngine.Object.Destroy(cloned);
                }
            }

            faceMain = targetFaceSmr;
            return kept.ToArray();
        }

        static Vector3 ComputeDefaultSkullPivot(Vector3[] verts)
        {
            if (verts == null || verts.Length == 0) return new Vector3(0f, 0.085f, 0.005f);
            float maxY = float.NegativeInfinity;
            for (int i = 0; i < verts.Length; i++)
            {
                if (verts[i].y > maxY) maxY = verts[i].y;
            }
            float yCut = maxY - 0.14f;
            Vector3 sum = Vector3.zero;
            int cnt = 0;
            for (int i = 0; i < verts.Length; i++)
            {
                if (verts[i].y >= yCut)
                {
                    sum += verts[i];
                    cnt++;
                }
            }
            if (cnt == 0) return new Vector3(0f, 0.085f, 0.005f);
            Vector3 avg = sum / cnt;
            return new Vector3(0f, avg.y, avg.z);
        }

        static void ApplySplitPosXSubmesh(
            SkinnedMeshRenderer hairSmr,
            Mesh mesh,
            Vector3[] verts,
            Texture2D posXMainTex,
            Texture2D posXShadowTex,
            List<Material> runtimeClonedMaterials)
        {
            var srcMats = hairSmr.sharedMaterials;
            if (srcMats == null || srcMats.Length == 0) return;

            int oldSubCount = mesh.subMeshCount;
            var newTriLists = new List<int[]>();
            var newMats = new List<Material>();

            for (int s = 0; s < oldSubCount; s++)
            {
                int[] tris = mesh.GetTriangles(s);
                Material baseMat = s < srcMats.Length ? srcMats[s] : srcMats[0];
                if (tris == null || tris.Length < 3 || baseMat == null) continue;

                var negTris = new List<int>(tris.Length / 2);
                var posTris = new List<int>(tris.Length / 2);

                for (int i = 0; i + 2 < tris.Length; i += 3)
                {
                    int i0 = tris[i], i1 = tris[i + 1], i2 = tris[i + 2];
                    float cx = (verts[i0].x + verts[i1].x + verts[i2].x) * (1f / 3f);
                    if (cx < 0f)
                    {
                        negTris.Add(i0);
                        negTris.Add(i1);
                        negTris.Add(i2);
                    }
                    else
                    {
                        posTris.Add(i0);
                        posTris.Add(i1);
                        posTris.Add(i2);
                    }
                }

                if (negTris.Count > 0)
                {
                    newTriLists.Add(negTris.ToArray());
                    newMats.Add(baseMat);
                }
                if (posTris.Count > 0)
                {
                    // 必须严格保持材质名为原名（如 mtl_chr_hair_00），确保 CharacterModel 正确识别并写入 2451 渲染队列与睫毛透发模板。
                    var posMat = new Material(baseMat) { name = baseMat.name };
                    posMat.SetTexture(ShaderPropertyID.MAIN_TEX_ID, posXMainTex);
                    if (posXShadowTex != null) posMat.SetTexture(ShaderPropertyID.SHADOW_TEX_ID, posXShadowTex);
                    runtimeClonedMaterials?.Add(posMat);

                    newTriLists.Add(posTris.ToArray());
                    newMats.Add(posMat);
                }
            }

            if (newTriLists.Count == 0) return;
            mesh.subMeshCount = newTriLists.Count;
            for (int i = 0; i < newTriLists.Count; i++)
            {
                mesh.SetTriangles(newTriLists[i], i, false);
            }
            hairSmr.sharedMaterials = newMats.ToArray();
        }

        static void RemoveRendererSafely(SkinnedMeshRenderer r)
        {
            if (r == null) return;
            if (r.transform.childCount == 0)
            {
                r.gameObject.SetActive(false);
                r.transform.SetParent(null);
                UnityEngine.Object.Destroy(r.gameObject);
            }
            else
            {
                r.enabled = false;
                UnityEngine.Object.Destroy(r);
            }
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
