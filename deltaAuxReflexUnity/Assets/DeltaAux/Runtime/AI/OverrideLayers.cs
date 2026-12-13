using System;
using System.Collections.Generic;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>
    /// AI 개입 레이어 — 조종사 생체 · 행동 신호를 AI 개입의 근거로 쓰는 규칙들. 레이어마다 따로 켜고 끈다
    /// (Godot fbw/override_layers.gd).
    ///
    ///   L1 eegHard     EEG 확인 근거(override.eligible)가 있으면 조종사 부스트를 무시하고 AI 회피 부스트 허용
    ///                  (EEG 파이프라인이 없으면 Bio-FSM PANIC — F3 목업 / 튜닝 시뮬레이션)
    ///   L2 eegLatch    EEG 근거가 한 번 확인되면 몇 초 유지된 것(latched)도 L1 근거로 인정
    ///   L3 eegSoft     빠른 지표 readiness(0..1, 약 0.6 s 지연)만큼 미리 준비: NIL 회피 문턱 ↓, 급회피 시점 ↑
    ///   L4 pilotFreeze 적 미사일 경보 후 freezeWindowS 동안 조종사의 회피 입력(이동 · 부스트)이 없으면 "무반응"
    ///                  → NIL 판단을 기다리지 않고 가장 위험한 미사일에 급회피를 걸어 둠 (readiness = 1)
    /// 모든 레이어의 시작/끝과 근거는 LayerEvent → 세션 로그 "ai_layer".
    /// 조종사 우선 원칙: L3 · L4는 조종사가 부스트를 누르고 있으면 개입하지 않음 (부스트 무시는 L1만).
    /// ShipFlight의 PanicOverrideProvider / OverrideBasisProvider를 이 컴포넌트가 채운다.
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
        [Tooltip("readiness 1일 때 NIL 회피 문턱을 이만큼 낮춤")]
        public float softThresholdDrop = 0.2f;
        [Tooltip("readiness 1일 때 급회피 시점을 이만큼(s) 일찍")]
        public float softBreakTtcAdd = 0.15f;

        [Header("L4 Pilot freeze")]
        [Tooltip("경보 후 이 시간(s) 동안 회피 입력이 없으면 무반응")]
        public float freezeWindowS = 1.5f;
        [Tooltip("이동 입력 크기가 이 이상이면 회피 입력으로 봄 (0..1)")]
        public float freezeInputMin = 0.3f;

        /// <summary>(레이어, 켜짐, 근거)</summary>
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
        /// <summary>조종사 부스트를 무시해도 되는 근거 ("" = 없음).</summary>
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
        /// <summary>EEG만으로 본 준비도.</summary>
        public float EegReadiness()
        {
            if (eegSoft && eeg != null && eeg.IsActive && (eeg.Calibrated || !eeg.requireCalibrated)) return eeg.SoftReadiness;
            return 0f;
        }

        /// <summary>실제로 쓰는 준비도 = max(EEG 준비도, 조종사 무반응이면 1).</summary>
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

        /// <summary>지금 AI 개입의 근거 요약 (로그 · HUD).</summary>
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
