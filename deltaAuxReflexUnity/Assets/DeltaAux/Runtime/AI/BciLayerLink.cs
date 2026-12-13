using System;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>
    /// BCI 상태(Bio-FSM: CALM / FOCUS / PANIC — EEG 수신기 또는 F1~F3 목업이 ShipFlight에 넣음) × AI 레이어 연동.
    ///   FOCUS  파일럿 존중: NIL 회피 임계값 ↑ (0.70), 막판 구제 반경 ↓ (30 m)
    ///   CALM   표준: 임계값 0.55, 구제 반경 40 m
    ///   PANIC  생존 우선: 임계값 ↓ (0.35), OpenDecider(NIL) 자동 회피 켬 (L1 · L2는 회피만 — LLM · 협조 보조 · 오버라이드는 그대로)
    ///          + AI 회피가 조종사 부스트 · 이동 스틱보다 우선
    /// 채터링 방지 (뇌파 노이즈로 깜빡이지 않게):
    ///   진입 — PANIC이 panicSustain(0.5 s) 이상 이어지거나, PANIC + 미사일 경보가 동시에 있을 때만
    ///   해제 — PANIC과 위협이 모두 끝난 뒤 holdAfter(3 s) 유지
    /// Barebone: BCI 꺼짐 — 아무것도 하지 않고 진행 중인 PANIC 회피도 해제 (FbwModeController.BciEnabled).
    /// ThreatAdvisor가 임계값 · 구제 반경 · 우선권을 여기서 읽음 (없으면 자동으로 붙임).
    /// </summary>
    [DefaultExecutionOrder(-46)]
    public sealed class BciLayerLink : MonoBehaviour
    {
        [Tooltip("BCI 상태로 임계값 · PANIC 자동 회피를 조절")]
        public bool linkEnabled = true;

        [Header("NIL 회피 임계값 (evade_now.prob)")]
        [Range(0f, 1f)] public float focusThreshold = 0.70f;
        [Range(0f, 1f)] public float calmThreshold = 0.55f;
        [Range(0f, 1f)] public float panicThreshold = 0.35f;

        [Header("막판 구제 반경 (예상 최근접 거리, m)")]
        public float focusRescueRadius = 30f;
        public float calmRescueRadius = 40f;

        [Header("PANIC → OpenDecider 자동 회피 (히스테리시스)")]
        [Tooltip("PANIC이 이 시간(s) 이상 이어져야 켬 (미사일 경보가 같이 있으면 바로)")]
        public float panicSustain = 0.5f;
        [Tooltip("PANIC과 위협이 끝난 뒤 자동 회피 유지 시간 (s)")]
        public float holdAfter = 3f;

        /// <summary>PANIC 자동 회피 시작 / 끝 (켜짐, 근거).</summary>
        public event Action<bool, string> PromotionChanged;

        /// <summary>BCI가 살아 있음 (링크 켜짐 + Barebone 아님).</summary>
        public bool Active => linkEnabled && (modes == null || !modes.isActiveAndEnabled || modes.BciEnabled);
        public BioState State => ship != null ? ship.Bio : BioState.Calm;
        /// <summary>지금 PANIC으로 자동 회피 중 (끝난 뒤 유지 구간 포함).</summary>
        public bool Promoted { get; private set; }
        /// <summary>PANIC이 이어진 시간 (s, 끊기면 0).</summary>
        public float PanicTime { get; private set; }
        /// <summary>AI 회피가 조종사 입력보다 우선 (자동 회피 중이고 아직 PANIC).</summary>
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
                // Barebone · 링크 꺼짐: PANIC 없음 — 진행 중인 자동 회피 해제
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
                // 켬 (또는 유지): PANIC · 위협이 끝난 뒤 holdAfter 동안 남음
                holdLeft = holdAfter;
                if (modes != null && modes.isActiveAndEnabled) modes.SetPanicEvasion(holdAfter);
                if (!Promoted)
                {
                    Promoted = true;
                    string why = threat ? $"PANIC + missile warning ({PanicTime:0.00} s)" : $"PANIC sustained {PanicTime:0.00} s";
                    Debug.Log($"[BCI] PANIC 자동 회피 — {why}");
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
            Debug.Log($"[BCI] PANIC 자동 회피 해제 — {why}");
            PromotionChanged?.Invoke(false, why);
        }

        /// <summary>나를 노리는 적 미사일이 있음 (미사일 경보).</summary>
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
