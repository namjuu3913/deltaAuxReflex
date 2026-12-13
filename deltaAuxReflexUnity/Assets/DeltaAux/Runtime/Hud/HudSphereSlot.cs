using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 구형 모니터 면 위의 작은 HUD 면 하나 — 표적 마커 1개(적 ▽ · 미사일 △ · 락온 괄호 · 리드 X 등)를 그린다.
    /// AR 큐브 면에 그리면 면 경계(±45°)에서 잘리거나 늘어나 각져 보여서, 마커마다 그 방향의 모니터 구면에
    /// 캔버스(MonitorUiCanvas + 곡면 UI 셰이더)를 붙이고 마커를 캔버스 원점 둘레에 그린다.
    /// 단위는 AR 면 중심과 같은 각도 (같은 Godot 코드 · 같은 크기로 그려짐).
    /// 원근감(VR 입체): 마커는 표적의 실제 거리(depth)에 놓이고 거리에 비례해 커져, 보이는 크기는 같고 깊이는 표적과 같다.
    /// TacticalHud가 프레임마다 필요한 만큼 빌려 쓰고 남는 건 숨긴다.
    /// </summary>
    public sealed class HudSphereSlot : HudSurface
    {
        public readonly MonitorUiCanvas canvas;
        /// <summary>지금 눈에서 이 면까지 (m).</summary>
        public float radius => canvas.radius;
        /// <summary>캔버스 1 단위의 각도 (라디안).</summary>
        public readonly float radPerUnit;

        static Material curvedBase;

        public HudSphereSlot(Transform pivot, float radius, float radPerUnit, int index)
        {
            this.radPerUnit = radPerUnit;
            var go = new GameObject($"AR Marker {index}", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            go.layer = pivot.gameObject.layer;
            var r = (RectTransform)go.transform;
            r.SetParent(pivot, false);
            r.localScale = Vector3.one * (radius * radPerUnit);
            r.sizeDelta = new Vector2(400f, 400f);
            go.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            go.GetComponent<CanvasScaler>().dynamicPixelsPerUnit = 3f;
            canvas = go.AddComponent<MonitorUiCanvas>();
            canvas.radius = radius;
            canvas.Apply();
            InitContent(r, r.sizeDelta);
        }

        protected override Material OverlayBase()
        {
            if (curvedBase == null) curvedBase = MonitorUiCanvas.CreateTempMaterial();
            return curvedBase != null ? curvedBase : base.OverlayBase();
        }

        protected override void OnGraphicCreated(Graphic g)
        {
            var cm = g.gameObject.AddComponent<MonitorCurveMesh>();
            cm.radius = radius;
        }

        /// <summary>
        /// 모니터 원점(눈) 기준 방향(부모 좌표)으로 옮김. depth = 눈에서의 거리 (m, 0이면 그대로) —
        /// 거리에 비례해 키워 보이는 크기는 그대로, VR 입체 깊이만 표적에 맞춤.
        /// </summary>
        public void Place(Vector3 localDir, float depth = 0f)
        {
            if (localDir.sqrMagnitude < 1e-8f) return;
            localDir.Normalize();
            if (depth > 0f && !Mathf.Approximately(depth, canvas.radius))
            {
                canvas.radius = depth;
                canvas.transform.localScale = Vector3.one * (depth * radPerUnit);
            }
            canvas.yawDeg = Mathf.Atan2(localDir.x, localDir.z) * Mathf.Rad2Deg;
            canvas.pitchDeg = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(localDir.y, -1f, 1f)) * Mathf.Rad2Deg, -89f, 89f);
            canvas.Apply();
        }

        /// <summary>
        /// 월드 점 → 이 면의 Godot 좌표 (원점 = 면 중심, y 아래가 +). MonitorUI 셰이더의 휘기(호 길이)를 거꾸로:
        /// 면 기준 방향 → (가로 각, 세로 각) → 단위. 면 중심에서 90° 넘게 떨어지면 false.
        /// </summary>
        public bool Project(Vector3 world, out Vector2 g)
        {
            g = Vector2.zero;
            var t = canvas.transform;
            Vector3 eye = t.parent != null ? t.parent.position : t.position - t.forward * radius;
            Vector3 d = t.InverseTransformDirection(world - eye);
            if (d.sqrMagnitude < 1e-8f) return false;
            d.Normalize();
            float a = Mathf.Atan2(d.x, d.z), b = Mathf.Asin(Mathf.Clamp(d.y, -1f, 1f));
            if (Mathf.Abs(a) > Mathf.PI * 0.5f) return false;
            g = new Vector2(a / radPerUnit, -b / radPerUnit);
            return true;
        }
    }
}
