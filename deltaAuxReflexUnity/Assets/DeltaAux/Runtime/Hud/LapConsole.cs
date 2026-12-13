using UnityEngine;

namespace DeltaAux.Hud
{
    /// <summary>
    /// Lap 6-section console layout. Parent origin = pilot eye (VR HUD Panels root), +Z forward · +Y up.
    ///
    ///   [OuterLeft brainwave] [InnerLeft AI·FBW] [Center main console] [InnerRight radar] [OuterRight weapons]
    ///                                        ( BottomCenter 3D hologram map + RWR )
    ///
    /// · The 5 row panels sit on a horizontal arc around the pilot (radius CurveRadius), each facing the arc center.
    /// · All panels are tilted back about X by TiltAngle (0° = upright, 90° = flat on the lap) → face-on when you look down.
    /// · Neighboring panels are at least PanelSpacing apart in angular span around the arc axis (measured at the bottom edge closest to the axis) → no overlap · Z-fighting.
    /// · BottomCenter sits right below the center panel in the same plane, PanelSpacing apart.
    /// · Panel size is each slot's RectTransform (sizeDelta) × PanelScale. Changing Width/Height re-lays out automatically.
    ///
    /// Moving panels one by one: dragging a panel in the Scene view (move tool) projects the drop point onto the arc and stores it as that panel's LapPanel values (angle · height),
    /// then re-aligns — tilt · facing the pilot are always automatic, with magnetic snapping to the default spot · neighbor heights (center · top · bottom edges),
    /// pushing toward a neighbor pushes the neighbor away so nothing overlaps (preventOverlap). Fore/aft (depthOffset, perpendicular to the panel face · - = toward the seat) is also
    /// draggable (the Local handle's blue Z arrow is exactly fore/aft) — small fore/aft drift from curvature when dragging sideways is absorbed by snapping. Undo supported.
    /// Turning with the rotate tool stores rotationOffset relative to the auto-aligned orientation (0 within snapAngle). The overlap check approximates including roll.
    /// If the bottom slot is the 3D spherical map (HoloTacticalMap) it moves freely in 3D (including fore/aft) — pushed out when touching a panel;
    /// turning off LapPanel.followCenter makes it independent of the center panel (relative to the default spot).
    /// Fine-tuning in VR: changing Inspector values or dragging in the Scene view during play applies immediately (reverts when stopped — carry over with Copy Component).
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    public sealed class LapConsole : MonoBehaviour
    {
        public const int SlotCount = 6, BottomIndex = 5;

        [Header("Layout (relative to the pilot eye)")]
        [Tooltip("Center panel default position (m, relative to the eye: x right · y up · z forward)")]
        public Vector3 LapOffset = new Vector3(0f, -0.40f, 0.36f);
        [Tooltip("Tilt-back angle (°): 0 = vertical, 90 = flat on the lap. 45~55° recommended")]
        [Range(0f, 90f)] public float TiltAngle = 50f;
        [Tooltip("Radius of the arc around the pilot (m, relative to the center panel center). Smaller curves more")]
        [Min(0.15f)] public float CurveRadius = 0.6f;
        [Tooltip("Gap between panels (m)")]
        [Min(0f)] public float PanelSpacing = 0.012f;
        [Tooltip("1 canvas unit = m (panel physical size)")]
        [Min(0.00001f)] public float PanelScale = 0.0002f;

        [Header("Drag to move panels")]
        [Tooltip("Dragging a panel in the Scene view auto-aligns it to the arc · tilt (off = it returns to its spot even when dragged)")]
        public bool alignOnDrag = true;
        [Tooltip("Pushing toward a neighbor pushes the neighbor away (prevents overlap)")]
        public bool preventOverlap = true;
        [Tooltip("Height · side magnetic snap distance (m) — sticks to the default spot · neighbor panel center/edges. 0 = off")]
        [Min(0f)] public float snapDistance = 0.012f;
        [Tooltip("Arc angle magnetic snap (°) — sticks to the default spot. 0 = off")]
        [Min(0f)] public float snapAngle = 1.5f;

        [Header("Slots (each panel)")]
        public RectTransform outerLeft;
        public RectTransform innerLeft;
        public RectTransform center;
        public RectTransform innerRight;
        public RectTransform outerRight;
        [Tooltip("Right below the center panel (3D hologram map)")]
        public RectTransform bottomCenter;

        /// <summary>Point the arc axis passes through (parent-relative, height = LapOffset.y).</summary>
        public Vector3 ArcCenterLocal => new Vector3(LapOffset.x, LapOffset.y, LapOffset.z - CurveRadius);

        /// <summary>Row panel order (left → right).</summary>
        public RectTransform[] Row => new[] { outerLeft, innerLeft, center, innerRight, outerRight };

        /// <summary>All slots (row 5 + bottom).</summary>
        public RectTransform[] Slots => new[] { outerLeft, innerLeft, center, innerRight, outerRight, bottomCenter };

        /// <summary>Arc angle of each row panel center (°, + = right) — result of the last Apply (including offsets · pushes).</summary>
        public float[] RowAngles { get; } = new float[5];
        /// <summary>Default angles packed tightly without offsets (°).</summary>
        public float[] DefaultAngles { get; } = new float[5];

        readonly RectTransform[] slots = new RectTransform[SlotCount];
        readonly LapPanel[] panels = new LapPanel[SlotCount];
        readonly Vector3[] lastPos = new Vector3[SlotCount];
        readonly Quaternion[] lastRot = new Quaternion[SlotCount], autoRot = new Quaternion[SlotCount];
        readonly bool[] placed = new bool[SlotCount];
        readonly float[] snapBuf = new float[16];
        Vector3 bottomBase;
        Quaternion bottomFrame = Quaternion.identity;
        bool dirty = true;

        public void MarkDirty() => dirty = true;

        void OnEnable()
        {
            dirty = true;
            for (int i = 0; i < SlotCount; i++) placed[i] = false;   // don't treat positions right after opening the scene as "dragged"
            Apply();
        }

        void OnValidate() => dirty = true;

        void Update()
        {
#if UNITY_EDITOR
            Apply();   // every frame in the editor (edit · play) — follows panels dragged in the Scene view · changed sizes
#else
            if (dirty) Apply();
#endif
        }

        // ── Panel size · offsets ──
        /// <summary>Per-panel size multiplier (LapPanel.scale — 1 for the 3D spherical map, whose size comes from HoloRadius).</summary>
        float Scl(int i) => panels[i] == null || (i == BottomIndex && IsSphere) ? 1f : Mathf.Max(panels[i].scale, 0.05f);
        float W(int i) => slots[i] != null ? slots[i].sizeDelta.x * PanelScale * Scl(i) : 0f;
        float H(int i) => slots[i] != null ? slots[i].sizeDelta.y * PanelScale * Scl(i) : 0f;
        float Roll(int i) => panels[i] != null ? panels[i].rotationOffset.z * Mathf.Deg2Rad : 0f;
        /// <summary>Bounding rectangle including roll (for the overlap check).</summary>
        float BW(int i) => Mathf.Abs(W(i) * Mathf.Cos(Roll(i))) + Mathf.Abs(H(i) * Mathf.Sin(Roll(i)));
        float BH(int i) => Mathf.Abs(W(i) * Mathf.Sin(Roll(i))) + Mathf.Abs(H(i) * Mathf.Cos(Roll(i)));
        bool IsSphere => slots[BottomIndex] != null && slots[BottomIndex].TryGetComponent<HoloTacticalMap>(out _);
        float Hgt(int i) => panels[i] != null ? panels[i].heightOffset : 0f;
        float Dep(int i) => panels[i] != null ? panels[i].depthOffset : 0f;
        float SinT => Mathf.Sin(TiltAngle * Mathf.Deg2Rad);
        float CosT => Mathf.Cos(TiltAngle * Mathf.Deg2Rad);

        /// <summary>Arc-axis distance of the panel's bottom edge (a tilted panel is closest to the axis there and spans the widest angle).</summary>
        float BottomR(int i, bool withOffsets) =>
            Mathf.Max(CurveRadius + (withOffsets ? Dep(i) * CosT + Hgt(i) * SinT : 0f) - (withOffsets ? BH(i) : H(i)) * 0.5f * SinT, 0.05f);

        float Half(int i, bool withOffsets) => slots[i] != null ? Mathf.Atan((withOffsets ? BW(i) : W(i)) * 0.5f / BottomR(i, withOffsets)) : 0f;

        /// <summary>Minimum angle between two row panel centers (°) — so their angular spans are PanelSpacing apart.</summary>
        float Sep(int a, int b, bool withOffsets)
        {
            float r = Mathf.Min(BottomR(a, withOffsets), BottomR(b, withOffsets));
            return (Half(a, withOffsets) + Half(b, withOffsets) + 2f * Mathf.Asin(Mathf.Clamp(PanelSpacing * 0.5f / r, 0f, 1f))) * Mathf.Rad2Deg;
        }

        /// <summary>Whether two row panels' height ranges overlap (pushed sideways only when they do).</summary>
        bool VerticalOverlap(int a, int b) =>
            Hgt(a) - BH(a) * 0.5f < Hgt(b) + BH(b) * 0.5f + PanelSpacing && Hgt(b) - BH(b) * 0.5f < Hgt(a) + BH(a) * 0.5f + PanelSpacing;

        /// <summary>Sets slot positions · rotations · scales to current values (panels dragged in the Scene view are converted to offsets first).</summary>
        public void Apply()
        {
            dirty = false;
            slots[0] = outerLeft; slots[1] = innerLeft; slots[2] = center; slots[3] = innerRight; slots[4] = outerRight; slots[5] = bottomCenter;
            for (int i = 0; i < SlotCount; i++)
            {
                if (slots[i] == null) { panels[i] = null; continue; }
                if (panels[i] == null || panels[i].transform != slots[i])
                    panels[i] = slots[i].TryGetComponent<LapPanel>(out var lp) ? lp : slots[i].gameObject.AddComponent<LapPanel>();
            }

            ComputeDefaults();
#if UNITY_EDITOR
            if (alignOnDrag) AbsorbDrags();
#endif
            Layout();
        }

        /// <summary>Default angles (packed tightly outward from the center without offsets — panel size · scale included).</summary>
        void ComputeDefaults()
        {
            DefaultAngles[2] = 0f;
            DefaultAngles[1] = -Sep(2, 1, false);
            DefaultAngles[0] = DefaultAngles[1] - Sep(1, 0, false);
            DefaultAngles[3] = Sep(2, 3, false);
            DefaultAngles[4] = DefaultAngles[3] + Sep(3, 4, false);
        }

        void Layout()
        {
            float s = PanelScale, R = CurveRadius;
            var tiltQ = Quaternion.Euler(TiltAngle, 0f, 0f);   // top leans forward (away) → screen faces up
            Vector3 axis = ArcCenterLocal;

            for (int i = 0; i < 5; i++) RowAngles[i] = DefaultAngles[i] + (panels[i] != null ? panels[i].angleOffset : 0f);
            if (preventOverlap)
            {
                // from the center outward: push away as far as height overlaps with inner panels
                for (int i = 1; i >= 0; i--)
                    for (int j = i + 1; j <= 2; j++)
                        if (slots[i] != null && slots[j] != null && VerticalOverlap(i, j)) RowAngles[i] = Mathf.Min(RowAngles[i], RowAngles[j] - Sep(i, j, true));
                for (int i = 3; i <= 4; i++)
                    for (int j = i - 1; j >= 2; j--)
                        if (slots[i] != null && slots[j] != null && VerticalOverlap(i, j)) RowAngles[i] = Mathf.Max(RowAngles[i], RowAngles[j] + Sep(i, j, true));
            }
            for (int i = 0; i < 5; i++)
            {
                if (slots[i] == null) continue;
                var yaw = Quaternion.Euler(0f, RowAngles[i], 0f);
                autoRot[i] = yaw * tiltQ;
                var pos = axis + yaw * new Vector3(0f, 0f, R) + autoRot[i] * new Vector3(0f, Hgt(i), Dep(i));   // height = up along the face, fore/aft = perpendicular to the face
                Place(i, pos, autoRot[i] * Quaternion.Euler(panels[i].rotationOffset), s * Scl(i));
            }

            // bottom slot: default = center panel plane, PanelSpacing below its bottom edge (with followCenter off, relative to the center panel's default spot) + offset
            if (slots[BottomIndex] == null) return;
            var p = panels[BottomIndex];
            bool follow = p.followCenter && slots[2] != null;
            bottomFrame = follow ? slots[2].localRotation : tiltQ;
            Vector3 cPos = follow ? slots[2].localPosition : LapOffset;
            bottomBase = cPos + bottomFrame * new Vector3(0f, -(H(2) * 0.5f + PanelSpacing + H(BottomIndex) * 0.5f), 0f);
            autoRot[BottomIndex] = bottomFrame;
            if (IsSphere)
            {
                // 3D spherical map: free position, pushed out when touching panels (HoloTacticalMap aligns the content to the ship axes → no rotation offset)
                var pos = bottomBase + bottomFrame * new Vector3(p.sideOffset, p.heightOffset, p.depthOffset);
                if (preventOverlap) pos = PushOutOfPanels(pos, H(BottomIndex) * 0.5f);
                Place(BottomIndex, pos, bottomFrame, s);
            }
            else
            {
                float side = p.sideOffset, up = p.heightOffset;
                if (preventOverlap && follow && Mathf.Abs(side) < (W(2) + W(BottomIndex)) * 0.5f + PanelSpacing) up = Mathf.Min(up, 0f);   // doesn't overlap the center panel
                Place(BottomIndex, bottomBase + bottomFrame * new Vector3(side, up, p.depthOffset), bottomFrame * Quaternion.Euler(p.rotationOffset), s * Scl(BottomIndex));
            }
        }

        /// <summary>Pushes the sphere center at least (radius + PanelSpacing) away from the row panels. Toward the pilot (-Z) if inside a panel face.</summary>
        Vector3 PushOutOfPanels(Vector3 c, float radius)
        {
            float need = radius + PanelSpacing;
            for (int iter = 0; iter < 3; iter++)
                for (int i = 0; i < 5; i++)
                {
                    var rt = slots[i];
                    if (rt == null) continue;
                    var inv = Quaternion.Inverse(rt.localRotation);
                    Vector3 l = inv * (c - rt.localPosition);
                    var closest = new Vector3(Mathf.Clamp(l.x, -W(i) * 0.5f, W(i) * 0.5f), Mathf.Clamp(l.y, -H(i) * 0.5f, H(i) * 0.5f), 0f);
                    Vector3 d = l - closest;
                    float dist = d.magnitude;
                    if (dist >= need - 1e-6f) continue;
                    Vector3 dir = dist > 1e-6f ? d / dist : Vector3.back;
                    c = rt.localPosition + rt.localRotation * (closest + dir * need);
                }
            return c;
        }

        void Place(int i, Vector3 pos, Quaternion rot, float scale)
        {
            var rt = slots[i];
            if ((rt.localPosition - pos).sqrMagnitude > 1e-12f) rt.localPosition = pos;
            if (Quaternion.Angle(rt.localRotation, rot) > 1e-4f) rt.localRotation = rot;
            var sc = Vector3.one * scale;
            if ((rt.localScale - sc).sqrMagnitude > 1e-14f) rt.localScale = sc;
            lastPos[i] = rt.localPosition;
            lastRot[i] = rt.localRotation;
            placed[i] = true;
        }

#if UNITY_EDITOR
        /// <summary>Panels whose position changed since the last layout = dragged in the Scene view → project the drop point onto the arc and store as LapPanel values.</summary>
        void AbsorbDrags()
        {
            for (int i = 0; i < SlotCount; i++)
            {
                var rt = slots[i];
                if (rt == null || !placed[i]) continue;
                bool moved = (rt.localPosition - lastPos[i]).sqrMagnitude >= 1e-10f;
                bool turned = Quaternion.Angle(rt.localRotation, lastRot[i]) > 0.01f;
                if (!moved && !turned) continue;
                var p = panels[i];
                UnityEditor.Undo.RecordObject(p, "Move Lap Panel");
                if (turned && !(i == BottomIndex && IsSphere)) AbsorbRotation(i, rt.localRotation, p);
                if (moved)
                {
                    if (i == BottomIndex) AbsorbBottom(rt.localPosition, p);
                    else AbsorbRow(i, rt.localPosition, p);
                }
                UnityEditor.EditorUtility.SetDirty(p);
            }
        }

        void AbsorbRow(int i, Vector3 pos, LapPanel p)
        {
            Vector3 d = pos - ArcCenterLocal;
            float theta = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
            // arc angle θ, horizontal distance ρ in that direction · height y → (up along face h, perpendicular depth): ρ - R = h·sinT + depth·cosT, y = h·cosT - depth·sinT
            float rho = new Vector2(d.x, d.z).magnitude - CurveRadius;
            float h = SinT * rho + CosT * d.y;
            float depth = CosT * rho - SinT * d.y;
            float ang = Mathf.DeltaAngle(DefaultAngles[i], theta);
            if (Mathf.Abs(ang) < snapAngle) ang = 0f;
            // height snap candidates: default (0) · other row panels' center · top edge · bottom edge alignment
            int n = 0;
            snapBuf[n++] = 0f;
            for (int j = 0; j < 5; j++)
            {
                if (j == i || slots[j] == null) continue;
                snapBuf[n++] = Hgt(j);
                snapBuf[n++] = Hgt(j) + (H(j) - H(i)) * 0.5f;
                snapBuf[n++] = Hgt(j) - (H(j) - H(i)) * 0.5f;
            }
            p.angleOffset = ang;
            p.heightOffset = Snap(h, n);
            // fore/aft snap candidates: default (0) · other row panels' fore/aft
            n = 0;
            snapBuf[n++] = 0f;
            for (int j = 0; j < 5; j++)
                if (j != i && slots[j] != null) snapBuf[n++] = Dep(j);
            p.depthOffset = Snap(depth, n);
        }

        void AbsorbBottom(Vector3 pos, LapPanel p)
        {
            bool sphere = IsSphere;
            if (sphere && preventOverlap) pos = PushOutOfPanels(pos, H(BottomIndex) * 0.5f);   // store the pushed-out position
            var local = Quaternion.Inverse(bottomFrame) * (pos - bottomBase);   // reference plane coordinates (z = perpendicular to the face)
            snapBuf[0] = 0f;
            p.sideOffset = Snap(local.x, 1);
            p.heightOffset = Snap(local.y, 1);
            if (sphere) p.depthOffset = Snap(local.z, 1);   // the spherical map is free in 3D (flat panels stay in their plane)
            else if (preventOverlap && p.followCenter && Mathf.Abs(p.sideOffset) < (W(2) + W(BottomIndex)) * 0.5f + PanelSpacing)
                p.heightOffset = Mathf.Min(p.heightOffset, 0f);   // store the clamped value (so it doesn't jump when moved sideways later)
        }

        /// <summary>Amount turned with the rotate tool → Euler relative to the auto-aligned orientation (0 per axis within snapAngle).</summary>
        void AbsorbRotation(int i, Quaternion rot, LapPanel p)
        {
            var e = (Quaternion.Inverse(autoRot[i]) * rot).eulerAngles;
            float S(float a)
            {
                a = Mathf.DeltaAngle(0f, a);
                return Mathf.Abs(a) < snapAngle ? 0f : Mathf.Round(a * 100f) / 100f;
            }
            p.rotationOffset = new Vector3(S(e.x), S(e.y), S(e.z));
        }

        float Snap(float v, int n)
        {
            float best = v, bestD = snapDistance;
            for (int k = 0; k < n; k++)
            {
                float dd = Mathf.Abs(v - snapBuf[k]);
                if (dd < bestD) { bestD = dd; best = snapBuf[k]; }
            }
            return best;
        }
#endif

        // ═════════════ Mirror left/right · grow the main console ═════════════

        /// <summary>
        /// Mirrors the left panels' (OuterLeft · InnerLeft) layout onto the right (OuterRight · InnerRight) — symmetric about the main console's center angle.
        /// Angles · rotation y/z are flipped, height · fore/aft · rotation x · size (Width/Height · scale) stay the same.
        /// </summary>
        [ContextMenu("Mirror Left Panels → Right")]
        public void MirrorLeftToRight()
        {
            Apply();
            Record("Mirror Left → Right");
            float c = RowAngles[2];
            var abs = new float[5];
            for (int i = 0; i < 5; i++) abs[i] = RowAngles[i];
            foreach (var (l, r) in new[] { (1, 3), (0, 4) })
            {
                if (panels[l] == null || panels[r] == null) continue;
                var src = panels[l];
                var dst = panels[r];
                slots[r].sizeDelta = slots[l].sizeDelta;
                dst.scale = src.scale;
                dst.heightOffset = src.heightOffset;
                dst.depthOffset = src.depthOffset;
                dst.rotationOffset = new Vector3(src.rotationOffset.x, -src.rotationOffset.y, -src.rotationOffset.z);
                abs[r] = 2f * c - abs[l];
            }
            ComputeDefaults();   // default angles too if sizes changed
            for (int i = 3; i <= 4; i++)
                if (panels[i] != null) panels[i].angleOffset = abs[i] - DefaultAngles[i];
            Apply();
        }

        /// <summary>
        /// Keeps the side panels where they are and grows the main console (LapPanel.scale) to fill the gap — leaving PanelSpacing to the inner panels.
        /// Text · gauges grow together (keeps the 2:3 ratio). The spherical map below moves down by the growth. Returns = the new scale.
        /// </summary>
        [ContextMenu("Fit Main Console To Gap")]
        public float FitCenterToGap()
        {
            Apply();
            var p = panels[2];
            if (p == null) return 1f;
            Record("Fit Main Console");
            var abs = new float[5];
            for (int i = 0; i < 5; i++) abs[i] = RowAngles[i];
            float old = p.scale;
            bool Fits(float k)
            {
                p.scale = k;
                bool ok = true;
                if (slots[1] != null) ok &= abs[2] - Sep(2, 1, true) >= abs[1] - 1e-4f;
                if (slots[3] != null) ok &= abs[2] + Sep(2, 3, true) <= abs[3] + 1e-4f;
                return ok;
            }
            float lo = Mathf.Min(old, 1f), hi = 3f;
            if (!Fits(lo)) { p.scale = old; return old; }   // already full
            for (int it = 0; it < 40; it++)
            {
                float mid = (lo + hi) * 0.5f;
                if (Fits(mid)) lo = mid; else hi = mid;
            }
            p.scale = Mathf.Max(old, Mathf.Floor(lo * 1000f) / 1000f);
            ComputeDefaults();   // a larger center changes the default angles → sides keep their absolute angles
            for (int i = 0; i < 5; i++)
                if (i != 2 && panels[i] != null) panels[i].angleOffset = abs[i] - DefaultAngles[i];
            panels[2].angleOffset = abs[2] - DefaultAngles[2];
            Apply();
            return p.scale;
        }

        /// <summary>Mirror the right from the left → grow the main console to fill the gap.</summary>
        [ContextMenu("Align Right To Left + Fit Main Console")]
        public void AlignRightAndFitCenter()
        {
            MirrorLeftToRight();
            FitCenterToGap();
        }

        void Record(string what)
        {
#if UNITY_EDITOR
            var list = new System.Collections.Generic.List<Object>();
            for (int i = 0; i < SlotCount; i++)
            {
                if (panels[i] != null) list.Add(panels[i]);
                if (slots[i] != null) list.Add(slots[i]);
            }
            UnityEditor.Undo.RecordObjects(list.ToArray(), what);
            foreach (var o in list) UnityEditor.EditorUtility.SetDirty(o);
#endif
        }

        [ContextMenu("Reset All Panel Offsets")]
        public void ResetAllOffsets()
        {
            foreach (var s in Slots)
                if (s != null && s.TryGetComponent<LapPanel>(out var p)) p.ResetOffsets();
            dirty = true;
            Apply();
        }
    }
}
