using System;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>
    /// BCI state (Bio-FSM: CALM / FOCUS / PANIC — set on ShipFlight by the EEG receiver or the F1~F3 mock) × AI layer coupling.
    ///   FOCUS  respect the pilot: NIL evade threshold ↑ (0.70), last-ditch rescue radius ↓ (30 m)
    ///   CALM   standard: threshold 0.55, rescue radius 40 m
    ///   PANIC  survival first: threshold ↓ (0.35), OpenDecider (NIL) auto-evade on (L1 · L2 evade only — LLM · cooperative assist · override unchanged)
    ///          + AI evasion takes priority over the pilot's boost · translation stick
    /// Anti-chatter (so EEG noise does not cause flicker):
    ///   enter — only when PANIC persists for panicSustain (0.5 s) or more, or PANIC + missile warning occur together
    ///   exit  — held for holdAfter (3 s) after both PANIC and the threat have ended
    /// Barebone: BCI off — does nothing and also releases any PANIC evasion in progress (FbwModeController.BciEnabled).
    /// ThreatAdvisor reads the threshold · rescue radius · priority from here (attached automatically if missing).
    /// </summary>
    [DefaultExecutionOrder(-46)]
    public sealed class BciLayerLink : MonoBehaviour
    {
        [Tooltip("Adjust thresholds · PANIC auto-evade by BCI state")]
        public bool linkEnabled = true;

        [Header("NIL evade threshold (evade_now.prob)")]
        [Range(0f, 1f)] public float focusThreshold = 0.70f;
        [Range(0f, 1f)] public float calmThreshold = 0.55f;
        [Range(0f, 1f)] public float panicThreshold = 0.35f;

        [Header("Last-ditch rescue radius (predicted closest approach, m)")]
        public float focusRescueRadius = 30f;
        public float calmRescueRadius = 40f;

        [Header("PANIC → OpenDecider auto-evade (hysteresis)")]
        [Tooltip("PANIC must persist this long (s) to turn on (immediately if a missile warning is also active)")]
        public float panicSustain = 0.5f;
        [Tooltip("How long auto-evade stays on after PANIC and the threat end (s)")]
        public float holdAfter = 3f;

        /// <summary>PANIC auto-evade start / end (on, basis).</summary>
        public event Action<bool, string> PromotionChanged;

        /// <summary>BCI is alive (link on + not Barebone).</summary>
        public bool Active => linkEnabled && (modes == null || !modes.isActiveAndEnabled || modes.BciEnabled);
        public BioState State => ship != null ? ship.Bio : BioState.Calm;
        /// <summary>Currently auto-evading due to PANIC (including the hold period after it ends).</summary>
        public bool Promoted { get; private set; }
        /// <summary>How long PANIC has persisted (s, 0 when interrupted).</summary>
        public float PanicTime { get; private set; }
        /// <summary>AI evasion takes priority over pilot input (auto-evading and still PANIC).</summary>
        public bool PanicPriority => Active && Promoted && State == BioState.Panic;

        public float EvadeThreshold => !Active ? calmThreshold : State switch
        {
            BioState.Focus => focusThreshold,
            BioState.Panic => panicThreshold,
            _ => calmThreshold,
        };

        public float RescueRadius => Active && State == BioState.Focus ? focusRescueRadius : calmRescueRadius;

        ShipFlight ship;
        FbwModeController modes;
        float holdLeft;

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            modes = GetComponent<FbwModeController>();
        }

        void FixedUpdate()
        {
            float dt = Time.fixedDeltaTime;
            if (!Active)
            {
                // Barebone · link off: no PANIC — release any auto-evade in progress
                PanicTime = 0f;
                holdLeft = 0f;
                if (Promoted) Release("BCI off");
                return;
            }
            bool panic = State == BioState.Panic;
            PanicTime = panic ? PanicTime + dt : 0f;
            bool threat = MissileIncoming();
            bool trigger = panic && (PanicTime >= panicSustain || threat);

            if (trigger || (Promoted && (panic || threat)))
            {
                // on (or held): remains for holdAfter after PANIC · the threat end
                holdLeft = holdAfter;
                if (modes != null && modes.isActiveAndEnabled) modes.SetPanicEvasion(holdAfter);
                if (!Promoted)
                {
                    Promoted = true;
                    string why = threat ? $"PANIC + missile warning ({PanicTime:0.00} s)" : $"PANIC sustained {PanicTime:0.00} s";
                    Debug.Log($"[BCI] PANIC auto-evade — {why}");
                    PromotionChanged?.Invoke(true, why);
                }
            }
            else if (Promoted)
            {
                holdLeft = Mathf.Max(holdLeft - dt, 0f);
                bool modeHolds = modes != null && modes.isActiveAndEnabled && modes.PanicEvasionActive;
                if (holdLeft <= 0f && !modeHolds) Release("released");
            }
        }

        void Release(string why)
        {
            Promoted = false;
            if (modes != null && modes.isActiveAndEnabled) modes.ClearPanicEvasion();
            Debug.Log($"[BCI] PANIC auto-evade released — {why}");
            PromotionChanged?.Invoke(false, why);
        }

        /// <summary>There is an enemy missile targeting me (missile warning).</summary>
        bool MissileIncoming()
        {
            foreach (var t in Targetable.All)
                if (t != null && t.IsMissile && t.faction == Faction.Enemy && t.IsAlive && t.Missile != null
                    && t.Missile.target != null && t.Missile.target.transform == transform)
                    return true;
            return false;
        }
    }
}
