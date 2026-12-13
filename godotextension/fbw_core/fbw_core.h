// fbw_core.h — 6DoF Fly-by-wire controller, Layer 1 (engine independent)
//
// This file and fbw_core.cpp are pure C++17 with no Godot dependency.
// So the same code compiles as-is in Godot (GDExtension), other engines, or on a HIL board:
//   - standard library <cmath> only, no dynamic allocation, float32, fixed-step step()
//   - only one coordinate frame, the body frame. Engine frame conversion is done by an outside adapter.
//
// Body frame (same as Godot, right-handed)
//   +X = right wing, +Y = up, -Z = nose direction
//   rotation components: x = pitch (+ nose up), y = yaw (+ left turn), z = roll (+ left roll)
//
// Control structure (does not interfere with the pilot's maneuver decisions: only executes stick commands stably)
//
//   stick (-1..1) ──▶ deadzone ──▶ × max rate ──▶ 1st-order command filter ──┐
//                                                                    ├─▶ target rate ──▶ rate loop (PI + feed-forward)
//   stick released ──▶ remember attitude once rotation has stopped ──▶ attitude error × Kp ──┘                     │
//                                                                                                  ▼
//                                                       torque = inertia ⊙ (Kp·e + Ki·∫e + Kff·target angular accel), per-axis limits
//
//   - attitude hold: after the stick is released, remember the attitude at the moment the angular rate drops below hold_engage_rate and return to it
//     (remembering immediately on release leaves a pull-back feel from residual rotation → stop rotating first, then remember)
//   - on a large disturbance (collision, teleport, respawn) where the attitude error exceeds recapture_angle, remember the current attitude instead
//     (never force a return to the old attitude)
//   - anti-windup: on axes where torque hits the limit, that frame's integration is rolled back
//
// Translation (step6): thrust commands (-1..1) become force exactly as the pilot set them (no interference with maneuver decisions)
//   + base drag: on all axes F = -m · lin_drag · v   (replaces the engine's linear_damp)
//   + translation SAS: only on sway/heave axes with zero command, F = -m · sas_lin_gain · ratio · v
//     → sideways/vertical drift stops smoothly when hands are off. Forward (surge) keeps its momentum.
//
// SAS strength (sas_damping_ratio 0..1): adjusted live from outside (e.g. Bio-FSM cognitive load / panic)
//   - rotation: scales rotation-stop strength on release and attitude-hold strength by 0.25 + 0.75·ratio
//     (ratio 1 = default tuning as-is, 0 = very soft stop and almost no attitude hold)
//   - translation: scales the translation SAS term above by ratio
#pragma once

namespace fbw {

struct Vec3 {
    float x = 0.f, y = 0.f, z = 0.f;
};

// unit quaternion, body → world rotation
struct Quat {
    float x = 0.f, y = 0.f, z = 0.f, w = 1.f;
};

struct Params {
    Vec3 max_rate{3.4f, 3.5f, 4.1f};      // target rotation rate at full stick (rad/s): pitch, yaw, roll
    Vec3 max_accel{40.f, 35.f, 60.f};     // max angular acceleration per axis (rad/s²) → torque limit = inertia × this
    Vec3 rate_kp{16.f, 16.f, 16.f};       // rate loop proportional (1/s)
    Vec3 rate_ki{20.f, 20.f, 20.f};       // rate loop integral (1/s²)
    float rate_ff = 1.f;                   // target angular acceleration feed-forward (0–1)
    float attitude_kp = 6.f;               // attitude hold: attitude error (rad) → target rate (1/s)
    float hold_max_rate = 1.5f;            // max return rate while holding attitude (rad/s)
    float hold_engage_rate = 0.25f;        // remember the attitude once the rate drops below this (rad/s)
    float recapture_angle = 0.6f;          // if the attitude error exceeds this (rad), remember the current attitude
    float stick_deadzone = 0.03f;          // stick deadzone (per axis)
    float cmd_tau = 0.04f;                 // command filter time constant (s)
    float integrator_limit = 1.0f;         // integrator state limit (rad)
    float authority = 1.f;                 // max rate multiplier (adjustable from external state)

    // ── Translation (step6) ──
    Vec3 thrust_pos{50.f, 50.f, 50.f};     // max thrust in + direction (N): right (sway), up (heave), forward (surge)
    Vec3 thrust_neg{50.f, 50.f, 50.f};     // max thrust in - direction (N): left, down, backward
    float lin_drag = 1.5f;                  // base drag (1/s), all axes
    float sas_lin_gain = 4.f;               // translation SAS (1/s), sway/heave axes with zero command
    float sas_damping_ratio = 0.8f;         // SAS strength 0..1 (shared by rotation and translation)
};

struct Input {
    float dt = 1.f / 60.f;   // control period (s)
    Vec3 stick;              // pilot command -1..1 (x pitch, y yaw, z roll)
    Vec3 omega_body;         // measured angular velocity, body frame (rad/s)
    Quat attitude;           // measured attitude (body → world)
    Vec3 inertia;            // principal moments of inertia, body-frame diagonal (kg·m²)
};

// 6-axis input (step6): rotation command is Input.stick; translation command/velocity/mass are here
struct Input6 : Input {
    Vec3 translate;          // translation command -1..1: x sway (+right), y heave (+up), z surge (+forward)
    Vec3 vel_body;           // measured linear velocity, body frame (m/s) — forward is -Z
    float mass = 1.f;        // kg
};

struct Output {
    Vec3 torque_body;        // torque to apply, body frame (N·m)
    Vec3 force_body;         // force to apply, body frame (N) — only filled by step6
    Vec3 rate_cmd;           // target rotation rate this step (rad/s)
    Vec3 attitude_error;     // attitude hold error, body-frame rotation vector (rad)
    bool holding = false;    // whether attitude hold is active
    bool saturated = false;  // whether any axis hit its torque limit
};

class Controller {
public:
    Params params;

    // Reset state (on respawn / mode switch). Remembers attitude as the current attitude and starts in attitude hold.
    void reset(const Quat& attitude);
    // One control step. Call exactly once per engine physics step.
    Output step(const Input& in);
    // One 6DoF step (rotation + translation). Call exactly once per engine physics step.
    Output step6(const Input6& in);

    bool holding() const { return holding_; }

private:
    Quat hold_att_{};
    bool holding_ = false;
    bool waiting_to_hold_ = false;
    Vec3 integ_{};
    Vec3 cmd_filt_{};
    Vec3 prev_cmd_{};
    bool initialized_ = false;
};

}  // namespace fbw
