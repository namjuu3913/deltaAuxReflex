// fly_by_wire.h — Godot adapter: wraps fbw::Controller (engine-independent core) for use from GDScript
//
//   var fbw := FlyByWire.new()
//   fbw.max_rate = Vector3(3.4, 3.5, 4.1)
//   var torque_body: Vector3 = fbw.step(delta, stick, omega_body, attitude_quat, inertia)
//   apply_torque(global_basis * torque_body)
//
// Coordinate conversion (world ↔ body) is done by the caller (player.gd). This class only converts types.
#pragma once

#include <godot_cpp/classes/ref_counted.hpp>
#include <godot_cpp/core/class_db.hpp>
#include <godot_cpp/variant/quaternion.hpp>
#include <godot_cpp/variant/vector3.hpp>

#include "fbw_core.h"

namespace godot {

class FlyByWire : public RefCounted {
    GDCLASS(FlyByWire, RefCounted)

public:
    void reset(const Quaternion &attitude);
    // dt, stick (x pitch, y yaw, z roll, -1..1), angular velocity (body frame), attitude (body→world), inertia (body frame) → torque (body frame)
    Vector3 step(double dt, const Vector3 &stick, const Vector3 &omega_body, const Quaternion &attitude,
                 const Vector3 &inertia);

    // 6DoF: the rotation inputs above + translation command (x sway, y heave, z surge, -1..1), linear velocity (body), mass → torque (returned), force (get_force_body)
    Vector3 step6(double dt, const Vector3 &stick, const Vector3 &translate, const Vector3 &omega_body,
                  const Vector3 &vel_body, const Quaternion &attitude, const Vector3 &inertia, double mass);
    Vector3 get_force_body() const { return to_g(last_.force_body); }

    bool is_holding() const { return last_.holding; }
    bool is_saturated() const { return last_.saturated; }
    Vector3 get_rate_command() const { return to_g(last_.rate_cmd); }
    Vector3 get_attitude_error() const { return to_g(last_.attitude_error); }

    // parameters (1:1 with fbw::Params)
    void set_max_rate(const Vector3 &v) { ctrl_.params.max_rate = to_f(v); }
    Vector3 get_max_rate() const { return to_g(ctrl_.params.max_rate); }
    void set_max_accel(const Vector3 &v) { ctrl_.params.max_accel = to_f(v); }
    Vector3 get_max_accel() const { return to_g(ctrl_.params.max_accel); }
    void set_rate_kp(const Vector3 &v) { ctrl_.params.rate_kp = to_f(v); }
    Vector3 get_rate_kp() const { return to_g(ctrl_.params.rate_kp); }
    void set_rate_ki(const Vector3 &v) { ctrl_.params.rate_ki = to_f(v); }
    Vector3 get_rate_ki() const { return to_g(ctrl_.params.rate_ki); }
    void set_rate_ff(double v) { ctrl_.params.rate_ff = float(v); }
    double get_rate_ff() const { return ctrl_.params.rate_ff; }
    void set_attitude_kp(double v) { ctrl_.params.attitude_kp = float(v); }
    double get_attitude_kp() const { return ctrl_.params.attitude_kp; }
    void set_hold_max_rate(double v) { ctrl_.params.hold_max_rate = float(v); }
    double get_hold_max_rate() const { return ctrl_.params.hold_max_rate; }
    void set_hold_engage_rate(double v) { ctrl_.params.hold_engage_rate = float(v); }
    double get_hold_engage_rate() const { return ctrl_.params.hold_engage_rate; }
    void set_recapture_angle(double v) { ctrl_.params.recapture_angle = float(v); }
    double get_recapture_angle() const { return ctrl_.params.recapture_angle; }
    void set_stick_deadzone(double v) { ctrl_.params.stick_deadzone = float(v); }
    double get_stick_deadzone() const { return ctrl_.params.stick_deadzone; }
    void set_cmd_tau(double v) { ctrl_.params.cmd_tau = float(v); }
    double get_cmd_tau() const { return ctrl_.params.cmd_tau; }
    void set_authority(double v) { ctrl_.params.authority = float(v); }
    double get_authority() const { return ctrl_.params.authority; }
    void set_thrust_pos(const Vector3 &v) { ctrl_.params.thrust_pos = to_f(v); }
    Vector3 get_thrust_pos() const { return to_g(ctrl_.params.thrust_pos); }
    void set_thrust_neg(const Vector3 &v) { ctrl_.params.thrust_neg = to_f(v); }
    Vector3 get_thrust_neg() const { return to_g(ctrl_.params.thrust_neg); }
    void set_lin_drag(double v) { ctrl_.params.lin_drag = float(v); }
    double get_lin_drag() const { return ctrl_.params.lin_drag; }
    void set_sas_lin_gain(double v) { ctrl_.params.sas_lin_gain = float(v); }
    double get_sas_lin_gain() const { return ctrl_.params.sas_lin_gain; }
    void set_sas_damping_ratio(double v) { ctrl_.params.sas_damping_ratio = float(v); }
    double get_sas_damping_ratio() const { return ctrl_.params.sas_damping_ratio; }

protected:
    static void _bind_methods();

private:
    static fbw::Vec3 to_f(const Vector3 &v) { return {float(v.x), float(v.y), float(v.z)}; }
    static Vector3 to_g(const fbw::Vec3 &v) { return Vector3(v.x, v.y, v.z); }

    fbw::Controller ctrl_;
    fbw::Output last_;
};

}  // namespace godot
