// FbwCore.cs — a C# port of godotextension/fbw_core (C++17), unchanged. Engine independent (no UnityEngine references).
//
// The control law · variable names · computation order are kept identical to the C++ → outputs compared against the C++ original in Tools/fbw_parity.
// When changing it, change the C++ side too and rerun the parity test.
//
// Body frame (C++ original = Godot, right-handed)
//   +X = right wing, +Y = up, -Z = nose direction
//   rotation components: x = pitch (+ nose up), y = yaw (+ left turn), z = roll (+ left roll)
// Conversion between Unity (left-handed, +Z nose) and this frame is done by FbwFrame.
//
// See godotextension/fbw_core/fbw_core.h for the control structure · parameter descriptions.
using System;

namespace DeltaAux.Flight.Fbw
{
    public struct Vec3
    {
        public float x, y, z;
        public Vec3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public override string ToString() => $"({x:0.####}, {y:0.####}, {z:0.####})";
    }

    /// <summary>Unit quaternion, body → world rotation.</summary>
    public struct Quat
    {
        public float x, y, z, w;
        public Quat(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }
        public static Quat Identity => new Quat(0f, 0f, 0f, 1f);
    }

    [Serializable]
    public sealed class FbwParams
    {
        public Vec3 max_rate = new Vec3(3.4f, 3.5f, 4.1f);     // target rotation rate at full stick (rad/s)
        public Vec3 max_accel = new Vec3(40f, 35f, 60f);       // max angular acceleration per axis (rad/s²)
        public Vec3 rate_kp = new Vec3(16f, 16f, 16f);         // rate loop proportional (1/s)
        public Vec3 rate_ki = new Vec3(20f, 20f, 20f);         // rate loop integral (1/s²)
        public float rate_ff = 1f;                             // target angular acceleration feed-forward (0~1)
        public float attitude_kp = 6f;                         // attitude error (rad) → target rotation rate (1/s)
        public float hold_max_rate = 1.5f;                     // attitude hold return rate cap (rad/s)
        public float hold_engage_rate = 0.25f;                 // remember attitude once angular velocity drops below this
        public float recapture_angle = 0.6f;                   // re-capture attitude if the error exceeds this (rad)
        public float stick_deadzone = 0.03f;
        public float cmd_tau = 0.04f;                          // command filter time constant (s)
        public float integrator_limit = 1.0f;                  // integrator state limit (rad)
        public float authority = 1f;                           // max rotation rate multiplier

        public Vec3 thrust_pos = new Vec3(50f, 50f, 50f);      // max thrust in + direction (N): sway, heave, surge
        public Vec3 thrust_neg = new Vec3(50f, 50f, 50f);      // max thrust in - direction (N)
        public float lin_drag = 1.5f;                          // base drag (1/s)
        public float sas_lin_gain = 4f;                        // translation SAS (1/s), on lateral/vertical axes with 0 command
        public float sas_damping_ratio = 0.8f;                 // SAS strength 0..1
    }

    public struct FbwInput
    {
        public float dt;          // control period (s)
        public Vec3 stick;        // pilot command -1..1 (x pitch, y yaw, z roll)
        public Vec3 omega_body;   // measured angular velocity, body frame (rad/s)
        public Quat attitude;     // measured attitude (body → world)
        public Vec3 inertia;      // principal moments of inertia (kg·m²)
        // step6 only
        public Vec3 translate;    // translation command -1..1: x sway (+right), y heave (+up), z surge (+forward)
        public Vec3 vel_body;     // measured linear velocity, body frame (m/s) — forward is -Z
        public float mass;        // kg
    }

    public struct FbwOutput
    {
        public Vec3 torque_body;     // body frame torque (N·m)
        public Vec3 force_body;      // body frame force (N) — Step6 only
        public Vec3 rate_cmd;        // target rotation rate this period (rad/s)
        public Vec3 attitude_error;  // attitude hold error (rad)
        public bool holding;
        public bool saturated;
    }

    public sealed class FbwController
    {
        public FbwParams p = new FbwParams();

        Quat hold_att_ = Quat.Identity;
        bool holding_;
        bool waiting_to_hold_;
        Vec3 integ_;
        Vec3 cmd_filt_;
        Vec3 prev_cmd_;
        bool initialized_;

