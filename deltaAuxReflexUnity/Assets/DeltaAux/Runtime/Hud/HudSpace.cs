using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// HUD 공간 — 콕핏 리그에 붙은 "멀리 띄운" 월드 공간 캔버스 (실제 전투기 HUD처럼 시준).
    ///   · 리그(또는 AR 큐브 면) 앞 distance(기본 50 m)에 평면 캔버스. 1000 단위 = 세로 ±35°.
    ///   · 항상 다른 물체 위에 그려짐 (ZTest Always, 렌더 큐 Overlay).
    ///   · VR: 가까운 평면 HUD는 먼 표적과 초점이 어긋나 이중으로 보임 → 멀리 두면 표적과 같은 깊이처럼 보임.
    ///     기체(리그)에 고정이라 고개를 돌려도 조준선은 기수에 남는다.
    /// Project(world)는 기준 transform 원점(= 데스크톱 카메라 위치)에서 본 방향을 HUD 단위 좌표로 바꾼다.
    /// </summary>
    public sealed class HudSpace : HudSurface
    {
        public readonly Transform rig;
        public readonly float distance;
        public readonly float metersPerUnit;

        public const float HalfFovDeg = 35f;   // 500 단위 = 35°

        public HudSpace(Transform rig, Camera cam, float distance) : this(rig, rig, cam, distance) { }

        /// <summary>
        /// 투영 기준(projectionRef)과 캔버스 위치(canvasParent)를 나눈 형태 — 전방위 모니터 AR 면:
        /// 투영은 콕핏 기준, 캔버스는 RenderTexture 카메라가 찍는 멀리 떨어진 무대에 둔다.
        /// </summary>
        public HudSpace(Transform projectionRef, Transform canvasParent, Camera cam, float distance)
        {
            rig = projectionRef;
            this.distance = distance;
            metersPerUnit = 2f * distance * Mathf.Tan(HalfFovDeg * Mathf.Deg2Rad) / 1000f;

            var go = new GameObject("HUD", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            go.layer = canvasParent.gameObject.layer;
            var r = (RectTransform)go.transform;
            r.SetParent(canvasParent, false);
            r.localPosition = new Vector3(0f, 0f, distance);
            r.localRotation = Quaternion.identity;
            r.localScale = Vector3.one * metersPerUnit;
            r.sizeDelta = new Vector2(3000f, 2000f);
            var canvas = go.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.worldCamera = cam;
            go.GetComponent<CanvasScaler>().dynamicPixelsPerUnit = 3f;
            InitContent(r, r.sizeDelta);
        }

        /// <summary>월드 점 → HUD 단위 좌표. 뒤쪽이면 false.</summary>
        public bool Project(Vector3 world, out Vector2 p)
        {
            Vector3 l = rig.InverseTransformPoint(world);
            if (l.z < 0.05f)
            {
                p = Vector2.zero;
                return false;
            }
            p = new Vector2(l.x, l.y) * (distance / l.z / metersPerUnit);
            return true;
        }

        /// <summary>월드 방향 → HUD 좌표 (기준 원점에서 그 방향 무한대 점).</summary>
        public bool ProjectDir(Vector3 worldDir, out Vector2 p) => Project(rig.position + worldDir * 10000f, out p);

        /// <summary>각도(°) → HUD 단위 (화면 중심 기준 근사).</summary>
        public float DegToUnits(float deg) => Mathf.Tan(deg * Mathf.Deg2Rad) * distance / metersPerUnit;
    }
}
