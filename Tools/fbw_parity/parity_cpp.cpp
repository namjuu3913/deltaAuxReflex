// Feeds the original C++ fbw_core a deterministic input sequence and writes the output as CSV. Same sequence as ParityCs.cs.
#include "../../godotextension/fbw_core/fbw_core.h"
#include <cstdio>
#include <cstdint>
#include <cmath>

static uint32_t st = 12345u;
static float rnd() { st = st * 1664525u + 1013904223u; return float(st >> 8) / 16777216.0f; }   // 0..1
static float sym() { return rnd() * 2.f - 1.f; }

int main() {
    fbw::Controller c;
    c.params.max_rate = {3.42f, 3.49f, 4.14f};
    c.params.max_accel = {30.f, 26.f, 45.f};
    c.params.rate_kp = {10.f, 10.f, 10.f};
    c.params.attitude_kp = 3.f;
    c.params.cmd_tau = 0.16f;
    c.params.hold_max_rate = 0.8f;
    c.params.hold_engage_rate = 0.08f;
    c.params.sas_lin_gain = 1.5f;
    c.params.thrust_pos = {50.f, 90.f, 90.f};
    fbw::Input6 in;
    in.dt = 1.f / 60.f; in.inertia = {1.3633f, 1.6667f, 0.3633f}; in.mass = 1.f;
    fbw::Vec3 stick{}, tr{}, w{}, v{};
    fbw::Quat q{0.f, 0.f, 0.f, 1.f};
    for (int i = 0; i < 6000; ++i) {
        if (i % 30 == 0) {
            bool idle = rnd() < 0.35f;
            stick = idle ? fbw::Vec3{} : fbw::Vec3{sym(), sym(), sym()};
            tr = rnd() < 0.5f ? fbw::Vec3{} : fbw::Vec3{sym(), sym(), sym()};
        }
        w = {w.x * 0.95f + sym() * 0.05f, w.y * 0.95f + sym() * 0.05f, w.z * 0.95f + sym() * 0.05f};
        v = {v.x + sym(), v.y + sym(), v.z + sym()};
        if (i % 500 == 250) w = {0.01f, 0.f, 0.f};
        q = {q.x + sym() * 0.01f, q.y + sym() * 0.01f, q.z + sym() * 0.01f, q.w};
        float n = std::sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
        q = {q.x / n, q.y / n, q.z / n, q.w / n};
        in.stick = stick; in.translate = tr; in.omega_body = w; in.vel_body = v; in.attitude = q;
        fbw::Output o = c.step6(in);
        std::printf("%d,%.6g,%.6g,%.6g,%.6g,%.6g,%.6g,%d,%d\n", i, o.torque_body.x, o.torque_body.y, o.torque_body.z,
                    o.force_body.x, o.force_body.y, o.force_body.z, o.holding ? 1 : 0, o.saturated ? 1 : 0);
    }
    return 0;
}
