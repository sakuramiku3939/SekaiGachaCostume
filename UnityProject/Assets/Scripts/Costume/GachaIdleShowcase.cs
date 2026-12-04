using System;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace SekaiGacha
{
    // 官方换装间待机动作播放器（对应 Haruki-3D / character/motion/costume_setting/{id:02d}_00）：
    // 使用 PlayableGraph 双层混合（Layer 0 躯干骨骼 motion/motion_loop + Layer 1 面部表情 face/face_loop），
    // 先播放角色专属登场动作，结束后平滑淡入无限待机循环，完整保留原版睁眼眨眼与 UTJ SpringBone 物理。
    public sealed class GachaIdleShowcase : MonoBehaviour
    {
        const float CrossfadeDuration = 0.30f;

        PlayableGraph graph;
        AnimationLayerMixerPlayable layerMixer;
        AnimationMixerPlayable bodyMixer;
        AnimationMixerPlayable faceMixer;
        AnimationClipPlayable bodyIntro;
        AnimationClipPlayable bodyLoop;
        AnimationClipPlayable faceIntro;
        AnimationClipPlayable faceLoop;

        bool initialized;
        bool hasBodyIntro;
        bool hasBodyLoop;
        bool hasFaceIntro;
        bool hasFaceLoop;
        bool bodyLoopNative;
        bool faceLoopNative;
        bool playingIntro;
        bool paused;
        float introElapsed;
        float introDuration;
        float loopBodyDuration;
        float loopFaceDuration;

        public bool IsInitialized => initialized;

        public bool Initialize(Animator animator, AssetBundle motionBundle, bool playIntroFirst = true)
        {
            DisposeGraph();
            if (animator == null || motionBundle == null) return false;

            var allClips = motionBundle.LoadAllAssets<AnimationClip>();
            if (allClips == null || allClips.Length == 0)
            {
                Debug.LogWarning("GACHA_IDLE_NO_CLIPS motionBundle 不含 AnimationClip");
                return false;
            }

            AnimationClip clipMotion = FindClip(allClips, "motion");
            AnimationClip clipMotionLoop = FindClip(allClips, "motion_loop") ?? clipMotion;
            AnimationClip clipFace = FindClip(allClips, "face");
            AnimationClip clipFaceLoop = FindClip(allClips, "face_loop") ?? clipFace;

            if (clipMotionLoop == null && clipMotion == null)
            {
                clipMotionLoop = allClips[0];
            }

            hasBodyIntro = clipMotion != null;
            hasBodyLoop = clipMotionLoop != null;
            hasFaceIntro = clipFace != null;
            hasFaceLoop = clipFaceLoop != null;
            bodyLoopNative = hasBodyLoop && clipMotionLoop.isLooping;
            faceLoopNative = hasFaceLoop && clipFaceLoop.isLooping;

            introDuration = hasBodyIntro ? Mathf.Max(0.2f, clipMotion.length) : 0f;
            loopBodyDuration = hasBodyLoop ? Mathf.Max(0.2f, clipMotionLoop.length) : 1f;
            loopFaceDuration = hasFaceLoop ? Mathf.Max(0.2f, clipFaceLoop.length) : 1f;

            animator.avatar = null;
            animator.applyRootMotion = false;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.Rebind();

            graph = PlayableGraph.Create("SekaiCostumeShopIdle");
            graph.SetTimeUpdateMode(DirectorUpdateMode.GameTime);
            var output = AnimationPlayableOutput.Create(graph, "IdleAnimation", animator);

            int layerCount = (hasFaceIntro || hasFaceLoop) ? 2 : 1;
            layerMixer = AnimationLayerMixerPlayable.Create(graph, layerCount);

            bodyMixer = AnimationMixerPlayable.Create(graph, 2);
            if (hasBodyIntro)
            {
                bodyIntro = AnimationClipPlayable.Create(graph, clipMotion);
                bodyIntro.SetApplyFootIK(false);
                bodyIntro.SetApplyPlayableIK(false);
                graph.Connect(bodyIntro, 0, bodyMixer, 0);
            }
            if (hasBodyLoop)
            {
                bodyLoop = AnimationClipPlayable.Create(graph, clipMotionLoop);
                bodyLoop.SetApplyFootIK(false);
                bodyLoop.SetApplyPlayableIK(false);
                graph.Connect(bodyLoop, 0, bodyMixer, 1);
            }
            graph.Connect(bodyMixer, 0, layerMixer, 0);
            layerMixer.SetInputWeight(0, 1f);

            if (layerCount > 1)
            {
                faceMixer = AnimationMixerPlayable.Create(graph, 2);
                if (hasFaceIntro)
                {
                    faceIntro = AnimationClipPlayable.Create(graph, clipFace);
                    faceIntro.SetApplyFootIK(false);
                    faceIntro.SetApplyPlayableIK(false);
                    graph.Connect(faceIntro, 0, faceMixer, 0);
                }
                if (hasFaceLoop)
                {
                    faceLoop = AnimationClipPlayable.Create(graph, clipFaceLoop);
                    faceLoop.SetApplyFootIK(false);
                    faceLoop.SetApplyPlayableIK(false);
                    graph.Connect(faceLoop, 0, faceMixer, 1);
                }
                graph.Connect(faceMixer, 0, layerMixer, 1);
                layerMixer.SetLayerAdditive(1, false);
                layerMixer.SetInputWeight(1, 1f);
            }

            output.SetSourcePlayable(layerMixer);
            initialized = true;

            if (playIntroFirst && hasBodyIntro)
                ReplayIntro();
            else
                JumpToLoop();

            graph.Play();
            graph.Evaluate(0f);

            Debug.Log(
                $"GACHA_IDLE_READY motion={(hasBodyIntro ? clipMotion.length.ToString("F2") : "none")}s " +
                $"loop={(hasBodyLoop ? clipMotionLoop.length.ToString("F2") : "none")}s " +
                $"face={(hasFaceLoop ? clipFaceLoop.length.ToString("F2") : "none")}s"
            );
            return true;
        }

        public void ReplayIntro()
        {
            if (!initialized || !graph.IsValid()) return;
            if (!hasBodyIntro)
            {
                JumpToLoop();
                return;
            }
            playingIntro = true;
            introElapsed = 0f;
            if (bodyIntro.IsValid()) bodyIntro.SetTime(0.0);
            if (bodyLoop.IsValid()) bodyLoop.SetTime(0.0);
            bodyMixer.SetInputWeight(0, 1f);
            bodyMixer.SetInputWeight(1, 0f);

            if (faceMixer.IsValid())
            {
                if (faceIntro.IsValid()) faceIntro.SetTime(0.0);
                if (faceLoop.IsValid()) faceLoop.SetTime(0.0);
                faceMixer.SetInputWeight(0, hasFaceIntro ? 1f : 0f);
                faceMixer.SetInputWeight(1, hasFaceIntro ? 0f : 1f);
            }
        }

        public void JumpToLoop()
        {
            if (!initialized || !graph.IsValid()) return;
            playingIntro = false;
            if (bodyLoop.IsValid()) bodyLoop.SetTime(0.0);
            bodyMixer.SetInputWeight(0, 0f);
            bodyMixer.SetInputWeight(1, 1f);

            if (faceMixer.IsValid())
            {
                if (faceLoop.IsValid()) faceLoop.SetTime(0.0);
                faceMixer.SetInputWeight(0, 0f);
                faceMixer.SetInputWeight(1, 1f);
            }
        }

        public void SetPaused(bool isPaused)
        {
            paused = isPaused;
            if (!initialized || !graph.IsValid()) return;
            int count = graph.GetRootPlayableCount();
            for (int i = 0; i < count; i++)
            {
                graph.GetRootPlayable(i).SetSpeed(paused ? 0.0 : 1.0);
            }
        }

        void Update()
        {
            if (!initialized || !graph.IsValid() || paused) return;

            if (playingIntro)
            {
                introElapsed += Time.deltaTime;
                float fadeStart = Mathf.Max(0f, introDuration - CrossfadeDuration);
                if (introElapsed >= introDuration)
                {
                    playingIntro = false;
                    bodyMixer.SetInputWeight(0, 0f);
                    bodyMixer.SetInputWeight(1, 1f);
                    if (faceMixer.IsValid())
                    {
                        faceMixer.SetInputWeight(0, 0f);
                        faceMixer.SetInputWeight(1, 1f);
                    }
                }
                else if (introElapsed >= fadeStart)
                {
                    float u = Mathf.Clamp01((introElapsed - fadeStart) / CrossfadeDuration);
                    float smooth = u * u * (3f - 2f * u);
                    if (introElapsed - Time.deltaTime < fadeStart)
                    {
                        if (bodyLoop.IsValid()) bodyLoop.SetTime(0.0);
                        if (faceLoop.IsValid()) faceLoop.SetTime(0.0);
                    }
                    bodyMixer.SetInputWeight(0, 1f - smooth);
                    bodyMixer.SetInputWeight(1, smooth);
                    if (faceMixer.IsValid() && hasFaceIntro && hasFaceLoop)
                    {
                        faceMixer.SetInputWeight(0, 1f - smooth);
                        faceMixer.SetInputWeight(1, smooth);
                    }
                }
            }
            else
            {
                // 仅当原动画片段未勾选 m_LoopTime 时手动回绕，避免已原生循环片段出现跳帧
                if (!bodyLoopNative && bodyLoop.IsValid() && loopBodyDuration > 0.2f && bodyLoop.GetTime() >= loopBodyDuration)
                {
                    bodyLoop.SetTime(bodyLoop.GetTime() % loopBodyDuration);
                }
                if (!faceLoopNative && faceLoop.IsValid() && loopFaceDuration > 0.2f && faceLoop.GetTime() >= loopFaceDuration)
                {
                    faceLoop.SetTime(faceLoop.GetTime() % loopFaceDuration);
                }
            }
        }

        static AnimationClip FindClip(AnimationClip[] clips, string exactName)
        {
            for (int i = 0; i < clips.Length; i++)
            {
                if (clips[i] != null && clips[i].name.Equals(exactName, StringComparison.OrdinalIgnoreCase))
                    return clips[i];
            }
            return null;
        }

        public void DisposeGraph()
        {
            initialized = false;
            playingIntro = false;
            if (graph.IsValid())
            {
                graph.Destroy();
            }
        }

        void OnDestroy()
        {
            DisposeGraph();
        }
    }
}
