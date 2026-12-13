using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// A target's radar cross-section (RCS) · infrared (heat) intensity. Read by radar · IR seekers.
    /// Defaults if absent (RCS 5 m², heat 1). With ShipFlight present, heat follows thrust (throttle) · boost
    /// → cutting the throttle makes IR missiles lose you more easily (reduced engine thrust deception).
    /// </summary>
    public sealed class SignatureProfile : MonoBehaviour
    {
        [Tooltip("Radar cross-section (m²). Detection range scales with the 4th root of RCS (radar equation)")]
        public float rcs = 5f;
        [Tooltip("Heat intensity at max thrust (1 = reference fighter)")]
        public float heatAtFullThrust = 1f;
        [Tooltip("Heat ratio at zero thrust (idle) — hull surface · residual exhaust heat")]
        [Range(0f, 1f)] public float idleHeatFraction = 0.25f;
        [Tooltip("Heat multiplier during boost (overdrive)")]
        public float boostHeatMultiplier = 1.8f;
        [Tooltip("Heat ratio seen from the front relative to the rear (exhaust) — for all-aspect IR seekers")]
        [Range(0f, 1f)] public float frontAspectHeat = 0.3f;

        public const float DefaultRcs = 5f, DefaultHeat = 1f;

        ShipFlight ship;
        float smoothedThrottle = 1f;

        void Awake() => ship = GetComponent<ShipFlight>();

        /// <summary>Current thrust ratio 0..1 (from control input; heat follows over about 0.5 s).</summary>
        public float Throttle => smoothedThrottle;

        /// <summary>Tests · debug: set the throttle directly (follows control input again from the next step if there is any).</summary>
        public void SetThrottleForTest(float t) => smoothedThrottle = Mathf.Clamp01(t);

        void FixedUpdate()
        {
            if (ship == null) return;
            var c = ship.Command;
            float want = Mathf.Clamp01(c.Translation.magnitude);
            smoothedThrottle = Mathf.MoveTowards(smoothedThrottle, want, Time.fixedDeltaTime * 2f);
        }

        /// <summary>Current heat intensity (aspect independent, as seen from directly behind the exhaust).</summary>
        public float Heat
        {
            get
            {
                float h = heatAtFullThrust * Mathf.Lerp(idleHeatFraction, 1f, ship != null ? smoothedThrottle : 1f);
                if (ship != null && (ship.IsBoosting || ship.IsAiBoosting)) h *= boostHeatMultiplier;
                return h;
            }
        }

        /// <summary>Heat intensity seen from observer — larger the more the exhaust (rear) is visible.</summary>
        public float HeatSeenFrom(Vector3 observer)
        {
            Vector3 toObs = observer - transform.position;
            float rear = Vector3.Dot(-transform.forward, toObs.normalized);   // 1 = directly behind
            return Heat * Mathf.Lerp(frontAspectHeat, 1f, Mathf.Clamp01(rear * 0.5f + 0.5f));
        }

        public static float RcsOf(Component c)
        {
            var s = c != null ? c.GetComponentInParent<SignatureProfile>() : null;
            return s != null ? s.rcs : DefaultRcs;
        }

        /// <summary>That craft's throttle 0..1 (1 if it has no SignatureProfile — treated as max thrust).</summary>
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
