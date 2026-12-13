using DeltaAux.Flight;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>지금 유도에 쓰는 정보의 출처.</summary>
    public enum GuidanceSource { None, Seeker, Datalink, Memory }

    /// <summary>
    /// 모듈형 미사일 — MissileData(ScriptableObject)만 바꿔 IR 단거리 / ARH 중거리 / 대형 SAM.
    ///
    ///   추진: Boost(고추력) → Sustain(순항) → Coast(추력 0, 항력으로 감속 · 가용 G 감소)
    ///   유도: 진 비례항법 a = N · Vc · (Ω × r̂) (+ APN: N/2 · 표적 가속 수직 성분) + 중력 보정, |a| ≤ 가용 G
    ///   탐색기:
    ///     IR            — 열 세기/거리² ≥ 1 이면 추적. 짐벌 · (후방위) 시야각. 플레어가 시야에 겹치면 확률적 전이.
    ///     ActiveRadar   — 중간: 발사 플랫폼 레이더 데이터링크 (끊기면 마지막 추정 위치) → Pitbull 거리에서 내장 RadarSensor.
    ///     CommandGuided — 끝까지 포대 레이더 추적점을 따라감 (포대가 노치 · 지형 · 채프로 놓치면 유도 상실).
    ///   신관: 이동 구간 레이(직격) + 근접신관(proximityRadius 안에 든 뒤 최근접점(CPA)을 지나는 순간 기폭).
    ///   자폭: 최대 비행 시간 · 활공 중 최소 속도 미만 · 지면 충돌.
    /// 기폭 직전 후연(MissileExhaustFx)을 떼어 내 연기가 하늘에 남는다.
    /// </summary>
    public sealed class MissileController : MissileBase
    {
        public MissileData data;
        [Tooltip("중간 유도 데이터링크 / 지령 유도 레이더 (발사 플랫폼)")]
        public RadarSensor datalink;
        public MissileExhaustFx exhaust;

        public const float G = 9.81f;

        Vector3 vel;
        float time, lastTrackTime = -999f, reacquireLeft, noTargetTime;
        MotorPhase phase = MotorPhase.Boost;
        Targetable intended;
        Countermeasure decoy;
        RadarSensor seekerRadar;
        bool pitbull, lostRaised;
        Vector3 trackPos, trackVel, trackAcc, prevTrackVel;
        bool havePrevTrackVel;
        int sweepMask;
        Targetable self;
        System.Random rng;
        readonly HashSet<Countermeasure> rolledFlares = new HashSet<Countermeasure>();
        Vector3 lastCmd;

        public override float Speed => vel.magnitude;
        public override Vector3 Velocity => vel;
        public override MotorPhase Phase => phase;
        public override bool IsMotorBurning => !Done && phase != MotorPhase.Coast;
        public override ThreatCategory Category => data != null ? data.threatCategory : ThreatCategory.ARH_Missile;
        public override bool IsSeekerRadiating => pitbull && seekerRadar != null && seekerRadar.Emitting && seekerRadar.IsTracking;
        public override float AvailableAccel => AvailableG * G;

        /// <summary>발사 때 노린 표적 (기만체로 넘어가도 유지).</summary>
        public Targetable Intended => intended;
        /// <summary>쫓고 있는 기만체 (플레어 · 채프), 없으면 null.</summary>
        public Countermeasure Decoy => decoy != null ? decoy : seekerRadar != null ? seekerRadar.SeducedBy : datalink != null && Source == GuidanceSource.Datalink ? datalink.SeducedBy : null;
        public bool IsPitbull => pitbull;
        public RadarSensor SeekerRadar => seekerRadar;
        public GuidanceSource Source { get; private set; }
        public float FlightTime => time;
        /// <summary>표적을 못 찾은 채 날아간 시간 (s) — lostTargetSelfDestruct에서 자폭.</summary>
        public float NoTargetTime => noTargetTime;
        /// <summary>지금 낼 수 있는 최대 횡가속 (G).</summary>
        public float AvailableG => data == null ? 0f : data.maxG * Mathf.Min(1f, Sq(Speed / Mathf.Max(data.gReferenceSpeed, 1f))) * Density;
        /// <summary>마지막 유도 명령 횡가속 (G).</summary>
        public float CommandG => lastCmd.magnitude / G;
        public Vector3 TrackPoint => trackPos;
        public float Density => data != null ? Mathf.Exp(-Mathf.Max(transform.position.y, 0f) / Mathf.Max(data.densityScaleHeight, 1f)) : 1f;

        /// <summary>미사일 발사 (프리팹이 있으면 그 모양, 없으면 코드로 몸체 · 후연).</summary>
        public static MissileController Launch(MissileData data, Faction faction, Vector3 pos, Quaternion rot,
                                               Vector3 platformVelocity, Targetable target, RadarSensor datalink = null, int seed = 0)
        {
            CombatLayers.CheckLayers();
            var go = new GameObject($"{(faction == Faction.Player ? "Player" : "Enemy")}{data.displayName}");
            go.layer = CombatLayers.Layer(faction == Faction.Player ? CombatLayers.PlayerProjectile : CombatLayers.EnemyProjectile);
            go.transform.SetPositionAndRotation(pos, rot);

            var col = go.AddComponent<CapsuleCollider>();   // 탄 · 시야 레이에 걸리게 (트리거)
            col.direction = 2;
            col.radius = Mathf.Max(data.radius * 2f, 0.3f);
            col.height = data.length;
            col.isTrigger = true;
            var rb = go.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;

            MissileExhaustFx fx = null;
            if (data.prefab != null)
            {
                var model = Instantiate(data.prefab, go.transform, false);
                model.name = "Model";
                fx = model.GetComponentInChildren<MissileExhaustFx>(true);
                if (fx != null) { fx.settings = data.exhaust; fx.CreateParts(); }
            }
            else BuildBody(go.transform, data);
            if (fx == null) fx = MissileExhaustFx.Build(go.transform, -data.length * 0.5f, data.exhaust);

            var m = go.AddComponent<MissileController>();
            m.data = data;
            m.faction = faction;
            m.target = target;
            m.intended = target;
            m.datalink = datalink;
            m.exhaust = fx;
            m.vel = platformVelocity + go.transform.forward * data.launchSpeed;
            m.rng = seed != 0 ? new System.Random(seed) : new System.Random(Guid.NewGuid().GetHashCode());
            if (target != null) { m.trackPos = target.Position; m.trackVel = target.Velocity; m.lastTrackTime = 0f; }
            if (data.seeker == SeekerType.ActiveRadar) m.BuildSeekerRadar();

            var t = go.AddComponent<Targetable>();   // MissileController 뒤에 (Targetable.Awake가 미사일을 찾음)
            t.kind = ContactKind.Missile;
            t.faction = faction;
            return m;
        }

        static void BuildBody(Transform root, MissileData d)
        {
            var body = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            DestroyImmediate(body.GetComponent<Collider>());
            body.name = "Body";
            body.transform.SetParent(root, false);
            body.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            body.transform.localScale = new Vector3(d.radius * 2f, d.length * 0.5f, d.radius * 2f);
            var mr = body.GetComponent<MeshRenderer>();
            mr.sharedMaterial = BodyMaterial(d.bodyColor);
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            for (int i = 0; i < 4; i++)   // 꼬리 날개
            {
                var fin = GameObject.CreatePrimitive(PrimitiveType.Cube);
                DestroyImmediate(fin.GetComponent<Collider>());
                fin.name = "Fin";
                fin.transform.SetParent(root, false);
                fin.transform.localRotation = Quaternion.Euler(0f, 0f, 45f + i * 90f);
                fin.transform.localPosition = fin.transform.localRotation * new Vector3(0f, d.radius * 2.2f, 0f) + new Vector3(0f, 0f, -d.length * 0.4f);
                fin.transform.localScale = new Vector3(d.radius * 0.25f, d.radius * 2.6f, d.length * 0.12f);
                fin.GetComponent<MeshRenderer>().sharedMaterial = mr.sharedMaterial;
            }
        }

        static readonly Dictionary<Color, Material> bodyMats = new Dictionary<Color, Material>();
        static Material BodyMaterial(Color c)
        {
            if (!bodyMats.TryGetValue(c, out var m) || m == null) bodyMats[c] = m = CombatFx.MakeUnlit(c, false);
            return m;
        }

        void BuildSeekerRadar()
        {
            var sg = new GameObject("Seeker");
            sg.transform.SetParent(transform, false);
            sg.SetActive(false);
            seekerRadar = sg.AddComponent<RadarSensor>();
            seekerRadar.faction = faction;
            seekerRadar.search = false;
            seekerRadar.antenna = transform;
            data.radar.ApplyTo(seekerRadar);
            seekerRadar.HostMissile = this;
            seekerRadar.VelocityProvider = () => vel;
            seekerRadar.Emitting = false;   // Pitbull 전까지 송신 안 함 (RWR에 안 잡힘)
            seekerRadar.LockLost += OnSeekerLost;
            sg.SetActive(true);
        }

        void Start()
        {
            self = GetComponent<Targetable>();
            // 직격 레이: 상대 기체 + 잔해 + 지형(Default)
            int terrain = 1 << 0;
            sweepMask = (faction == Faction.Player ? CombatLayers.PlayerShotMask : CombatLayers.EnemyShotMask) | terrain;
            if (seekerRadar != null && datalink == null && intended != null
                && Vector3.Distance(transform.position, intended.Position) <= data.pitbullDistance)
                GoActive();   // 데이터링크 없이 가까이서 쏨 → 바로 자체 레이더 (fire and forget)
        }

        // ─────────────────────────────────────────────
        //  비행
        // ─────────────────────────────────────────────

        void FixedUpdate()
        {
            if (Done || data == null) return;
            float dt = Time.fixedDeltaTime;
            time += dt;
            UpdatePhase();

            bool track = UpdateSeeker(dt);
            // 표적을 못 찾은 시간 (탐색기 · 데이터링크로 실제 추적 중일 때만 0으로)
            bool real = Source == GuidanceSource.Seeker || Source == GuidanceSource.Datalink;
            noTargetTime = real || time < data.guidanceDelay ? 0f : noTargetTime + dt;
            if (data.lostTargetSelfDestruct > 0f && noTargetTime >= data.lostTargetSelfDestruct)
            {
                Detonate(null, transform.position, false);   // 표적 상실 자폭
                return;
            }
            Vector3 pos = transform.position;
            float v = Mathf.Max(vel.magnitude, 0.01f);
            Vector3 fwd = vel / v;

            // 유도 가속 (횡방향)
            Vector3 gravity = data.gravity ? Vector3.down * G : Vector3.zero;
            Vector3 cmd = Vector3.zero;
            if (time >= data.guidanceDelay && track) cmd = ProNav(pos, trackPos, trackVel, trackAcc);
            Vector3 gPerp = gravity - Vector3.Dot(gravity, fwd) * fwd;
            cmd -= gPerp;   // 오토파일럿 중력 보정 (추적이 없으면 직진 유지)
            cmd -= Vector3.Dot(cmd, fwd) * fwd;
            float aMax = AvailableG * G;
            if (cmd.magnitude > aMax) cmd = cmd.normalized * aMax;
            lastCmd = cmd;

            // 추력 · 항력
            float thrust = phase == MotorPhase.Boost ? data.boostAccel : phase == MotorPhase.Sustain ? data.sustainAccel : 0f;
            float rho = Density;
            float drag = data.dragK * rho * v * v + data.inducedDrag * cmd.sqrMagnitude / v;
            Vector3 accel = fwd * (thrust - drag) + cmd + gravity;

            vel += accel * dt;
            Vector3 step = vel * dt;
            Vector3 to = pos + step;
            Traveled += step.magnitude;

            // 직격 (이동 구간 레이 — 고속 터널링 없음)
            if (Physics.Raycast(pos, step, out var hit, step.magnitude, sweepMask, QueryTriggerInteraction.Ignore))
            {
                transform.position = hit.point;
                Detonate(hit.collider, hit.point, true);
                return;
            }

            // 근접신관: 이번 스텝 안에 최근접점(CPA)이 있고 그 거리가 반경 안이면 그 지점에서 기폭
            if (time >= data.fuzeArmTime && Fuze(pos, to, dt, out var victim, out float k))
            {
                transform.position = Vector3.Lerp(pos, to, k);
                Detonate(victim, transform.position, false);
                return;
            }

            transform.position = to;
            if (vel.sqrMagnitude > 1e-4f) transform.rotation = Quaternion.LookRotation(vel, transform.up);

            // 맵 밖 → 자폭 (지형이 있는 씬에서 지형 · 수면 어디에도 위에 있지 않으면)
            if (data.destructOutsideMap && Terrain.activeTerrains.Length > 0 && DeltaAux.Flight.GroundProbe.AltitudeAgl(to) == null)
            {
                Detonate(null, to, false);
                return;
            }

            if (time >= data.maxFlightTime || (phase == MotorPhase.Coast && Speed < data.minSpeed))
            {
                Detonate(null, transform.position, false);   // 에너지 고갈 · 시간 초과 → 자폭
                return;
            }
            if (MaxDistance > 0f && Traveled >= MaxDistance) Detonate(null, transform.position, false);
        }

        void UpdatePhase()
        {
            var p = time < data.boostTime ? MotorPhase.Boost
                : time < data.boostTime + data.sustainTime ? MotorPhase.Sustain : MotorPhase.Coast;
            if (p == phase) return;
            phase = p;
            if (exhaust != null) exhaust.SetPhase(p);
        }

        /// <summary>
        /// 진 비례항법: Ω = (r × v_r)/|r|², Vc = −r̂·v_r, a = N·Vc·(Ω × r̂). APN이면 + N/2 · 표적 가속의 시선 수직 성분.
        /// </summary>
        Vector3 ProNav(Vector3 mPos, Vector3 tPos, Vector3 tVel, Vector3 tAcc)
        {
            Vector3 r = tPos - mPos;
            float r2 = r.sqrMagnitude;
            if (r2 < 1f) return Vector3.zero;
            Vector3 rHat = r / Mathf.Sqrt(r2);
            Vector3 vr = tVel - vel;
            Vector3 omega = Vector3.Cross(r, vr) / r2;
            float vc = -Vector3.Dot(rHat, vr);
            // 멀어지는 중(뒤쫓기 실패)이면 최소 접근 속도로 — 그래도 시선 쪽으로 돌게
            vc = Mathf.Max(vc, Speed * 0.25f);
            Vector3 a = data.navConstant * vc * Vector3.Cross(omega, rHat);
            if (data.augmented)
            {
                Vector3 aT = tAcc - Vector3.Dot(tAcc, rHat) * rHat;
                a += 0.5f * data.navConstant * aT;
            }
            // 표적이 거의 옆/뒤 (짐벌 근처)면 시선 방향으로 직접 돌림 보조 (PN은 큰 각에서 느림)
            float off = Vector3.Angle(vel, r);
            if (off > 30f)
            {
                Vector3 lat = rHat - Vector3.Dot(rHat, vel.normalized) * vel.normalized;
                a += lat.normalized * (AvailableG * G) * Mathf.Clamp01((off - 30f) / 30f);
            }
            return a;
        }

        // ─────────────────────────────────────────────
        //  탐색기
        // ─────────────────────────────────────────────

        /// <summary>추적점 갱신. 유도할 정보가 있으면 true.</summary>
        bool UpdateSeeker(float dt)
        {
            bool got = false;
            Vector3 p = default, v = default;
            GuidanceSource src = GuidanceSource.None;

            switch (data.seeker)
            {
                case SeekerType.InfraRed:
                    got = IrSeek(out p, out v);
                    src = got ? GuidanceSource.Seeker : GuidanceSource.None;
                    break;
                case SeekerType.ActiveRadar:
                    if (pitbull)
                    {
                        if (seekerRadar.IsTracking) { got = true; p = seekerRadar.TrackPosition; v = seekerRadar.TrackVelocity; src = GuidanceSource.Seeker; NoteSeduction(seekerRadar); }
                        else TryReacquireRadar(dt);
                    }
                    else
                    {
                        got = DatalinkTrack(out p, out v);
                        if (got) { src = GuidanceSource.Datalink; NoteSeduction(datalink); }
                        Vector3 aim = got ? p : trackPos;
                        if (Vector3.Distance(transform.position, aim) <= data.pitbullDistance) GoActive();
                        if (pitbull && seekerRadar.IsTracking) { got = true; p = seekerRadar.TrackPosition; v = seekerRadar.TrackVelocity; src = GuidanceSource.Seeker; }
                    }
                    break;
                case SeekerType.CommandGuided:
                    got = DatalinkTrack(out p, out v);
                    if (got) { src = GuidanceSource.Datalink; NoteSeduction(datalink); }
                    else if (lastTrackTime > 0f && !lostRaised && time - lastTrackTime > 0.05f) LoseTarget();
                    break;
            }

            if (got)
            {
                if (havePrevTrackVel && dt > 0f) trackAcc = Vector3.Lerp(trackAcc, (v - prevTrackVel) / dt, 0.2f);
                prevTrackVel = v;
                havePrevTrackVel = true;
                trackPos = p;
                trackVel = v;
                lastTrackTime = time;
                Source = src;
                return true;
            }
            havePrevTrackVel = false;
            // 기억 추적: 마지막 위치 + 속도로 외삽
            if (time - lastTrackTime <= data.memoryTime && lastTrackTime > -1f)
            {
                trackPos += trackVel * dt;
                Source = GuidanceSource.Memory;
                return true;
            }
            Source = GuidanceSource.None;
            if (target != null && time >= data.guidanceDelay) LoseTarget();   // 유도 정보 없음 → 직진
            return false;
        }

        bool DatalinkTrack(out Vector3 p, out Vector3 v)
        {
            p = v = default;
            if (datalink == null || !datalink.isActiveAndEnabled || !datalink.IsTracking) return false;
            // 플랫폼이 다른 표적으로 바꿨으면 데이터링크 무효 (채프로 넘어간 건 그대로 따라감)
            if (datalink.LockedTarget != null && datalink.LockedTarget != intended) return false;
            p = datalink.TrackPosition;
            v = datalink.TrackVelocity;
            return true;
        }

        /// <summary>레이더 추적점이 채프로 넘어갔으면 표적 상실 처리.</summary>
        void NoteSeduction(RadarSensor r)
        {
            if (r != null && r.SeducedBy != null && r.LockedTarget == null) LoseTarget();
            else if (r != null && r.LockedTarget == intended && intended != null && target == null) { target = intended; lostRaised = false; }
        }

        void GoActive()
        {
            if (seekerRadar == null) return;
            if (!pitbull)
            {
                pitbull = true;
                seekerRadar.Emitting = true;
                if (faction == Faction.Enemy && intended != null && intended.kind == ContactKind.Player)
                    CombatLog.Post($"<color=#ff5544>MISSILE ACTIVE</color>  {data.displayName}");
            }
            if (Targetable.Valid(intended) && seekerRadar.Lock(intended)) { target = intended; lostRaised = false; }
            reacquireLeft = data.reacquireInterval;
        }

        void TryReacquireRadar(float dt)
        {
            reacquireLeft -= dt;
            if (reacquireLeft > 0f) return;
            reacquireLeft = data.reacquireInterval;
            if (Targetable.Valid(intended) && seekerRadar.Lock(intended)) { target = intended; lostRaised = false; }
        }

        void OnSeekerLost(Targetable lost, RadarLoss why)
        {
            if (lost != null && lost == intended) LoseTarget();
        }

        void LoseTarget()
        {
            target = null;
            if (lostRaised) return;
            lostRaised = true;
            RaiseTargetLost();
        }

        /// <summary>IR 탐색기: 열 / 거리² ≥ 1 이고 짐벌 · 시야각 안. 플레어가 같은 시야에 들어오면 확률적 전이.</summary>
        bool IrSeek(out Vector3 p, out Vector3 v)
        {
            p = v = default;
            Vector3 me = transform.position;
            Vector3 fwd = vel.sqrMagnitude > 1e-4f ? vel.normalized : transform.forward;

            if (decoy != null)
            {
                if (decoy.Alive && decoy.HeatStrength > 0.05f && Vector3.Angle(fwd, decoy.Position - me) <= data.seekerGimbalDeg)
                {
                    p = decoy.Position;
                    v = decoy.Velocity;
                    return true;
                }
                decoy = null;   // 플레어가 꺼짐 → 원래 표적 다시 찾기
            }

            if (!Targetable.Valid(intended)) return false;
            float heat = IrIntensity(intended, me, fwd);
            if (heat < 1f)
            {
                if (target != null) LoseTarget();
                return false;
            }
            if (target == null && !lostRaised) target = intended;
            if (target == null && lostRaised && heat >= 1.2f) { target = intended; lostRaised = false; }   // 재포착

            // 플레어 판정
            var cms = Countermeasure.All;
            Vector3 toT = intended.Position - me;
            for (int i = 0; i < cms.Count; i++)
            {
                var c = cms[i];
                if (c.type != CountermeasureType.Flare || c.faction == faction || !c.Alive || rolledFlares.Contains(c)) continue;
                Vector3 toC = c.Position - me;
                if (Vector3.Angle(toT, toC) > data.flareGateDeg || Vector3.Angle(fwd, toC) > data.seekerGimbalDeg) continue;
                rolledFlares.Add(c);
                float distK = Sq(toT.magnitude / Mathf.Max(toC.magnitude, 1f));
                float fHeat = c.HeatStrength * distK;
                float tHeat = SignatureProfile.HeatOf(intended, me);
                float ratio = fHeat / (fHeat + tHeat);
                float aspect = Vector3.Angle(-intended.transform.forward, me - intended.Position);   // 0 = 꼬리, 90 = 측면
                float chance = data.FlareChance(ratio, SignatureProfile.ThrottleOf(intended), aspect);
                LastFlareChance = chance;
                if (rng.NextDouble() < chance)
                {
                    decoy = c;
                    LoseTarget();
                    p = c.Position;
                    v = c.Velocity;
                    return true;
                }
            }
            p = intended.Position;
            v = intended.Velocity;
            return true;
        }

        /// <summary>마지막 플레어 판정 확률 (진단 · 테스트, 아직 없으면 -1).</summary>
        public float LastFlareChance { get; private set; } = -1f;

        /// <summary>IR 신호 세기 (1 = 잡을 수 있는 한계). 시야각 밖이면 0.</summary>
        public float IrIntensity(Targetable t, Vector3 me, Vector3 fwd)
        {
            Vector3 to = t.Position - me;
            float d = to.magnitude;
            if (Vector3.Angle(fwd, to) > data.seekerGimbalDeg) return 0f;
            if (!data.allAspect)
            {
                float rearAngle = Vector3.Angle(-t.transform.forward, -to);   // 표적 꼬리 쪽에서 본 각도
                if (rearAngle > data.rearAspectHalfDeg) return 0f;
            }
            // 지형이 가리면 열도 안 보임
            if (Physics.Linecast(me, t.Position, out var hit, TerrainMask, QueryTriggerInteraction.Ignore)
                && hit.collider.GetComponentInParent<Targetable>() != t) return 0f;
            float heat = SignatureProfile.HeatOf(t, me);
            return heat / Sq(Mathf.Max(d, 1f) / Mathf.Max(data.irLockRange, 1f));
        }

        // ─────────────────────────────────────────────
        //  신관 · 기폭
        // ─────────────────────────────────────────────

        bool Fuze(Vector3 from, Vector3 to, float dt, out Component victim, out float kHit)
        {
            victim = null;
            kHit = 0f;
            float best = float.MaxValue;
            var all = Targetable.All;
            for (int i = 0; i < all.Count; i++)
            {
                var t = all[i];
                if (t.faction == faction || !t.IsAlive || t.IsMissile) continue;
                Vector3 a = from - t.Position;
                if (a.sqrMagnitude > Sq(data.proximityRadius + (to - from).magnitude + t.Velocity.magnitude * dt + 5f)) continue;
                Vector3 ab = (to - (t.Position + t.Velocity * dt)) - a;
                float dmin = Ballistics.ClosestApproach(a, ab, out float k);
                // k < 1: 이 스텝 안에서 거리가 최소가 된 뒤 멀어지기 시작 = CPA 통과
                if (dmin <= data.proximityRadius && k < 0.999f && dmin < best)
                {
                    best = dmin;
                    victim = t;
                    kHit = k;
                }
            }
            return victim != null;
        }

        public override void ShootDown()
        {
            if (Done) return;
            RaiseShotDown();
            Detonate(null, transform.position, false);
        }

        /// <param name="impact">true = 직격 (레이에 맞음 → 전체 피해), false = 근접 · 자폭 (거리 비례).</param>
        void Detonate(Component hit, Vector3 at, bool impact)
        {
            if (Done) return;
            Done = true;
            // 피해: 직격 대상은 전부, 근접 반경 안의 적대 기체는 거리 비례 (반경 끝 = edgeDamageFraction)
            IDamageable direct = impact && hit != null ? hit.GetComponentInParent<IDamageable>() : null;
            if (direct != null && direct.Faction != faction && direct.IsAlive) direct.TakeDamage(data.damage, "missile");
            else if (hit != null && hit.GetComponentInParent<IShootDown>() is IShootDown sd && !ReferenceEquals(sd, this)) sd.ShootDown();
            var all = Targetable.All;
            for (int i = all.Count - 1; i >= 0; i--)
            {
                var t = all[i];
                if (t == null || t.faction == faction || t.IsMissile || !t.IsAlive) continue;
                var dmg = t.GetComponent<IDamageable>();
                if (dmg == null || ReferenceEquals(dmg, direct) || !dmg.IsAlive) continue;
                float d = Vector3.Distance(at, t.Position);
                if (d <= data.proximityRadius) dmg.TakeDamage(data.damage * DamageFalloff(d), "missile");
            }

            RaiseDetonated(hit);
            if (self != null) self.NotifyDestroyed();
            if (exhaust != null) exhaust.Detach();   // 연기 · 트레일은 하늘에 남김
            CombatFx.Explosion(at, data.explosionColor, data.explosionScale, 0.5f);
            Destroy(gameObject);
        }

        float DamageFalloff(float d) => Mathf.Lerp(1f, data.edgeDamageFraction, Mathf.Clamp01(d / Mathf.Max(data.proximityRadius, 0.01f)));

        static float Sq(float x) => x * x;

        /// <summary>지형 · 장애물 (Default + World).</summary>
        public static int TerrainMask
        {
            get
            {
                int w = LayerMask.NameToLayer(CombatLayers.World);
                return 1 << 0 | (w >= 0 ? 1 << w : 0);
            }
        }

        void OnEnable() => FloatingOrigin.Shifted += OnOriginShift;
        void OnDisable() => FloatingOrigin.Shifted -= OnOriginShift;
        void OnOriginShift(Vector3 delta) => trackPos += delta;   // 마지막 추적 위치 (외삽 기준)

        void OnDestroy()
        {
            if (seekerRadar != null) seekerRadar.LockLost -= OnSeekerLost;
        }
    }
}
