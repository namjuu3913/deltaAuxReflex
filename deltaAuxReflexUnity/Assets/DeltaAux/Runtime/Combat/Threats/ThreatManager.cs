using System;
using System.Collections.Generic;
using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 기체에 붙는 RWR / 위협 데이터 허브. 매 물리 스텝 나를 노리는 레이더 락온 · 미사일 · CIWS 사격을 모아
    /// List&lt;ThreatInfo&gt;로 유지한다 — 다음 단계의 FBW 자동 회피 · AI 전술 판단(OpenDecider) · RWR/HUD가 이것만 읽으면 됨.
    ///
    ///   센서 모사 (simulateSensors, 기본 켬):
    ///     RWR  — 레이더 송신만 감지: 나를 STT 락온한 레이더, Pitbull 이후 ARH 탐색기, 나를 지령 유도 중인 SAM 포대.
    ///            데이터링크 중간 유도 중인 ARH는 미사일 자체는 안 보이고 발사 플랫폼의 락온만 보임 (현실과 같음).
    ///     MAWS — 모터가 타는 미사일(배기 자외선) mawsRange 안, 활공 중이면 mawsCoastRange 안에서만.
    ///            → IR 미사일은 레이더 경보가 없고, 모터가 꺼지면 늦게 보인다.
    ///   권장 회피 (기하 규칙 — 결정은 FBW/AI 몫):
    ///     TTI ≤ breakTti                → Break (시선 수직 최대 기동)
    ///     레이더 유도(ARH · SAM · 락온)  → Beam (수평 시선 수직, 도플러 노치) + 지형 하강 권고 (AGL > descentAgl)
    ///     활공 중 · 멀리 있는 미사일     → Drag (등지고 달려 에너지 소진)
    ///     IR 원거리 연소 중              → Drag, 가까우면 Beam + 플레어
    ///     대형 SAM                      → Descend (협곡 저공 — 포대 레이더 지형 마스킹 · 클러터)
    ///     CIWS                          → Extend (사거리 밖으로)
    ///     대공포(SPAAG)                  → Jink (사선 측면 요동 — 리드 예측 깨기). 레이더 모드 = RWR "AAA",
    ///                                     광학 모드 = RWR 무경보, 근접 탄을 본 뒤(visualMemory 동안)만 AAA_Optical
    ///     MANPADS                       → Break + 플레어. 발사 전 무경보, 모터 연소 중 IRST(RWR 통합)가 화염 감지
    /// </summary>
    [DefaultExecutionOrder(-45)]
    public sealed class ThreatManager : MonoBehaviour
    {
        [Header("Sensors")]
        [Tooltip("끄면 센서 무시 (전지 시점) — 디버그 · AI 학습용")]
        public bool simulateSensors = true;
        [Tooltip("RWR 감지 거리 (m)")]
        public float rwrRange = 80000f;
        [Tooltip("MAWS: 모터 연소 중 미사일 감지 거리 (m)")]
        public float mawsRange = 10000f;
        [Tooltip("MAWS: 활공(모터 꺼짐) 미사일 감지 거리 (m)")]
        public float mawsCoastRange = 2500f;
        [Tooltip("IRST (RWR 통합): MANPADS 모터 화염 감지 거리 (m) — 발사 전 적외선 조준은 못 잡음")]
        public float irstPlumeRange = 8000f;
        [Tooltip("광학 대공포: 근접 탄(예광탄 · 충격파)을 본 뒤 사격을 인지하는 시간 (s)")]
        public float visualMemory = 2f;

        [Header("Evasion rules")]
        [Tooltip("충돌까지 이 시간(s) 이하면 Break")]
        public float breakTti = 3f;
        [Tooltip("활공 미사일이 이 시간(s)보다 멀면 Drag")]
        public float dragTti = 10f;
        [Tooltip("이 AGL(m)보다 높으면 지형 하강 권고 (레이더 클러터 고도)")]
        public float descentAgl = 150f;
        [Tooltip("이 AGL(m)보다 낮으면 하강 성분 넣지 않음 (지면 충돌 방지)")]
        public float floorAgl = 40f;
        [Tooltip("지형이 없을 때 지면 높이 (m)")]
        public float fallbackGroundY = 0f;

        readonly List<ThreatInfo> threats = new List<ThreatInfo>();
        readonly Dictionary<(Transform, ThreatCategory), float> firstSeen = new Dictionary<(Transform, ThreatCategory), float>();
        readonly HashSet<(Transform, ThreatCategory)> seenNow = new HashSet<(Transform, ThreatCategory)>();
        readonly List<(Transform, ThreatCategory)> gone = new List<(Transform, ThreatCategory)>();

        /// <summary>지금 위협 (Urgency 높은 순).</summary>
        public IReadOnlyList<ThreatInfo> Threats => threats;
        public int Count => threats.Count;
        /// <summary>레이더가 나를 락온 중 (RWR "SPIKE").</summary>
        public bool IsSpiked { get; private set; }
        /// <summary>나를 노리는 미사일이 보임.</summary>
        public bool MissileInbound { get; private set; }

        public event Action<ThreatInfo> ThreatAdded;
        public event Action<Transform, ThreatCategory> ThreatRemoved;
        /// <summary>매 물리 스텝 갱신 직후.</summary>
        public event Action<ThreatManager> Updated;

        Targetable self;
        Rigidbody body;
        Vector3 lastPos, ownVel;
        bool havePos;

        public Targetable Self => self;

        void Awake()
        {
            self = GetComponent<Targetable>();
            body = GetComponent<Rigidbody>();
        }

        void OnEnable() => FloatingOrigin.Shifted += OnOriginShift;
        void OnDisable() => FloatingOrigin.Shifted -= OnOriginShift;
        void OnOriginShift(Vector3 delta) => lastPos += delta;

        /// <summary>그 기체의 ThreatManager (없으면 null).</summary>
        public static ThreatManager Of(Component c) => c != null ? c.GetComponentInParent<ThreatManager>() : null;

        public bool TryGetMostUrgent(out ThreatInfo info)
        {
            if (threats.Count > 0) { info = threats[0]; return true; }
            info = default;
            return false;
        }

        /// <summary>이 미사일이 지금 센서(RWR · MAWS · IRST)에 잡혀 있음 — RWR 기호 표시 조건.</summary>
        public bool Detects(MissileBase m)
        {
            foreach (var t in threats) if (t.Missile == m) return true;
            return false;
        }

        /// <summary>충돌까지 가장 짧은 미사일.</summary>
        public bool TryGetSoonestMissile(out ThreatInfo info)
        {
            info = default;
            float best = float.PositiveInfinity;
            bool found = false;
            foreach (var t in threats)
                if (t.IsMissile && t.TimeToImpact < best) { best = t.TimeToImpact; info = t; found = true; }
            return found;
        }

        public int CountOf(ThreatCategory c)
        {
            int n = 0;
            foreach (var t in threats) if (t.Category == c) n++;
            return n;
        }

        Vector3 OwnVelocity => body != null ? body.linearVelocity : ownVel;

        void FixedUpdate()
        {
            if (havePos) ownVel = (transform.position - lastPos) / Mathf.Max(Time.fixedDeltaTime, 1e-4f);
            lastPos = transform.position;
            havePos = true;
            Refresh();
        }

        /// <summary>위협 목록 다시 계산 (테스트에서 직접 불러도 됨).</summary>
        public void Refresh()
        {
            threats.Clear();
            seenNow.Clear();
            IsSpiked = MissileInbound = false;
            if (self == null) self = GetComponent<Targetable>();
            Vector3 me = transform.position;
            float agl = Agl(me);

            // 미사일
            var all = Targetable.All;
            for (int i = 0; i < all.Count; i++)
            {
                var t = all[i];
                if (!t.IsMissile || !t.IsAlive || self == null || t.faction == self.faction) continue;
                var m = t.Missile;
                var mc = m as MissileController;
                bool aimed = m.target == self || (mc != null && mc.Intended == self);
                if (!aimed) continue;
                float dist = Vector3.Distance(me, m.transform.position);
                var det = DetectMissile(m, mc, dist);
                if (det == ThreatDetection.None) continue;
                var info = Build(m.transform, m.Category, m.transform.position, m.Velocity, agl);
                info.Missile = m;
                info.IsMotorBurning = m.IsMotorBurning;
                info.DetectedBy = det;
                info.IsActiveTerminal = m.IsSeekerRadiating || (mc != null && mc.data != null && mc.data.seeker == SeekerType.CommandGuided
                                                                 && mc.datalink != null && mc.datalink.IsLocking(self));
                bool decoyed = m.target != self;
                Advise(ref info, agl);
                info.Urgency = Mathf.Clamp01(1f - info.TimeToImpact / 30f) * (info.IsMotorBurning ? 1f : 0.8f) * (decoyed ? 0.3f : 1f)
                               + (info.Category == ThreatCategory.SAM_Heavy || info.Category == ThreatCategory.MANPADS_IR ? 0.1f : 0f) + 0.2f;
                Add(info);
                MissileInbound = true;
            }

            // 레이더 락온 (미사일 탐색기 제외 — 위에서 미사일로 분류)
            var radars = RadarSensor.Active;
            for (int i = 0; i < radars.Count; i++)
            {
                var r = radars[i];
                if (r == null || r.HostMissile != null || self == null || !r.IsLocking(self) || r.faction == self.faction) continue;
                if (r.GetComponentInParent<SpaagSite>() != null) continue;   // 대공포 사격 통제 레이더 — 아래 AAA로
                float dist = Vector3.Distance(me, r.Origin);
                if (simulateSensors && dist > rwrRange) continue;
                var info = Build(r.transform, ThreatCategory.RadarLock, r.Origin, r.OwnVelocity, agl);
                info.Radar = r;
                info.TimeToImpact = float.PositiveInfinity;   // 락온만으로는 충돌 없음
                info.DetectedBy = simulateSensors ? ThreatDetection.Rwr : ThreatDetection.Truth;
                Advise(ref info, agl);
                info.Urgency = 0.15f + 0.15f * Mathf.Clamp01(1f - dist / 40000f);
                Add(info);
                IsSpiked = true;
            }

            // CIWS
            var guns = CiwsTurret.Active;
            for (int i = 0; i < guns.Count; i++)
            {
                var g = guns[i];
                if (g == null || self == null || !g.IsEngaging(self)) continue;
                var info = Build(g.transform, ThreatCategory.CIWS_Fire, g.transform.position, Vector3.zero, agl);
                float bulletSpeed = g.gun != null ? g.gun.muzzleVelocity : 1000f;
                info.TimeToImpact = info.Distance / Mathf.Max(bulletSpeed + info.ClosingSpeed, 1f);   // 지금 쏜 탄의 도달 시간
                info.DetectedBy = simulateSensors ? ThreatDetection.Rwr : ThreatDetection.Truth;
                Advise(ref info, agl);
                info.Urgency = 0.5f + 0.3f * Mathf.Clamp01(1f - info.Distance / Mathf.Max(g.range, 1f));
                Add(info);
            }

            // 대공포 (SPAAG)
            var aaa = SpaagSite.Active;
            for (int i = 0; i < aaa.Count; i++)
            {
                var g = aaa[i];
                if (g == null || !g.IsAlive || self == null) continue;
                bool radarLock = g.RadarLocking(self);
                bool firing = g.IsEngaging(self);
                ThreatCategory cat;
                ThreatDetection det;
                if (radarLock)
                {
                    float dr = Vector3.Distance(me, g.Radar.Origin);
                    if (simulateSensors && dr > rwrRange) continue;
                    cat = ThreatCategory.AAA_Radar;
                    det = simulateSensors ? ThreatDetection.Rwr : ThreatDetection.Truth;
                }
                else if (firing)
                {
                    // 광학 사격: 레이더 송신 없음 → 근접 탄을 본 뒤에만 앎
                    bool seen = g.LastNearMissTarget == self && Time.time - g.LastNearMissTime <= visualMemory;
                    if (simulateSensors && !seen) continue;
                    cat = ThreatCategory.AAA_Optical;
                    det = simulateSensors ? ThreatDetection.Visual : ThreatDetection.Truth;
                }
                else continue;
                var info = Build(g.transform, cat, g.transform.position, Vector3.zero, agl);
                info.Radar = radarLock ? g.Radar : null;
                info.DetectedBy = det;
                float range = Mathf.Max(g.CurrentRange, 1f);
                info.TimeToImpact = firing ? info.Distance / Mathf.Max(g.muzzleVelocity + info.ClosingSpeed, 1f) : float.PositiveInfinity;
                Advise(ref info, agl);
                info.Urgency = (firing ? 0.55f : 0.3f) + 0.3f * Mathf.Clamp01(1f - info.Distance / range);
                Add(info);
                if (radarLock) IsSpiked = true;
            }

            threats.Sort((a, b) => b.Urgency.CompareTo(a.Urgency));

            // 추가 · 제거 이벤트
            gone.Clear();
            foreach (var k in firstSeen.Keys) if (!seenNow.Contains(k)) gone.Add(k);
            foreach (var k in gone)
            {
                firstSeen.Remove(k);
                ThreatRemoved?.Invoke(k.Item1, k.Item2);
            }
            Updated?.Invoke(this);
        }

        ThreatDetection DetectMissile(MissileBase m, MissileController mc, float dist)
        {
            if (!simulateSensors) return ThreatDetection.Truth;
            var d = ThreatDetection.None;
            if (dist <= rwrRange)
            {
                if (m.IsSeekerRadiating) d |= ThreatDetection.Rwr;
                if (mc != null && mc.data != null && mc.data.seeker == SeekerType.CommandGuided && mc.datalink != null && mc.datalink.IsLocking(self))
                    d |= ThreatDetection.Rwr;   // 지령 유도 포대의 추적 레이더
                if (mc == null) d |= ThreatDetection.Rwr;   // 기존 단순 유도탄(HomingMissile)은 항상 보임 (예전 HUD와 같음)
            }
            if ((m.IsMotorBurning && dist <= mawsRange) || dist <= mawsCoastRange) d |= ThreatDetection.Maws;
            if (m.Category == ThreatCategory.MANPADS_IR && m.IsMotorBurning && dist <= irstPlumeRange) d |= ThreatDetection.Irst;   // IRST: 발사 화염
            return d;
        }

        ThreatInfo Build(Transform src, ThreatCategory cat, Vector3 pos, Vector3 vel, float agl)
        {
            Vector3 rel = pos - transform.position;
            float dist = rel.magnitude;
            Vector3 los = dist > 1e-3f ? rel / dist : transform.forward;
            float closing = -Vector3.Dot(vel - OwnVelocity, los);
            return new ThreatInfo
            {
                ThreatSource = src,
                Category = cat,
                WorldDirection = los,
                Direction = transform.InverseTransformDirection(los),
                Distance = dist,
                ClosingSpeed = closing,
                TimeToImpact = closing > 1f ? dist / closing : float.PositiveInfinity,
                IsMotorBurning = false,
            };
        }

        void Add(ThreatInfo info)
        {
            var key = (info.ThreatSource, info.Category);
            seenNow.Add(key);
            bool isNew = !firstSeen.TryGetValue(key, out float t0);
            if (isNew) firstSeen[key] = t0 = Time.time;
            info.FirstSeen = t0;
            threats.Add(info);
            if (isNew) ThreatAdded?.Invoke(info);
        }

        /// <summary>권장 회피 (월드에서 계산 → 로컬로).</summary>
        void Advise(ref ThreatInfo t, float agl)
        {
            Vector3 los = t.WorldDirection;
            Vector3 v = OwnVelocity;
            Vector3 beam = Vector3.Cross(Vector3.up, los);
            if (beam.sqrMagnitude < 1e-4f) beam = transform.right;   // 위협이 바로 위/아래
            beam.Normalize();
            if (Vector3.Dot(beam, v) < 0f) beam = -beam;             // 지금 가는 쪽으로 (에너지 유지)
            Vector3 drag = new Vector3(-los.x, 0f, -los.z);
            drag = drag.sqrMagnitude > 1e-4f ? drag.normalized : -transform.forward;
            Vector3 brk = v - Vector3.Dot(v, los) * los;
            brk = brk.sqrMagnitude > 1f ? brk.normalized : beam;

            bool canDescend = agl > floorAgl;
            bool wantDescend = agl > descentAgl && canDescend;
            Vector3 dir;
            EvasionManeuver man;
            bool descent = false;
            switch (t.Category)
            {
                case ThreatCategory.CIWS_Fire:
                    man = EvasionManeuver.Extend;
                    dir = (drag + beam * 0.5f).normalized;
                    break;
                case ThreatCategory.AAA_Radar:
                case ThreatCategory.AAA_Optical:
                    man = EvasionManeuver.Jink;   // 사선 측면 (탄 비행 시간마다 좌우 — 채프 · 플레어 무용)
                    dir = beam;
                    break;
                case ThreatCategory.MANPADS_IR:
                    man = EvasionManeuver.Break;  // 플레어 + 급선회 (짧은 사거리 · 높은 G → 드래그할 시간 없음)
                    dir = brk;
                    break;
                case ThreatCategory.RadarLock:
                    man = EvasionManeuver.Beam;
                    dir = beam;
                    descent = wantDescend;
                    break;
                default:
                    if (t.TimeToImpact <= breakTti)
                    {
                        man = EvasionManeuver.Break;
                        dir = brk;
                    }
                    else if (t.Category == ThreatCategory.SAM_Heavy)
                    {
                        man = wantDescend ? EvasionManeuver.Descend : EvasionManeuver.Beam;
                        dir = beam;
                        descent = wantDescend;
                    }
                    else if (!t.IsMotorBurning && t.TimeToImpact > dragTti)
                    {
                        man = EvasionManeuver.Drag;
                        dir = drag;
                    }
                    else if (t.Category == ThreatCategory.IR_Missile)
                    {
                        man = t.TimeToImpact > dragTti ? EvasionManeuver.Drag : EvasionManeuver.Beam;
                        dir = man == EvasionManeuver.Drag ? drag : beam;
                    }
                    else
                    {
                        man = EvasionManeuver.Beam;
                        dir = beam;
                        descent = wantDescend;
                    }
                    break;
            }
            if (descent) dir = (dir + Vector3.down * 0.6f).normalized;
            t.RecommendedManeuver = man;
            t.RecommendTerrainDescent = descent;
            t.RecommendedEvasion = transform.InverseTransformDirection(dir);
        }

        float Agl(Vector3 p)
        {
            var a = GroundProbe.AltitudeAgl(p);
            return a ?? p.y - fallbackGroundY;
        }
    }
}
