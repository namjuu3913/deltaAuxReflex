using UnityEngine;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 무릎 위(Lap) 6분할 콘솔 배치. 부모 원점 = 조종사 눈 (VR HUD Panels 루트), +Z 앞 · +Y 위.
    ///
    ///   [OuterLeft 뇌파] [InnerLeft AI·FBW] [Center 메인 콘솔] [InnerRight 레이더] [OuterRight 무장]
    ///                                        ( BottomCenter 3D 홀로그램 맵 + RWR )
    ///
    /// · 줄 패널 5장은 조종사를 감싸는 수평 원호(반경 CurveRadius) 위에 놓이고 각자 원호 중심을 향한다.
    /// · 모든 패널은 X축으로 TiltAngle만큼 뒤로 눕힘 (0° = 세움, 90° = 무릎에 평평) → 고개를 숙이면 정면.
    /// · 이웃 패널은 원호 축 기준 각도 구간이 PanelSpacing 이상 떨어짐 (축에 가장 가까운 아래 가장자리 기준) → 겹침 · Z-fighting 없음.
    /// · BottomCenter는 중앙 패널과 같은 면에서 바로 아래, PanelSpacing 띄움.
    /// · 패널 크기는 각 슬롯 RectTransform(sizeDelta) × PanelScale. Width/Height를 바꾸면 자동으로 다시 배치.
    ///
    /// 패널 하나씩 옮기기: Scene 뷰에서 패널을 끌면(이동 도구) 놓은 자리를 원호 위로 투영해 그 패널의 LapPanel 값(각도 · 높이)으로
    /// 저장하고 다시 정렬한다 — 기울기 · 조종사를 향하는 방향은 항상 자동, 기본 자리 · 이웃 높이(중심 · 위 · 아래 가장자리)에 자석 스냅,
    /// 이웃 쪽으로 밀면 이웃이 밀려나 겹치지 않음 (preventOverlap). 앞뒤(depthOffset, 패널 면에 수직 · - = 조종석 쪽)도
    /// 끌어서 (Local 핸들의 파란 Z 화살표가 정확히 앞뒤) — 옆으로 끌 때 곡률로 생기는 작은 앞뒤 어긋남은 스냅으로 흡수. Undo 가능.
    /// 회전 도구로 돌리면 자동 정렬 방향 기준 rotationOffset으로 저장 (snapAngle 안은 0으로). 겹침 판정은 롤까지 반영한 근사.
    /// 아래 슬롯이 3D 구형 맵(HoloTacticalMap)이면 3D로 자유롭게 (앞뒤 포함) — 패널에 닿으면 밖으로 밀려남,
    /// LapPanel.followCenter를 끄면 중앙 패널과 따로 (기본 자리 기준).
    /// VR에서 미세조정: 플레이 중 인스펙터 값을 바꾸거나 Scene 뷰에서 끌면 바로 반영 (멈추면 되돌아감 — Copy Component로 옮기기).
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    public sealed class LapConsole : MonoBehaviour
    {
        public const int SlotCount = 6, BottomIndex = 5;

        [Header("배치 (조종사 눈 기준)")]
        [Tooltip("중앙 패널 기본 위치 (m, 눈 기준: x 오른쪽 · y 위 · z 앞)")]
        public Vector3 LapOffset = new Vector3(0f, -0.40f, 0.36f);
        [Tooltip("뒤로 눕힌 각도 (°): 0 = 수직, 90 = 무릎에 평평. 45~55° 권장")]
        [Range(0f, 90f)] public float TiltAngle = 50f;
        [Tooltip("조종사를 감싸는 원호 반경 (m, 중앙 패널 중심 기준). 작을수록 많이 휨")]
        [Min(0.15f)] public float CurveRadius = 0.6f;
        [Tooltip("패널 사이 여백 (m)")]
        [Min(0f)] public float PanelSpacing = 0.012f;
        [Tooltip("캔버스 1 단위 = m (패널 물리 크기)")]
        [Min(0.00001f)] public float PanelScale = 0.0002f;

        [Header("패널 끌어 옮기기")]
        [Tooltip("Scene 뷰에서 패널을 끌면 원호 · 기울기에 맞춰 자동 정렬 (끄면 끌어도 원래 자리로)")]
        public bool alignOnDrag = true;
        [Tooltip("이웃 쪽으로 밀면 이웃이 밀려남 (겹침 방지)")]
        public bool preventOverlap = true;
        [Tooltip("높이 · 좌우 자석 스냅 거리 (m) — 기본 자리 · 이웃 패널 중심/가장자리에 붙음. 0 = 끔")]
        [Min(0f)] public float snapDistance = 0.012f;
        [Tooltip("원호 각도 자석 스냅 (°) — 기본 자리에 붙음. 0 = 끔")]
        [Min(0f)] public float snapAngle = 1.5f;

        [Header("슬롯 (각 패널)")]
        public RectTransform outerLeft;
        public RectTransform innerLeft;
        public RectTransform center;
        public RectTransform innerRight;
        public RectTransform outerRight;
        [Tooltip("중앙 패널 바로 아래 (3D 홀로그램 맵)")]
        public RectTransform bottomCenter;

        /// <summary>원호 축이 지나는 점 (부모 기준, 높이 = LapOffset.y).</summary>
        public Vector3 ArcCenterLocal => new Vector3(LapOffset.x, LapOffset.y, LapOffset.z - CurveRadius);

        /// <summary>줄 패널 순서 (왼쪽 → 오른쪽).</summary>
        public RectTransform[] Row => new[] { outerLeft, innerLeft, center, innerRight, outerRight };

        /// <summary>모든 슬롯 (줄 5 + 아래).</summary>
        public RectTransform[] Slots => new[] { outerLeft, innerLeft, center, innerRight, outerRight, bottomCenter };

        /// <summary>줄 패널 중심의 원호 각도 (°, + = 오른쪽) — 마지막 Apply 결과 (오프셋 · 밀림 포함).</summary>
        public float[] RowAngles { get; } = new float[5];
        /// <summary>오프셋 없이 꽉 붙인 기본 각도 (°).</summary>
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
            for (int i = 0; i < SlotCount; i++) placed[i] = false;   // 씬을 연 직후 위치를 "끌었다"로 보지 않음
            Apply();
        }

        void OnValidate() => dirty = true;

        void Update()
        {
#if UNITY_EDITOR
            Apply();   // 에디터(편집 · 플레이)에선 매 프레임 — Scene 뷰에서 끈 패널 · 바뀐 크기를 따라감
#else
            if (dirty) Apply();
#endif
        }

        // ── 패널 크기 · 오프셋 ──
        /// <summary>패널별 크기 배율 (LapPanel.scale — 3D 구형 맵은 HoloRadius로 크기를 정하므로 1).</summary>
        float Scl(int i) => panels[i] == null || (i == BottomIndex && IsSphere) ? 1f : Mathf.Max(panels[i].scale, 0.05f);
        float W(int i) => slots[i] != null ? slots[i].sizeDelta.x * PanelScale * Scl(i) : 0f;
        float H(int i) => slots[i] != null ? slots[i].sizeDelta.y * PanelScale * Scl(i) : 0f;
        float Roll(int i) => panels[i] != null ? panels[i].rotationOffset.z * Mathf.Deg2Rad : 0f;
        /// <summary>롤까지 반영한 외곽 사각형 (겹침 판정용).</summary>
        float BW(int i) => Mathf.Abs(W(i) * Mathf.Cos(Roll(i))) + Mathf.Abs(H(i) * Mathf.Sin(Roll(i)));
        float BH(int i) => Mathf.Abs(W(i) * Mathf.Sin(Roll(i))) + Mathf.Abs(H(i) * Mathf.Cos(Roll(i)));
        bool IsSphere => slots[BottomIndex] != null && slots[BottomIndex].TryGetComponent<HoloTacticalMap>(out _);
        float Hgt(int i) => panels[i] != null ? panels[i].heightOffset : 0f;
        float Dep(int i) => panels[i] != null ? panels[i].depthOffset : 0f;
        float SinT => Mathf.Sin(TiltAngle * Mathf.Deg2Rad);
        float CosT => Mathf.Cos(TiltAngle * Mathf.Deg2Rad);

        /// <summary>패널 아래 가장자리의 원호 축 거리 (눕힌 패널은 여기서 축에 가장 가깝고 가장 넓은 각을 차지).</summary>
        float BottomR(int i, bool withOffsets) =>
            Mathf.Max(CurveRadius + (withOffsets ? Dep(i) * CosT + Hgt(i) * SinT : 0f) - (withOffsets ? BH(i) : H(i)) * 0.5f * SinT, 0.05f);

        float Half(int i, bool withOffsets) => slots[i] != null ? Mathf.Atan((withOffsets ? BW(i) : W(i)) * 0.5f / BottomR(i, withOffsets)) : 0f;

        /// <summary>두 줄 패널 중심 사이 최소 각도 (°) — 각도 구간이 PanelSpacing만큼 떨어지게.</summary>
        float Sep(int a, int b, bool withOffsets)
        {
            float r = Mathf.Min(BottomR(a, withOffsets), BottomR(b, withOffsets));
            return (Half(a, withOffsets) + Half(b, withOffsets) + 2f * Mathf.Asin(Mathf.Clamp(PanelSpacing * 0.5f / r, 0f, 1f))) * Mathf.Rad2Deg;
        }

        /// <summary>두 줄 패널의 높이 구간이 겹치는지 (겹칠 때만 옆으로 밀어냄).</summary>
        bool VerticalOverlap(int a, int b) =>
            Hgt(a) - BH(a) * 0.5f < Hgt(b) + BH(b) * 0.5f + PanelSpacing && Hgt(b) - BH(b) * 0.5f < Hgt(a) + BH(a) * 0.5f + PanelSpacing;

        /// <summary>슬롯 위치 · 회전 · 배율을 지금 값으로 (Scene 뷰에서 끈 패널은 먼저 오프셋으로 바꿈).</summary>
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

        /// <summary>기본 각도 (오프셋 없이 중앙에서 바깥으로 꽉 붙임 — 패널 크기 · 배율 반영).</summary>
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
            var tiltQ = Quaternion.Euler(TiltAngle, 0f, 0f);   // 위쪽이 앞(멀리)으로 → 화면이 위를 봄
            Vector3 axis = ArcCenterLocal;

            for (int i = 0; i < 5; i++) RowAngles[i] = DefaultAngles[i] + (panels[i] != null ? panels[i].angleOffset : 0f);
            if (preventOverlap)
            {
                // 중앙에서 바깥으로: 안쪽 패널들과 높이가 겹치면 그만큼 밀어냄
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
                var pos = axis + yaw * new Vector3(0f, 0f, R) + autoRot[i] * new Vector3(0f, Hgt(i), Dep(i));   // 높이 = 면 위쪽, 앞뒤 = 면에 수직
                Place(i, pos, autoRot[i] * Quaternion.Euler(panels[i].rotationOffset), s * Scl(i));
            }

            // 아래 슬롯: 기본 = 중앙 패널 면, 아래 가장자리에서 PanelSpacing 띄운 자리 (followCenter 끄면 중앙 패널 기본 자리 기준) + 오프셋
            if (slots[BottomIndex] == null) return;
            var p = panels[BottomIndex];
            bool follow = p.followCenter && slots[2] != null;
            bottomFrame = follow ? slots[2].localRotation : tiltQ;
            Vector3 cPos = follow ? slots[2].localPosition : LapOffset;
            bottomBase = cPos + bottomFrame * new Vector3(0f, -(H(2) * 0.5f + PanelSpacing + H(BottomIndex) * 0.5f), 0f);
            autoRot[BottomIndex] = bottomFrame;
            if (IsSphere)
            {
                // 3D 구형 맵: 자유 위치, 패널에 닿으면 밖으로 (내용은 HoloTacticalMap이 기체 축에 맞춤 → 회전 오프셋 없음)
                var pos = bottomBase + bottomFrame * new Vector3(p.sideOffset, p.heightOffset, p.depthOffset);
                if (preventOverlap) pos = PushOutOfPanels(pos, H(BottomIndex) * 0.5f);
                Place(BottomIndex, pos, bottomFrame, s);
            }
            else
            {
                float side = p.sideOffset, up = p.heightOffset;
                if (preventOverlap && follow && Mathf.Abs(side) < (W(2) + W(BottomIndex)) * 0.5f + PanelSpacing) up = Mathf.Min(up, 0f);   // 중앙 패널과 안 겹침
                Place(BottomIndex, bottomBase + bottomFrame * new Vector3(side, up, p.depthOffset), bottomFrame * Quaternion.Euler(p.rotationOffset), s * Scl(BottomIndex));
            }
        }

        /// <summary>구 중심을 줄 패널들에서 (반지름 + PanelSpacing) 이상 떨어지게 밀어냄. 패널 면 안쪽이면 조종사 쪽(-Z)으로.</summary>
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
        /// <summary>마지막 배치 뒤 위치가 바뀐 패널 = Scene 뷰에서 끈 것 → 놓은 자리를 원호 위로 투영해 LapPanel 값으로.</summary>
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
            // 원호 각도 θ, 그 방향 수평 거리 ρ · 높이 y → (면 위쪽 h, 면에 수직 depth): ρ - R = h·sinT + depth·cosT, y = h·cosT - depth·sinT
            float rho = new Vector2(d.x, d.z).magnitude - CurveRadius;
            float h = SinT * rho + CosT * d.y;
            float depth = CosT * rho - SinT * d.y;
            float ang = Mathf.DeltaAngle(DefaultAngles[i], theta);
            if (Mathf.Abs(ang) < snapAngle) ang = 0f;
            // 높이 스냅 후보: 기본(0) · 다른 줄 패널의 중심 · 위 가장자리 · 아래 가장자리 정렬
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
            // 앞뒤 스냅 후보: 기본(0) · 다른 줄 패널의 앞뒤
            n = 0;
            snapBuf[n++] = 0f;
            for (int j = 0; j < 5; j++)
                if (j != i && slots[j] != null) snapBuf[n++] = Dep(j);
            p.depthOffset = Snap(depth, n);
        }

        void AbsorbBottom(Vector3 pos, LapPanel p)
        {
            bool sphere = IsSphere;
            if (sphere && preventOverlap) pos = PushOutOfPanels(pos, H(BottomIndex) * 0.5f);   // 밀려난 자리를 저장
            var local = Quaternion.Inverse(bottomFrame) * (pos - bottomBase);   // 기준 면 좌표 (z = 면에 수직)
            snapBuf[0] = 0f;
            p.sideOffset = Snap(local.x, 1);
            p.heightOffset = Snap(local.y, 1);
            if (sphere) p.depthOffset = Snap(local.z, 1);   // 구형 맵은 3D로 자유 (평면 패널은 면을 안 벗어남)
            else if (preventOverlap && p.followCenter && Mathf.Abs(p.sideOffset) < (W(2) + W(BottomIndex)) * 0.5f + PanelSpacing)
                p.heightOffset = Mathf.Min(p.heightOffset, 0f);   // 막힌 값을 저장 (나중에 옆으로 옮길 때 튀지 않게)
        }

        /// <summary>회전 도구로 돌린 만큼 → 자동 정렬 방향 기준 오일러 (축마다 snapAngle 안이면 0).</summary>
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

        // ═════════════ 좌우 맞춤 · 메인 콘솔 키우기 ═════════════

        /// <summary>
        /// 왼쪽 패널(OuterLeft · InnerLeft) 배치를 오른쪽(OuterRight · InnerRight)에 거울로 복사 — 메인 콘솔 중심 각도 기준 대칭.
        /// 각도 · 회전 y/z는 반대로, 높이 · 앞뒤 · 회전 x · 크기(Width/Height · scale)는 그대로.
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
            ComputeDefaults();   // 크기가 바뀌었으면 기본 각도도
            for (int i = 3; i <= 4; i++)
                if (panels[i] != null) panels[i].angleOffset = abs[i] - DefaultAngles[i];
            Apply();
        }

        /// <summary>
        /// 양옆 패널은 지금 자리에 둔 채 메인 콘솔(LapPanel.scale)을 키워 빈틈을 채움 — 안쪽 패널과 PanelSpacing만큼 남김.
        /// 글자 · 게이지가 함께 커짐 (2:3 비율 유지). 아래 구형 맵은 커진 만큼 내려감. 반환 = 새 배율.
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
            if (!Fits(lo)) { p.scale = old; return old; }   // 이미 꽉 참
            for (int it = 0; it < 40; it++)
            {
                float mid = (lo + hi) * 0.5f;
                if (Fits(mid)) lo = mid; else hi = mid;
            }
            p.scale = Mathf.Max(old, Mathf.Floor(lo * 1000f) / 1000f);
            ComputeDefaults();   // 중앙이 커지면 기본 각도가 바뀜 → 양옆은 절대 각도 유지
            for (int i = 0; i < 5; i++)
                if (i != 2 && panels[i] != null) panels[i].angleOffset = abs[i] - DefaultAngles[i];
            panels[2].angleOffset = abs[2] - DefaultAngles[2];
            Apply();
            return p.scale;
        }

        /// <summary>왼쪽 기준으로 오른쪽 맞춤 → 메인 콘솔을 빈틈만큼 키움.</summary>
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
