using System;
using DeltaAux.Flight;
using DeltaAux.Input;
using UnityEngine;
using UnityEngine.Rendering;

namespace DeltaAux.Hud
{
    /// <summary>
    /// Cockpit virtual dual joysticks (HOSAS) — shows the real input as-is (a sense of hand · stick position in VR).
    ///   right grip: Pitch (fore/aft tilt) · Roll (left/right tilt) · Yaw (twist)
    ///   left grip:  Surge (fore/aft) · Strafe (left/right) · Heave (twist) — follows the physical stick even in Cruise (can be locked with freezeLeftInCruise)
    ///   extras: left base throttle slider (cruiseThrottle 0..1), hat switch tilt, trigger pull
    ///
    /// Meshes: if the scene's cockpit seat has GripBase{L/R} · Grip{L/R} · GripHat{L/R} (the sticks from Build Flight Test Scene),
    /// they are used as-is with a rotation pivot inserted above the base (at runtime only — the scene is unchanged). Otherwise primitives are built.
    /// Input is PilotInput.Current (raw pilot input — before FBW masking); hat · trigger use HOTAS device values (+ keyboard arrow keys = left hat).
    /// </summary>
    [DefaultExecutionOrder(95)]
    public sealed class VirtualJoystickAnimator : MonoBehaviour
    {
        [Serializable]
        public sealed class StickParts
        {
            [Tooltip("Fixed base (reference for the FBW selector menu position)")] public Transform anchor;
            [Tooltip("Grip rotation pivot (top of the base)")] public Transform pivot;
            public Transform hat, trigger, slider;
        }

        public PilotInput input;
        public FbwModeController modes;
        [Tooltip("Cockpit rig in which to find / build the sticks (empty = child CockpitRig)")]
        public Transform cockpitRoot;
        public StickParts left = new StickParts();
        public StickParts right = new StickParts();

        [Header("Motion")]
        [Tooltip("Max tilt (°)")] public float maxTiltDeg = 22f;
        [Tooltip("Max twist (°)")] public float maxTwistDeg = 18f;
        [Tooltip("Smoothing speed (1/s) — higher is more immediate")] public float smoothSpeed = 14f;
        public float hatTiltDeg = 15f;
        public float triggerPullDeg = 20f;
        [Tooltip("Slider travel (± m)")] public float sliderTravel = 0.035f;
        [Tooltip("Lock the left grip centered in Cruise (Cruise does not use left-hand translation)")]
        public bool freezeLeftInCruise;

        [Header("Procedural (when the scene has no sticks)")]
        public bool buildIfMissing = true;
        [Tooltip("Base position relative to the rig (left · right x mirrored)")]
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

            // right hand: pushing forward (pitch -) tilts the top forward (+X rotation), right (roll +) tilts the top right (-Z rotation), right turn = +Y
            var tr = new Vector3(-c.pitch * maxTiltDeg, c.yaw * maxTwistDeg, -c.roll * maxTiltDeg);
            var tl = new Vector3(c.surge * maxTiltDeg, c.heave * maxTwistDeg, -c.sway * maxTiltDeg);
            if (freezeLeftInCruise && modes != null && modes.Mode == FlightMode.Cruise) tl = Vector3.zero;
            curR = Vector3.Lerp(curR, tr, k);
            curL = Vector3.Lerp(curL, tl, k);
            if (right.pivot != null) right.pivot.localRotation = Quaternion.Euler(curR);
            if (left.pivot != null) left.pivot.localRotation = Quaternion.Euler(curL);

            // hat
            var hotas = input != null ? input.Hotas : null;
            Vector2 hl = hotas?.Left != null ? hotas.Left.Hat : Vector2.zero;
            Vector2 hr = hotas?.Right != null ? hotas.Right.Hat : Vector2.zero;
            hl += KeyHat();
            curHatL = Vector3.Lerp(curHatL, HatEuler(hl), k);
            curHatR = Vector3.Lerp(curHatR, HatEuler(hr), k);
            if (left.hat != null) left.hat.localRotation = hatRestL * Quaternion.Euler(curHatL);
            if (right.hat != null) right.hat.localRotation = hatRestR * Quaternion.Euler(curHatR);

