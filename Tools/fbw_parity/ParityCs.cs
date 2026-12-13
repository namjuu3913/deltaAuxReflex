// Feeds the C# port FbwCore the same input sequence as parity_cpp.cpp and writes the output as CSV.
using System;
using DeltaAux.Flight.Fbw;

static class ParityCs
{
    static uint st = 12345u;
    static float rnd() { st = st * 1664525u + 1013904223u; return (float)(st >> 8) / 16777216.0f; }
    static float sym() => rnd() * 2f - 1f;

    static void Main()
    {
        var c = new FbwController();
        c.p.max_rate = new Vec3(3.42f, 3.49f, 4.14f);
        c.p.max_accel = new Vec3(30f, 26f, 45f);
        c.p.rate_kp = new Vec3(10f, 10f, 10f);
        c.p.attitude_kp = 3f;
        c.p.cmd_tau = 0.16f;
        c.p.hold_max_rate = 0.8f;
        c.p.hold_engage_rate = 0.08f;
        c.p.sas_lin_gain = 1.5f;
        c.p.thrust_pos = new Vec3(50f, 90f, 90f);
        var inp = new FbwInput { dt = 1f / 60f, inertia = new Vec3(1.3633f, 1.6667f, 0.3633f), mass = 1f };
        Vec3 stick = default, tr = default, w = default, v = default;
        var q = new Quat(0f, 0f, 0f, 1f);
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < 6000; ++i)
        {
            if (i % 30 == 0)
            {
                bool idle = rnd() < 0.35f;
                stick = idle ? default : new Vec3(sym(), sym(), sym());
                tr = rnd() < 0.5f ? default : new Vec3(sym(), sym(), sym());
            }
            w = new Vec3(w.x * 0.95f + sym() * 0.05f, w.y * 0.95f + sym() * 0.05f, w.z * 0.95f + sym() * 0.05f);
            v = new Vec3(v.x + sym(), v.y + sym(), v.z + sym());
            if (i % 500 == 250) w = new Vec3(0.01f, 0f, 0f);
            q = new Quat(q.x + sym() * 0.01f, q.y + sym() * 0.01f, q.z + sym() * 0.01f, q.w);
            float n = MathF.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
            q = new Quat(q.x / n, q.y / n, q.z / n, q.w / n);
            inp.stick = stick; inp.translate = tr; inp.omega_body = w; inp.vel_body = v; inp.attitude = q;
            var o = c.Step6(inp);
            sb.Append(string.Format(ci, "{0},{1:G6},{2:G6},{3:G6},{4:G6},{5:G6},{6:G6},{7},{8}\n", i,
                o.torque_body.x, o.torque_body.y, o.torque_body.z, o.force_body.x, o.force_body.y, o.force_body.z,
                o.holding ? 1 : 0, o.saturated ? 1 : 0));
        }
        Console.Write(sb.ToString());
    }
}
