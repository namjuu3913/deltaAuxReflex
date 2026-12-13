using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 표적의 레이더 반사 면적(RCS) · 적외선(열) 세기. 레이더 · IR 탐색기가 읽는다.
    /// 없으면 기본값 (RCS 5 m², 열 1). ShipFlight가 있으면 열은 추력(스로틀) · 부스트에 따라 바뀜
    /// → 스로틀을 줄이면 IR 미사일이 놓치기 쉬워진다 (엔진 추력 감소 기만).
    /// </summary>
    public sealed class SignatureProfile : MonoBehaviour
    {
        [Tooltip("레이더 반사 면적 (m²). 탐지 거리는 RCS의 4제곱근에 비례 (레이더 방정식)")]
        public float rcs = 5f;
        [Tooltip("최대 추력에서의 열 세기 (1 = 기준 전투기)")]
        public float heatAtFullThrust = 1f;
        [Tooltip("추력 0(아이들)에서의 열 비율 — 기체 표면 · 배기 잔열")]
        [Range(0f, 1f)] public float idleHeatFraction = 0.25f;
        [Tooltip("부스트(오버드라이브) 중 열 배율")]
        public float boostHeatMultiplier = 1.8f;
        [Tooltip("뒤쪽(배기구)에서 볼 때 대비 앞쪽에서 볼 때 열 비율 (전방위 IR 탐색기용)")]
        [Range(0f, 1f)] public float frontAspectHeat = 0.3f;

        public const float DefaultRcs = 5f, DefaultHeat = 1f;

        ShipFlight ship;
        float smoothedThrottle = 1f;

        void Awake() => ship = GetComponent<ShipFlight>();

        /// <summary>지금 추력 비율 0..1 (조종 입력 기준, 열은 0.5 s 정도에 걸쳐 따라감).</summary>
        public float Throttle => smoothedThrottle;

        /// <summary>테스트 · 디버그: 스로틀을 바로 정함 (조종 입력이 있으면 다음 스텝부터 다시 따라감).</summary>
        public void SetThrottleForTest(float t) => smoothedThrottle = Mathf.Clamp01(t);

        void FixedUpdate()
        {
            if (ship == null) return;
            var c = ship.Command;
            float want = Mathf.Clamp01(c.Translation.magnitude);
            smoothedThrottle = Mathf.MoveTowards(smoothedThrottle, want, Time.fixedDeltaTime * 2f);
        }

        /// <summary>지금 열 세기 (보는 방향 무관, 배기구 정면 기준).</summary>
        public float Heat
        {
            get
            {
                float h = heatAtFullThrust * Mathf.Lerp(idleHeatFraction, 1f, ship != null ? smoothedThrottle : 1f);
                if (ship != null && (ship.IsBoosting || ship.IsAiBoosting)) h *= boostHeatMultiplier;
                return h;
            }
        }

        /// <summary>observer에서 본 열 세기 — 배기구(뒤)를 볼수록 큼.</summary>
        public float HeatSeenFrom(Vector3 observer)
        {
            Vector3 toObs = observer - transform.position;
            float rear = Vector3.Dot(-transform.forward, toObs.normalized);   // 1 = 정후방
            return Heat * Mathf.Lerp(frontAspectHeat, 1f, Mathf.Clamp01(rear * 0.5f + 0.5f));
        }

        public static float RcsOf(Component c)
        {
            var s = c != null ? c.GetComponentInParent<SignatureProfile>() : null;
            return s != null ? s.rcs : DefaultRcs;
        }

        /// <summary>그 기체의 스로틀 0..1 (SignatureProfile이 없으면 1 — 최대 추력으로 취급).</summary>
        public static float ThrottleOf(Component c)
        {
            var s = c != null ? c.GetComponentInParent<SignatureProfile>() : null;
            return s != null ? s.Throttle : 1f;
        }

        public static float HeatOf(Component c, Vector3 observer)
        {
            var s = c != null ? c.GetComponentInParent<SignatureProfile>() : null;
            if (s != null) return s.HeatSeenFrom(observer);
            var m = c != null ? c.GetComponentInParent<MissileBase>() : null;
            if (m != null) return m.IsMotorBurning ? 0.6f : 0.05f;
            return DefaultHeat;
        }
    }
}
