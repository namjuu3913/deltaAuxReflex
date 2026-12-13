// fbw_core.cpp — 엔진 독립 플라이바이와이어 회전 제어기 (설명은 fbw_core.h)
#include "fbw_core.h"

#include <cmath>

namespace fbw {
namespace {

inline float clampf(float v, float lo, float hi) { return v < lo ? lo : (v > hi ? hi : v); }
inline float deadzone(float v, float dz) {
    // 데드존 밖에서 0부터 다시 시작하도록 재스케일 (데드존 경계에서 명령이 튀지 않음)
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

// 현재 자세에서 목표 자세로 가는 회전 (기체 좌표계 회전 벡터, rad)
//   q_err = q_cur⁻¹ · q_target  → 현재 기체 좌표계에서 본 나머지 회전
Vec3 rotation_to(const Quat& cur, const Quat& target) {
    Quat e = normalized(mul(conj(cur), target));
    if (e.w < 0.f) e = {-e.x, -e.y, -e.z, -e.w};   // 짧은 쪽으로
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

    // 1) 조종사 명령 → 목표 회전 속도
    const Vec3 s{deadzone(clampf(in.stick.x, -1.f, 1.f), p.stick_deadzone),
                 deadzone(clampf(in.stick.y, -1.f, 1.f), p.stick_deadzone),
                 deadzone(clampf(in.stick.z, -1.f, 1.f), p.stick_deadzone)};
    const bool pilot_active = (s.x != 0.f) || (s.y != 0.f) || (s.z != 0.f);
    Vec3 demand{s.x * p.max_rate.x * p.authority, s.y * p.max_rate.y * p.authority, s.z * p.max_rate.z * p.authority};

    // SAS 강도: 회전 정지/자세 유지 이득 배율
    const float sas = 0.25f + 0.75f * clampf(p.sas_damping_ratio, 0.f, 1.f);

    // 2) 자세 유지 상태 전환
    if (pilot_active) {
        holding_ = false;
        waiting_to_hold_ = true;          // 스틱을 놓으면 회전이 멈춘 뒤 기억
    } else if (waiting_to_hold_) {
        if (vlen(in.omega_body) < p.hold_engage_rate) {
            hold_att_ = normalized(in.attitude);
            holding_ = true;
            waiting_to_hold_ = false;
        }
        // 기억 전까지는 목표 회전 속도 0 (회전만 멈춤)
    }
    if (holding_) {
        Vec3 e = rotation_to(in.attitude, hold_att_);
        if (vlen(e) > p.recapture_angle) {   // 큰 외란/순간이동: 새 자세를 기억 (억지 복귀 안 함)
            hold_att_ = normalized(in.attitude);
            e = {};
        }
        out.attitude_error = e;
        const float akp = p.attitude_kp * sas;
        demand = {clampf(e.x * akp, -p.hold_max_rate, p.hold_max_rate),
                  clampf(e.y * akp, -p.hold_max_rate, p.hold_max_rate),
                  clampf(e.z * akp, -p.hold_max_rate, p.hold_max_rate)};
    }

    // 3) 명령 필터 (1차) + 목표 각가속도(피드포워드용)
    const float a = p.cmd_tau > 1e-4f ? 1.f - std::exp(-dt / p.cmd_tau) : 1.f;
    cmd_filt_.x += a * (demand.x - cmd_filt_.x);
    cmd_filt_.y += a * (demand.y - cmd_filt_.y);
    cmd_filt_.z += a * (demand.z - cmd_filt_.z);
    const Vec3 cmd_rate_dot{(cmd_filt_.x - prev_cmd_.x) / dt, (cmd_filt_.y - prev_cmd_.y) / dt,
                            (cmd_filt_.z - prev_cmd_.z) / dt};
    prev_cmd_ = cmd_filt_;
    out.rate_cmd = cmd_filt_;

    // 4) 회전 속도 루프 (축별 PI + 피드포워드) → 토크 = 관성 × 목표 각가속도
    const float cmd[3] = {cmd_filt_.x, cmd_filt_.y, cmd_filt_.z};
    const float meas[3] = {in.omega_body.x, in.omega_body.y, in.omega_body.z};
    const float ff[3] = {cmd_rate_dot.x, cmd_rate_dot.y, cmd_rate_dot.z};
    const float inertia[3] = {in.inertia.x, in.inertia.y, in.inertia.z};
    // 조종사가 회전 중이면 기본 이득, 손을 뗐으면(정지/유지) SAS 강도 반영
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
            *integ[i] = prev_integ;   // 포화: 이번 프레임 적분 취소 (windup 방지)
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

    // 조종사 추력: 명령 그대로 (기동 판단 개입 없음). 기체 좌표: 전진 = -Z
    const float cmd[3] = {clampf(in.translate.x, -1.f, 1.f), clampf(in.translate.y, -1.f, 1.f),
                          clampf(in.translate.z, -1.f, 1.f)};
    const float pos[3] = {p.thrust_pos.x, p.thrust_pos.y, p.thrust_pos.z};
    const float neg[3] = {p.thrust_neg.x, p.thrust_neg.y, p.thrust_neg.z};
    float thrust[3];
    for (int i = 0; i < 3; ++i) thrust[i] = cmd[i] * (cmd[i] >= 0.f ? pos[i] : neg[i]);

    // 측정 속도를 같은 축 순서로 (sway = x, heave = y, surge = -z)
    const float v[3] = {in.vel_body.x, in.vel_body.y, -in.vel_body.z};
    float f[3];
    for (int i = 0; i < 3; ++i) {
        float k = p.lin_drag;                                    // 기본 항력
        const bool sas_axis = (i != 2);                          // 측면/수직만 SAS (전진은 관성 유지)
        if (sas_axis && std::fabs(cmd[i]) < 1e-3f) k += p.sas_lin_gain * ratio;
        f[i] = thrust[i] - m * k * v[i];
    }
    out.force_body = {f[0], f[1], -f[2]};                        // surge → -Z
    return out;
}

}  // namespace fbw
