using System;
using System.Text;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>
    /// Receives the state JSON from the passive BCI pipeline (BCI/passive_bci, Python) — UDP 5007, about 10 Hz (Godot bci_state_receiver.gd).
    ///
    ///   {"v":1,"seq":…,"panic":0.81,"relax":0.12,"load":0.40,"label":"PANIC","gated":false,"calibrated":true,
    ///    "override":{"eligible":true,"level":0.81,"held_s":2.3,"latched":false,"reason":"pilot EEG panic …"},
    ///    "soft":{"readiness":0.7}}
    ///
    /// While receiving (IsActive):
    ///   · Bio-FSM: label (CALM/FOCUS/PANIC) → ShipFlight.SetBioState (not applied before calibration)
    ///   · VAD: panic/relax/load → ShipFlight.bioVad
    ///   · AI override basis: OverrideLayers uses override.eligible
    ///   · Describe() for NIL tactical text · LLM priority text
    /// When the link drops (no packets for staleS), the Bio state this component set is returned to CALM and the basis is released.
    /// During tuning panel simulation (ShipFlight.manualBioOverride) it only receives and does not apply.
    /// </summary>
    public sealed class BCIStateReceiver : MonoBehaviour
    {
        public bool receive = true;
        public int port = 5007;
        [Tooltip("Link is considered lost after this many seconds without packets")]
        public float staleS = 1f;
        [Tooltip("Apply label to the Bio-FSM")]
        public bool driveBioState = true;
        [Tooltip("Do not use pre-calibration values for the Bio-FSM · overrides")]
        public bool requireCalibrated = true;

        public event Action<bool> LinkChanged;
        public event Action<string> LabelChanged;
        public event Action<bool, string> OverrideChanged;

        public bool Online { get; private set; }
        public float Panic { get; private set; }
        public float Relax { get; private set; }
        public float Load { get; private set; }
        public string Label { get; private set; } = "CALM";
        public bool Calibrated { get; private set; }
        public bool Gated { get; private set; }
        public bool OverrideEligible { get; private set; }
        public float OverrideLevel { get; private set; }
        public float OverrideHeldS { get; private set; }
        public string OverrideReason { get; private set; } = "";
        public bool OverrideLatched { get; private set; }
        public float SoftReadiness { get; private set; }
        public int Packets { get; private set; }
        public string LastJson { get; private set; } = "";

        ShipFlight ship;
        UdpEndpoint udp;
        float lastWall = -1f;
        bool droveState;

        bool CalOk => Calibrated || !requireCalibrated;

        void Awake() => ship = GetComponent<ShipFlight>();

        void OnEnable()
        {
            if (!receive) return;
            udp = UdpEndpoint.Listen(port);
            UdpEndpoint.Warn("BCIState", $"bind 127.0.0.1:{port}", udp);
        }

        void OnDisable()
        {
            udp?.Dispose();
            udp = null;
        }

        /// <summary>Currently applying EEG state to the game (receiving + not simulating).</summary>
        public bool IsActive => Online && ship != null && !ship.manualBioOverride;

        /// <summary>Usable as an AI override basis (receiving + calibrated + pipeline eligible).</summary>
        public bool CanJustifyOverride => IsActive && OverrideEligible && CalOk;

        /// <summary>One line for NIL / LLM text (English).</summary>
        public string Describe()
        {
            if (!IsActive) return "";
            return $"Pilot EEG ({(Calibrated ? "calibrated" : "not calibrated")}): panic {Panic:0.00}, relax {Relax:0.00}, " +
                   $"cognitive load {Load:0.00}, state {Label}; {OverrideReason}.";
        }

        void Update()
        {
            bool got = false;
            if (udp != null)   // with receive = false there is no socket; data only comes via Feed() (replay · tests)
                foreach (var pkt in udp.Poll())
                    got |= Feed(Encoding.UTF8.GetString(pkt));
            float now = Time.realtimeSinceStartup;
            if (got) lastWall = now;
            bool on = lastWall >= 0f && now - lastWall < staleS;
            if (on == Online) return;
            Online = on;
            LinkChanged?.Invoke(on);
            if (!on) OnLost();
        }

        /// <summary>Applies one packet (can be called directly from tests · replay). true if the format is valid.</summary>
        public bool Feed(string json)
        {
            var d = MiniJson.ParseObject(json);
            if (d == null || !d.ContainsKey("panic")) return false;
            LastJson = json;
            Packets++;
            lastWall = Time.realtimeSinceStartup;
            Apply(d);
            return true;
        }

        void Apply(System.Collections.Generic.Dictionary<string, object> d)
        {
            Panic = d.F("panic");
            Relax = d.F("relax");
            Load = d.F("load");
            Calibrated = d.Bool("calibrated");
            Gated = d.Bool("gated");
            var ov = d.Obj("override");
            bool elig = ov.Bool("eligible") && CalOk;
            OverrideLevel = ov != null ? ov.F("level", Panic) : Panic;
            OverrideHeldS = ov.F("held_s");
            OverrideReason = ov.Str("reason");
            OverrideLatched = ov.Bool("latched");
            SoftReadiness = CalOk ? d.Obj("soft").F("readiness") : 0f;
            if (elig != OverrideEligible)
            {
                OverrideEligible = elig;
                OverrideChanged?.Invoke(elig, OverrideReason);
            }
            string label = d.Str("label", "CALM");
            if (label != Label)
            {
                Label = label;
                LabelChanged?.Invoke(label);
            }
            if (ship == null || ship.manualBioOverride) return;
            // VAD (0..1): V = toward relaxation +, A = arousal (larger of panic · load), D = sense of control (low when panicking)
            ship.bioVad = new Vector3(Mathf.Clamp01(0.5f + 0.5f * (Relax - Panic)), Mathf.Max(Panic, Load), 1f - Panic);
            if (driveBioState && CalOk && Enum.TryParse(label, true, out BioState s))
            {
                ship.SetBioState(s);
                droveState = true;
            }
        }

        void OnLost()
        {
            SoftReadiness = 0f;
            OverrideLatched = false;
            if (OverrideEligible)
            {
                OverrideEligible = false;
                OverrideChanged?.Invoke(false, "EEG link lost");
            }
            if (droveState && ship != null && !ship.manualBioOverride) ship.SetBioState(BioState.Calm);
            droveState = false;
        }
    }
}
