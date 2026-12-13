#include "fly_by_wire.h"

using namespace godot;

void FlyByWire::reset(const Quaternion &q) {
    ctrl_.reset({float(q.x), float(q.y), float(q.z), float(q.w)});
    last_ = {};
}

Vector3 FlyByWire::step(double dt, const Vector3 &stick, const Vector3 &omega_body, const Quaternion &q,
                        const Vector3 &inertia) {
    fbw::Input in;
    in.dt = float(dt);
    in.stick = to_f(stick);
    in.omega_body = to_f(omega_body);
    in.attitude = {float(q.x), float(q.y), float(q.z), float(q.w)};
    in.inertia = to_f(inertia);
    last_ = ctrl_.step(in);
    return to_g(last_.torque_body);
}

Vector3 FlyByWire::step6(double dt, const Vector3 &stick, const Vector3 &translate, const Vector3 &omega_body,
                         const Vector3 &vel_body, const Quaternion &q, const Vector3 &inertia, double mass) {
    fbw::Input6 in;
    in.dt = float(dt);
    in.stick = to_f(stick);
    in.translate = to_f(translate);
    in.omega_body = to_f(omega_body);
    in.vel_body = to_f(vel_body);
    in.attitude = {float(q.x), float(q.y), float(q.z), float(q.w)};
    in.inertia = to_f(inertia);
    in.mass = float(mass);
    last_ = ctrl_.step6(in);
    return to_g(last_.torque_body);
}

void FlyByWire::_bind_methods() {
    ClassDB::bind_method(D_METHOD("reset", "attitude"), &FlyByWire::reset);
    ClassDB::bind_method(D_METHOD("step", "dt", "stick", "omega_body", "attitude", "inertia"), &FlyByWire::step);
    ClassDB::bind_method(D_METHOD("step6", "dt", "stick", "translate", "omega_body", "vel_body", "attitude",
                                  "inertia", "mass"), &FlyByWire::step6);
    ClassDB::bind_method(D_METHOD("get_force_body"), &FlyByWire::get_force_body);
    ClassDB::bind_method(D_METHOD("is_holding"), &FlyByWire::is_holding);
    ClassDB::bind_method(D_METHOD("is_saturated"), &FlyByWire::is_saturated);
    ClassDB::bind_method(D_METHOD("get_rate_command"), &FlyByWire::get_rate_command);
    ClassDB::bind_method(D_METHOD("get_attitude_error"), &FlyByWire::get_attitude_error);

#define FBW_PROP(type, name)                                                                  \
    ClassDB::bind_method(D_METHOD("set_" #name, "value"), &FlyByWire::set_##name);           \
    ClassDB::bind_method(D_METHOD("get_" #name), &FlyByWire::get_##name);                    \
    ADD_PROPERTY(PropertyInfo(Variant::type, #name), "set_" #name, "get_" #name);

    FBW_PROP(VECTOR3, max_rate)
    FBW_PROP(VECTOR3, max_accel)
    FBW_PROP(VECTOR3, rate_kp)
    FBW_PROP(VECTOR3, rate_ki)
    FBW_PROP(FLOAT, rate_ff)
    FBW_PROP(FLOAT, attitude_kp)
    FBW_PROP(FLOAT, hold_max_rate)
    FBW_PROP(FLOAT, hold_engage_rate)
    FBW_PROP(FLOAT, recapture_angle)
    FBW_PROP(FLOAT, stick_deadzone)
    FBW_PROP(FLOAT, cmd_tau)
    FBW_PROP(FLOAT, authority)
    FBW_PROP(VECTOR3, thrust_pos)
    FBW_PROP(VECTOR3, thrust_neg)
    FBW_PROP(FLOAT, lin_drag)
    FBW_PROP(FLOAT, sas_lin_gain)
    FBW_PROP(FLOAT, sas_damping_ratio)
#undef FBW_PROP
}