            // trigger (right hand = fire, left hand = boost by default)
            float pl = Mathf.Max(hotas?.Left != null ? hotas.Left.TriggerValue : 0f, c.boost ? 1f : 0f);
            float pr = Mathf.Max(hotas?.Right != null ? hotas.Right.TriggerValue : 0f, c.shoot ? 1f : 0f);
            curTrigL = Mathf.Lerp(curTrigL, pl, k);
            curTrigR = Mathf.Lerp(curTrigR, pr, k);
            if (left.trigger != null) left.trigger.localRotation = trigRestL * Quaternion.Euler(-curTrigL * triggerPullDeg, 0f, 0f);
            if (right.trigger != null) right.trigger.localRotation = trigRestR * Quaternion.Euler(-curTrigR * triggerPullDeg, 0f, 0f);

            // throttle slider (0 = back, 1 = forward)
            float thr = modes != null ? modes.CruiseThrottle : c.hasSpeedLimitAxis ? c.speedLimitAxis : 0f;
            curSlider = Mathf.Lerp(curSlider, thr, k);
            if (left.slider != null) left.slider.localPosition = sliderRest + Vector3.forward * Mathf.Lerp(-sliderTravel, sliderTravel, curSlider);
        }

        Vector3 HatEuler(Vector2 h) => new Vector3(Mathf.Clamp(h.y, -1f, 1f) * hatTiltDeg, 0f, -Mathf.Clamp(h.x, -1f, 1f) * hatTiltDeg);

        static Vector2 KeyHat() => new Vector2(
            (KeyBindings.Held(KeyBindings.RadialHatRight) ? 1f : 0f) - (KeyBindings.Held(KeyBindings.RadialHatLeft) ? 1f : 0f),
            (KeyBindings.Held(KeyBindings.RadialHatUp) ? 1f : 0f) - (KeyBindings.Held(KeyBindings.RadialHatDown) ? 1f : 0f));

        // ─────────────────────────────────────────────
        //  Find · build sticks
        // ─────────────────────────────────────────────
        void Setup(StickParts p, string side, float sx)
        {
            if (p.pivot != null) return;   // linked directly in the Inspector
            var baseT = p.anchor != null ? p.anchor : FindDeep(cockpitRoot, "GripBase" + side);
            var grip = FindDeep(cockpitRoot, "Grip" + side);
            var head = FindDeep(cockpitRoot, "GripHat" + side);
            Material gripMat = grip != null ? grip.GetComponent<Renderer>()?.sharedMaterial : null;
            Material baseMat = baseT != null ? baseT.GetComponent<Renderer>()?.sharedMaterial : null;
            int layer = cockpitRoot.gameObject.layer;

            if (baseT == null)
            {
                if (!buildIfMissing) return;
                // primitive stick: base + grip + head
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

            // rotation pivot = center of the base top (same parent as the base — unaffected by base scale)
            var pivot = new GameObject("StickPivot" + side).transform;
            pivot.SetParent(baseT.parent, false);
            pivot.localPosition = baseT.localPosition + baseT.localRotation * new Vector3(0f, baseT.localScale.y * 0.5f, 0f);
            pivot.localRotation = Quaternion.identity;
            pivot.gameObject.layer = layer;
            if (grip != null) grip.SetParent(pivot, true);
            if (head != null) head.SetParent(pivot, true);
            p.pivot = pivot;

            var accent = Mat("VirtualStickAccent", new Color(0.32f, 0.36f, 0.4f));
            // hat switch: a small mushroom on top of the head
            if (p.hat == null && head != null)
            {
                p.hat = Part("HatSwitch" + side, PrimitiveType.Cube, pivot, Vector3.zero, Vector3.one * 0.014f, accent, layer);
                p.hat.position = head.position + head.up * (head.lossyScale.y * 0.5f + 0.006f) + head.forward * 0.012f;
                p.hat.rotation = head.rotation;
            }
            // trigger: front of the grip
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
            // base throttle slider (left hand only): rail on the outer top + knob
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
