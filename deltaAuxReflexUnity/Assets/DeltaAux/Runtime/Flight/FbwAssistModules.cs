using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// FBW 보조 모듈들 — 각자 독립, 가중치(0..1)만 받아 동작. FbwModeController가 순서대로 부른다.
    ///   명령 단계 (FBW 앞):  CruiseAssist(수평 · 고도 · 속도 · TFR) → AI 오버라이드 → AutoGcas(명령 정리 · 기수 회피)
    ///   힘 단계   (FBW 뒤):  AntiGravity → AeroAlignment → AutoGcas(강제 회피 추력) → AI 회피 추력
    /// 축 규약은 PilotCommand와 같은 의미 기준: translate (sway, heave, surge), rotate (pitch +기수 올림, yaw +우, roll +우).
    /// </summary>
    public static class FbwMath
    {
        public static Vector3 Clamp1(Vector3 v) =>
            new Vector3(Mathf.Clamp(v.x, -1f, 1f), Mathf.Clamp(v.y, -1f, 1f), Mathf.Clamp(v.z, -1f, 1f));

        /// <summary>월드 방향으로 기수를 돌리는 회전 명령 (pitch, yaw, 0).</summary>
        public static Vector3 AlignRates(Transform tf, Vector3 worldDir, float gain)
        {
            if (worldDir.sqrMagnitude < 1e-6f) return Vector3.zero;
            Vector3 d = tf.InverseTransformDirection(worldDir.normalized);
            float yaw = Mathf.Atan2(d.x, d.z);
            float pitch = Mathf.Atan2(d.y, Mathf.Sqrt(d.x * d.x + d.z * d.z));
            return Clamp1(new Vector3(pitch * gain, yaw * gain, 0f));
        }

        /// <summary>조종사가 조작 중이 아닌 축만 value 쪽으로 w만큼 (조종사 우선).</summary>
        public static Vector3 BlendFree(Vector3 cur, Vector3 value, Vector3 pilot, float w, float deadzone)
        {
            for (int i = 0; i < 3; i++)
                if (Mathf.Abs(pilot[i]) <= deadzone) cur[i] = Mathf.Lerp(cur[i], value[i], w);
            return cur;
        }
    }

    /// <summary>중력 상쇄: 받는 중력 = Physics.gravity × (1 − 상쇄). Rigidbody.useGravity는 끈 채로 여기서 직접 건다.</summary>
    public static class AntiGravity
    {
        public static void Apply(Rigidbody body, float antiGravity)
        {
            float k = 1f - Mathf.Clamp01(antiGravity);
            if (k > 1e-4f) body.AddForce(Physics.gravity * k, ForceMode.Acceleration);
        }
    }

    /// <summary>공력 정렬 (Cruise): 속도 벡터를 기수 방향으로 돌림 — 속력은 유지, 옆 · 위아래 미끄러짐이 사라져 전투기처럼.</summary>
    public static class AeroAlignment
    {
        /// <param name="maxAccel">속도 벡터를 꺾는 최대 가속도 (m/s², 기동 한계 g)</param>
        public static void Apply(Rigidbody body, Transform tf, float rate, float minSpeed, float dt, float maxAccel = float.PositiveInfinity)
        {
            if (rate <= 1e-3f) return;
            Vector3 v = body.linearVelocity;
            float speed = v.magnitude;
            if (speed < minSpeed) return;
            Vector3 fwd = tf.forward;
            float along = Vector3.Dot(v, fwd) / speed;
            if (along <= 0f) return;   // 뒤로 미끄러지는 중엔 정렬하지 않음
            float k = (1f - Mathf.Exp(-rate * dt)) * Mathf.Clamp01(along * 2f);
            body.AddForce(Vector3.ClampMagnitude((fwd * speed - v) * k, maxAccel * dt), ForceMode.VelocityChange);
        }
    }

    /// <summary>
    /// Auto-GCAS: 속도 방향과 기수 방향으로 기체 크기 구를 쏴서 지형 · 장애물(World 레이어) 충돌 임박을 감지.
    ///   위험도 = max(충돌까지 시간 기준, 거리 기준) → 0..1
    ///   ① 명령 정리: 장애물 쪽 이동 명령을 줄이고 반대로 밀어냄
    ///   ② 강제 회피 추력: 장애물 반대 방향 가속 + 장애물 쪽 속도 제거 (조종사가 막을 수 없는 안전 채널)
    ///   ③ 기수 회피 (가중치 gcasRotate): 기수를 장애물 면을 따라 위로 — 순항처럼 속도가 기수를 따라갈 때
    /// </summary>
    public sealed class AutoGcas
    {
        public float Danger { get; private set; }
        public float Distance { get; private set; } = float.PositiveInfinity;
        /// <summary>충돌까지 예상 시간 (s, 다가가지 않으면 ∞).</summary>
        public float TimeToImpact { get; private set; } = float.PositiveInfinity;
        /// <summary>장애물 면에서 바깥쪽 (월드).</summary>
        public Vector3 Normal { get; private set; }
        /// <summary>감지한 장애물 지점 (월드) — Active일 때만 의미 있음.</summary>
        public Vector3 Point { get; private set; }
        public bool Active => Danger > 0f;

        public void Clear()
        {
            Danger = 0f;
            Distance = TimeToImpact = float.PositiveInfinity;
        }

        /// <param name="commandWorld">이동 명령 (월드 방향) — 느릴 때 감지 방향</param>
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
                // 느릴 때: 조종사 · AI가 미는 방향 (벽에 붙어서도 계속 미는 경우)
                Vector3 push = commandWorld;
                moveDir = push.magnitude >= 0.1f ? push.normalized : Vector3.zero;
            }
            bool moving = speed >= s.gcasMinSpeed;
            if (moveDir != Vector3.zero) Probe(pos, moveDir, reach, v, s, mask, moving);
            // 기수 방향 (속도와 다를 때만 — 기수가 지형으로 향하는 것도 미리)
            Vector3 fwd = tf.forward;
            if (moveDir == Vector3.zero || Vector3.Dot(fwd, moveDir) < 0.97f)
                Probe(pos, fwd, Mathf.Max(s.gcasMinDistance, s.gcasStandoff * 2.6f), v, s, mask, moving);
        }

        /// <param name="moving">움직이는 중이면 다가가지 않는 면(평행 · 멀어짐)은 거리만으로 위험 취급하지 않음 — 협곡 벽 옆을 나란히 날 때 간섭 방지</param>
        void Probe(Vector3 pos, Vector3 dir, float reach, Vector3 v, FbwSharedSettings s, int mask, bool moving)
        {
            if (!Physics.SphereCast(pos, s.gcasProbeRadius, dir, out var hit, reach, mask, QueryTriggerInteraction.Ignore))
                return;
            Vector3 n = hit.normal.normalized;
            if (Vector3.Dot(n, dir) > 0f) n = -dir;
            float closing = -Vector3.Dot(v, n);   // 면 쪽으로 다가가는 속도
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

        /// <summary>① 이동 명령에서 장애물 쪽 성분을 줄이고 반대쪽으로 밀어냄.</summary>
        /// <param name="frame">이동 명령의 기준 회전 (기체 또는 Normal의 수평 헤딩)</param>
        public Vector3 ShapeTranslate(Vector3 t, Quaternion frame, float weight)
        {
            float d = Danger * weight;
            if (d <= 0f) return t;
            Vector3 nb = Quaternion.Inverse(frame) * Normal;
            for (int i = 0; i < 3; i++)
            {
                float into = -nb[i] * Mathf.Sign(t[i]);   // > 0 이면 장애물 쪽으로 미는 명령
                if (t[i] != 0f && into > 0f) t[i] *= 1f - d * Mathf.Clamp01(into);
            }
            return FbwMath.Clamp1(t + nb * d);
        }

        /// <summary>③ 기수를 장애물 면을 따라 바깥쪽으로 (조종사 입력보다 우선 — GCAS).</summary>
        public Vector3 ShapeRotate(Vector3 r, Transform tf, float weight, float gain)
        {
            float d = Danger * weight;
            if (d <= 0f) return r;
            Vector3 fwd = tf.forward;
            Vector3 want = fwd - Normal * Mathf.Min(Vector3.Dot(fwd, Normal), 0f) + Normal * (0.3f + d);
            Vector3 a = FbwMath.AlignRates(tf, want, gain);
            return new Vector3(Mathf.Lerp(r.x, a.x, d), Mathf.Lerp(r.y, a.y, d), r.z);
        }

        /// <summary>② 강제 회피 가속도 (m/s², 월드).</summary>
        public Vector3 AvoidAccel(Vector3 velocity, FbwSharedSettings s, float weight)
        {
            float d = Danger * weight;
            if (d <= 0f) return Vector3.zero;
            float closing = Mathf.Max(-Vector3.Dot(velocity, Normal), 0f);
            float a = Mathf.Min(d * s.gcasMaxAccel + closing * s.gcasBrakeGain * d, s.gcasMaxAccel * 2f);
            return Normal * a;
        }

        /// <summary>이 월드 방향으로 가속하면 장애물 쪽인가 (부스트 · 돌진 차단).</summary>
        public bool IsBlocking(Vector3 worldDir) =>
            Danger > 0.3f && Vector3.Dot(worldDir.normalized, -Normal) > 0.3f;
    }

    /// <summary>
    /// 순항 보조 (Cruise L2 · L3): 입력을 뗀 축만 보조 (조종사 우선).
    ///   자동 수평 유지 — 롤 입력이 없으면 날개 수평
    ///   고도 유지     — 수직(상승 · 피치) 입력을 떼면 그 고도를 기억. 속도가 빠르고 공력 정렬이 켜져 있으면 피치로, 아니면 상하 추력으로
    ///   순항 속도 유지 — 전진 입력을 떼면 그 속도를 기억 (항력만큼 추력 보충)
    ///   쓰로틀        — throttleSpeed(≥0)가 오면 그 속도가 목표: cruiseSpeedHold 0 = 항력만큼만 내는 출력(개루프, 전투기 쓰로틀),
    ///                   1 = 목표 속도까지 폐루프. 조종사 전진 입력과 무관하게 항상 (쓰로틀 자체가 조종사 명령)
    ///   지형 추적(TFR) — 고도 기준을 지면 위 고도로 (낮게 날 때 기억한 AGL 유지) + 앞쪽 지형을 미리 보고 최소 고도 아래로 안 내려감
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

        /// <param name="thrustPos">+방향 최대 추력 (sway, heave, surge, N)</param>
        /// <param name="thrustNeg">−방향 최대 추력 (N)</param>
        public void Apply(ref Vector3 trans, ref Vector3 rot, Vector3 pilotT, Vector3 pilotR, Rigidbody body, Transform tf,
                          in FbwProfile p, FbwSharedSettings s, Vector3 thrustPos, Vector3 thrustNeg, float linDrag, float dt,
                          float throttleSpeed = -1f, float throttleWeight = 0f)
        {
            float dz = s.pilotDeadzone;
            float m = body.mass;
            Vector3 v = body.linearVelocity;
            float speed = v.magnitude;

            float bank = Mathf.Atan2(tf.right.y, tf.up.y);   // + = 오른쪽 날개가 올라감 → 우롤(+)로
            float bankDeg = Mathf.Abs(bank) * Mathf.Rad2Deg;
            float pathDeg = speed > 1f ? Mathf.Asin(Mathf.Clamp(v.y / speed, -1f, 1f)) * Mathf.Rad2Deg : 0f;

            // ── 자동 수평 유지: 롤을 뗀 지 holdCaptureDelay 지났고 거의 수평일 때만 (일부러 기울인 선회는 그대로) ──
            rollIdle = Mathf.Abs(pilotR.z) <= dz && Mathf.Abs(pilotR.x) <= dz ? rollIdle + dt : 0f;
            if (p.autoLevel > 0.001f && rollIdle >= s.holdCaptureDelay && bankDeg <= s.autoLevelMaxBankDeg)
                rot.z = Mathf.Lerp(rot.z, Mathf.Clamp(bank * s.autoLevelGain, -1f, 1f), p.autoLevel);

            // ── 고도 유지 · 지형 추적 ──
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
                // 거의 수평 비행으로 손을 뗐을 때만 고도를 잡음 (선회 · 상승 · 강하 중이면 그 비행경로를 그대로 유지)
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
                        target = Mathf.Lerp(target, Mathf.Max(target, ground + s.tfrMinClearance), p.terrainFollow);   // 최소 고도
                    }
                    AltitudeTarget = target;
                    float vzWant = Mathf.Clamp((target - y) * s.altitudeGain, -s.maxClimbRate, s.maxClimbRate);

                    // 빠르고 공력 정렬 중이면 피치로 (비행경로각), 아니면 상하 추력으로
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
                        float az = (vzWant - v.y) * s.climbRateGain;              // 월드 위쪽 가속 (m/s²)
                        Vector3 f = tf.InverseTransformDirection(Vector3.up) * (az * m);
                        float heave = f.y / Mathf.Max(f.y >= 0f ? thrustPos.y : thrustNeg.y, 1e-3f);
                        trans.y = Mathf.Lerp(trans.y, Mathf.Clamp(heave, -1f, 1f), vw * (1f - pitchShare));
                    }
                }
            }

            // ── 쓰로틀 (Cruise 상대 쓰로틀) ──
            if (throttleSpeed >= 0f && throttleWeight > 0.001f)
            {
                surgeIdle = 0f;
                HoldingSpeed = true;
                SpeedHold = throttleSpeed;
                float vFwd = Vector3.Dot(v, tf.forward);
                float aOpen = linDrag * throttleSpeed;                                      // 그 속도에서 항력 = 추력
                float aClosed = linDrag * vFwd + s.speedHoldGain * (throttleSpeed - vFwd);
                float a = Mathf.Lerp(aOpen, aClosed, p.cruiseSpeedHold);
                // 항력 보충을 뺀 실제 가감속만 제한 (높은 속도 유지에 필요한 추력은 그대로)
                float net = Mathf.Clamp(a - linDrag * vFwd, -s.cruiseMaxAccel, s.cruiseMaxAccel);
                a = linDrag * vFwd + net;
                float cmd = a * m / Mathf.Max(a >= 0f ? thrustPos.z : thrustNeg.z, 1e-3f);
                trans.z = Mathf.Lerp(trans.z, Mathf.Clamp(cmd, -1f, 1f), throttleWeight);
                // 섞인 최종 명령도 같은 가감속 한계 안으로 — 모드 보간 중 남은 조종사 전진 입력이
                // (Cruise 최고속 하한이 오르며 커진 추력으로) 급가속하지 않게
                float tz = trans.z >= 0f ? thrustPos.z : thrustNeg.z;
                float netNow = trans.z * tz / m - linDrag * vFwd;
                float lim = s.cruiseMaxAccel;
                if (netNow > lim) trans.z = Mathf.Clamp((lim + linDrag * vFwd) * m / Mathf.Max(thrustPos.z, 1e-3f), -1f, 1f);
                else if (netNow < -lim)
                {
                    float want = -lim + linDrag * vFwd;   // 필요한 추력 가속 (음수면 역추력)
                    trans.z = Mathf.Clamp(want * m / Mathf.Max(want >= 0f ? thrustPos.z : thrustNeg.z, 1e-3f), -1f, 1f);
                }
            }
            // ── 순항 속도 유지 ──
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
                    float a = linDrag * vFwd + s.speedHoldGain * (SpeedHold - vFwd);   // 항력 보충 + 오차
                    float cmd = a * m / Mathf.Max(a >= 0f ? thrustPos.z : thrustNeg.z, 1e-3f);
                    trans.z = Mathf.Lerp(trans.z, Mathf.Clamp(cmd, -1f, 1f), p.cruiseSpeedHold);
                }
            }
        }

        /// <summary>지금 위치와 앞으로 갈 곳들 중 가장 높은 지면 (m).</summary>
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
