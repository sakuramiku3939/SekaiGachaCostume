using UnityEngine;

namespace SekaiGacha
{
    // 360° 动态检视轨道相机：
    // 仅在 Studio 检视模式下生效，于 LateUpdate（执行顺序 1000，晚于 Timeline 相机轨道求值）平滑覆写主相机位姿；
    // 退出检视模式时自动还原相机原始 FOV / 近远裁剪面，对正常抽卡运镜零干扰。
    [DefaultExecutionOrder(1000)]
    public sealed class GachaStudioCamera : MonoBehaviour
    {
        public bool Active { get; private set; }
        public bool Turntable { get; set; }

        Camera targetCamera;
        Transform headAnchor;
        Transform hipAnchor;

        bool hasSavedCameraState;
        float savedFov;
        float savedNear;
        float savedFar;

        Vector3 baseFrontDir = Vector3.back;
        Vector3 smoothedFocusPos;
        bool hasFocusPos;

        float yawDeg;
        float pitchDeg = 3f;
        float distance = 0.72f;
        float fov = 28f;
        float focusHeightT = 1f;
        Vector3 panOffset = new Vector3(0f, -0.02f, 0f);

        float targetYawDeg;
        float targetPitchDeg = 3f;
        float targetDistance = 0.72f;
        float targetFov = 28f;
        float targetFocusHeightT = 1f;
        Vector3 targetPanOffset = new Vector3(0f, -0.02f, 0f);

        bool draggingOrbit;
        bool draggingPan;
        Vector3 lastMousePos;
        float lastPinchDist;

        public void Activate(Camera cam, Transform head, Transform hip, bool preserveAngle, Transform frontRef = null)
        {
            if (targetCamera != null && targetCamera != cam && hasSavedCameraState)
            {
                RestoreCameraState();
            }

            targetCamera = cam;
            headAnchor = head;
            hipAnchor = hip;

            if (targetCamera != null)
            {
                if (!hasSavedCameraState)
                {
                    savedFov = targetCamera.fieldOfView;
                    savedNear = targetCamera.nearClipPlane;
                    savedFar = targetCamera.farClipPlane;
                    hasSavedCameraState = true;
                }

                // 仅在相机尚未由检视控制器接管时标定正脸水平朝向：
                // 换装间待机模式下优先采用角色根节点正前向（避免登场动作初期歪头偏移）；其余沿用 Head.forward。
                Transform orientSrc = frontRef != null ? frontRef : headAnchor;
                if (!Active && orientSrc != null)
                {
                    Vector3 fwd = orientSrc.forward;
                    fwd.y = 0f;
                    if (fwd.sqrMagnitude > 0.0004f)
                    {
                        baseFrontDir = fwd.normalized;
                    }
                    else
                    {
                        baseFrontDir = Vector3.forward;
                    }
                }
            }

            Active = targetCamera != null;
            hasFocusPos = false;
            draggingOrbit = false;
            draggingPan = false;
            lastPinchDist = 0f;

            if (!preserveAngle)
            {
                ApplyPreset("face_front", instant: true);
            }
            else if (Active)
            {
                UpdateCameraTransform(instant: true);
            }
        }

        public void Deactivate()
        {
            Active = false;
            Turntable = false;
            draggingOrbit = false;
            draggingPan = false;
            RestoreCameraState();
            targetCamera = null;
            headAnchor = null;
            hipAnchor = null;
            hasFocusPos = false;
        }

        void RestoreCameraState()
        {
            if (targetCamera != null && hasSavedCameraState)
            {
                targetCamera.fieldOfView = savedFov;
                targetCamera.nearClipPlane = savedNear;
                targetCamera.farClipPlane = savedFar;
            }
            hasSavedCameraState = false;
        }

        public void SetOrbit(float? yaw, float? pitch, float? dist, bool instant = false)
        {
            if (yaw.HasValue) { Turntable = false; targetYawDeg = yaw.Value; }
            if (pitch.HasValue) targetPitchDeg = Mathf.Clamp(pitch.Value, -55f, 78f);
            if (dist.HasValue) targetDistance = Mathf.Clamp(dist.Value, 0.32f, 3.8f);
            if (instant)
            {
                yawDeg = targetYawDeg;
                pitchDeg = targetPitchDeg;
                distance = targetDistance;
                if (Active) UpdateCameraTransform(instant: true);
            }
        }

