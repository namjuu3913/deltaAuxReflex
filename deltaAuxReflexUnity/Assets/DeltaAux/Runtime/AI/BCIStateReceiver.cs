using System;
using System.Text;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>
    /// Passive BCI 파이프라인(BCI/passive_bci, Python) 상태 JSON 수신 — UDP 5007, 약 10 Hz (Godot bci_state_receiver.gd).
    ///
    ///   {"v":1,"seq":…,"panic":0.81,"relax":0.12,"load":0.40,"label":"PANIC","gated":false,"calibrated":true,
    ///    "override":{"eligible":true,"level":0.81,"held_s":2.3,"latched":false,"reason":"pilot EEG panic …"},
    ///    "soft":{"readiness":0.7}}
    ///
    /// 수신 중(IsActive)이면:
    ///   · Bio-FSM: label(CALM/FOCUS/PANIC) → ShipFlight.SetBioState (캘리브레이션 전에는 반영 안 함)
    ///   · VAD: panic/relax/load → ShipFlight.bioVad
    ///   · AI 오버라이드 근거: OverrideLayers가 override.eligible을 씀
    ///   · NIL 전술 문장 · LLM 우선순위 문장에 Describe()
    /// 끊기면(staleS 동안 패킷 없음) 이 컴포넌트가 바꿔 둔 Bio 상태를 CALM으로 되돌리고 근거도 해제.
    /// 튜닝 패널 시뮬레이션(ShipFlight.manualBioOverride) 중에는 수신만 하고 반영하지 않음.
    /// </summary>
    public sealed class BCIStateReceiver : MonoBehaviour
    {
        public bool receive = true;
        public int port = 5007;
        [Tooltip("이 시간(s) 동안 패킷이 없으면 끊김")]
        public float staleS = 1f;
        [Tooltip("label을 Bio-FSM에 반영")]
        public bool driveBioState = true;
        [Tooltip("캘리브레이션 전 값은 Bio-FSM · 오버라이드에 쓰지 않음")]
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
            UdpEndpoint.Warn("BCIState", $"127.0.0.1:{port} 바인드", udp);
        }

        void OnDisable()
        {
            udp?.Dispose();
            udp = null;
        }

        /// <summary>지금 EEG 상태를 게임에 반영하는 중 (수신 중 + 시뮬레이션 아님).</summary>
        public bool IsActive => Online && ship != null && !ship.manualBioOverride;

        /// <summary>AI 오버라이드 근거로 쓸 수 있음 (수신 중 + 캘리브레이션 + 파이프라인 eligible).</summary>
        public bool CanJustifyOverride => IsActive && OverrideEligible && CalOk;

        /// <summary>NIL / LLM 문장용 한 줄 (영어).</summary>
        public string Describe()
        {
            if (!IsActive) return "";
            return $"Pilot EEG ({(Calibrated ? "calibrated" : "not calibrated")}): panic {Panic:0.00}, relax {Relax:0.00}, " +
                   $"cognitive load {Load:0.00}, state {Label}; {OverrideReason}.";
        }

        void Update()
        {
            bool got = false;
            if (udp != null)   // receive = false면 소켓 없이 Feed()로만 받음 (리플레이 · 테스트)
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

        /// <summary>패킷 하나 반영 (테스트 · 리플레이에서도 직접 호출 가능). 형식이 맞으면 true.</summary>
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
            // VAD (0..1): V = 이완 쪽 +, A = 각성(패닉 · 부하 중 큰 것), D = 통제감 (패닉이면 낮음)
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
