using System;
using DeltaAux.Flight.Fbw;
using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// FbwModeController가 매 틱 넣는 보조 배율 (Identity = 인스펙터 값 그대로 = 예전 동작).
    /// rotationAssist 1 = FBW 회전 속도 제어 + 자세 유지, 0 = 스틱이 곧 토크 (뉴턴 회전) — 그 사이는 토크를 섞음.
    /// </summary>
    public struct FbwAssistScales
    {
        public float linDrag, sasLin, attitude, rateAuthority, rotationAssist;
        /// <summary>피치 · 요 회전 속도 상한 (rad/s, 기동 한계 g / 속력). ∞ = 제한 없음.</summary>
        public float maxTurnRate;

        /// <summary>
        /// 지평선 고정 (Normal · Ground Skim) 0..1 — 회전은 attitudeTarget 추종(월드 기준, 롤 0° · Ground Skim은 피치도 0°),
        /// 이동은 headingFrame(Normal = 기수, Ground Skim = 수평 헤딩) 기준.
        /// 0이면 아래 값은 안 씀. 그 사이는 FBW 코어 출력과 섞음 (모드 보간).
        /// </summary>
        public float worldUp;
        public Quaternion attitudeTarget, headingFrame;
        /// <summary>목표 자세가 움직이는 각속도 (월드, rad/s) — 추종 지연 없게 앞먹임.</summary>
        public Vector3 attitudeRate;
        /// <summary>자세 추종 고유진동수 (rad/s, 임계 감쇠).</summary>
        public float attitudeOmega;
        public float antiSpin, antiSpinRate, antiSpinGain, antiSpinBase;

        public static FbwAssistScales Identity => new FbwAssistScales
        {
            linDrag = 1f, sasLin = 1f, attitude = 1f, rateAuthority = 1f, rotationAssist = 1f,
            maxTurnRate = float.PositiveInfinity,
            attitudeTarget = Quaternion.identity, headingFrame = Quaternion.identity, attitudeOmega = 8f,
        };
    }

    /// <summary>
    /// Layer 1 — 6DoF 플라이바이와이어 (Godot fbw/fbw_controller.gd의 Unity판).
    /// 제어 법칙은 FbwCore(C++ fbw_core 이식, 결과 동일 검증)에 있고, 이 컴포넌트는 어댑터:
    /// 6축 목표 명령을 받아 Unity ↔ 코어 좌표 변환을 하고 Rigidbody에 힘/토크를 건다.
    ///
    /// 목표 명령은 PilotCommand와 같은 "의미" 기준 (-1..1):
    ///   translate = (sway +오른쪽, heave +위, surge +전진), rotate = (pitch +기수 올림, yaw +우선회, roll +우측 롤)
    ///
    /// 켜져 있으면 Rigidbody의 linearDamping / angularDamping을 0으로 두고 내부 항력·SAS가 대신한다.
    /// 기본값은 Godot player.tscn의 FBWController와 같다.
    /// </summary>
    [RequireComponent(typeof(Rigidbody))]
    public sealed class FlyByWire : MonoBehaviour
    {
        [SerializeField] bool fbwEnabled = true;

        [Header("SAS")]
        [Tooltip("SAS 강도 0..1 (회전 정지·자세 유지 이득 0.25+0.75×ratio 배, 이동 드리프트 상쇄 ratio 배)")]
        [Range(0f, 1f)] public float sasDampingRatio = 0.8f;
        [Tooltip("기본 항력 (1/s). 1.5 = Godot 예전 linear_damp와 같은 감속")]
        [Range(0f, 5f)] public float linDrag = 1.5f;
        [Tooltip("이동 SAS (1/s) — 입력 없는 측면/수직 축 드리프트 상쇄 (× sasDampingRatio)")]
        [Range(0f, 15f)] public float sasLinGain = 1.5f;

        [Header("Rotation")]
        [Tooltip("회전 반응 시간 (s) — 명령 필터 시정수. 작을수록 날카로움")]
        [Range(0.02f, 0.4f)] public float responseTime = 0.16f;
        [Tooltip("명령 1.0일 때 회전 속도 (°/s): 피치, 요, 롤")]
        public Vector3 maxRateDeg = new Vector3(196f, 200f, 237f);
        [Range(0.3f, 2f)] public float rateScale = 1f;
        [Tooltip("축별 최대 각가속도 (rad/s²)")]
        public Vector3 maxAccel = new Vector3(30f, 26f, 45f);
        [Range(4f, 40f)] public float rateKp = 10f;
        [Tooltip("자세 유지 복귀 강도 (1/s)")]
        [Range(0f, 15f)] public float attitudeKp = 3f;
        [Range(0.1f, 3f)] public float holdMaxRate = 0.8f;
        [Tooltip("손을 뗀 뒤 회전이 이 속도(rad/s) 아래로 줄면 그 자세를 기억")]
        [Range(0.02f, 0.5f)] public float holdEngageRate = 0.08f;

        [Header("Thrust (소유자가 매 틱 갱신)")]
        public float thrustForce = 50f;
        [Tooltip("전진 · 상승 메인 스러스터 배율")]
        public float mainThrustRatio = 1.8f;

        [Header("Direct rotation (회전 보조 0 = 뉴턴 회전)")]
        [Tooltip("회전 보조가 꺼졌을 때 스틱 1.0의 각가속도 (rad/s²): 피치, 요, 롤")]
        public Vector3 directAccel = new Vector3(8f, 7f, 12f);

        [Header("FBW 꺼짐일 때 Rigidbody 감쇠 (Godot player.tscn 값)")]
        public float manualLinearDamping = 1.5f;
        public float manualAngularDamping = 6f;

        public Vector3 TargetTranslate { get; private set; }
        public Vector3 TargetRotate { get; private set; }
        public FbwOutput LastOutput { get; private set; }

        /// <summary>모드 보조 배율 (FbwModeController가 매 틱 갱신, 없으면 Identity).</summary>
        [NonSerialized] public FbwAssistScales Scales = FbwAssistScales.Identity;

        Rigidbody body;
        readonly FbwController core = new FbwController();

        public bool Enabled
        {
            get => fbwEnabled;
            set
            {
                if (fbwEnabled == value) return;
                fbwEnabled = value;
                ApplyMode();
            }
        }

        public bool IsActive => fbwEnabled && isActiveAndEnabled && body != null;

        /// <summary>HUD용: MANUAL(꺼짐) / RATE(조종 중) / HOLD(자세 유지).</summary>
        public string Status => !IsActive ? "MANUAL" : Scales.worldUp >= 0.5f ? "LEVEL" : Scales.rotationAssist < 0.5f ? "DIRECT" : core.Holding ? "HOLD" : "RATE";

        void Awake()
        {
            body = GetComponent<Rigidbody>();
        }

        void OnEnable() => ApplyMode();
        void OnDisable() => ApplyMode();

        void OnValidate()
        {
            if (body != null && Application.isPlaying) ApplyMode();
        }

        public void SetTargets(Vector3 translate, Vector3 rotate)
        {
            TargetTranslate = translate;
            TargetRotate = rotate;
        }

        /// <summary>현재 자세를 기억하고 자세 유지로 다시 시작 (리스폰 · 순간이동 후).</summary>
        public void ResetController()
        {
            if (body != null) core.Reset(FbwFrame.RotationToCore(body.rotation));
        }

        /// <summary>물리 한 틱: 목표 명령 → FbwCore → 힘/토크. FixedUpdate에서 입력을 넣은 직후 호출.</summary>
        public void Step(float dt)
        {
            if (!IsActive) return;

            var p = core.p;
            Vector3 rate = maxRateDeg * (Mathf.Deg2Rad * rateScale);
            if (Scales.maxTurnRate < float.PositiveInfinity)
            {
                // 기동 한계: 피치 · 요는 (한계 g / 속력)까지 — 권한 배율을 곱한 뒤 그 값이 되도록
                float cap = Scales.maxTurnRate / Mathf.Max(Scales.rateAuthority, 0.01f);
                rate.x = Mathf.Min(rate.x, cap);
                rate.y = Mathf.Min(rate.y, cap);
            }
            p.max_rate = FbwFrame.ToVec3(rate);
            p.max_accel = FbwFrame.ToVec3(maxAccel);
            p.rate_kp = new Vec3(rateKp, rateKp, rateKp);
            p.attitude_kp = attitudeKp * Scales.attitude;
            p.authority = Scales.rateAuthority;
            p.cmd_tau = responseTime;
            p.hold_max_rate = holdMaxRate;
            p.hold_engage_rate = holdEngageRate;
            p.sas_damping_ratio = sasDampingRatio;
            p.lin_drag = linDrag * Scales.linDrag;
            p.sas_lin_gain = sasLinGain * Scales.sasLin;
            // 추력 한계: (+오른쪽, +위, +전진) / (-왼쪽, -아래, -후진) — 전진·상승은 메인 스러스터
            p.thrust_pos = new Vec3(thrustForce, thrustForce * mainThrustRatio, thrustForce * mainThrustRatio);
            p.thrust_neg = new Vec3(thrustForce, thrustForce, thrustForce);

            Quaternion rot = body.rotation;
            Quaternion inv = Quaternion.Inverse(rot);
            Vector3 r = TargetRotate;
            var input = new FbwInput
            {
                dt = dt,
                // 의미 기준 → 코어 기준: 요·롤은 코어에서 + = 왼쪽
                stick = new Vec3(r.x, -r.y, -r.z),
                translate = FbwFrame.ToVec3(TargetTranslate),
                omega_body = FbwFrame.AxialToCore(inv * body.angularVelocity),
                vel_body = FbwFrame.PolarToCore(inv * body.linearVelocity),
                attitude = FbwFrame.RotationToCore(rot),
                inertia = FbwFrame.ToVec3(body.inertiaTensor),
                mass = body.mass,
            };
            FbwOutput o = core.Step6(input);
            LastOutput = o;
            Vector3 torque = rot * FbwFrame.AxialFromCore(o.torque_body);
            float w = Mathf.Clamp01(Scales.rotationAssist);
            if (w < 0.999f)
            {
                // 자세 유지 목표가 지금 자세를 따라가게 → 보조가 다시 켜질 때 옛 자세로 홱 돌아가지 않고 회전만 멈춤
                core.Recapture(FbwFrame.RotationToCore(rot));
                core.ClearIntegrator();
                torque = Vector3.Lerp(rot * DirectTorqueLocal(inv * body.angularVelocity), torque, w);
            }
            Vector3 force = rot * FbwFrame.PolarFromCore(o.force_body);

            float wu = Mathf.Clamp01(Scales.worldUp);
            if (wu > 0.001f)
            {
                // 지평선 고정: 코어의 자세 기억은 지금 자세를 따라가게 (나갈 때 옛 자세로 홱 돌지 않게)
                core.Recapture(FbwFrame.RotationToCore(rot));
                core.ClearIntegrator();
                torque = Vector3.Lerp(torque, LevelTorque(rot, inv), wu);
                force = Vector3.Lerp(force, HeadingForce(), wu);
            }
            body.AddTorque(torque, ForceMode.Force);
            body.AddForce(force, ForceMode.Force);
        }

        /// <summary>
        /// 지평선 고정 자세 추종 (월드 기준): 목표 자세까지의 회전 오차 × ω² + (목표 각속도 − 지금 각속도) × 2ω (임계 감쇠),
        /// 축별 최대 각가속도로 제한 → 토크.
        /// </summary>
        Vector3 LevelTorque(Quaternion rot, Quaternion inv)
        {
            Quaternion err = Scales.attitudeTarget * inv;
            err.ToAngleAxis(out float ang, out Vector3 axis);
            if (ang > 180f) ang -= 360f;
            Vector3 e = float.IsNaN(axis.x) || float.IsInfinity(axis.x) ? Vector3.zero : axis * (ang * Mathf.Deg2Rad);
            float om = Mathf.Max(Scales.attitudeOmega, 0.5f);
            Vector3 accW = e * (om * om) + (Scales.attitudeRate - body.angularVelocity) * (2f * om);
            Vector3 accL = inv * accW;
            accL = new Vector3(Mathf.Clamp(accL.x, -maxAccel.x, maxAccel.x), Mathf.Clamp(accL.y, -maxAccel.y, maxAccel.y),
                               Mathf.Clamp(accL.z, -maxAccel.z, maxAccel.z));
            return rot * Vector3.Scale(body.inertiaTensor, accL);
        }

        /// <summary>
        /// 명령 좌표 기준 추력 (지평선 고정): headingFrame = 수평 헤딩(Ground Skim) 또는 기수(Normal, 헤딩 + 피치).
        /// 좌우 · 상하 · 전후 = 그 좌표의 직교 축 (피치가 0이면 상하 = 월드 Y축).
        /// 코어와 같은 법칙 — 추력 한계(전진 · 상승 = 메인), 기본 항력, 명령 없는 좌우 · 상하 축만 SAS.
        /// </summary>
        Vector3 HeadingForce()
        {
            Quaternion h = Scales.headingFrame;
            Vector3 R = h * Vector3.right, U = h * Vector3.up, F = h * Vector3.forward;
            Vector3 c = TargetTranslate;
            Vector3 v = body.linearVelocity;
            float m = body.mass;
            float k = linDrag * Scales.linDrag;
            float sas = sasLinGain * Scales.sasLin * Mathf.Clamp01(sasDampingRatio);
            float Thr(float cmd, float pos, float neg) { cmd = Mathf.Clamp(cmd, -1f, 1f); return cmd * (cmd >= 0f ? pos : neg); }
            float main = thrustForce * mainThrustRatio;
            float kR = k + (Mathf.Abs(c.x) < 1e-3f ? sas : 0f);
            float kU = k + (Mathf.Abs(c.y) < 1e-3f ? sas : 0f);
            return R * (Thr(c.x, thrustForce, thrustForce) - m * kR * Vector3.Dot(v, R))
                 + U * (Thr(c.y, main, thrustForce) - m * kU * Vector3.Dot(v, U))
                 + F * (Thr(c.z, main, thrustForce) - m * k * Vector3.Dot(v, F));
        }

        /// <summary>
        /// 회전 보조 없음: 스틱 → 각가속도 (Unity 로컬 토크). 의미 기준 피치(+기수 올림) = -X, 요(+우) = +Y, 롤(+우) = -Z.
        /// Anti-Spin: 각속도가 antiSpinRate를 넘는 부분을 강하게, 전체는 약하게 감쇠.
        /// </summary>
        Vector3 DirectTorqueLocal(Vector3 omegaLocal)
        {
            Vector3 r = TargetRotate;
            Vector3 acc = new Vector3(-r.x * directAccel.x, r.y * directAccel.y, -r.z * directAccel.z) * Scales.rateAuthority;
            if (Scales.antiSpin > 0f)
            {
                float mag = omegaLocal.magnitude;
                Vector3 excess = mag > Scales.antiSpinRate && mag > 1e-4f ? omegaLocal * (1f - Scales.antiSpinRate / mag) : Vector3.zero;
                acc -= (excess * Scales.antiSpinGain + omegaLocal * Scales.antiSpinBase) * Scales.antiSpin;
            }
            return Vector3.Scale(body.inertiaTensor, acc);
        }

        /// <summary>켜짐: 감쇠 0 (내부 항력/SAS가 대신) / 꺼짐: Godot 기본 감쇠.</summary>
        void ApplyMode()
        {
            if (body == null) return;
            if (IsActive)
            {
                body.linearDamping = 0f;
                body.angularDamping = 0f;
                ResetController();
            }
            else
            {
                body.linearDamping = manualLinearDamping;
                body.angularDamping = manualAngularDamping;
            }
        }
    }
}
