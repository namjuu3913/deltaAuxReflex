using System;
using System.Collections.Generic;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>
    /// AI intervention layers — rules that use the pilot's physiological · behavioral signals as a basis for AI intervention. Each layer toggles independently
    /// (Godot fbw/override_layers.gd).
    ///
    ///   L1 eegHard     with a confirmed EEG basis (override.eligible), ignore the pilot's boost and allow AI evade boost
    ///                  (without an EEG pipeline, Bio-FSM PANIC — F3 mock / tuning simulation)
    ///   L2 eegLatch    once an EEG basis is confirmed, the held (latched) state also counts as an L1 basis for a few seconds
    ///   L3 eegSoft     prepare in advance by the fast readiness indicator (0..1, ~0.6 s delay): NIL evade threshold ↓, hard-evade timing ↑
    ///   L4 pilotFreeze if the pilot gives no evasive input (translation · boost) for freezeWindowS after an enemy missile warning = "unresponsive"
    ///                  → arms a hard evade against the most dangerous missile without waiting for the NIL decision (readiness = 1)
    /// Start/end and basis of every layer → LayerEvent → session log "ai_layer".
    /// Pilot-first principle: L3 · L4 do not intervene while the pilot holds boost (only L1 overrides boost).
    /// This component fills ShipFlight's PanicOverrideProvider / OverrideBasisProvider.
    /// </summary>
    [DefaultExecutionOrder(-45)]
    public sealed class OverrideLayers : MonoBehaviour
    {
        [Header("Layers")]
        public bool eegHard = true;
        public bool eegLatch = true;
        public bool eegSoft = true;
        public bool pilotFreeze = true;

        [Header("L3 EEG soft")]
        [Tooltip("Lowers the NIL evade threshold by this much at readiness 1")]
        public float softThresholdDrop = 0.2f;
        [Tooltip("Moves the hard-evade timing this many seconds earlier at readiness 1")]
        public float softBreakTtcAdd = 0.15f;

        [Header("L4 Pilot freeze")]
        [Tooltip("Unresponsive if there is no evasive input for this long (s) after the warning")]
        public float freezeWindowS = 1.5f;
        [Tooltip("Translation input at or above this magnitude counts as evasive input (0..1)")]
        public float freezeInputMin = 0.3f;

        /// <summary>(layer, on, basis)</summary>
        public event Action<string, bool, string> LayerEvent;

        ShipFlight ship;
        BCIStateReceiver eeg;
        float time;
        float warnStart = -1f;
        float lastInput = -1e9f;
        readonly Dictionary<string, bool> active = new Dictionary<string, bool>();

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            eeg = GetComponent<BCIStateReceiver>();
            ship.PanicOverrideProvider = () => HardBasis() != "";
            ship.OverrideBasisProvider = () =>
            {
                string h = HardBasis();
                return h != "" ? h : "no biometric basis";
            };
        }

        void FixedUpdate()
        {
            time += Time.fixedDeltaTime;
            var c = ship.Command;
            if (c.Translation.magnitude >= freezeInputMin || ship.IsPilotBoostHeld) lastInput = time;
            bool incoming = IncomingCount() > 0;
            if (incoming && warnStart < 0f) warnStart = time;
            else if (!incoming) warnStart = -1f;
            Edge("pilot_freeze", PilotUnresponsive(), FreezeBasis());
            Edge("eeg_soft", EegReadiness() >= 0.5f, $"EEG soft readiness {EegReadiness():0.00}");
            Edge("eeg_hard", HardBasis() != "", HardBasis());
        }

        void Edge(string layer, bool on, string reason)
        {
            active.TryGetValue(layer, out bool was);
            if (on == was) return;
            active[layer] = on;
            LayerEvent?.Invoke(layer, on, reason);
        }

        int IncomingCount()
        {
            int n = 0;
            foreach (var t in Targetable.All)
                if (t.IsMissile && t.faction == Faction.Enemy && t.IsAlive && t.Missile.target != null
                    && t.Missile.target.transform == transform)
                    n++;
            return n;
        }

        // ─── L1 + L2 ───
        /// <summary>Basis for ignoring the pilot's boost ("" = none).</summary>
        public string HardBasis()
        {
            if (!eegHard) return "";
            if (eeg != null && eeg.IsActive)
            {
                if (eeg.CanJustifyOverride && (eegLatch || !eeg.OverrideLatched)) return "EEG: " + eeg.OverrideReason;
                return "";
            }
            if (ship.Bio == BioState.Panic)
                return $"Bio-FSM PANIC without EEG pipeline ({(ship.manualBioOverride ? "debug simulation" : "legacy receiver or F3 mock")})";
            return "";
        }

        // ─── L3 ───
        /// <summary>Readiness from EEG alone.</summary>
        public float EegReadiness()
        {
            if (eegSoft && eeg != null && eeg.IsActive && (eeg.Calibrated || !eeg.requireCalibrated)) return eeg.SoftReadiness;
            return 0f;
        }

        /// <summary>Effective readiness = max(EEG readiness, 1 if the pilot is unresponsive).</summary>
        public float SoftReadiness() => PilotUnresponsive() ? 1f : EegReadiness();

        public float EffectiveEvadeThreshold(float b) => Mathf.Max(b - SoftReadiness() * softThresholdDrop, 0.05f);
        public float EffectiveBreakTtc(float b) => b + SoftReadiness() * softBreakTtcAdd;

        // ─── L4 ───
        public bool PilotUnresponsive()
        {
            if (!pilotFreeze || warnStart < 0f || ship.controlsSuspended) return false;
            return time - warnStart >= freezeWindowS && time - Mathf.Max(lastInput, warnStart) >= freezeWindowS;
        }

        public string FreezeBasis()
        {
            if (!PilotUnresponsive()) return "";
            return $"pilot no evasive input for {time - Mathf.Max(lastInput, warnStart):0.0} s since missile warning";
        }

        /// <summary>Summary of the current basis for AI intervention (log · HUD).</summary>
        public string Describe()
        {
            var parts = new List<string>();
            string h = HardBasis();
            if (h != "") parts.Add($"hard[{h}]");
            float s = SoftReadiness();
            if (s > 0f) parts.Add($"soft {s:0.00}");
            string f = FreezeBasis();
            if (f != "") parts.Add($"freeze[{f}]");
            return parts.Count > 0 ? string.Join(", ", parts) : "none";
        }
    }
}
