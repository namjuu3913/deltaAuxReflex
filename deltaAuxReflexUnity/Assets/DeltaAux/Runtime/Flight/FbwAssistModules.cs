using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// FBW assist modules — each independent, taking only a weight (0..1). Called in order by FbwModeController.
    ///   command stage (before FBW): CruiseAssist (level · altitude · speed · TFR) → AI override → AutoGcas (command trimming · nose avoidance)
    ///   force stage   (after FBW):  AntiGravity → AeroAlignment → AutoGcas (forced evade thrust) → AI evade thrust
    /// Axis convention is the same semantic one as PilotCommand: translate (sway, heave, surge), rotate (pitch +nose up, yaw +right, roll +right).
    /// </summary>
    public static class FbwMath
    {
        public static Vector3 Clamp1(Vector3 v) =>
            new Vector3(Mathf.Clamp(v.x, -1f, 1f), Mathf.Clamp(v.y, -1f, 1f), Mathf.Clamp(v.z, -1f, 1f));

        /// <summary>Rotation command turning the nose toward a world direction (pitch, yaw, 0).</summary>
        public static Vector3 AlignRates(Transform tf, Vector3 worldDir, float gain)
        {
            if (worldDir.sqrMagnitude < 1e-6f) return Vector3.zero;
            Vector3 d = tf.InverseTransformDirection(worldDir.normalized);
            float yaw = Mathf.Atan2(d.x, d.z);
            float pitch = Mathf.Atan2(d.y, Mathf.Sqrt(d.x * d.x + d.z * d.z));
            return Clamp1(new Vector3(pitch * gain, yaw * gain, 0f));
        }

        /// <summary>Moves only the axes the pilot is not using toward value by w (pilot first).</summary>
        public static Vector3 BlendFree(Vector3 cur, Vector3 value, Vector3 pilot, float w, float deadzone)
        {
            for (int i = 0; i < 3; i++)
                if (Mathf.Abs(pilot[i]) <= deadzone) cur[i] = Mathf.Lerp(cur[i], value[i], w);
            return cur;
        }
    }

    /// <summary>Gravity compensation: applied gravity = Physics.gravity × (1 − compensation). Rigidbody.useGravity stays off and it is applied here directly.</summary>
    public static class AntiGravity
    {
        public static void Apply(Rigidbody body, float antiGravity)
        {
            float k = 1f - Mathf.Clamp01(antiGravity);
            if (k > 1e-4f) body.AddForce(Physics.gravity * k, ForceMode.Acceleration);
        }
    }

    /// <summary>Aero alignment (Cruise): turns the velocity vector toward the nose — speed is kept, sideways · vertical slip disappears, like a fighter jet.</summary>
    public static class AeroAlignment
    {
        /// <param name="maxAccel">Max acceleration bending the velocity vector (m/s², maneuver g limit)</param>
        public static void Apply(Rigidbody body, Transform tf, float rate, float minSpeed, float dt, float maxAccel = float.PositiveInfinity)
        {
            if (rate <= 1e-3f) return;
            Vector3 v = body.linearVelocity;
            float speed = v.magnitude;
            if (speed < minSpeed) return;
            Vector3 fwd = tf.forward;
            float along = Vector3.Dot(v, fwd) / speed;
            if (along <= 0f) return;   // no alignment while sliding backwards
            float k = (1f - Mathf.Exp(-rate * dt)) * Mathf.Clamp01(along * 2f);
            body.AddForce(Vector3.ClampMagnitude((fwd * speed - v) * k, maxAccel * dt), ForceMode.VelocityChange);
        }
    }

    /// <summary>
    /// Auto-GCAS: casts a ship-sized sphere along the velocity and nose directions to detect imminent terrain · obstacle (World layer) collisions.
    ///   danger = max(time-to-impact based, distance based) → 0..1
    ///   ① command trimming: reduces translation commands toward the obstacle and pushes back
    ///   ② forced evade thrust: accelerates away from the obstacle + removes velocity toward it (a safety channel the pilot cannot override)
    ///   ③ nose avoidance (weight gcasRotate): pulls the nose up along the obstacle surface — for when velocity follows the nose, as in cruise
    /// </summary>
    public sealed class AutoGcas
    {
        public float Danger { get; private set; }
        public float Distance { get; private set; } = float.PositiveInfinity;
        /// <summary>Estimated time to impact (s, ∞ if not approaching).</summary>
        public float TimeToImpact { get; private set; } = float.PositiveInfinity;
        /// <summary>Outward direction from the obstacle surface (world).</summary>
        public Vector3 Normal { get; private set; }
        /// <summary>Detected obstacle point (world) — only meaningful when Active.</summary>
        public Vector3 Point { get; private set; }
        public bool Active => Danger > 0f;

        public void Clear()
        {
            Danger = 0f;
            Distance = TimeToImpact = float.PositiveInfinity;
        }

        /// <param name="commandWorld">Translation command (world direction) — probe direction when slow</param>
        public void Sense(Rigidbody body, Transform tf, Vector3 commandWorld, FbwSharedSettings s, int mask)
        {
            Clear();
            Vector3 v = body.linearVelocity;
            float speed = v.magnitude;
            Vector3 pos = body.position;
            float reach = Mathf.Max(speed * s.gcasLookahead, Mathf.Max(s.gcasMinDistance, s.gcasStandoff * 2.6f));

            Vector3 moveDir;
            if (speed >= s.gcasMinSpeed) moveDir = v / speed;
            else
            {
                // when slow: the direction the pilot · AI is pushing (in case they keep pushing while touching a wall)
                Vector3 push = commandWorld;
                moveDir = push.magnitude >= 0.1f ? push.normalized : Vector3.zero;
            }
            bool moving = speed >= s.gcasMinSpeed;
            if (moveDir != Vector3.zero) Probe(pos, moveDir, reach, v, s, mask, moving);
            // nose direction (only when different from velocity — catches the nose pointing at terrain ahead of time)
            Vector3 fwd = tf.forward;
            if (moveDir == Vector3.zero || Vector3.Dot(fwd, moveDir) < 0.97f)
                Probe(pos, fwd, Mathf.Max(s.gcasMinDistance, s.gcasStandoff * 2.6f), v, s, mask, moving);
        }

        /// <param name="moving">While moving, surfaces not being approached (parallel · receding) aren't treated as dangerous by distance alone — avoids interference when flying alongside a canyon wall</param>
        void Probe(Vector3 pos, Vector3 dir, float reach, Vector3 v, FbwSharedSettings s, int mask, bool moving)
        {
            if (!Physics.SphereCast(pos, s.gcasProbeRadius, dir, out var hit, reach, mask, QueryTriggerInteraction.Ignore))
                return;
            Vector3 n = hit.normal.normalized;
            if (Vector3.Dot(n, dir) > 0f) n = -dir;
            float closing = -Vector3.Dot(v, n);   // speed approaching the surface
            float byTime = closing > 0.1f ? Mathf.Clamp01(1f - hit.distance / closing / s.gcasLookahead) : 0f;
            float byDist = Mathf.Clamp01(1f - (hit.distance + s.gcasProbeRadius) / (s.gcasStandoff * 2.6f));
            if (moving && closing <= 0.5f) byDist = 0f;
            float danger = Mathf.SmoothStep(0f, 1f, Mathf.Max(byTime, byDist));
            if (danger <= Danger) return;
            Danger = danger;
            Distance = hit.distance;
            Normal = n;
            Point = hit.point;
            TimeToImpact = closing > 0.1f ? hit.distance / closing : float.PositiveInfinity;
        }

        /// <summary>① Reduces the obstacle-ward component of the translation command and pushes back the other way.</summary>
        /// <param name="frame">Reference rotation of the translation command (the ship, or the horizontal heading in Normal)</param>
        public Vector3 ShapeTranslate(Vector3 t, Quaternion frame, float weight)
        {
            float d = Danger * weight;
            if (d <= 0f) return t;
            Vector3 nb = Quaternion.Inverse(frame) * Normal;
            for (int i = 0; i < 3; i++)
            {
                float into = -nb[i] * Mathf.Sign(t[i]);   // > 0 means a command pushing toward the obstacle
                if (t[i] != 0f && into > 0f) t[i] *= 1f - d * Mathf.Clamp01(into);
            }
            return FbwMath.Clamp1(t + nb * d);
        }

        /// <summary>③ Turns the nose outward along the obstacle surface (overrides pilot input — GCAS).</summary>
        public Vector3 ShapeRotate(Vector3 r, Transform tf, float weight, float gain)
        {
            float d = Danger * weight;
            if (d <= 0f) return r;
            Vector3 fwd = tf.forward;
            Vector3 want = fwd - Normal * Mathf.Min(Vector3.Dot(fwd, Normal), 0f) + Normal * (0.3f + d);
            Vector3 a = FbwMath.AlignRates(tf, want, gain);
            return new Vector3(Mathf.Lerp(r.x, a.x, d), Mathf.Lerp(r.y, a.y, d), r.z);
        }

        /// <summary>② Forced evade acceleration (m/s², world).</summary>
        public Vector3 AvoidAccel(Vector3 velocity, FbwSharedSettings s, float weight)
        {
            float d = Danger * weight;
            if (d <= 0f) return Vector3.zero;
            float closing = Mathf.Max(-Vector3.Dot(velocity, Normal), 0f);
            float a = Mathf.Min(d * s.gcasMaxAccel + closing * s.gcasBrakeGain * d, s.gcasMaxAccel * 2f);
            return Normal * a;
        }

        /// <summary>Whether accelerating in this world direction heads toward an obstacle (blocks boost · charges).</summary>
        public bool IsBlocking(Vector3 worldDir) =>
            Danger > 0.3f && Vector3.Dot(worldDir.normalized, -Normal) > 0.3f;
    }

    /// <summary>
    /// Cruise assist (Cruise L2 · L3): assists only the axes with input released (pilot first).
    ///   auto level     — wings level when there is no roll input
    ///   altitude hold  — remembers the altitude when vertical (climb · pitch) input is released. Uses pitch if fast with aero alignment on, otherwise vertical thrust
    ///   cruise speed hold — remembers the speed when forward input is released (adds thrust to cover drag)
    ///   throttle       — if throttleSpeed (≥0) is given that speed is the target: cruiseSpeedHold 0 = only the output that covers drag (open loop, fighter throttle),
    ///                    1 = closed loop to the target speed. Always applies regardless of pilot forward input (the throttle itself is a pilot command)
    ///   terrain following (TFR) — altitude reference becomes height above ground (keeps the AGL remembered when flying low) + looks at terrain ahead and never goes below the minimum altitude
    /// </summary>
    public sealed class CruiseAssist
    {
        public bool HoldingAltitude { get; private set; }
        public float AltitudeTarget { get; private set; }
        public float AglHold { get; private set; } = -1f;
        public bool HoldingSpeed { get; private set; }
        public float SpeedHold { get; private set; }

        float altHold, vertIdle, surgeIdle, rollIdle;

        public void Reset()
        {
            HoldingAltitude = HoldingSpeed = false;
            AglHold = -1f;
            vertIdle = surgeIdle = rollIdle = 0f;
        }

        /// <param name="thrustPos">Max thrust in + direction (sway, heave, surge, N)</param>
        /// <param name="thrustNeg">Max thrust in − direction (N)</param>
        public void Apply(ref Vector3 trans, ref Vector3 rot, Vector3 pilotT, Vector3 pilotR, Rigidbody body, Transform tf,
                          in FbwProfile p, FbwSharedSettings s, Vector3 thrustPos, Vector3 thrustNeg, float linDrag, float dt,
                          float throttleSpeed = -1f, float throttleWeight = 0f)
        {
            float dz = s.pilotDeadzone;
            float m = body.mass;
            Vector3 v = body.linearVelocity;
            float speed = v.magnitude;

            float bank = Mathf.Atan2(tf.right.y, tf.up.y);   // + = right wing up → roll right (+)
            float bankDeg = Mathf.Abs(bank) * Mathf.Rad2Deg;
            float pathDeg = speed > 1f ? Mathf.Asin(Mathf.Clamp(v.y / speed, -1f, 1f)) * Mathf.Rad2Deg : 0f;

            // ── Auto level: only once holdCaptureDelay has passed since roll was released and the wings are nearly level (deliberate banked turns stay) ──
            rollIdle = Mathf.Abs(pilotR.z) <= dz && Mathf.Abs(pilotR.x) <= dz ? rollIdle + dt : 0f;
            if (p.autoLevel > 0.001f && rollIdle >= s.holdCaptureDelay && bankDeg <= s.autoLevelMaxBankDeg)
                rot.z = Mathf.Lerp(rot.z, Mathf.Clamp(bank * s.autoLevelGain, -1f, 1f), p.autoLevel);

            // ── Altitude hold · terrain following ──
            float vw = Mathf.Max(p.altitudeHold, p.terrainFollow);
            bool vertPilot = Mathf.Abs(pilotT.y) > dz || Mathf.Abs(pilotR.x) > dz;
            if (vw <= 0.001f || vertPilot)
            {
                vertIdle = 0f;
                HoldingAltitude = false;
                AglHold = -1f;
            }
            else
            {
                vertIdle += dt;
                float y = body.position.y;
                float? agl = GroundProbe.AltitudeAgl(body.position);
                // capture altitude only when released in nearly level flight (while turning · climbing · descending the flight path is kept as-is)
                if (!HoldingAltitude && vertIdle >= s.holdCaptureDelay
                    && bankDeg <= s.altHoldMaxBankDeg && Mathf.Abs(pathDeg) <= s.altHoldMaxPathDeg)
                {
                    HoldingAltitude = true;
                    altHold = y;
                    AglHold = agl.HasValue && agl.Value <= s.tfrMaxClearance ? Mathf.Max(agl.Value, s.tfrMinClearance) : -1f;
                }
                if (HoldingAltitude)
                {
                    float target = altHold;
                    if (p.terrainFollow > 0.001f && agl.HasValue)
                    {
                        float ground = GroundAhead(body.position, v, agl.Value, s);
                        if (AglHold > 0f) target = Mathf.Lerp(target, ground + AglHold, p.terrainFollow);
                        target = Mathf.Lerp(target, Mathf.Max(target, ground + s.tfrMinClearance), p.terrainFollow);   // minimum altitude
                    }
                    AltitudeTarget = target;
                    float vzWant = Mathf.Clamp((target - y) * s.altitudeGain, -s.maxClimbRate, s.maxClimbRate);

                    // fast with aero alignment → via pitch (flight path angle), otherwise via vertical thrust
                    float pitchShare = Mathf.Clamp01(p.aeroAlignment / 2f) * Mathf.Clamp01((speed - s.aeroMinSpeed) / 15f);
                    if (pitchShare > 0f)
                    {
                        float maxGamma = s.maxFlightPathDeg * Mathf.Deg2Rad;
                        float gammaWant = Mathf.Asin(Mathf.Clamp(vzWant / Mathf.Max(speed, 1f), -Mathf.Sin(maxGamma), Mathf.Sin(maxGamma)));
                        float noseUp = Mathf.Asin(Mathf.Clamp(tf.forward.y, -1f, 1f));
                        float cmd = Mathf.Clamp((gammaWant - noseUp) * s.pitchGain, -1f, 1f) * Mathf.Clamp01(tf.up.y);
                        rot.x = Mathf.Lerp(rot.x, cmd, vw * pitchShare);
                    }
                    if (pitchShare < 1f)
                    {
                        float az = (vzWant - v.y) * s.climbRateGain;              // world upward acceleration (m/s²)
                        Vector3 f = tf.InverseTransformDirection(Vector3.up) * (az * m);
                        float heave = f.y / Mathf.Max(f.y >= 0f ? thrustPos.y : thrustNeg.y, 1e-3f);
                        trans.y = Mathf.Lerp(trans.y, Mathf.Clamp(heave, -1f, 1f), vw * (1f - pitchShare));
                    }
                }
            }

            // ── Throttle (Cruise relative throttle) ──
            if (throttleSpeed >= 0f && throttleWeight > 0.001f)
            {
                surgeIdle = 0f;
                HoldingSpeed = true;
                SpeedHold = throttleSpeed;
                float vFwd = Vector3.Dot(v, tf.forward);
                float aOpen = linDrag * throttleSpeed;                                      // drag at that speed = thrust
                float aClosed = linDrag * vFwd + s.speedHoldGain * (throttleSpeed - vFwd);
                float a = Mathf.Lerp(aOpen, aClosed, p.cruiseSpeedHold);
                // limit only the actual acceleration/deceleration excluding drag compensation (thrust needed to hold high speed stays)
                float net = Mathf.Clamp(a - linDrag * vFwd, -s.cruiseMaxAccel, s.cruiseMaxAccel);
                a = linDrag * vFwd + net;
                float cmd = a * m / Mathf.Max(a >= 0f ? thrustPos.z : thrustNeg.z, 1e-3f);
                trans.z = Mathf.Lerp(trans.z, Mathf.Clamp(cmd, -1f, 1f), throttleWeight);
                // the blended final command also stays within the same acceleration limit — so leftover pilot forward input during mode blending
                // doesn't accelerate hard (with the larger thrust from the rising Cruise top speed floor)
                float tz = trans.z >= 0f ? thrustPos.z : thrustNeg.z;
                float netNow = trans.z * tz / m - linDrag * vFwd;
                float lim = s.cruiseMaxAccel;
                if (netNow > lim) trans.z = Mathf.Clamp((lim + linDrag * vFwd) * m / Mathf.Max(thrustPos.z, 1e-3f), -1f, 1f);
                else if (netNow < -lim)
                {
                    float want = -lim + linDrag * vFwd;   // required thrust acceleration (negative = reverse thrust)
                    trans.z = Mathf.Clamp(want * m / Mathf.Max(want >= 0f ? thrustPos.z : thrustNeg.z, 1e-3f), -1f, 1f);
                }
            }
            // ── Cruise speed hold ──
            else if (p.cruiseSpeedHold <= 0.001f || Mathf.Abs(pilotT.z) > dz)
            {
                surgeIdle = 0f;
                HoldingSpeed = false;
            }
            else
            {
                surgeIdle += dt;
                float vFwd = Vector3.Dot(v, tf.forward);
                if (!HoldingSpeed && surgeIdle >= s.holdCaptureDelay)
                {
                    HoldingSpeed = true;
                    SpeedHold = Mathf.Max(vFwd, 0f);
                }
                if (HoldingSpeed)
                {
                    float a = linDrag * vFwd + s.speedHoldGain * (SpeedHold - vFwd);   // drag compensation + error
                    float cmd = a * m / Mathf.Max(a >= 0f ? thrustPos.z : thrustNeg.z, 1e-3f);
                    trans.z = Mathf.Lerp(trans.z, Mathf.Clamp(cmd, -1f, 1f), p.cruiseSpeedHold);
                }
            }
        }

        /// <summary>Highest ground among the current position and the places ahead (m).</summary>
        static float GroundAhead(Vector3 pos, Vector3 v, float aglNow, FbwSharedSettings s)
        {
            float ground = pos.y - aglNow;
            Vector3 vh = new Vector3(v.x, 0f, v.z);
            if (s.tfrLookaheadTimes == null) return ground;
            foreach (float t in s.tfrLookaheadTimes)
            {
                Vector3 q = pos + vh * t;
                float? a = GroundProbe.AltitudeAgl(q);
                if (a.HasValue) ground = Mathf.Max(ground, q.y - a.Value);
            }
            return ground;
        }
    }
}
