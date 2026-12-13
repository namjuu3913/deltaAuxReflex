// fbw_core.cpp — engine-independent fly-by-wire rotation controller (see fbw_core.h for details)
#include "fbw_core.h"

#include <cmath>

namespace fbw {
namespace {

inline float clampf(float v, float lo, float hi) { return v < lo ? lo : (v > hi ? hi : v); }
inline float deadzone(float v, float dz) {
    // rescale so the command restarts from 0 outside the deadzone (no jump at the deadzone edge)
    const float a = std::fabs(v);
    if (a <= dz) return 0.f;
    const float s = (a - dz) / (1.f - dz);
    return v < 0.f ? -s : s;
}
inline float vlen(const Vec3& v) { return std::sqrt(v.x * v.x + v.y * v.y + v.z * v.z); }

inline Quat conj(const Quat& q) { return {-q.x, -q.y, -q.z, q.w}; }
inline Quat mul(const Quat& a, const Quat& b) {
    return {
        a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
        a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
        a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
        a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z,
    };
}
inline Quat normalized(const Quat& q) {
    const float n = std::sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
    if (n < 1e-8f) return {};
    return {q.x / n, q.y / n, q.z / n, q.w / n};
}

// rotation from the current attitude to the target attitude (body-frame rotation vector, rad)
//   q_err = q_cur⁻¹ · q_target  → the remaining rotation seen in the current body frame
Vec3 rotation_to(const Quat& cur, const Quat& target) {
    Quat e = normalized(mul(conj(cur), target));
    if (e.w < 0.f) e = {-e.x, -e.y, -e.z, -e.w};   // take the short way
    const float s = std::sqrt(e.x * e.x + e.y * e.y + e.z * e.z);
    if (s < 1e-7f) return {2.f * e.x, 2.f * e.y, 2.f * e.z};
    const float angle = 2.f * std::atan2(s, e.w);
    const float k = angle / s;
    return {e.x * k, e.y * k, e.z * k};
}

}  // namespace

void Controller::reset(const Quat& attitude) {
    hold_att_ = normalized(attitude);
    holding_ = true;
    waiting_to_hold_ = false;
    integ_ = {};
    cmd_filt_ = {};
    prev_cmd_ = {};
    initialized_ = true;
}

Output Controller::step(const Input& in) {
    Output out;
    const Params& p = params;
    const float dt = in.dt > 1e-5f ? in.dt : 1e-5f;
    if (!initialized_) reset(in.attitude);

    // 1) pilot command → target rotation rate
    const Vec3 s{deadzone(clampf(in.stick.x, -1.f, 1.f), p.stick_deadzone),
                 deadzone(clampf(in.stick.y, -1.f, 1.f), p.stick_deadzone),
                 deadzone(clampf(in.stick.z, -1.f, 1.f), p.stick_deadzone)};
    const bool pilot_active = (s.x != 0.f) || (s.y != 0.f) || (s.z != 0.f);
    Vec3 demand{s.x * p.max_rate.x * p.authority, s.y * p.max_rate.y * p.authority, s.z * p.max_rate.z * p.authority};

    // SAS strength: gain multiplier for rotation stop / attitude hold
    const float sas = 0.25f + 0.75f * clampf(p.sas_damping_ratio, 0.f, 1.f);

    // 2) attitude hold state transitions
    if (pilot_active) {
        holding_ = false;
        waiting_to_hold_ = true;          // on stick release, remember once rotation has stopped
    } else if (waiting_to_hold_) {
        if (vlen(in.omega_body) < p.hold_engage_rate) {
            hold_att_ = normalized(in.attitude);
            holding_ = true;
            waiting_to_hold_ = false;
        }
        // until remembered, target rotation rate is 0 (just stop rotating)
    }
    if (holding_) {
        Vec3 e = rotation_to(in.attitude, hold_att_);
        if (vlen(e) > p.recapture_angle) {   // large disturbance / teleport: remember the new attitude (no forced return)
            hold_att_ = normalized(in.attitude);
            e = {};
        }
        out.attitude_error = e;
        const float akp = p.attitude_kp * sas;
        demand = {clampf(e.x * akp, -p.hold_max_rate, p.hold_max_rate),
                  clampf(e.y * akp, -p.hold_max_rate, p.hold_max_rate),
                  clampf(e.z * akp, -p.hold_max_rate, p.hold_max_rate)};
    }

    // 3) command filter (1st order) + target angular acceleration (for feed-forward)
    const float a = p.cmd_tau > 1e-4f ? 1.f - std::exp(-dt / p.cmd_tau) : 1.f;
    cmd_filt_.x += a * (demand.x - cmd_filt_.x);
    cmd_filt_.y += a * (demand.y - cmd_filt_.y);
    cmd_filt_.z += a * (demand.z - cmd_filt_.z);
    const Vec3 cmd_rate_dot{(cmd_filt_.x - prev_cmd_.x) / dt, (cmd_filt_.y - prev_cmd_.y) / dt,
                            (cmd_filt_.z - prev_cmd_.z) / dt};
    prev_cmd_ = cmd_filt_;
    out.rate_cmd = cmd_filt_;

    // 4) rate loop (per-axis PI + feed-forward) → torque = inertia × target angular acceleration
    const float cmd[3] = {cmd_filt_.x, cmd_filt_.y, cmd_filt_.z};
    const float meas[3] = {in.omega_body.x, in.omega_body.y, in.omega_body.z};
    const float ff[3] = {cmd_rate_dot.x, cmd_rate_dot.y, cmd_rate_dot.z};
    const float inertia[3] = {in.inertia.x, in.inertia.y, in.inertia.z};
    // base gain while the pilot is rotating; with hands off (stop/hold) the SAS strength applies
    const float ks = pilot_active ? 1.f : sas;
    const float kp[3] = {p.rate_kp.x * ks, p.rate_kp.y * ks, p.rate_kp.z * ks};
    const float ki[3] = {p.rate_ki.x, p.rate_ki.y, p.rate_ki.z};
    const float amax[3] = {p.max_accel.x, p.max_accel.y, p.max_accel.z};
    float* integ[3] = {&integ_.x, &integ_.y, &integ_.z};
    float torque[3];
    for (int i = 0; i < 3; ++i) {
        const float err = cmd[i] - meas[i];
        const float prev_integ = *integ[i];
        *integ[i] = clampf(*integ[i] + err * dt, -p.integrator_limit, p.integrator_limit);
        float acc = kp[i] * err + ki[i] * *integ[i] + p.rate_ff * ff[i];
        if (acc > amax[i] || acc < -amax[i]) {
            *integ[i] = prev_integ;   // saturated: cancel this frame's integration (anti-windup)
            acc = clampf(acc, -amax[i], amax[i]);
            out.saturated = true;
        }
        torque[i] = (inertia[i] > 0.f ? inertia[i] : 1.f) * acc;
    }
    out.torque_body = {torque[0], torque[1], torque[2]};
    out.holding = holding_;
    return out;
}

Output Controller::step6(const Input6& in) {
    Output out = step(in);
    const Params& p = params;
    const float ratio = clampf(p.sas_damping_ratio, 0.f, 1.f);
    const float m = in.mass > 0.f ? in.mass : 1.f;

    // pilot thrust: command as-is (no maneuver interference). Body frame: forward = -Z
    const float cmd[3] = {clampf(in.translate.x, -1.f, 1.f), clampf(in.translate.y, -1.f, 1.f),
                          clampf(in.translate.z, -1.f, 1.f)};
    const float pos[3] = {p.thrust_pos.x, p.thrust_pos.y, p.thrust_pos.z};
    const float neg[3] = {p.thrust_neg.x, p.thrust_neg.y, p.thrust_neg.z};
    float thrust[3];
    for (int i = 0; i < 3; ++i) thrust[i] = cmd[i] * (cmd[i] >= 0.f ? pos[i] : neg[i]);

    // measured velocity in the same axis order (sway = x, heave = y, surge = -z)
    const float v[3] = {in.vel_body.x, in.vel_body.y, -in.vel_body.z};
    float f[3];
    for (int i = 0; i < 3; ++i) {
        float k = p.lin_drag;                                    // base drag
        const bool sas_axis = (i != 2);                          // SAS on sway/heave only (forward keeps momentum)
        if (sas_axis && std::fabs(cmd[i]) < 1e-3f) k += p.sas_lin_gain * ratio;
        f[i] = thrust[i] - m * k * v[i];
    }
    out.force_body = {f[0], f[1], -f[2]};                        // surge → -Z
    return out;
}

}  // namespace fbw
