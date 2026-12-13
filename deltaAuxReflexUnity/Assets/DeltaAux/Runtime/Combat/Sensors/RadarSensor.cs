using System;
using System.Collections.Generic;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>탐지 실패 · 락 해제 이유 (HUD · 로그 · 테스트).</summary>
    public enum RadarLoss { None, OutOfRange, OutOfCone, TerrainMasked, Clutter, Notched, Chaff, TargetDestroyed, Released }

    /// <summary>도플러 노치 기준 속도.</summary>
    public enum NotchReference
    {
        /// <summary>표적의 지면 기준 시선 속도 (실제 펄스 도플러: 지면 클러터와 속도가 같아지면 노치) — 레이더가 움직여도 맞음.</summary>
        GroundReferenced,
        /// <summary>레이더 대비 상대 접근 속도 (Dot(targetVel − radarVel, LOS)) — 정지 레이더에서는 위와 같음.</summary>
        RelativeToRadar,
    }

    /// <summary>한 번의 탐지 판정 결과.</summary>
    public struct RadarReturn
    {
        public bool detected;
        public RadarLoss reason;
        public float distance;
        /// <summary>상대 접근 속도 (m/s, +는 가까워짐) = −Dot(targetVel − radarVel, LOS).</summary>
        public float closingSpeed;
        /// <summary>노치 판정에 쓴 시선 속도 크기 (m/s).</summary>
        public float notchVelocity;
        /// <summary>지면 클러터 세기 0..1 (내려다봄 × 저고도 · 배경 지면).</summary>
        public float clutter;
        /// <summary>배경이 지면 (시선 연장선이 지면에 닿거나 내려다보는 중).</summary>
        public bool groundBackdrop;
        /// <summary>이 표적에 대한 유효 탐지 거리 (RCS · 클러터 반영, m).</summary>
        public float effectiveRange;
    }

    /// <summary>
    /// 펄스 도플러 레이더 — 적 전투기 · SAM 포대 · ARH 미사일 탐색기가 공통으로 쓴다.
    ///
    ///   탐색(Search): searchInterval마다 상대 진영 표적을 훑어 Contacts 갱신.
    ///   추적(STT 락온): Lock(t) 후 매 물리 스텝 판정 — 실패하면 즉시(지형 · 노치) 또는 확률적으로(클러터) 락 해제.
    ///
    ///   판정 순서:
    ///     1) 거리: 유효 거리 = maxRange × (RCS / 5 m²)^¼ × 클러터 감소
    ///     2) 스캔 콘: 방위각 · 고각 반각 안
    ///     3) 지형 마스킹: 레이더 → 표적 Linecast가 지형 · 장애물에 걸리면 즉시 탐지 불가 · 락 해제
    ///     4) 지면 클러터: 내려다보는 각도(look-down) × 표적 AGL이 낮을수록(≤ clutterAgl) 거리 · 락 유지 확률 급감.
    ///        배경 지면 = 내려다보거나, 시선 연장선이 지면(산 등)에 닿음
    ///     5) 도플러 노치: 배경이 지면이고 |시선 속도| ≤ notchSpeed (≈ 빔 기동 90° ± 10°) → 도플러 필터에 걸려 탐지 상실
    ///     6) 채프: 추적 중 채프가 같은 분해능 셀(각도 · 거리)에 있고 도플러가 겹치면 확률적으로 락이 채프로 넘어감
    /// </summary>
    [DefaultExecutionOrder(-50)]   // ThreatManager(-45) · 미사일보다 먼저 추적 갱신
    public sealed class RadarSensor : MonoBehaviour
    {
        [Header("Coverage")]
        public Faction faction = Faction.Enemy;
        [Tooltip("RCS 5 m² 표적 기준 최대 탐지 거리 (m)")]
        public float maxRange = 20000f;
        [Tooltip("방위각 스캔 반각 (°, 180 = 전방위)")]
        [Range(1f, 180f)] public float azimuthHalfDeg = 60f;
        [Tooltip("고각 스캔 반각 (°, 90 = 위아래 전부)")]
        [Range(1f, 90f)] public float elevationHalfDeg = 60f;
        [Tooltip("스캔 콘 기준 방향 (비우면 이 오브젝트). 회전하는 안테나 등")]
        public Transform antenna;
        [Tooltip("탐색 갱신 간격 (s)")]
        public float searchInterval = 0.5f;
        [Tooltip("탐색 모드 사용 (미사일 탐색기는 끔 — 락온만)")]
        public bool search = true;

        [Header("Terrain masking")]
        [Tooltip("지형 · 장애물 레이어 (비우면 Default + World)")]
        public LayerMask terrainMask;

        [Header("Ground clutter (look-down)")]
        [Tooltip("이 AGL(m) 이하 표적은 클러터 최대")]
        public float clutterAgl = 150f;
        [Tooltip("이 AGL(m) 이상이면 클러터 없음")]
        public float clutterFadeAgl = 600f;
        [Tooltip("이 내려다봄 각도(°)에서 클러터 최대 (0° = 수평)")]
        public float lookDownFullDeg = 3f;
        [Tooltip("클러터 최대일 때 탐지 거리 배율")]
        [Range(0.05f, 1f)] public float clutterRangeFactor = 0.3f;
        [Tooltip("클러터 최대일 때 1초 동안 락이 유지될 확률")]
        [Range(0f, 1f)] public float clutterHoldPerSecond = 0.55f;
        [Tooltip("시선 연장선이 이 거리(m) 안에서 지면에 닿으면 배경 지면")]
        public float backdropRange = 15000f;
        [Tooltip("지형이 없을 때 지면 높이 (m)")]
        public float fallbackGroundY = 0f;

        [Header("Doppler notch")]
        public NotchReference notchReference = NotchReference.GroundReferenced;
        [Tooltip("|시선 속도|가 이 값(m/s) 이하이고 배경이 지면이면 노치")]
        public float notchSpeed = 40f;

        [Header("Chaff")]
        [Tooltip("각도 분해능 (°) — 채프와 표적이 이 안이면 같은 셀")]
        public float chaffAngleDeg = 2.5f;
        [Tooltip("거리 게이트 (m)")]
        public float chaffRangeGate = 300f;
        [Tooltip("도플러 게이트 (m/s) — 채프와 표적의 시선 속도 차가 이 안이어야 넘어감")]
        public float chaffDopplerGate = 60f;
        [Tooltip("조건이 맞은 채프 하나당 기본 전이 확률")]
        [Range(0f, 1f)] public float chaffSeduceChance = 0.6f;
        [Tooltip("채프 저항 (ECCM) 0..1")]
        [Range(0f, 1f)] public float chaffResistance = 0f;

        [Tooltip("판정용 난수 시드 (0 = 무작위)")]
        public int seed;

        static readonly List<RadarSensor> active = new List<RadarSensor>();
        public static IReadOnlyList<RadarSensor> Active => active;

        /// <summary>지금 추적 중인 진짜 표적 (채프로 넘어갔으면 null).</summary>
        public Targetable LockedTarget { get; private set; }
        /// <summary>채프로 넘어가 추적 중인 기만체.</summary>
        public Countermeasure SeducedBy { get; private set; }
        public bool IsTracking => LockedTarget != null || SeducedBy != null;
        /// <summary>추적점 (표적 또는 채프) — 미사일 데이터링크 · 탐색기가 쫓는 곳.</summary>
        public Vector3 TrackPosition { get; private set; }
        public Vector3 TrackVelocity { get; private set; }
        public float TrackAge { get; private set; }
        public RadarReturn LastReturn { get; private set; }
        public RadarLoss LastLoss { get; private set; }
        /// <summary>전원 · 송신 중 (RWR이 감지). 미사일 탐색기는 Pitbull 전까지 꺼져 있음.</summary>
        public bool Emitting { get; set; } = true;
        /// <summary>이 레이더를 단 미사일 (ARH 탐색기). ThreatManager가 레이더 락이 아니라 미사일 위협으로 분류.</summary>
        public MissileBase HostMissile { get; set; }

        /// <summary>탐색 모드에서 보이는 표적.</summary>
        public IReadOnlyList<Targetable> Contacts => contacts;

        /// <summary>레이더 자신의 속도 (비우면 Rigidbody / 위치 변화로).</summary>
        public Func<Vector3> VelocityProvider { get; set; }

        public event Action<Targetable> Locked;
        public event Action<Targetable, RadarLoss> LockLost;
        public event Action<Countermeasure> Seduced;

        readonly List<Targetable> contacts = new List<Targetable>();
        readonly HashSet<Countermeasure> rolledChaff = new HashSet<Countermeasure>();
        System.Random rng;
        Rigidbody body;
        Vector3 lastPos, ownVel;
        bool havePos;
        float searchLeft;

        public Vector3 Origin => (antenna != null ? antenna : transform).position;
        Transform Frame => antenna != null ? antenna : transform;

        int Mask => terrainMask.value != 0 ? terrainMask.value
            : (1 << 0) | (LayerMask.NameToLayer(CombatLayers.World) >= 0 ? 1 << LayerMask.NameToLayer(CombatLayers.World) : 0);

        public Vector3 OwnVelocity => VelocityProvider != null ? VelocityProvider()
            : body != null ? body.linearVelocity : ownVel;

        void Awake()
        {
            body = GetComponentInParent<Rigidbody>();
            rng = seed != 0 ? new System.Random(seed) : new System.Random(Guid.NewGuid().GetHashCode());
        }

        void OnEnable()
        {
            active.Add(this);
            FloatingOrigin.Shifted += OnOriginShift;
        }

        void OnOriginShift(Vector3 delta)
        {
            lastPos += delta;
            TrackPosition += delta;
        }

        void OnDisable()
        {
            FloatingOrigin.Shifted -= OnOriginShift;
            active.Remove(this);
            if (IsTracking) Drop(RadarLoss.Released);
        }

        void FixedUpdate()
        {
            float dt = Time.fixedDeltaTime;
            Vector3 p = Origin;
            if (havePos && dt > 0f) ownVel = (p - lastPos) / dt;
            lastPos = p;
            havePos = true;

            if (search && Emitting)
            {
                searchLeft -= dt;
                if (searchLeft <= 0f)
                {
                    searchLeft = searchInterval;
                    Scan();
                }
            }
            if (IsTracking) UpdateTrack(dt);
        }

        // ─────────────────────────────────────────────
        //  탐색 · 락온
        // ─────────────────────────────────────────────

        /// <summary>지금 보이는 상대 진영 표적 목록 갱신 (확률 없음 — 탐지 여부만).</summary>
        public void Scan()
        {
            contacts.Clear();
            foreach (var t in Targetable.All)
            {
                if (!t.IsAlive || t.faction == faction) continue;
                if (HostMissile != null && t.IsMissile) continue;
                if (Evaluate(t).detected) contacts.Add(t);
            }
        }

        /// <summary>표적 락온 시도. 지금 탐지되면 true.</summary>
        public bool Lock(Targetable t)
        {
            if (!Targetable.Valid(t) || !Emitting) return false;
            var r = Evaluate(t);
            LastReturn = r;
            if (!r.detected)
            {
                LastLoss = r.reason;
                return false;
            }
            bool changed = LockedTarget != t;
            LockedTarget = t;
            SeducedBy = null;
            rolledChaff.Clear();
            TrackPosition = t.Position;
            TrackVelocity = t.Velocity;
            TrackAge = 0f;
            LastLoss = RadarLoss.None;
            if (changed) Locked?.Invoke(t);
            return true;
        }

        public void Unlock()
        {
            if (IsTracking) Drop(RadarLoss.Released);
        }

        /// <summary>이 레이더가 t를 락온(STT)하고 송신 중 — RWR "SPIKE".</summary>
        public bool IsLocking(Targetable t) => Emitting && t != null && LockedTarget == t;

        void UpdateTrack(float dt)
        {
            TrackAge += dt;
            if (!Emitting) { Drop(RadarLoss.Released); return; }
            if (SeducedBy != null)
            {
                // 채프를 쫓는 중: 채프가 레이더에 보이는 동안 유지, 다 퍼지면 상실
                if (!SeducedBy.Alive || SeducedBy.RadarStrength < 1f) { Drop(RadarLoss.Chaff); return; }
                var rc = EvaluatePoint(SeducedBy.Position, SeducedBy.Velocity, SeducedBy.RadarStrength, null);
                if (!rc.detected) { Drop(rc.reason); return; }
                TrackPosition = SeducedBy.Position;
                TrackVelocity = SeducedBy.Velocity;
                return;
            }
            if (!Targetable.Valid(LockedTarget)) { Drop(RadarLoss.TargetDestroyed); return; }

            var r = Evaluate(LockedTarget);
            LastReturn = r;
            if (!r.detected) { Drop(r.reason); return; }
            // 클러터: 락 유지 확률 (1초당 hold → 스텝당 hold^dt)
            if (r.clutter > 0f)
            {
                float holdPerSec = Mathf.Lerp(1f, clutterHoldPerSecond, r.clutter);
                if (holdPerSec < 1f && rng.NextDouble() > Math.Pow(holdPerSec, dt)) { Drop(RadarLoss.Clutter); return; }
            }
            TrackPosition = LockedTarget.Position;
            TrackVelocity = LockedTarget.Velocity;
            CheckChaff(r);
        }

        /// <summary>추적 셀에 채프가 겹치면 확률적으로 채프로 락 전이 (채프 하나당 한 번만 판정).</summary>
        void CheckChaff(in RadarReturn tr)
        {
            var cms = Countermeasure.All;
            if (cms.Count == 0) return;
            Vector3 o = Origin;
            Vector3 toT = TrackPosition - o;
            float tDist = toT.magnitude;
            float tRadial = Vector3.Dot(TrackVelocity - NotchFrameVelocity, toT / Mathf.Max(tDist, 0.01f));
            for (int i = 0; i < cms.Count; i++)
            {
                var c = cms[i];
                if (c.type != CountermeasureType.Chaff || c.faction == faction || !c.Alive || c.RadarStrength < 1f) continue;
                if (rolledChaff.Contains(c)) continue;
                Vector3 toC = c.Position - o;
                float cDist = toC.magnitude;
                if (Mathf.Abs(cDist - tDist) > chaffRangeGate) continue;
                if (Vector3.Angle(toT, toC) > chaffAngleDeg) continue;
                // 같은 셀 — 반사 면적이 피는 동안 판정 (bloom 후 한 번)
                if (c.Age < 0.2f) continue;
                rolledChaff.Add(c);
                float cRadial = Vector3.Dot(c.Velocity - NotchFrameVelocity, toC / Mathf.Max(cDist, 0.01f));
                if (Mathf.Abs(cRadial - tRadial) > chaffDopplerGate) continue;   // 도플러가 달라 구분됨
                float rcsT = SignatureProfile.RcsOf(LockedTarget);
                float ratio = c.RadarStrength / (c.RadarStrength + rcsT);
                float p = chaffSeduceChance * (1f - chaffResistance) * Mathf.Clamp01(ratio * 1.25f);
                if (rng.NextDouble() < p)
                {
                    var lost = LockedTarget;
                    LockedTarget = null;
                    SeducedBy = c;
                    TrackPosition = c.Position;
                    TrackVelocity = c.Velocity;
                    LastLoss = RadarLoss.Chaff;
                    Seduced?.Invoke(c);
                    LockLost?.Invoke(lost, RadarLoss.Chaff);
                    return;
                }
            }
        }

        void Drop(RadarLoss why)
        {
            var lost = LockedTarget;
            LockedTarget = null;
            SeducedBy = null;
            LastLoss = why;
            rolledChaff.Clear();
            if (lost != null) LockLost?.Invoke(lost, why);
            else LockLost?.Invoke(null, why);
        }

        // ─────────────────────────────────────────────
        //  판정
        // ─────────────────────────────────────────────

        Vector3 NotchFrameVelocity => notchReference == NotchReference.RelativeToRadar ? OwnVelocity : Vector3.zero;

        /// <summary>표적 하나 판정 (확률 요소 없음).</summary>
        public RadarReturn Evaluate(Targetable t)
        {
            if (!Targetable.Valid(t)) return new RadarReturn { reason = RadarLoss.TargetDestroyed };
            return EvaluatePoint(t.Position, t.Velocity, SignatureProfile.RcsOf(t), t);
        }

        /// <summary>임의 점 판정 (rcs m², self = 지형 레이에서 무시할 표적).</summary>
        public RadarReturn EvaluatePoint(Vector3 pos, Vector3 vel, float rcs, Targetable self)
        {
            var r = new RadarReturn();
            Vector3 o = Origin;
            Vector3 d = pos - o;
            float dist = d.magnitude;
            r.distance = dist;
            if (dist < 0.01f) { r.detected = true; return r; }
            Vector3 los = d / dist;
            r.closingSpeed = -Vector3.Dot(vel - OwnVelocity, los);

            // 2) 스캔 콘 (레이더 좌표: +Z 정면)
            Vector3 l = Frame.InverseTransformDirection(los);
            float az = Mathf.Atan2(l.x, l.z) * Mathf.Rad2Deg;
            float el = Mathf.Atan2(l.y, new Vector2(l.x, l.z).magnitude) * Mathf.Rad2Deg;
            if (Mathf.Abs(az) > azimuthHalfDeg || Mathf.Abs(el) > elevationHalfDeg) { r.reason = RadarLoss.OutOfCone; return r; }

            // 4) 클러터: 내려다봄 × 저고도, 또는 시선 연장선 뒤에 지면
            float agl = Agl(pos);
            float lowAlt = 1f - Mathf.Clamp01((agl - clutterAgl) / Mathf.Max(clutterFadeAgl - clutterAgl, 1f));
            float lookDownDeg = -Mathf.Asin(Mathf.Clamp(los.y, -1f, 1f)) * Mathf.Rad2Deg;   // + = 아래를 봄
            float lookDown = Mathf.Clamp01(lookDownDeg / Mathf.Max(lookDownFullDeg, 0.01f));
            bool backdrop = lookDownDeg > 0.25f || BackdropIsGround(pos, los);
            r.groundBackdrop = backdrop;
            r.clutter = backdrop ? Mathf.Max(lookDown, 0.5f) * lowAlt : 0f;

            // 1) 거리 (레이더 방정식: R ∝ RCS^¼)
            float rcsScale = Mathf.Pow(Mathf.Max(rcs, 0.01f) / SignatureProfile.DefaultRcs, 0.25f);
            r.effectiveRange = maxRange * rcsScale * Mathf.Lerp(1f, clutterRangeFactor, r.clutter);
            if (dist > r.effectiveRange) { r.reason = r.clutter > 0.01f && dist <= maxRange * rcsScale ? RadarLoss.Clutter : RadarLoss.OutOfRange; return r; }

            // 3) 지형 마스킹
            if (Masked(o, pos, self)) { r.reason = RadarLoss.TerrainMasked; return r; }

            // 5) 도플러 노치 (배경이 지면일 때만 — 하늘 배경이면 클러터가 없어 0 도플러도 보임)
            r.notchVelocity = Mathf.Abs(Vector3.Dot(vel - NotchFrameVelocity, los));
            if (backdrop && r.notchVelocity <= notchSpeed) { r.reason = RadarLoss.Notched; return r; }

            r.detected = true;
            return r;
        }

        bool Masked(Vector3 from, Vector3 to, Targetable self)
        {
            if (!Physics.Linecast(from, to, out var hit, Mask, QueryTriggerInteraction.Ignore)) return false;
            if (self != null && hit.collider.GetComponentInParent<Targetable>() == self) return false;
            // 레이더 자신(포대 몸체 등)에 걸린 경우: 그 너머로 다시
            if (hit.collider.transform.IsChildOf(transform.root))
            {
                Vector3 dir = (to - from).normalized;
                return Physics.Linecast(hit.point + dir * 0.05f, to, Mask, QueryTriggerInteraction.Ignore);
            }
            return true;
        }

        bool BackdropIsGround(Vector3 pos, Vector3 los)
        {
            if (los.y >= 0f && Terrain.activeTerrains.Length == 0) return false;   // 평평한 바닥만: 올려다보면 하늘
            if (Physics.Raycast(pos + los * 2f, los, backdropRange, Mask, QueryTriggerInteraction.Ignore)) return true;
            if (los.y < 0f) return true;   // 지형 밖이어도 아래를 보면 지면
            return false;
        }

        /// <summary>지형 기준 고도 (지형이 없으면 fallbackGroundY 기준).</summary>
        public float Agl(Vector3 p)
        {
            var a = GroundProbe.AltitudeAgl(p);
            return a ?? p.y - fallbackGroundY;
        }

        // 테스트용
        public void ReseedForTest(int s) => rng = new System.Random(s);
    }
}