        public bool Holding => holding_;

        static float clampf(float v, float lo, float hi) => v < lo ? lo : (v > hi ? hi : v);

        static float deadzone(float v, float dz)
        {
            float a = MathF.Abs(v);
            if (a <= dz) return 0f;
            float s = (a - dz) / (1f - dz);
            return v < 0f ? -s : s;
        }

        static float vlen(Vec3 v) => MathF.Sqrt(v.x * v.x + v.y * v.y + v.z * v.z);

        static Quat conj(Quat q) => new Quat(-q.x, -q.y, -q.z, q.w);

        static Quat mul(Quat a, Quat b) => new Quat(
            a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
            a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
            a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
            a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z);

        static Quat normalized(Quat q)
        {
            float n = MathF.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
            if (n < 1e-8f) return Quat.Identity;
            return new Quat(q.x / n, q.y / n, q.z / n, q.w / n);
        }

        /// <summary>Rotation from the current attitude to the target attitude (body frame rotation vector, rad).</summary>
        static Vec3 rotation_to(Quat cur, Quat target)
        {
            Quat e = normalized(mul(conj(cur), target));
            if (e.w < 0f) e = new Quat(-e.x, -e.y, -e.z, -e.w);
            float s = MathF.Sqrt(e.x * e.x + e.y * e.y + e.z * e.z);
            if (s < 1e-7f) return new Vec3(2f * e.x, 2f * e.y, 2f * e.z);
            float angle = 2f * MathF.Atan2(s, e.w);
            float k = angle / s;
            return new Vec3(e.x * k, e.y * k, e.z * k);
        }

        /// <summary>State reset (respawn/mode change). Remembers attitude and starts in attitude hold.</summary>
        public void Reset(Quat attitude)
        {
            hold_att_ = normalized(attitude);
            holding_ = true;
            waiting_to_hold_ = false;
            integ_ = default;
            cmd_filt_ = default;
            prev_cmd_ = default;
            initialized_ = true;
        }

        // ── Unity-only helpers (not in the C++ original — control law unchanged, used for FbwModeController rotation assist blending) ──
        /// <summary>Moves only the attitude hold target to the current attitude (command filter · state unchanged).</summary>
        public void Recapture(Quat attitude)
        {
            hold_att_ = normalized(attitude);
            initialized_ = true;
        }

        /// <summary>Resets the rate loop integrator (prevents windup while FBW torque is unused).</summary>
        public void ClearIntegrator() => integ_ = default;

