using System;
using DeltaAux.Input;
using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// 기체 비행 (Godot player.gd의 비행 · 최고속 · 부스트 · Bio 배율 부분).
    ///
    /// 한 물리 틱 순서 (Godot과 같음): 입력 → (Layer 2 보조) → 최고속 제한 → FBW(Layer 1) → 부스트 → 최고속 초과 감속
    /// FBW가 꺼져 있으면 예전 방식(토크·힘 직접 + Rigidbody 감쇠).
    /// FbwModeController가 있으면 기동 모드 × 보조 레이어 단계가 끼어듦 (입력 증폭 → 순항 보조 · AI 주입 · GCAS → 감쇠 배율 → 중력 · 공력 정렬 · 회피 추력).
    ///
    /// 기체 좌표는 Unity 로컬: +X 오른쪽, +Y 위, +Z 기수. PilotCommand의 이동 벡터(sway, heave, surge)가 그대로 로컬 방향.
    /// </summary>
    [RequireComponent(typeof(Rigidbody))]
    [DefaultExecutionOrder(-50)]
    public sealed class ShipFlight : MonoBehaviour
    {
        public PilotInput input;
        public FlyByWire fbw;
        [Tooltip("기동 모드 × 보조 레이어 (없으면 예전 비행 그대로)")]
        public FbwModeController modes;

        [Header("Flight")]
        [Tooltip("보조 스러스터(좌우 · 후진 · 하강) 기준 추력 (N)")]
        public float baseThrust = 50f;
        [Tooltip("메인 스러스터(전진 · 상승) = baseThrust × 이 배율")]
        [Range(1f, 2.5f)] public float mainThrustRatio = 1.8f;
        [Tooltip("FBW 꺼짐일 때 축별 최대 토크 (피치, 요, 롤)")]
        public Vector3 torqueStrength = new Vector3(28f, 35f, 9f);
        [Range(0.1f, 3f)] public float torqueScale = 1f;

        [Header("Speed Limit")]
        [Tooltip("최고속 설정 범위 (m/s). 휠/햇 = ±step, HOTAS 스로틀 = 범위 안 절대값. 시작 = 최솟값")]
        public float speedLimitMin = 30f;
        [Tooltip("기본 최고 속력 (m/s) — Cruise · Normal · Extreme · Barebone 공통")]
        public float speedLimitMax = 300f;
        public float speedLimitStep = 10f;
        [Tooltip("PANIC 가속 보너스 (m/s) — PANIC이면 최고 속력 · 설정 속도 + 이 값 (300 → 360). " +
                 "Barebone은 PANIC이 없는 대신 이 보너스가 상시 적용")]
        [Min(0f)] public float panicSpeedBonus = 60f;
        [Tooltip("최고속을 넘었을 때 감속도 (m/s²)")]
        public float speedBrakeDecel = 60f;

        [Header("Boost")]
        [Tooltip("발동 순간 그 방향 속도 + 이 값으로 즉시 가속 (m/s, Bio 배율 적용)")]
        public float boostSpeed = 40f;
        [Tooltip("부스트 버튼을 한 번 누르고 있는 동안 최대 부스트 시간 (s)")]
        public float boostMaxHold = 2f;
        [Tooltip("PANIC(근거 있음)이면 조종사가 부스트를 누르고 있어도 AI 회피 부스트가 우선")]
        public bool panicAiEvadeOverridesShift = true;

        [Header("Physics")]
        [Tooltip("물리 주기 (Hz). Godot판과 같은 60. 0이면 프로젝트 설정 그대로")]
        public int physicsRate = 60;
        [Tooltip("충돌 한 번(물리 스텝)이 바꿀 수 있는 회전 속도 상한 (rad/s, 0 = 제한 없음). " +
                 "기체 관성이 작아 지면 · 벽에 긁히면 10 rad/s 넘게 튀어 FBW가 1초 가까이 못 잡던 것을 막음 — 충격감은 남김")]
        [Min(0f)] public float collisionSpinLimit = 1.2f;

        [Header("Bio-FSM (목업 F1~F3, 나중에 BCI)")]
        [SerializeField] BioState bioState = BioState.Calm;

        /// <summary>true면 이동 · 부스트 입력 무시 (NIL 명령 입력창에 글자를 치는 동안 등).</summary>
        [NonSerialized] public bool controlsSuspended;

        /// <summary>true면 실제 BCI 신호를 무시 (튜닝 패널의 VAD 시뮬레이션 사용 중).</summary>
        [NonSerialized] public bool manualBioOverride;

        /// <summary>최신 VAD (x Valence, y Arousal, z Dominance, 0..1). BCI 수신기 또는 튜닝 패널이 갱신.</summary>
        [NonSerialized] public Vector3 bioVad = new Vector3(0.5f, 0.2f, 0.5f);

        /// <summary>입력을 PilotInput 대신 여기서 받음 (테스트 · 리플레이 · 오토파일럿). null이면 PilotInput.</summary>
        public Func<PilotCommand> CommandProvider { get; set; }

        /// <summary>true를 돌려주는 동안 최고속 초과 감속을 하지 않음 (근접 돌진 등 무기 쪽이 속도를 직접 제어할 때).</summary>
        public Func<bool> SpeedLimitSuspended { get; set; }

        /// <summary>Layer 2 AI 보조 (없으면 조종사 입력 그대로).</summary>
        public IFlightAssist Assist { get; set; }

        /// <summary>AI 오버라이드 근거 판정 (L1/L2 레이어가 연결). null이면 Bio 상태 PANIC 여부.</summary>
        public Func<bool> PanicOverrideProvider { get; set; }
        public Func<string> OverrideBasisProvider { get; set; }

        public event Action<BioState, BioState> BioStateChanged;   // (new, old)
        public event Action<Vector3> BoostStarted;                 // 로컬 방향
        public event Action BoostEnded;
        public event Action<string> AiOverrodePilot;               // 근거

        public Rigidbody Body { get; private set; }
        /// <summary>적용 중인 Bio 상태 — Barebone이면 BCI가 꺼져 항상 Calm (PANIC 없음).</summary>
        public BioState Bio => BciSuspended ? BioState.Calm : bioState;
        /// <summary>BCI · 목업이 넣은 원래 Bio 상태 (Barebone에서도 그대로).</summary>
        public BioState RawBio => bioState;
        /// <summary>Barebone: BCI 꺼짐 (Bio = Calm, PANIC 없음).</summary>
        public bool BciSuspended => Modes != null && !Modes.BciEnabled;
        public float SpeedLimit { get; private set; }
        public float CurrentThrust => baseThrust * Bio.ThrustMultiplier();
        /// <summary>PANIC 가속 보너스가 걸려 있음 (PANIC, 또는 Barebone 상시).</summary>
        public bool SpeedBonusActive => Bio == BioState.Panic || (Modes != null && Modes.Mode == FlightMode.Barebone);
        /// <summary>지금 보너스 (m/s): SpeedBonusActive면 panicSpeedBonus, 아니면 0.</summary>
        public float SpeedBonus => SpeedBonusActive ? panicSpeedBonus : 0f;
        /// <summary>지금 최고 속력 = speedLimitMax(300) + 보너스 (PANIC · Barebone = 360).</summary>
        public float TopSpeed => speedLimitMax + SpeedBonus;
        /// <summary>
        /// 최고속 제한 = min(조종사 설정 + 보너스, 최고 속력). Cruise에선 쓰로틀 목표 속도 아래로 내려가지 않음 (슬라이더가 속도를 정함).
        /// </summary>
        public float EffectiveSpeedLimit => Mathf.Max(Mathf.Min(SpeedLimit + SpeedBonus, TopSpeed),
                                                      Modes != null ? Modes.CruiseSpeedCeiling : 0f);
        public float Speed => Body.linearVelocity.magnitude;
        public bool IsBoosting => boosting;
        /// <summary>AI 회피 부스트 진행 중 (HUD: SYS AI OVERRIDE - EVADE 방향).</summary>
        public bool IsAiBoosting => aiBoostLeft > 0f;
        public Vector3 AiBoostDirection => aiBoostDir;
        public float BoostTimeLeft => Mathf.Max(boostMaxHold - boostHoldUsed, 0f);
        public string FbwStatus => fbw != null ? fbw.Status : "MANUAL";

        /// <summary>켜져 있는 모드 컨트롤러 (없거나 꺼져 있으면 null).</summary>
        FbwModeController Modes => modes != null && modes.isActiveAndEnabled ? modes : null;

        bool boosting;
        float boostHoldUsed;
        Vector3 boostLocalDir;
        float boostTargetAlong;
        float aiBoostLeft;
        bool aiBoostFull;
        float aiBoostSpeed;

        /// <summary>AI 회피 부스트 속도 (m/s, Bio 배율 전) — FBW 모드 설정, 없으면 조종사 부스트와 같음.</summary>
        public float AiEvasionBoostSpeed => Modes != null ? Modes.EvasionBoostSpeed : boostSpeed;

        /// <summary>
        /// 이동 · 부스트 명령 좌표 (sway, heave, surge) — Normal(지평선 고정)은 수평 헤딩, 그 밖은 기체.
        /// 기수를 숙여도 전진 부스트가 땅으로 꽂히지 않음.
        /// </summary>
        public Quaternion CommandFrame => Modes != null && fbw != null && fbw.IsActive ? Modes.CommandFrame : transform.rotation;
        public Vector3 ToCommandLocal(Vector3 world) => Quaternion.Inverse(CommandFrame) * world;
        public Vector3 FromCommandLocal(Vector3 local) => CommandFrame * local;
        Vector3 aiBoostDir;
        float lastSpeedAxis = -1f;

        void Awake()
        {
            Body = GetComponent<Rigidbody>();
            if (input == null) input = GetComponent<PilotInput>();
            if (fbw == null) fbw = GetComponent<FlyByWire>();
            if (modes == null) modes = GetComponent<FbwModeController>();
            Body.useGravity = false;   // 중력은 FbwModeController가 직접 (중력 상쇄 가중치만큼 빼고) 건다
            Body.maxAngularVelocity = 50f;   // Unity 기본 7 rad/s 제한 해제 (Godot엔 제한 없음)
            if (physicsRate > 0) Time.fixedDeltaTime = 1f / physicsRate;
            SpeedLimit = speedLimitMin;
        }

        /// <summary>
        /// Barebone 진입 (FbwModeController가 부름): PANIC 강제 해제 + 진행 중인 AI 회피 부스트 · 우선권 끝
        /// (BCI 꺼짐 — 나간 뒤에도 옛 PANIC이 남지 않게. 실제 EEG는 다음 패킷에 다시 넣음).
        /// </summary>
        public void ClearPanicForBarebone()
        {
            aiBoostLeft = 0f;
            aiPriorityLeft = 0f;
            if (bioState != BioState.Calm) SetBioState(BioState.Calm);
        }

        // ── one-shot 입력은 Update에서 (FixedUpdate는 프레임마다 0번 또는 여러 번 돎) ──
        /// <summary>이번 프레임 조종 명령 (CommandProvider 또는 PilotInput).</summary>
        public PilotCommand Command => ReadCommand();

        PilotCommand ReadCommand() =>
            CommandProvider != null ? CommandProvider() : input != null ? input.Current : default;

        void Update()
        {
            var c = ReadCommand();
            if (c.speedLimitStep != 0) AdjustSpeedLimit(c.speedLimitStep);
            if (c.hasSpeedLimitAxis && Mathf.Abs(c.speedLimitAxis - lastSpeedAxis) > 0.01f)
            {
                // 스로틀을 움직였을 때만 반영 → 휠로 바꾼 값을 슬라이더가 매 프레임 덮어쓰지 않게
                lastSpeedAxis = c.speedLimitAxis;
                SpeedLimit = Mathf.Lerp(speedLimitMin, speedLimitMax, c.speedLimitAxis);
            }
            // FBW 모드 · 보조 레이어 (one-shot)
            if (modes != null)
            {
                if (c.fbwModeSelect >= 1 && c.fbwModeSelect <= 4) modes.SetFlightMode((FlightMode)(c.fbwModeSelect - 1));
                else if (c.fbwModeCycle) modes.SetFlightMode((FlightMode)(((int)modes.Mode + 1) % 4));
                if (c.fbwLayerStep != 0)
                    modes.SetAssistLayer((AssistLayer)Mathf.Clamp((int)modes.BaseLayer + c.fbwLayerStep, 0, 2));
            }
            if (c.bioMock != BioMock.None)
                SetBioState(c.bioMock switch
                {
                    BioMock.Focus => BioState.Focus,
                    BioMock.Panic => BioState.Panic,
                    _ => BioState.Calm,
                });
        }

        Vector3 preStepAngular;
        bool preStepValid;

        void FixedUpdate()
        {
            float dt = Time.fixedDeltaTime;
            preStepAngular = Body.angularVelocity;   // 이번 물리 스텝 전 회전 (충돌 회전 제한 기준)
            preStepValid = true;
            if (aiPriorityLeft > 0f) aiPriorityLeft = Mathf.Max(aiPriorityLeft - dt, 0f);
            PilotCommand c = ReadCommand();
            HandleFlight(c, dt);
            HandleBoost(c, dt);
            EnforceSpeedLimit(dt);
        }

        // 충돌 콜백은 물리 스텝 직후 — 스텝 전 회전과 비교해 충돌이 만든 회전 변화를 collisionSpinLimit으로 자름.
        // (FBW 토크가 한 스텝에 바꾸는 회전은 0.5 rad/s 안쪽이라 상한 1.2에 걸리지 않음)
        // 지면 · 벽에 계속 긁히면(OnCollisionStay 매 스텝) 상한만큼씩 쌓이지 않게, 충돌로는 회전 속도가
        // max(스텝 전 속도, 상한)을 넘지 못함 — 조종사가 이미 빠르게 돌던 중이면 그 속도는 그대로.
        void OnCollisionEnter(Collision c) => LimitCollisionSpin();
        void OnCollisionStay(Collision c) => LimitCollisionSpin();

        void LimitCollisionSpin()
        {
            if (collisionSpinLimit <= 0f || !preStepValid || Body == null || Body.isKinematic) return;
            Vector3 w = Body.angularVelocity;
            Vector3 dw = w - preStepAngular;
            float cap = Mathf.Max(preStepAngular.magnitude, collisionSpinLimit);
            if (dw.sqrMagnitude <= collisionSpinLimit * collisionSpinLimit && w.sqrMagnitude <= cap * cap) return;
            w = preStepAngular + Vector3.ClampMagnitude(dw, collisionSpinLimit);
            Body.angularVelocity = Vector3.ClampMagnitude(w, cap);
        }

        // ─────────────────────────────────────────────
        //  비행: 입력 → (Layer 2) → (Layer 1 FBW) → 힘/토크
        // ─────────────────────────────────────────────
        void HandleFlight(in PilotCommand c, float dt)
        {
            Vector3 rot = c.Rotation;
            // AI 구제 우선 구간에 AI 회피 부스트 중이면 조종사 이동 스틱은 잠시 무시 (조준 = 회전은 그대로 조종사)
            Vector3 trans = controlsSuspended || (AiPriorityActive && aiBoostLeft > 0f) ? Vector3.zero : c.Translation;
            var m = Modes;
            if (m != null) m.Tick(dt);

            if (fbw != null && fbw.IsActive)
            {
                if (m != null) m.ShapePilot(ref trans, ref rot, c, dt);   // 입력 증폭 + Cruise: 왼쪽 스틱 차단, 쓰로틀 슬라이더 → 전진 출력
                Vector3 pilotT = trans, pilotR = rot;
                if (Assist != null)
                    Assist.Blend(trans, rot, dt, out trans, out rot);
                // 최고속 설정까지 실제로 올라갈 수 있게 추력 자동 상향 (전진 종단속도 = 최고속 × 1.2, 실제 상한은 LimitSpeed)
                // 기준은 인스펙터 linDrag (모드 감쇠 배율과 무관 → 모드를 바꿔도 추력 감각이 같음)
                float need = EffectiveSpeedLimit * 1.2f * fbw.linDrag * Body.mass / Mathf.Max(mainThrustRatio, 0.1f);
                fbw.thrustForce = Mathf.Max(CurrentThrust, need);
                fbw.mainThrustRatio = mainThrustRatio;
                if (m != null)
                {
                    m.ShapeCommands(ref trans, ref rot, pilotT, pilotR, dt);
                    m.ConfigureFbw(fbw, rot, dt);
                }
                fbw.SetTargets(m == null || m.SpeedGovernor > 0.5f ? LimitSpeed(trans) : trans, rot);
                fbw.Step(dt);
                if (m != null) m.ApplyForces(dt);
                return;
            }

            // ── 예전 방식 (FBW 꺼짐): 토크 · 힘 직접 + Rigidbody 감쇠 ──
            // 의미 기준 회전 → Unity 로컬 토크: 피치(+기수 올림) = -X, 요(+우선회) = +Y, 롤(+우롤) = -Z
            Vector3 s = torqueStrength * torqueScale;
            var localTorque = new Vector3(-rot.x * s.x, rot.y * s.y, -rot.z * s.z);
            if (localTorque != Vector3.zero) Body.AddRelativeTorque(localTorque, ForceMode.Force);
            trans = LimitSpeed(trans);
            var localDir = new Vector3(trans.x,
                trans.y * (trans.y > 0f ? mainThrustRatio : 1f),
                trans.z * (trans.z > 0f ? mainThrustRatio : 1f));
            if (localDir != Vector3.zero) Body.AddRelativeForce(localDir * CurrentThrust, ForceMode.Force);
        }

        public void AdjustSpeedLimit(int steps)
        {
            SpeedLimit = Mathf.Clamp(SpeedLimit + steps * speedLimitStep, speedLimitMin, speedLimitMax);
        }

        /// <summary>최고속 초과분 감속 (부스트 중이 아닐 때만).</summary>
        void EnforceSpeedLimit(float dt)
        {
            if (boosting || (SpeedLimitSuspended != null && SpeedLimitSuspended())) return;
            float gov = Modes != null && fbw != null && fbw.IsActive ? Modes.SpeedGovernor : 1f;   // Barebone = 0
            if (gov <= 0.001f) return;
            Vector3 v = Body.linearVelocity;
            float speed = v.magnitude;
            float excess = speed - EffectiveSpeedLimit;
            if (excess > 0.2f)
                Body.AddForce(-v / speed * Mathf.Min(excess, speedBrakeDecel * dt) * Body.mass * gov, ForceMode.Impulse);
        }

        /// <summary>최고속 근처(98%~)에서 속도를 더 올리는 추진 성분을 줄이고, 넘으면 0. 감속 · 옆 추진은 그대로.</summary>
        Vector3 LimitSpeed(Vector3 trans)
        {
            float limit = EffectiveSpeedLimit;
            float speed = Body.linearVelocity.magnitude;
            if (speed < limit * 0.98f || trans == Vector3.zero) return trans;
            Vector3 vCmd = ToCommandLocal(Body.linearVelocity) / Mathf.Max(speed, 0.001f);
            float along = Vector3.Dot(trans, vCmd);
            if (along <= 0f) return trans;
            float keep = Mathf.Clamp01((limit - speed) / (limit * 0.02f));
            return trans - vCmd * along * (1f - keep);
        }

        // ─────────────────────────────────────────────
        //  오버드라이브 부스트 (홀드형, 쿨타임 없음) — 규칙은 Godot player.gd _handle_boost 주석과 같음
        // ─────────────────────────────────────────────
        void HandleBoost(in PilotCommand c, float dt)
        {
            if (controlsSuspended)
            {
                boostHoldUsed = 0f;
                aiBoostLeft = 0f;
                SetBoosting(false);
                return;
            }
            if (!c.boost)
            {
                boostHoldUsed = 0f;
                // 조종사가 부스트를 안 누를 때만: AI 회피 부스트
                if (aiBoostLeft > 0f)
                {
                    aiBoostLeft -= dt;
                    RunBoost(aiBoostDir);
                    return;
                }
                SetBoosting(false);
                return;
            }
            // PANIC(근거 있음) 또는 피격 직전 AI 구제 우선 구간: 조종사가 누르고 있어도 진행 중인 AI 회피 부스트 우선
            if (aiBoostLeft > 0f && (PanicOverride() || AiPriorityActive))
            {
                aiBoostLeft -= dt;
                RunBoost(aiBoostDir);
                return;
            }
            aiBoostLeft = 0f;   // 조종사 부스트 → AI 부스트 즉시 취소 (조종사 우선)

            Vector3 held = BoostInputDir(c);
            if (held == Vector3.zero || boostHoldUsed >= boostMaxHold)
            {
                SetBoosting(false);
                return;
            }
            boostHoldUsed += dt;
            RunBoost(held);
        }

        /// <summary>
        /// 이동 입력 → 부스트 방향 (로컬, 정규화). 아날로그 축은 0.5 넘으면 눌린 것으로 본다.
        /// 보조 방향(좌우 · 후진 · 하강)이 있으면 그쪽만, 없을 때만 메인 방향(전진 · 상승).
        /// </summary>
        static Vector3 BoostInputDir(in PilotCommand c)
        {
            const float t = 0.5f;
            Vector3 dir = Vector3.zero;
            if (Mathf.Abs(c.sway) > t) dir.x = Mathf.Sign(c.sway);
            if (c.surge < -t) dir.z = -1f;
            if (c.heave < -t) dir.y = -1f;
            if (dir == Vector3.zero)
            {
                if (c.surge > t) dir.z = 1f;
                if (c.heave > t) dir.y = 1f;
            }
            return dir == Vector3.zero ? Vector3.zero : dir.normalized;
        }

        /// <summary>
        /// AI(전술 회피 / NIL)가 부스트 요청. 조종사가 부스트를 누르고 있으면 거절 (조종사 우선),
        /// 단 근거 있는 PANIC이면 받아들이고 근거를 남김. localDir: 기체 로컬 방향 (+Z 전방).
        /// </summary>
        /// <param name="fullReversal">
        /// true(다단 기동): 그 방향 속도가 음수(반대로 가던 중)여도 목표 = boostSpeed — 방향을 뒤집으면 상대 속도 변화가 2배.
        /// false: 예전처럼 지금 그 방향 속도 + boostSpeed.
        /// </param>
        /// <param name="speed">부스트 속도 (m/s, Bio 배율 전). 0 이하면 FBW 모드의 AI 회피 부스트 속도(없으면 boostSpeed).</param>
        public bool RequestAiBoost(Vector3 localDir, float duration, bool fullReversal = false, float speed = -1f)
        {
            if (controlsSuspended || PilotBlocksAiBoost() || localDir == Vector3.zero) return false;
            if (Modes != null && fbw != null && fbw.IsActive && !Modes.AllowsAiEvasion) return false;   // 레이어가 AI 위협 회피를 막음
            aiBoostFull = fullReversal;
            aiBoostSpeed = speed > 0f ? speed : AiEvasionBoostSpeed;
            if (IsPilotBoostHeld)
                AiOverrodePilot?.Invoke(OverrideBasis());
            aiBoostDir = localDir.normalized;
            aiBoostLeft = duration;
            boosting = false;   // 새 방향 기준으로 목표 속도 다시 잡기
            return true;
        }

        public bool IsPilotBoostHeld => ReadCommand().boost && !controlsSuspended;
        public bool PilotBlocksAiBoost() => IsPilotBoostHeld && !PanicOverride() && !AiPriorityActive;

        /// <summary>
        /// AI 구제 우선권 (Auto-GCAS처럼 짧게): duration(s) 동안 AI 회피 부스트 · 채프가 조종사 부스트 · 이동 스틱보다 우선.
        /// 피격 직전(예상 최근접 거리가 근접신관 반경 안) · PANIC 승격 때 ThreatAdvisor가 부름.
        /// </summary>
        public void GrantAiPriority(float duration) => aiPriorityLeft = Mathf.Max(aiPriorityLeft, duration);
        public bool AiPriorityActive => aiPriorityLeft > 0f;
        float aiPriorityLeft;

        bool PanicOverride()
        {
            if (!panicAiEvadeOverridesShift) return false;
            if (BciSuspended) return false;   // Barebone: PANIC 없음
            if (PanicOverrideProvider != null) return PanicOverrideProvider();
            return bioState == BioState.Panic;   // 레이어 없음: F3 목업
        }

        public string OverrideBasis()
        {
            if (OverrideBasisProvider != null) return OverrideBasisProvider();
            return bioState == BioState.Panic
                ? $"Bio-FSM PANIC without EEG pipeline ({(manualBioOverride ? "debug simulation" : "F3 mock")})"
                : "no biometric basis";
        }

        void RunBoost(Vector3 dir)
        {
            if (!boosting || dir != boostLocalDir)
            {
                // 발동 / 방향 전환 순간: 지금 그 방향 속도 + boostSpeed 를 목표로 고정
                float alongNow = Vector3.Dot(Body.linearVelocity, FromCommandLocal(dir));
                float add = (aiBoostLeft > 0f && aiBoostSpeed > 0f ? aiBoostSpeed : boostSpeed) * Bio.ThrustMultiplier();
                boostTargetAlong = aiBoostFull && aiBoostLeft > 0f ? Mathf.Max(alongNow + add, add) : alongNow + add;
            }
            boostLocalDir = dir;
            SetBoosting(true);
            SustainBoostVelocity();
        }

        void SetBoosting(bool on)
        {
            if (on == boosting) return;
            boosting = on;
            if (on) BoostStarted?.Invoke(boostLocalDir);
            else BoostEnded?.Invoke();
        }

        /// <summary>부스트 방향 속도가 목표보다 낮으면 그만큼만 충격량으로 보충.</summary>
        void SustainBoostVelocity()
        {
            Vector3 worldDir = FromCommandLocal(boostLocalDir);
            if (fbw != null && fbw.IsActive)
            {
                if (Assist != null && Assist.IsBlockingDirection(worldDir)) return;
                if (Modes != null && Modes.IsBlockingDirection(worldDir)) return;
            }
            float along = Vector3.Dot(Body.linearVelocity, worldDir);
            if (along < boostTargetAlong)
                Body.AddForce(worldDir * (boostTargetAlong - along) * Body.mass, ForceMode.Impulse);
        }

        public void SetBioState(BioState s)
        {
            if (s == bioState) return;
            var old = bioState;
            bioState = s;
            Debug.Log($"[Bio-FSM] {s} — 추력 x{Bio.ThrustMultiplier():0.0} = {CurrentThrust:0.0} N, 최고 속력 {TopSpeed:0}" +
                      (BciSuspended ? " (Barebone: BCI 꺼짐 — 적용 안 됨)" : ""));
            BioStateChanged?.Invoke(s, old);
        }

        /// <summary>리스폰 · 순간이동: 속도 0, 부스트 해제, FBW 자세 기억 초기화.</summary>
        public void ResetFlight()
        {
            Body.linearVelocity = Vector3.zero;
            Body.angularVelocity = Vector3.zero;
            preStepValid = false;   // 충돌 콜백 안의 리스폰 → 충돌 회전 제한이 옛 회전을 되살리지 않게
            aiBoostLeft = 0f;
            boostHoldUsed = 0f;
            SetBoosting(false);
            if (fbw != null) fbw.ResetController();
            if (Modes != null) Modes.ResetState();
        }
    }
}