        public void ApplyPreset(string preset, bool instant = false)
        {
            string p = (preset ?? "face_front").Trim().ToLowerInvariant();
            switch (p)
            {
                case "face_closeup":
                case "closeup":
                    targetYawDeg = 0f;
                    targetPitchDeg = 1f;
                    targetDistance = 0.45f;
                    targetFov = 26f;
                    targetFocusHeightT = 1f;
                    targetPanOffset = new Vector3(0f, -0.008f, 0f);
                    break;
                case "face_34_l":
                case "left_34":
                    targetYawDeg = -36f;
                    targetPitchDeg = 4f;
                    targetDistance = 0.72f;
                    targetFov = 28f;
                    targetFocusHeightT = 1f;
                    targetPanOffset = new Vector3(0f, -0.02f, 0f);
                    break;
                case "face_34_r":
                case "right_34":
                    targetYawDeg = 36f;
                    targetPitchDeg = 4f;
                    targetDistance = 0.72f;
                    targetFov = 28f;
                    targetFocusHeightT = 1f;
                    targetPanOffset = new Vector3(0f, -0.02f, 0f);
                    break;
                case "side_l":
                case "side":
                    targetYawDeg = -85f;
                    targetPitchDeg = 4f;
                    targetDistance = 0.78f;
                    targetFov = 28f;
                    targetFocusHeightT = 1f;
                    targetPanOffset = new Vector3(0f, -0.02f, 0f);
                    break;
                case "side_r":
                    targetYawDeg = 85f;
                    targetPitchDeg = 4f;
                    targetDistance = 0.78f;
                    targetFov = 28f;
                    targetFocusHeightT = 1f;
                    targetPanOffset = new Vector3(0f, -0.02f, 0f);
                    break;
                case "back":
                    targetYawDeg = 180f;
                    targetPitchDeg = 7f;
                    targetDistance = 0.86f;
                    targetFov = 30f;
                    targetFocusHeightT = 0.94f;
                    targetPanOffset = new Vector3(0f, -0.03f, 0f);
                    break;
                case "top":
                    targetYawDeg = 15f;
                    targetPitchDeg = 56f;
                    targetDistance = 0.78f;
                    targetFov = 30f;
                    targetFocusHeightT = 1f;
                    targetPanOffset = new Vector3(0f, 0.02f, 0f);
                    break;
                case "bust":
                    targetYawDeg = 12f;
                    targetPitchDeg = 5f;
                    targetDistance = 1.25f;
                    targetFov = 32f;
                    targetFocusHeightT = 0.72f;
                    targetPanOffset = new Vector3(0f, -0.05f, 0f);
                    break;
                case "full":
                    targetYawDeg = 0f;
                    targetPitchDeg = 6f;
                    targetDistance = 2.55f;
                    targetFov = 36f;
                    targetFocusHeightT = 0.15f;
                    targetPanOffset = new Vector3(0f, -0.08f, 0f);
                    break;
                case "face_front":
                default:
                    targetYawDeg = 0f;
                    targetPitchDeg = 2f;
                    targetDistance = 0.68f;
                    targetFov = 28f;
                    targetFocusHeightT = 1f;
                    targetPanOffset = new Vector3(0f, -0.02f, 0f);
                    break;
            }

            if (instant)
            {
                yawDeg = targetYawDeg;
                pitchDeg = targetPitchDeg;
                distance = targetDistance;
                fov = targetFov;
                focusHeightT = targetFocusHeightT;
                panOffset = targetPanOffset;
                if (Active) UpdateCameraTransform(instant: true);
            }
        }

        void Update()
        {
            if (!Active || targetCamera == null) return;

            HandlePointerInput();

            if (Turntable && !draggingOrbit && !draggingPan)
            {
                targetYawDeg += 26f * Time.unscaledDeltaTime;
            }
        }

        void LateUpdate()
        {
            if (!Active || targetCamera == null) return;
            UpdateCameraTransform(instant: false);
        }

