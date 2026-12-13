using System;
using DeltaAux.Flight;
using DeltaAux.Input;
using UnityEngine;
using UnityEngine.Rendering;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 콕핏 가상 듀얼 조이스틱(HOSAS) — 실제 입력을 그대로 보여 줌 (VR에서 손 · 스틱 위치 감각).
    ///   오른손 그립: Pitch(앞뒤 기울기) · Roll(좌우 기울기) · Yaw(트위스트)
    ///   왼손 그립:   Surge(앞뒤) · Strafe(좌우) · Heave(트위스트) — Cruise에서도 물리 스틱을 따라감 (freezeLeftInCruise로 고정 가능)
    ///   부가: 왼손 베이스 쓰로틀 슬라이더(cruiseThrottle 0..1), 햇 스위치 기울기, 트리거 당김
    ///
    /// 메시: 씬의 콕핏 좌석에 GripBase{L/R} · Grip{L/R} · GripHat{L/R}(Build Flight Test Scene의 조종간)이 있으면
    /// 그것을 그대로 쓰고 베이스 위에 회전 피벗을 끼워 넣음 (실행 중에만 — 씬은 안 바뀜). 없으면 프리미티브로 만듦.
    /// 입력은 PilotInput.Current (조종사 원본 — FBW 마스킹 전), 햇 · 트리거는 HOTAS 장치 값 (+ 키보드 방향키 = 왼손 햇).
    /// </summary>
    [DefaultExecutionOrder(95)]
    public sealed class VirtualJoystickAnimator : MonoBehaviour
    {
        [Serializable]
        public sealed class StickParts
        {
            [Tooltip("고정 베이스 (FBW 선택 메뉴 위치 기준)")] public Transform anchor;
            [Tooltip("그립 회전 피벗 (베이스 윗면)")] public Transform pivot;
            public Transform hat, trigger, slider;
        }

        public PilotInput input;
        public FbwModeController modes;
        [Tooltip("조종간을 찾고 만들 콕핏 리그 (비우면 자식 CockpitRig)")]
        public Transform cockpitRoot;
        public StickParts left = new StickParts();
        public StickParts right = new StickParts();

        [Header("Motion")]
        [Tooltip("최대 기울기 (°)")] public float maxTiltDeg = 22f;
        [Tooltip("최대 트위스트 (°)")] public float maxTwistDeg = 18f;
        [Tooltip("보간 속도 (1/s) — 클수록 즉각")] public float smoothSpeed = 14f;
        public float hatTiltDeg = 15f;
        public float triggerPullDeg = 20f;
        [Tooltip("슬라이더 이동 범위 (± m)")] public float sliderTravel = 0.035f;
        [Tooltip("Cruise에서 왼손 그립을 가운데에 고정 (Cruise는 왼손 평행이동을 안 씀)")]
        public bool freezeLeftInCruise;

        [Header("Procedural (씬에 조종간이 없을 때)")]
        public bool buildIfMissing = true;
        [Tooltip("리그 기준 베이스 위치 (왼손 · 오른손 x는 좌우 대칭)")]
        public Vector3 basePosition = new Vector3(0.40f, -0.47f, 0.32f);

        Vector3 curL, curR, curHatL, curHatR;
        float curTrigL, curTrigR, curSlider;
        Quaternion hatRestL, hatRestR, trigRestL, trigRestR;
        Vector3 sliderRest;
        bool ready;

        public Transform LeftAnchor => left.anchor;

        void Start()
        {
            if (input == null) input = GetComponentInParent<PilotInput>() ?? FindFirstObjectByType<PilotInput>();
            if (modes == null) modes = GetComponentInParent<FbwModeController>() ?? FindFirstObjectByType<FbwModeController>();
            if (cockpitRoot == null)
            {
                var r = FindDeep(transform, "CockpitRig");
                cockpitRoot = r != null ? r : transform;
            }
            Setup(left, "L", -1f);
            Setup(right, "R", 1f);
            if (left.hat != null) hatRestL = left.hat.localRotation;
            if (right.hat != null) hatRestR = right.hat.localRotation;
            if (left.trigger != null) trigRestL = left.trigger.localRotation;
            if (right.trigger != null) trigRestR = right.trigger.localRotation;
            if (left.slider != null) sliderRest = left.slider.localPosition;
            ready = left.pivot != null || right.pivot != null;
        }

        void LateUpdate()
        {
            if (!ready) return;
            var c = input != null ? input.Current : default;
            float k = 1f - Mathf.Exp(-smoothSpeed * Time.deltaTime);

            // 오른손: 앞으로 밀면(피치 -) 위가 앞으로(+X 회전), 오른쪽(롤 +)이면 위가 오른쪽(-Z 회전), 우선회 = +Y
            var tr = new Vector3(-c.pitch * maxTiltDeg, c.yaw * maxTwistDeg, -c.roll * maxTiltDeg);
            var tl = new Vector3(c.surge * maxTiltDeg, c.heave * maxTwistDeg, -c.sway * maxTiltDeg);
            if (freezeLeftInCruise && modes != null && modes.Mode == FlightMode.Cruise) tl = Vector3.zero;
            curR = Vector3.Lerp(curR, tr, k);
            curL = Vector3.Lerp(curL, tl, k);
            if (right.pivot != null) right.pivot.localRotation = Quaternion.Euler(curR);
            if (left.pivot != null) left.pivot.localRotation = Quaternion.Euler(curL);

            // 햇
            var hotas = input != null ? input.Hotas : null;
            Vector2 hl = hotas?.Left != null ? hotas.Left.Hat : Vector2.zero;
            Vector2 hr = hotas?.Right != null ? hotas.Right.Hat : Vector2.zero;
            hl += KeyHat();
            curHatL = Vector3.Lerp(curHatL, HatEuler(hl), k);
            curHatR = Vector3.Lerp(curHatR, HatEuler(hr), k);
            if (left.hat != null) left.hat.localRotation = hatRestL * Quaternion.Euler(curHatL);
            if (right.hat != null) right.hat.localRotation = hatRestR * Quaternion.Euler(curHatR);

            // 트리거 (오른손 = 사격, 왼손 = 부스트 기본 배치)
            float pl = Mathf.Max(hotas?.Left != null ? hotas.Left.TriggerValue : 0f, c.boost ? 1f : 0f);
            float pr = Mathf.Max(hotas?.Right != null ? hotas.Right.TriggerValue : 0f, c.shoot ? 1f : 0f);
            curTrigL = Mathf.Lerp(curTrigL, pl, k);
            curTrigR = Mathf.Lerp(curTrigR, pr, k);
            if (left.trigger != null) left.trigger.localRotation = trigRestL * Quaternion.Euler(-curTrigL * triggerPullDeg, 0f, 0f);
            if (right.trigger != null) right.trigger.localRotation = trigRestR * Quaternion.Euler(-curTrigR * triggerPullDeg, 0f, 0f);

            // 쓰로틀 슬라이더 (0 = 뒤, 1 = 앞)
            float thr = modes != null ? modes.CruiseThrottle : c.hasSpeedLimitAxis ? c.speedLimitAxis : 0f;
            curSlider = Mathf.Lerp(curSlider, thr, k);
            if (left.slider != null) left.slider.localPosition = sliderRest + Vector3.forward * Mathf.Lerp(-sliderTravel, sliderTravel, curSlider);
        }

        Vector3 HatEuler(Vector2 h) => new Vector3(Mathf.Clamp(h.y, -1f, 1f) * hatTiltDeg, 0f, -Mathf.Clamp(h.x, -1f, 1f) * hatTiltDeg);

        static Vector2 KeyHat() => new Vector2(
            (KeyBindings.Held(KeyBindings.RadialHatRight) ? 1f : 0f) - (KeyBindings.Held(KeyBindings.RadialHatLeft) ? 1f : 0f),
            (KeyBindings.Held(KeyBindings.RadialHatUp) ? 1f : 0f) - (KeyBindings.Held(KeyBindings.RadialHatDown) ? 1f : 0f));

        // ─────────────────────────────────────────────
        //  조종간 찾기 · 만들기
        // ─────────────────────────────────────────────
        void Setup(StickParts p, string side, float sx)
        {
            if (p.pivot != null) return;   // 인스펙터에서 직접 연결함
            var baseT = p.anchor != null ? p.anchor : FindDeep(cockpitRoot, "GripBase" + side);
            var grip = FindDeep(cockpitRoot, "Grip" + side);
            var head = FindDeep(cockpitRoot, "GripHat" + side);
            Material gripMat = grip != null ? grip.GetComponent<Renderer>()?.sharedMaterial : null;
            Material baseMat = baseT != null ? baseT.GetComponent<Renderer>()?.sharedMaterial : null;
            int layer = cockpitRoot.gameObject.layer;

            if (baseT == null)
            {
                if (!buildIfMissing) return;
                // 프리미티브 조종간: 베이스 + 그립 + 머리
                gripMat = Mat("VirtualStickGrip", new Color(0.09f, 0.09f, 0.1f));
                baseMat = Mat("VirtualStickBase", new Color(0.16f, 0.17f, 0.19f));
                var bp = new Vector3(basePosition.x * sx, basePosition.y, basePosition.z);
                baseT = Part("GripBase" + side, PrimitiveType.Cube, cockpitRoot, bp, new Vector3(0.12f, 0.05f, 0.12f), baseMat, layer);
                grip = Part("Grip" + side, PrimitiveType.Cylinder, cockpitRoot, bp + new Vector3(0f, 0.10f, 0.01f), new Vector3(0.05f, 0.09f, 0.05f), gripMat, layer);
                grip.localRotation = Quaternion.Euler(12f, 0f, 0f);
                head = Part("GripHat" + side, PrimitiveType.Cube, cockpitRoot, bp + new Vector3(0f, 0.20f, 0.03f), new Vector3(0.06f, 0.04f, 0.07f), gripMat, layer);
                head.localRotation = Quaternion.Euler(12f, 0f, 0f);
            }
            p.anchor = baseT;

            // 회전 피벗 = 베이스 윗면 가운데 (베이스와 같은 부모 — 베이스 크기 영향 없음)
            var pivot = new GameObject("StickPivot" + side).transform;
            pivot.SetParent(baseT.parent, false);
            pivot.localPosition = baseT.localPosition + baseT.localRotation * new Vector3(0f, baseT.localScale.y * 0.5f, 0f);
            pivot.localRotation = Quaternion.identity;
            pivot.gameObject.layer = layer;
            if (grip != null) grip.SetParent(pivot, true);
            if (head != null) head.SetParent(pivot, true);
            p.pivot = pivot;

            var accent = Mat("VirtualStickAccent", new Color(0.32f, 0.36f, 0.4f));
            // 햇 스위치: 머리 윗면의 작은 버섯
            if (p.hat == null && head != null)
            {
                p.hat = Part("HatSwitch" + side, PrimitiveType.Cube, pivot, Vector3.zero, Vector3.one * 0.014f, accent, layer);
                p.hat.position = head.position + head.up * (head.lossyScale.y * 0.5f + 0.006f) + head.forward * 0.012f;
                p.hat.rotation = head.rotation;
            }
            // 트리거: 그립 앞쪽
            if (p.trigger == null && grip != null)
            {
                var tp = new GameObject("TriggerPivot" + side).transform;
                tp.SetParent(pivot, false);
                tp.position = grip.position + grip.up * (grip.lossyScale.y * 0.55f) + grip.forward * (grip.lossyScale.z * 0.5f);
                tp.rotation = grip.rotation;
                tp.gameObject.layer = layer;
                var t = Part("Trigger" + side, PrimitiveType.Cube, tp, new Vector3(0f, -0.018f, 0.006f), new Vector3(0.012f, 0.032f, 0.012f), accent, layer);
                t.localRotation = Quaternion.identity;
                p.trigger = tp;
            }
            // 베이스 쓰로틀 슬라이더 (왼손만): 바깥쪽 윗면 레일 + 손잡이
            if (side == "L" && p.slider == null)
            {
                Vector3 top = baseT.localPosition + new Vector3(0.042f * sx, baseT.localScale.y * 0.5f + 0.004f, 0f);
                Part("ThrottleRail" + side, PrimitiveType.Cube, baseT.parent, top, new Vector3(0.008f, 0.006f, sliderTravel * 2f + 0.02f), baseMat ?? accent, layer);
                p.slider = Part("ThrottleSlider" + side, PrimitiveType.Cube, baseT.parent, top + new Vector3(0f, 0.008f, 0f), new Vector3(0.016f, 0.014f, 0.012f), accent, layer);
            }
        }

        static Transform Part(string name, PrimitiveType type, Transform parent, Vector3 localPos, Vector3 scale, Material m, int layer)
        {
            var go = GameObject.CreatePrimitive(type);
            go.name = name;
            var col = go.GetComponent<Collider>();
            if (col != null) Destroy(col);
            go.layer = layer;
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = scale;
            var r = go.GetComponent<MeshRenderer>();
            r.shadowCastingMode = ShadowCastingMode.Off;
            if (m != null) r.sharedMaterial = m;
            return go.transform;
        }

        static Material Mat(string name, Color c)
        {
            var sh = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            var m = new Material(sh) { name = name };
            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
            m.color = c;
            if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", 0.4f);
            return m;
        }

        static Transform FindDeep(Transform root, string name)
        {
            if (root == null) return null;
            if (root.name == name) return root;
            foreach (Transform ch in root)
            {
                var f = FindDeep(ch, name);
                if (f != null) return f;
            }
            return null;
        }
    }
}
