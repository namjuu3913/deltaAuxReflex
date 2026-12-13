using System;
using DeltaAux.Flight.Fbw;
using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// Assist multipliers fed every tick by FbwModeController (Identity = Inspector values as-is = old behavior).
    /// rotationAssist 1 = FBW rate control + attitude hold, 0 = the stick is torque directly (Newtonian rotation) — torques are blended in between.
    /// </summary>
    public struct FbwAssistScales
    {
        public float linDrag, sasLin, attitude, rateAuthority, rotationAssist;
        /// <summary>Pitch · yaw rotation rate cap (rad/s, maneuver limit g / speed). ∞ = no limit.</summary>
        public float maxTurnRate;

        /// <summary>
        /// Horizon lock (Normal · Ground Skim) 0..1 — rotation tracks attitudeTarget (world-referenced, roll 0° · Ground Skim also pitch 0°),
        /// translation is relative to headingFrame (Normal = nose, Ground Skim = horizontal heading).
        /// At 0 the values below are unused. In between, blended with the FBW core output (mode blending).
        /// </summary>
        public float worldUp;
        public Quaternion attitudeTarget, headingFrame;
        /// <summary>Angular velocity of the moving target attitude (world, rad/s) — feed-forward so tracking does not lag.</summary>
        public Vector3 attitudeRate;
        /// <summary>Attitude tracking natural frequency (rad/s, critically damped).</summary>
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
    /// Layer 1 — 6DoF fly-by-wire (Unity version of Godot fbw/fbw_controller.gd).
    /// The control law lives in FbwCore (port of the C++ fbw_core, verified to give identical results); this component is the adapter:
    /// takes 6-axis target commands, converts Unity ↔ core coordinates and applies force/torque to the Rigidbody.
    ///
    /// Target commands use the same "semantic" convention as PilotCommand (-1..1):
    ///   translate = (sway +right, heave +up, surge +forward), rotate = (pitch +nose up, yaw +right turn, roll +right roll)
    ///
    /// When enabled, the Rigidbody's linearDamping / angularDamping are set to 0 and the internal drag · SAS take over.
    /// Defaults match the FBWController in Godot player.tscn.
    /// </summary>
    [RequireComponent(typeof(Rigidbody))]
    public sealed class FlyByWire : MonoBehaviour
    {
        [SerializeField] bool fbwEnabled = true;

        [Header("SAS")]
        [Tooltip("SAS strength 0..1 (rotation stop · attitude hold gains × (0.25+0.75×ratio), translation drift cancellation × ratio)")]
        [Range(0f, 1f)] public float sasDampingRatio = 0.8f;
        [Tooltip("Base drag (1/s). 1.5 = same deceleration as the old Godot linear_damp")]
        [Range(0f, 5f)] public float linDrag = 1.5f;
        [Tooltip("Translation SAS (1/s) — cancels drift on sway/heave axes with no input (× sasDampingRatio)")]
        [Range(0f, 15f)] public float sasLinGain = 1.5f;

        [Header("Rotation")]
        [Tooltip("Rotation response time (s) — command filter time constant. Smaller is sharper")]
        [Range(0.02f, 0.4f)] public float responseTime = 0.16f;
        [Tooltip("Rotation rate at command 1.0 (°/s): pitch, yaw, roll")]
        public Vector3 maxRateDeg = new Vector3(196f, 200f, 237f);
        [Range(0.3f, 2f)] public float rateScale = 1f;
        [Tooltip("Max angular acceleration per axis (rad/s²)")]
        public Vector3 maxAccel = new Vector3(30f, 26f, 45f);
        [Range(4f, 40f)] public float rateKp = 10f;
        [Tooltip("Attitude hold return strength (1/s)")]
        [Range(0f, 15f)] public float attitudeKp = 3f;
        [Range(0.1f, 3f)] public float holdMaxRate = 0.8f;
        [Tooltip("After release, remember the attitude once rotation slows below this rate (rad/s)")]
        [Range(0.02f, 0.5f)] public float holdEngageRate = 0.08f;

        [Header("Thrust (updated by the owner every tick)")]
        public float thrustForce = 50f;
        [Tooltip("Forward · climb main thruster multiplier")]
        public float mainThrustRatio = 1.8f;

        [Header("Direct rotation (rotation assist 0 = Newtonian rotation)")]
        [Tooltip("Angular acceleration at stick 1.0 with rotation assist off (rad/s²): pitch, yaw, roll")]
        public Vector3 directAccel = new Vector3(8f, 7f, 12f);

        [Header("Rigidbody damping with FBW off (Godot player.tscn values)")]
        public float manualLinearDamping = 1.5f;
        public float manualAngularDamping = 6f;

        public Vector3 TargetTranslate { get; private set; }
        public Vector3 TargetRotate { get; private set; }
        public FbwOutput LastOutput { get; private set; }

        /// <summary>Mode assist multipliers (updated every tick by FbwModeController, Identity if absent).</summary>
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

        /// <summary>For the HUD: MANUAL (off) / RATE (flying) / HOLD (attitude hold).</summary>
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

        /// <summary>Remembers the current attitude and restarts attitude hold (after respawn · teleport).</summary>
        public void ResetController()
        {
            if (body != null) core.Reset(FbwFrame.RotationToCore(body.rotation));
        }

        /// <summary>One physics tick: target command → FbwCore → force/torque. Call in FixedUpdate right after setting input.</summary>
        public void Step(float dt)
        {
            if (!IsActive) return;

            var p = core.p;
            Vector3 rate = maxRateDeg * (Mathf.Deg2Rad * rateScale);
            if (Scales.maxTurnRate < float.PositiveInfinity)
            {
                // maneuver limit: pitch · yaw up to (limit g / speed) — so the value after applying the authority multiplier stays within it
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
            // thrust limits: (+right, +up, +forward) / (-left, -down, -backward) — forward · climb use the main thrusters
            p.thrust_pos = new Vec3(thrustForce, thrustForce * mainThrustRatio, thrustForce * mainThrustRatio);
            p.thrust_neg = new Vec3(thrustForce, thrustForce, thrustForce);

            Quaternion rot = body.rotation;
            Quaternion inv = Quaternion.Inverse(rot);
            Vector3 r = TargetRotate;
            var input = new FbwInput
            {
                dt = dt,
                // semantic → core convention: in the core, yaw · roll + = left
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
                // keep the attitude-hold target following the current attitude → when assist turns back on, rotation just stops instead of snapping back to the old attitude
                core.Recapture(FbwFrame.RotationToCore(rot));
                core.ClearIntegrator();
                torque = Vector3.Lerp(rot * DirectTorqueLocal(inv * body.angularVelocity), torque, w);
            }
            Vector3 force = rot * FbwFrame.PolarFromCore(o.force_body);

            float wu = Mathf.Clamp01(Scales.worldUp);
            if (wu > 0.001f)
            {
                // horizon lock: keep the core's remembered attitude following the current attitude (no snap back to the old attitude on exit)
                core.Recapture(FbwFrame.RotationToCore(rot));
                core.ClearIntegrator();
                torque = Vector3.Lerp(torque, LevelTorque(rot, inv), wu);
                force = Vector3.Lerp(force, HeadingForce(), wu);
            }
            body.AddTorque(torque, ForceMode.Force);
            body.AddForce(force, ForceMode.Force);
        }

        /// <summary>
        /// Horizon-lock attitude tracking (world-referenced): rotation error to the target attitude × ω² + (target angular velocity − current angular velocity) × 2ω (critically damped),
        /// limited by the max angular acceleration per axis → torque.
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
        /// Thrust in command coordinates (horizon lock): headingFrame = horizontal heading (Ground Skim) or nose (Normal, heading + pitch).
        /// left/right · up/down · fore/aft = the orthogonal axes of that frame (with pitch 0, up/down = world Y).
        /// Same law as the core — thrust limits (forward · climb = main), base drag, SAS only on left/right · up/down axes with no command.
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
        /// No rotation assist: stick → angular acceleration (Unity local torque). Semantic pitch (+nose up) = -X, yaw (+right) = +Y, roll (+right) = -Z.
        /// Anti-Spin: strongly damps the part of angular velocity above antiSpinRate, weakly damps the whole.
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

        /// <summary>On: damping 0 (internal drag/SAS take over) / off: Godot default damping.</summary>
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