        /// <summary>One period, rotation only.</summary>
        public FbwOutput Step(in FbwInput inp)
        {
            var o = new FbwOutput();
            float dt = inp.dt > 1e-5f ? inp.dt : 1e-5f;
            if (!initialized_) Reset(inp.attitude);

            // 1) pilot command → target rotation rate
            var s = new Vec3(deadzone(clampf(inp.stick.x, -1f, 1f), p.stick_deadzone),
                             deadzone(clampf(inp.stick.y, -1f, 1f), p.stick_deadzone),
                             deadzone(clampf(inp.stick.z, -1f, 1f), p.stick_deadzone));
            bool pilot_active = s.x != 0f || s.y != 0f || s.z != 0f;
            var demand = new Vec3(s.x * p.max_rate.x * p.authority, s.y * p.max_rate.y * p.authority,
                                  s.z * p.max_rate.z * p.authority);

            float sas = 0.25f + 0.75f * clampf(p.sas_damping_ratio, 0f, 1f);

            // 2) attitude hold state transitions
            if (pilot_active)
            {
                holding_ = false;
                waiting_to_hold_ = true;
            }
            else if (waiting_to_hold_)
            {
                if (vlen(inp.omega_body) < p.hold_engage_rate)
                {
                    hold_att_ = normalized(inp.attitude);
                    holding_ = true;
                    waiting_to_hold_ = false;
                }
            }
            if (holding_)
            {
                Vec3 e = rotation_to(inp.attitude, hold_att_);
                if (vlen(e) > p.recapture_angle)
                {
                    hold_att_ = normalized(inp.attitude);
                    e = default;
                }
                o.attitude_error = e;
                float akp = p.attitude_kp * sas;
                demand = new Vec3(clampf(e.x * akp, -p.hold_max_rate, p.hold_max_rate),
                                  clampf(e.y * akp, -p.hold_max_rate, p.hold_max_rate),
                                  clampf(e.z * akp, -p.hold_max_rate, p.hold_max_rate));
            }

            // 3) command filter (first order) + target angular acceleration
            float a = p.cmd_tau > 1e-4f ? 1f - MathF.Exp(-dt / p.cmd_tau) : 1f;
            cmd_filt_.x += a * (demand.x - cmd_filt_.x);
            cmd_filt_.y += a * (demand.y - cmd_filt_.y);
            cmd_filt_.z += a * (demand.z - cmd_filt_.z);
            var cmd_rate_dot = new Vec3((cmd_filt_.x - prev_cmd_.x) / dt, (cmd_filt_.y - prev_cmd_.y) / dt,
                                        (cmd_filt_.z - prev_cmd_.z) / dt);
            prev_cmd_ = cmd_filt_;
            o.rate_cmd = cmd_filt_;

            // 4) rate loop (per-axis PI + feed-forward) → torque
            float ks = pilot_active ? 1f : sas;
            float t0 = Axis(cmd_filt_.x, inp.omega_body.x, cmd_rate_dot.x, inp.inertia.x, p.rate_kp.x * ks, p.rate_ki.x, p.max_accel.x, dt, ref integ_.x, ref o.saturated);
            float t1 = Axis(cmd_filt_.y, inp.omega_body.y, cmd_rate_dot.y, inp.inertia.y, p.rate_kp.y * ks, p.rate_ki.y, p.max_accel.y, dt, ref integ_.y, ref o.saturated);
            float t2 = Axis(cmd_filt_.z, inp.omega_body.z, cmd_rate_dot.z, inp.inertia.z, p.rate_kp.z * ks, p.rate_ki.z, p.max_accel.z, dt, ref integ_.z, ref o.saturated);
            o.torque_body = new Vec3(t0, t1, t2);
            o.holding = holding_;
            return o;
        }

        float Axis(float cmd, float meas, float ff, float inertia, float kp, float ki, float amax, float dt,
                   ref float integ, ref bool saturated)
        {
            float err = cmd - meas;
            float prev_integ = integ;
            integ = clampf(integ + err * dt, -p.integrator_limit, p.integrator_limit);
            float acc = kp * err + ki * integ + p.rate_ff * ff;
            if (acc > amax || acc < -amax)
            {
                integ = prev_integ;   // saturated: undo this frame's integration (prevents windup)
                acc = clampf(acc, -amax, amax);
                saturated = true;
            }
            return (inertia > 0f ? inertia : 1f) * acc;
        }

        /// <summary>One 6DoF period (rotation + translation). Exactly once per physics period.</summary>
        public FbwOutput Step6(in FbwInput inp)
        {
            FbwOutput o = Step(inp);
            float ratio = clampf(p.sas_damping_ratio, 0f, 1f);
            float m = inp.mass > 0f ? inp.mass : 1f;

            float c0 = clampf(inp.translate.x, -1f, 1f), c1 = clampf(inp.translate.y, -1f, 1f), c2 = clampf(inp.translate.z, -1f, 1f);
            float th0 = c0 * (c0 >= 0f ? p.thrust_pos.x : p.thrust_neg.x);
            float th1 = c1 * (c1 >= 0f ? p.thrust_pos.y : p.thrust_neg.y);
            float th2 = c2 * (c2 >= 0f ? p.thrust_pos.z : p.thrust_neg.z);

            // measured velocity in the same axis order (sway = x, heave = y, surge = -z)
            float v0 = inp.vel_body.x, v1 = inp.vel_body.y, v2 = -inp.vel_body.z;
            float k0 = p.lin_drag, k1 = p.lin_drag, k2 = p.lin_drag;   // base drag
            if (MathF.Abs(c0) < 1e-3f) k0 += p.sas_lin_gain * ratio;   // SAS only on lateral/vertical (forward keeps its inertia)
            if (MathF.Abs(c1) < 1e-3f) k1 += p.sas_lin_gain * ratio;
            float f0 = th0 - m * k0 * v0, f1 = th1 - m * k1 * v1, f2 = th2 - m * k2 * v2;
            o.force_body = new Vec3(f0, f1, -f2);   // surge → -Z
            return o;
        }
    }
}