        void HandlePointerInput()
        {
            if (Input.touchCount == 1)
            {
                Touch t = Input.GetTouch(0);
                if (t.phase == TouchPhase.Moved)
                {
                    Turntable = false;
                    targetYawDeg += t.deltaPosition.x * 0.35f;
                    targetPitchDeg = Mathf.Clamp(targetPitchDeg - t.deltaPosition.y * 0.28f, -55f, 78f);
                }
                lastPinchDist = 0f;
                return;
            }
            if (Input.touchCount >= 2)
            {
                Touch t0 = Input.GetTouch(0);
                Touch t1 = Input.GetTouch(1);
                float curDist = Vector2.Distance(t0.position, t1.position);
                if (lastPinchDist > 1f)
                {
                    float delta = (curDist - lastPinchDist) * 0.004f;
                    targetDistance = Mathf.Clamp(targetDistance - delta, 0.32f, 3.8f);
                }
                lastPinchDist = curDist;
                return;
            }
            lastPinchDist = 0f;

            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            if (Input.GetMouseButtonDown(0))
            {
                if (shift) draggingPan = true;
                else draggingOrbit = true;
                lastMousePos = Input.mousePosition;
            }
            if (Input.GetMouseButtonDown(1) || Input.GetMouseButtonDown(2))
            {
                draggingPan = true;
                lastMousePos = Input.mousePosition;
            }

            if (Input.GetMouseButtonUp(0))
            {
                draggingOrbit = false;
                if (shift) draggingPan = false;
            }
            if (Input.GetMouseButtonUp(1) || Input.GetMouseButtonUp(2))
            {
                draggingPan = false;
            }

            if (draggingOrbit || draggingPan)
            {
                Vector3 delta = Input.mousePosition - lastMousePos;
                lastMousePos = Input.mousePosition;

                if (draggingOrbit && delta.sqrMagnitude > 0.01f)
                {
                    Turntable = false;
                    targetYawDeg += delta.x * 0.42f;
                    targetPitchDeg = Mathf.Clamp(targetPitchDeg - delta.y * 0.32f, -55f, 78f);
                }
                else if (draggingPan && delta.sqrMagnitude > 0.01f)
                {
                    float panScale = Mathf.Max(0.0005f, distance * 0.0014f);
                    Vector3 right = targetCamera.transform.right;
                    Vector3 up = targetCamera.transform.up;
                    targetPanOffset -= right * (delta.x * panScale);
                    targetPanOffset -= up * (delta.y * panScale);
                    targetPanOffset.x = Mathf.Clamp(targetPanOffset.x, -0.7f, 0.7f);
                    targetPanOffset.y = Mathf.Clamp(targetPanOffset.y, -1.1f, 0.7f);
                    targetPanOffset.z = Mathf.Clamp(targetPanOffset.z, -0.7f, 0.7f);
                }
            }

            float scroll = Input.mouseScrollDelta.y;
            if (Mathf.Abs(scroll) > 0.001f)
            {
                float factor = Mathf.Pow(0.9f, scroll);
                targetDistance = Mathf.Clamp(targetDistance * factor, 0.32f, 3.8f);
            }
        }

        void UpdateCameraTransform(bool instant)
        {
            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);
            float t = instant ? 1f : (1f - Mathf.Exp(-14f * dt));

            yawDeg = Mathf.Lerp(yawDeg, targetYawDeg, t);
            pitchDeg = Mathf.Lerp(pitchDeg, targetPitchDeg, t);
            distance = Mathf.Lerp(distance, targetDistance, t);
            fov = Mathf.Lerp(fov, targetFov, t);
            focusHeightT = Mathf.Lerp(focusHeightT, targetFocusHeightT, t);
            panOffset = Vector3.Lerp(panOffset, targetPanOffset, t);

            Vector3 rawAnchor = ComputeAnchorPosition();
            if (!hasFocusPos || instant)
            {
                smoothedFocusPos = rawAnchor;
                hasFocusPos = true;
            }
            else
            {
                smoothedFocusPos = Vector3.Lerp(smoothedFocusPos, rawAnchor, 1f - Mathf.Exp(-8f * dt));
            }

            Vector3 lookAt = smoothedFocusPos + panOffset;
            Quaternion orbitRot = Quaternion.AngleAxis(yawDeg, Vector3.up);
            Vector3 horizDir = orbitRot * baseFrontDir;
            Vector3 rightAxis = Vector3.Cross(Vector3.up, horizDir);
            if (rightAxis.sqrMagnitude < 0.0001f) rightAxis = Vector3.right;
            else rightAxis.Normalize();

            Vector3 dir = Quaternion.AngleAxis(-pitchDeg, rightAxis) * horizDir;
            Vector3 camPos = lookAt + dir.normalized * distance;

            targetCamera.nearClipPlane = 0.04f;
            targetCamera.farClipPlane = Mathf.Max(savedFar, 120f);
            targetCamera.fieldOfView = fov;
            targetCamera.transform.SetPositionAndRotation(camPos, Quaternion.LookRotation(lookAt - camPos, Vector3.up));
        }

        Vector3 ComputeAnchorPosition()
        {
            if (headAnchor != null && hipAnchor != null)
            {
                // 按 PJSK Face bindpose 验证：Head 局部坐标 (-0.0444, 0, 0.01) 精确对应眼鼻面部中心。
                Vector3 headPos = headAnchor.TransformPoint(new Vector3(-0.0444f, 0f, 0.01f));
                Vector3 bodyCenter = Vector3.Lerp(hipAnchor.position, headPos, 0.35f);
                return Vector3.Lerp(bodyCenter, headPos, Mathf.Clamp01(focusHeightT));
            }
            if (headAnchor != null) return headAnchor.TransformPoint(new Vector3(-0.0444f, 0f, 0.01f));
            if (hipAnchor != null) return hipAnchor.position + Vector3.up * 0.52f;
            return new Vector3(0f, 1.38f, 0f);
        }
    }
}
