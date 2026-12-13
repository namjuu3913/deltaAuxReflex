using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 전방위 모니터 위 UI 캔버스 — 캔버스를 모니터 구면에 붙이고 휘어 그린다 (에디터에서도 동작).
    /// 부모 원점 = 조종사 눈 (VR HUD Panels 루트). 캔버스 중심은 그 방향(yaw · pitch)으로 radius 거리,
    /// 캔버스 내용은 MonitorUI 셰이더가 같은 반경의 구면으로 휜다 (캔버스를 모니터 면에 인쇄한 것처럼 · 호 길이 유지).
    ///
    /// Scene 뷰에서 이동 도구로 끌면 끈 방향으로 yaw · pitch가 바뀌고 다시 구면에 붙는다.
    /// 크기는 Rect 도구 · Width/Height, 글자 · 게이지는 자식에서 그대로 편집. snap을 끄면 자유 배치.
    /// 새로 넣은 Image · Text에도 곡면 재질(uiMaterial)과 MonitorCurveMesh가 자동으로 붙는다.
    /// (선택 테두리 · 클릭 영역은 Unity가 평면 사각형으로 계산 → 가장자리 요소는 Hierarchy에서 고르거나
    ///  Tools > Monitor UI > Flat Preview로 잠시 평면으로 보고 편집)
    /// Unity 각도: yaw + = 오른쪽, pitch + = 위.
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    public sealed class MonitorUiCanvas : MonoBehaviour
    {
        public static readonly int EyeId = Shader.PropertyToID("_MonitorEye");
        public static readonly int FlatId = Shader.PropertyToID("_MonitorUiFlat");
        public const string ShaderName = "DeltaAux/MonitorUI";

        [Tooltip("모니터 구면에 붙임 (끄면 자유 배치)")]
        public bool snap = true;
        [Tooltip("눈에서 캔버스 중심까지 (m) — 모니터(3.5 m)보다 살짝 안쪽")]
        [Min(0.3f)] public float radius = 3.4f;
        [Range(-180f, 180f)] public float yawDeg;
        [Range(-89f, 89f)] public float pitchDeg;
        [Tooltip("캔버스 기울기 (°)")]
        [Range(-180f, 180f)] public float rollDeg;
        [Tooltip("구면 UI 재질 (DeltaAux/MonitorUI). 캔버스 안 Graphic 중 재질이 비어 있는 것에 자동 적용")]
        public Material uiMaterial;
        [Tooltip("곡면 조각 크기 (°)")]
        [Range(0.5f, 10f)] public float segmentDeg = 2f;

        Vector3 lastPos;
        bool applied;
        int lastChildCount = -1;
        float nextScan;

        void OnEnable()
        {
            Apply();
            Conform();
        }

        void OnValidate()
        {
            Apply();
            lastChildCount = -1;
        }

        void Update()
        {
            if (Application.isPlaying) return;
            if (snap && applied && (transform.localPosition - lastPos).sqrMagnitude > 1e-8f)
            {
                // 이동 도구로 끌었으면 그 방향을 새 yaw · pitch로
                Vector3 d = transform.localPosition;
                if (d.sqrMagnitude > 1e-6f)
                {
                    d.Normalize();
                    yawDeg = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
                    pitchDeg = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(d.y, -1f, 1f)) * Mathf.Rad2Deg, -89f, 89f);
                }
            }
            Apply();
            // 새로 넣은 Image · Text에 곡면 적용 (에디터에서만, 가볍게)
            int cc = transform.hierarchyCount;
            if (cc != lastChildCount || Time.realtimeSinceStartup > nextScan)
            {
                lastChildCount = cc;
                nextScan = Time.realtimeSinceStartup + 1f;
                Conform();
            }
        }

        void LateUpdate() => PublishEye();

        /// <summary>셰이더에 눈 위치 (부모 원점) 전달.</summary>
        public void PublishEye()
        {
            var eye = transform.parent != null ? transform.parent.position : transform.position - transform.forward * radius;
            Shader.SetGlobalVector(EyeId, new Vector4(eye.x, eye.y, eye.z, 1f));
        }

        /// <summary>yaw · pitch 방향의 단위 벡터 (부모 기준).</summary>
        public Vector3 Direction => Quaternion.Euler(-pitchDeg, yawDeg, 0f) * Vector3.forward;

        /// <summary>캔버스 1 단위의 각도 (°, 구면 기준).</summary>
        public float DegPerUnit => transform.localScale.x / radius * Mathf.Rad2Deg;

        public void Apply()
        {
            PublishEye();
            if (!snap) return;
            var rot = Quaternion.Euler(-pitchDeg, yawDeg, 0f);
            transform.localRotation = rot * Quaternion.Euler(0f, 0f, rollDeg);   // 캔버스 앞(+Z) = 시선 방향
            transform.localPosition = rot * Vector3.forward * radius;
            lastPos = transform.localPosition;
            applied = true;
        }

        /// <summary>캔버스 안 모든 Graphic에 곡면 재질 · 메시 쪼개기 적용 (재질을 직접 지정한 것은 그대로).</summary>
        public void Conform()
        {
            if (uiMaterial == null) return;
            foreach (var g in GetComponentsInChildren<Graphic>(true))
            {
                if (g.material == g.defaultMaterial || g.material == null) g.material = uiMaterial;
                var cm = g.GetComponent<MonitorCurveMesh>();
                if (cm == null) cm = g.gameObject.AddComponent<MonitorCurveMesh>();
                if (!Mathf.Approximately(cm.radius, radius) || !Mathf.Approximately(cm.segmentDeg, segmentDeg))
                {
                    cm.radius = radius;
                    cm.segmentDeg = segmentDeg;
                    g.SetVerticesDirty();
                }
            }
        }

        /// <summary>구면 UI 재질 (에셋이 없을 때 실행 중 임시).</summary>
        public static Material CreateTempMaterial()
        {
            var sh = Shader.Find(ShaderName);
            if (sh == null)
            {
                Debug.LogWarning($"[MonitorUiCanvas] {ShaderName} 셰이더 없음 — UI가 평면으로 그려짐");
                return null;
            }
            return new Material(sh) { name = "MonitorUI (temp)" };
        }
    }
}
