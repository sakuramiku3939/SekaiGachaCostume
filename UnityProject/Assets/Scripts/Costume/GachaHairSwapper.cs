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

        public static GachaHairTweaks Default => new GachaHairTweaks
        {
            FitBlend = 1f,
            ScaleX = 1f,
            ScaleY = 1f,
            ScaleZ = 1f,
            OffsetYMm = 0f,
            OffsetZMm = 0f,
        };
    }

    // 挂在组装后的角色根节点上，支持 60fps 实时调节贴合强度/缩放/偏移，并在销毁时释放克隆网格。
    public sealed class GachaHairSwapRuntime : MonoBehaviour
    {
        Mesh clonedMesh;
        Vector3[] baseVertices;
        Vector3[] fitDeltas;
        Vector3[] workVertices;
        Vector3 skullPivot;

        public void Initialize(Mesh mesh, Vector3[] rawVertices, Vector3[] deltas, Vector3 pivot)
        {
            clonedMesh = mesh;
            baseVertices = rawVertices;
            fitDeltas = deltas;
            skullPivot = pivot;
            workVertices = rawVertices != null ? new Vector3[rawVertices.Length] : null;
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
                workVertices[i] = new Vector3(
                    px + (p.x - px) * sx,
                    py + (p.y - py) * sy + oy,
                    pz + (p.z - pz) * sz + oz
                );
            }

            clonedMesh.vertices = workVertices;
            clonedMesh.RecalculateBounds();
        }

        void OnDestroy()
        {
            if (clonedMesh != null)
            {
                UnityEngine.Object.Destroy(clonedMesh);
                clonedMesh = null;
            }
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
                    runtime.Initialize(cloned, rawVerts, deltas, pivot);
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
