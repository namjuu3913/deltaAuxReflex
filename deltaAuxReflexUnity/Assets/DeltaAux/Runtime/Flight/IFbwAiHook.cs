using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// Channel through which external AI (tactical AI · NIL · threat assessment) intervenes in the FBW pipeline. Implemented by FbwModeController.
    ///
    /// Injected values persist for duration, and how much actually applies is decided every tick by the current mode × layer aiOverride weight
    /// (L1 · Barebone = 0 → ignored, Extreme L3 = only on critical threats). So it follows naturally if the layer changes during injection.
    /// Pilot first: override commands never touch axes the pilot is actively using (evade thrust is a safety channel added as force).
    ///
    /// Axis convention: translate = (sway +right, heave +up, surge +forward), rotate = (pitch +nose up, yaw +right turn, roll +right roll), -1..1.
    /// </summary>
    public interface IFbwAiHook
    {
        /// <summary>Whether AI override currently applies (weight 0.5 or more).</summary>
        bool AllowsAiOverride { get; }

        /// <summary>
        /// Evade thrust: forced acceleration of accel (m/s²) in worldDir. critical = critical-threat basis
        /// (applies even in Extreme L3). Returns whether it applies now.
        /// </summary>
        bool InjectAvoidance(Vector3 worldDir, float accel, float duration, bool critical = false, string source = "AI");

        /// <summary>Thrust · attitude command override (authority 0..1 = blend ratio with pilot input). Returns whether it applies now.</summary>
        bool InjectOverride(Vector3 translate, Vector3 rotate, float authority, float duration, bool critical = false, string source = "AI");

        /// <summary>Critical threat flag (direct hit · imminent collision). Basis for momentary AI intervention in Extreme L3.</summary>
        void ReportCriticalThreat(float duration, string reason);

        /// <summary>Cancels all injected evasion · overrides.</summary>
        void ClearAiInjection();
    }
}
