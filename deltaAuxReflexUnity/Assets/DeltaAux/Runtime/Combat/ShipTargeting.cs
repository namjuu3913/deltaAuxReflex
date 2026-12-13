using System;
using System.Collections.Generic;
using DeltaAux.Flight;
using DeltaAux.Input;
using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 락온 · 레이더(IRST) · 미사일 다중 락온 · 리드 조준 (Godot player.gd 4장 + 레이더 부분).
    ///
    /// 조준 기준은 기수(aimOrigin = 콕핏 리그 앞쪽)이고, 화면이 아니라 각도로 판정한다 → VR에서 고개를 돌려도
    /// 조준선은 기체에 고정. Godot 화면 기준 값과 같은 크기:
    ///   락온 영역 = 화면 높이 26% 원(FOV 80) ≈ 기수에서 23.6° 원뿔.
    /// 레이더(IRST)는 전방위 모니터 기준: 360° 어느 방향이든 감지 거리 안 + 가리는 것(지형 등) 없음이면 감지.
    ///
    /// 락온 버튼(우클릭 · 오른손 스틱 3번 · VR 오른 그립)을 누르는 동안:
    ///   총 · 소총 → 영역 안 사거리 이내 · 시야 확보된 적(적 미사일 포함)을 자동 락온 + 리드 조준점 계산
    ///   미사일 → 자동 락온 없음
    /// 미사일 다중 락온 (최대 6): 미사일 무장에서 락온 버튼을 누를 때마다 시선(VR 머리 · 아이트래커, 없으면 기수) 방향
    ///   missileGazePickDeg 안의 적 하나(적 기체 또는 적 미사일)를 추가 → 락온 버튼을 누른 채 발사 = 락온된 적마다 1발씩 일제 발사.
    ///   그 밖에 Alt 커서 클릭 / AI 우선순위(SetMissileLocks). IRST에서 2초 넘게 안 보이면 해제.
    /// </summary>
    [DefaultExecutionOrder(-40)]
    public sealed class ShipTargeting : MonoBehaviour
    {
        [Tooltip("조준 기준 (콕핏 리그). 앞(+Z) = 조준선 방향")]
        public Transform aimOrigin;
        [Tooltip("IRST 시야 판정 카메라 (조종사 시점)")]
        public Camera viewCamera;

        [Header("Lock-On")]
        [Tooltip("락온 영역 반각 (°) — Godot lock_zone_size 0.26 @ FOV 80")]
        public float lockConeDeg = 23.6f;
        public bool lockEnemyMissiles = true;

        [Header("Radar (IRST)")]
        [Tooltip("레이더 감지 거리 (m) — 전방위 모니터 360°")]
        public float irstRange = 10000f;
        [Tooltip("미사일 락온 거리 (m, 레이더 감지 거리 이하)")]
        public float missileLockRange = 10000f;
        [SerializeField, HideInInspector] int rangeSpecVersion;
        [Tooltip("미사일: 락온 버튼을 누를 때 시선 방향에서 이 각도(°) 안의 적을 락온 목록에 추가")]
        public float missileGazePickDeg = 8f;

        [Header("Missile multi-lock")]
        [Tooltip("Alt 커서 클릭 판정 반경 (px, 1080p 기준 — 해상도 비례)")]
        public float missileClickRadiusPx = 36f;
        [Tooltip("미사일 락온 대상이 IRST에서 사라져도 이 시간(s)까지 유지")]
        public float missileLockMemory = 2f;

        public Targetable LockTarget { get; private set; }
        public Vector3 LeadPoint { get; private set; }
        public bool HasLead { get; private set; }
        /// <summary>리드 계산의 예측 탄 비행 시간 (s, 없으면 0) — 발칸 공중 폭발탄 시한신관.</summary>
        public float LeadTime { get; private set; }
        public bool LockHeld { get; private set; }
        public IReadOnlyList<Targetable> MissileLocks => missileLocks;
        public bool CursorModeActive { get; private set; }
        /// <summary>시선 조준 중 · 락온 없음일 때 총구가 향할 지점. null이면 기수 정면.</summary>
        public Vector3? FreeAimPoint { get; private set; }
        /// <summary>마지막 락온이 시선("gaze")인지 우클릭("rightclick")인지 — 세션 로그.</summary>
        public string LastLockSource { get; private set; } = "";
        public GazeTracker Gaze => gaze;

        public event Action<Targetable> TargetLocked;
        /// <summary>미사일 락온 목록에 하나 추가됨 (시선 + 락온 버튼).</summary>
        public event Action<Targetable> MissileLockAdded;
        public event Action TargetUnlocked;

        ShipFlight ship;
        ShipWeapons weapons;
        PilotInput input;
        GazeTracker gaze;
        readonly List<Targetable> missileLocks = new List<Targetable>();
        readonly HashSet<Targetable> irst = new HashSet<Targetable>();
        readonly Dictionary<Targetable, float> unseen = new Dictionary<Targetable, float>();
        readonly HashSet<Targetable> reported = new HashSet<Targetable>();
        readonly HashSet<Targetable> warnedMissiles = new HashSet<Targetable>();

        public int MaxMissileLocks => weapons != null ? weapons.missileSlots : 6;
        Vector3 AimPos => aimOrigin != null ? aimOrigin.position : transform.position;
        Vector3 AimFwd => aimOrigin != null ? aimOrigin.forward : transform.forward;
        // 락온 영역 기준: 시선 조준 중이면 실제 시선 방향 (시선을 돌리면 락온이 풀림), 아니면 기수
        Vector3 ZoneOrigin => IsGazeAiming ? gaze.Origin : AimPos;
        Vector3 ZoneDir => IsGazeAiming ? gaze.GazeDirection : AimFwd;

        /// <summary>시선 조준 중 (버튼 + 아이트래커 신호).</summary>
        public bool IsGazeAiming => gaze != null && gaze.IsActive;

        /// <summary>미사일 무장: 락온 버튼 = 시선 방향 적을 락온 목록에 추가 (최대 6), 락온 버튼 + 발사 = 일제 발사.</summary>
        public bool IsGazeMissileSelect => weapons != null && weapons.Current == Weapon.Missile && !CursorModeActive;

        // 시선 락온 기준: 시선 신호(VR 머리 · 아이트래커)가 있으면 그 방향, 없으면 기수
        public Vector3 PickOrigin => gaze != null && gaze.HasSignal ? gaze.Origin : AimPos;
        public Vector3 PickDir => gaze != null && gaze.HasSignal ? gaze.RawDirection : AimFwd;
        public float MissileRange => Mathf.Min(missileLockRange, irstRange);
        bool prevLockKey;

        /// <summary>씬에 저장된 예전 거리(레이더 5 km · 미사일 락온 2 km)를 10 km로 한 번 올림.</summary>
        void UpgradeRangeSpec()
        {
            if (rangeSpecVersion >= 1) return;
            rangeSpecVersion = 1;
            if (irstRange <= 5000f) irstRange = 10000f;
            if (missileLockRange <= 2000f) missileLockRange = 10000f;
        }

        void OnValidate() => UpgradeRangeSpec();

        void Awake()
        {
            UpgradeRangeSpec();
            ship = GetComponent<ShipFlight>();
            weapons = GetComponent<ShipWeapons>();
            input = GetComponent<PilotInput>();
            gaze = GetComponent<GazeTracker>();
            if (viewCamera == null) viewCamera = GetComponentInChildren<Camera>();
            if (aimOrigin == null && viewCamera != null) aimOrigin = viewCamera.transform.parent;
        }

        void Start()
        {
            // 컴포넌트를 코드로 붙인 순서와 무관하게 (Awake 시점엔 아직 없었을 수 있음)
            if (weapons == null) weapons = GetComponent<ShipWeapons>();
            if (input == null) input = GetComponent<PilotInput>();
            if (gaze == null) gaze = GetComponent<GazeTracker>();
            if (gaze != null) gaze.SnapTarget = () => Targetable.Valid(LockTarget) ? LockTarget.Position : (Vector3?)null;
        }

        // ─────────────────────────────────────────────
        //  물리 스텝: 락온 + 리드 (무기보다 먼저 — 이번 스텝 발사 방향에 반영)
        // ─────────────────────────────────────────────
        void FixedUpdate()
        {
            var cmd = ship != null ? ship.Command : default;
            bool locked = input != null && input.InputLocked;
            // 락온 모드: 우클릭, 또는 시선 조준 중 (시선 주변 적 자동 락온)
            LockHeld = (cmd.lockOn || IsGazeAiming) && !locked && !CursorModeActive;
            FreeAimPoint = null;

            if (!LockHeld)
            {
                Release();
                ApplyFreeAim();
                return;
            }
            // 미사일: 자동 락온 없음 — 시선(없으면 기수)으로 보고 락온 버튼을 누른 적만 락온 목록에 (Update)
            if (weapons != null && weapons.Current == Weapon.Missile)
            {
                Release();
                return;
            }
            if (!Targetable.Valid(LockTarget) || !IsLockable(LockTarget, LockRange))
            {
                var best = FindBest();
                if (best == null)
                {
                    Release();
                    ApplyFreeAim();
                    return;
                }
                Acquire(best);
            }
            LeadPoint = ComputeLead(LockTarget);
            HasLead = true;
        }

        public float LockRange => weapons != null ? weapons.LockRange : 300f;

        /// <summary>락온 가능: 생존 + 사거리 + 영역(원뿔) 안 + 시야 확보.</summary>
        public bool IsLockable(Targetable t, float range)
        {
            if (!Targetable.Valid(t)) return false;
            if (Vector3.Distance(AimPos, t.Position) > range) return false;
            if (Vector3.Angle(ZoneDir, t.Position - ZoneOrigin) > lockConeDeg) return false;
            return HasLineOfSight(t);
        }

        Targetable FindBest()
        {
            Targetable best = null;
            float bestA = float.MaxValue;
            float range = LockRange;
            foreach (var t in Targetable.All)
            {
                if (t.faction != Faction.Enemy) continue;
                if (t.IsMissile && !lockEnemyMissiles) continue;
                if (!IsLockable(t, range)) continue;
                float a = Vector3.Angle(ZoneDir, t.Position - ZoneOrigin);
                if (a < bestA) { bestA = a; best = t; }
            }
            return best;
        }

        /// <summary>
        /// 락온이 없을 때 총구 방향: 시선 조준 중이면 시선 레이가 처음 맞는 지점(없으면 락온 거리 지점) — 보는 곳으로 탄이 감.
        /// 좌/우 총구와 눈 사이 시차가 있어도 그 지점에 모인다. 시선이 아니면 기수 정면.
        /// </summary>
        void ApplyFreeAim()
        {
            if (!IsGazeAiming) return;
            Vector3 from = gaze.Origin, dir = gaze.GazeDirection;
            float range = weapons != null ? weapons.RangeOf(weapons.Current) : 1800f;
            FreeAimPoint = Physics.Raycast(from, dir, out var hit, range, CombatLayers.SightMask, QueryTriggerInteraction.Collide)
                ? hit.point : from + dir * LockRange;
        }

        /// <summary>
        /// 시선 미사일 락온 후보: 레이더에 보이고 미사일 사거리 안 · 아직 락온 안 된 적 중
        /// 시선 방향에서 missileGazePickDeg 안이고 가장 가까운 것 (락온 버튼을 누르면 이게 추가됨).
        /// </summary>
        public Targetable GazeMissileCandidate()
        {
            if (!IsGazeMissileSelect) return null;
            Targetable best = null;
            float bestA = missileGazePickDeg;
            Vector3 o = PickOrigin, dir = PickDir;
            foreach (var t in MissileLockables())
            {
                if (missileLocks.Contains(t)) continue;
                if (Vector3.Distance(o, t.Position) > MissileRange) continue;
                float a = Vector3.Angle(dir, t.Position - o);
                if (a <= bestA) { bestA = a; best = t; }
            }
            return best;
        }

        /// <summary>조준 기준점에서 대상까지 레이 — 처음 맞는 것이 그 대상이어야 함 (잔해 차폐).</summary>
        public bool HasLineOfSight(Targetable t)
        {
            Vector3 from = AimPos;
            Vector3 to = t.Position - from;
            if (!Physics.Raycast(from, to, out var hit, to.magnitude + 5f, CombatLayers.SightMask, QueryTriggerInteraction.Collide))
                return true;   // 아무것도 안 맞음 (대상 충돌체가 없음) → 가린 것도 없음
            return Targetable.Of(hit.collider) == t;
        }

        /// <summary>
        /// 리드 조준점: 탄은 기체 속도를 이어받으므로 상대속도로 |r + v·t| = s·t 를 풂.
        /// 탄은 생성 다음 스텝부터 날므로 1스텝 지연만큼 목표를 먼저 옮겨 놓고 계산. 그 스텝 동안 탄은 월드에 멈춰 있으므로
        /// 목표는 상대속도가 아니라 자기 속도로 옮김 (상대속도로 옮기면 기체 속도 × dt ≈ 6 m 어긋남).
        /// </summary>
        Vector3 ComputeLead(Targetable t)
        {
            Vector3 rel = t.Velocity - (ship != null ? ship.Body.linearVelocity : Vector3.zero);
            Vector3 delayed = t.Position + t.Velocity * Time.fixedDeltaTime;
            Vector3 muzzle = weapons != null ? weapons.ActiveMuzzleWorld : AimPos;
            float speed = weapons != null ? weapons.BulletSpeed : 600f;
            float hitTime = Ballistics.InterceptTime(delayed - muzzle, rel, speed);
            LeadTime = Mathf.Max(hitTime, 0f);
            return hitTime <= 0f ? t.Position : delayed + rel * hitTime;
        }

        void Acquire(Targetable t)
        {
            LockTarget = t;
            LastLockSource = IsGazeAiming ? "gaze" : "rightclick";
            ReportContact(t);
            CombatLog.Post($"<color=#ff5544>TARGET LOCKED</color>  {t.Designation}  {Vector3.Distance(transform.position, t.Position):0}m");
            TargetLocked?.Invoke(t);
        }

        public void Release()
        {
            HasLead = false;
            if (ReferenceEquals(LockTarget, null)) return;   // 파괴된 대상도 풀어야 함 (Unity의 == null은 파괴된 객체에 true)
            LockTarget = null;
            TargetUnlocked?.Invoke();
        }

        public Vector3 AimDirection => AimFwd;
        public Vector3 AimPosition => AimPos;

        // ─────────────────────────────────────────────
        //  렌더 프레임: 레이더 · 미사일 락온 유지 · Alt 커서
        // ─────────────────────────────────────────────
        void Update()
        {
            // 미사일 Alt 커서 중에는 시선 끔 (Godot과 같음)
            if (gaze != null) gaze.Suppressed = CursorModeActive;
            ScanIrst();
            WatchIncoming();
            PruneMissileLocks(Time.deltaTime);
            UpdateMissileCursor();
            // 미사일: 락온 버튼을 누를 때마다 시선 방향 적 하나 추가
            bool key = ship != null && ship.Command.lockOn && (input == null || !input.InputLocked) && !CursorModeActive;
            if (key && !prevLockKey && IsGazeMissileSelect)
            {
                var c = GazeMissileCandidate();
                if (c != null) AddMissileLock(c);
                else if (missileLocks.Count < MaxMissileLocks) CombatLog.Post("<color=#ffcc44>MSL: NO TARGET IN GAZE</color>");
            }
            prevLockKey = key;
        }

        /// <summary>미사일 락온 목록에 추가 (이미 있으면 그대로, 가득 차면 안 함). 추가했으면 true.</summary>
        public bool AddMissileLock(Targetable t)
        {
            if (!Targetable.Valid(t) || missileLocks.Contains(t)) return false;
            if (missileLocks.Count >= MaxMissileLocks)
            {
                CombatLog.Post($"<color=#ffcc44>MSL LOCK FULL</color>  {MaxMissileLocks}/{MaxMissileLocks}");
                return false;
            }
            missileLocks.Add(t);
            unseen.Remove(t);
            CombatLog.Post($"<color=#ff5544>MSL LOCK</color>  {t.Designation}  ({missileLocks.Count}/{MaxMissileLocks})");
            MissileLockAdded?.Invoke(t);
            return true;
        }

        /// <summary>IRST: 전방위 모니터(360°) 위 + 감지 거리 + 가리는 것 없음. 적 기체만 (적 미사일 경보는 따로).</summary>
        void ScanIrst()
        {
            irst.Clear();
            foreach (var t in Targetable.All)
            {
                if (!t.IsEnemyShip || !t.IsAlive) continue;
                if (Vector3.Distance(transform.position, t.Position) > irstRange) continue;
                if (!HasLineOfSight(t)) continue;
                irst.Add(t);
                ReportContact(t);
            }
        }

        public bool IsIrstTracked(Targetable t) => t != null && irst.Contains(t);

        /// <summary>미사일 락온 가능 대상: 레이더(IRST)에 보이는 적 기체 + 레이더 거리 안 · 시야 확보된 적 미사일 (요격).</summary>
        public IEnumerable<Targetable> MissileLockables()
        {
            foreach (var t in irst) if (t.IsAlive) yield return t;
            foreach (var t in Targetable.All)
                if (IsVisibleEnemyMissile(t)) yield return t;
        }

        bool IsVisibleEnemyMissile(Targetable t) =>
            t != null && t.IsMissile && t.faction == Faction.Enemy && t.IsAlive
            && Vector3.Distance(transform.position, t.Position) <= irstRange && HasLineOfSight(t);
        public IEnumerable<Targetable> IrstTracked => irst;

        void ReportContact(Targetable t)
        {
            if (!t.IsEnemyShip || !reported.Add(t)) return;
            CombatLog.Post($"<color=#ffcc44>NEW CONTACT</color>  {t.Designation}  {Vector3.Distance(transform.position, t.Position):0}m");
            t.Destroyed += x => reported.Remove(x);
        }

        /// <summary>나를 쫓는 적 미사일: 처음 보이면 경보, 회피 · 요격되면 알림.</summary>
        void WatchIncoming()
        {
            foreach (var t in Targetable.All)
            {
                if (!t.IsMissile || t.faction != Faction.Enemy || t.Missile.target == null
                    || t.Missile.target.transform != transform || !warnedMissiles.Add(t))
                    continue;
                CombatLog.Post($"<color=#ff4433><b>INCOMING MISSILE</b></color>  {Vector3.Distance(transform.position, t.Position):0}m");
                t.Missile.TargetLost += _ => CombatLog.Post("<color=#77ff99>MISSILE EVADED</color>");
                t.Missile.ShotDown += _ => CombatLog.Post($"<color=#77ff99>MISSILE SHOT DOWN</color>  {t.Designation}");
                t.Destroyed += x => warnedMissiles.Remove(x);
            }
        }

        /// <summary>나를 쫓는 적 미사일 수 (HUD 경보).</summary>
        public int IncomingCount()
        {
            int n = 0;
            foreach (var t in Targetable.All)
                if (t.IsMissile && t.faction == Faction.Enemy && t.IsAlive && t.Missile.target != null
                    && t.Missile.target.transform == transform)
                    n++;
            return n;
        }

        // ─── 미사일 다중 락온 ───
        public void ToggleMissileLock(Targetable t)
        {
            if (missileLocks.Remove(t))
            {
                CombatLog.Post($"<color=#888888>MSL UNLOCK</color>  {t.Designation}  ({missileLocks.Count}/{MaxMissileLocks})");
                return;
            }
            if (missileLocks.Count >= MaxMissileLocks)
            {
                CombatLog.Post($"<color=#ffcc44>MSL LOCK FULL</color>  {MaxMissileLocks}/{MaxMissileLocks}");
                return;
            }
            missileLocks.Add(t);
            unseen.Remove(t);
            CombatLog.Post($"<color=#ff5544>MSL LOCK</color>  {t.Designation}  ({missileLocks.Count}/{MaxMissileLocks})");
        }

        /// <summary>미사일 락온 목록을 통째로 지정 (AI 우선순위 자동 락온). 적 기체만, 최대 칸 수 · 남은 발수까지.</summary>
        public int SetMissileLocks(IEnumerable<Targetable> targets)
        {
            missileLocks.Clear();
            unseen.Clear();
            int cap = Mathf.Min(MaxMissileLocks, weapons != null ? weapons.MissilesLeft : MaxMissileLocks);
            foreach (var t in targets)
            {
                if (missileLocks.Count >= cap) break;
                if (Targetable.Valid(t) && t.IsEnemyShip && !missileLocks.Contains(t)) missileLocks.Add(t);
            }
            return missileLocks.Count;
        }

        public void ClearMissileLocks()
        {
            missileLocks.Clear();
            unseen.Clear();
        }

        void PruneMissileLocks(float dt)
        {
            for (int i = missileLocks.Count - 1; i >= 0; i--)
            {
                var t = missileLocks[i];
                if (!Targetable.Valid(t))
                {
                    missileLocks.RemoveAt(i);
                    continue;
                }
                if (irst.Contains(t) || IsVisibleEnemyMissile(t))
                {
                    unseen.Remove(t);
                    continue;
                }
                unseen.TryGetValue(t, out float u);
                u += dt;
                if (u > missileLockMemory)
                {
                    missileLocks.RemoveAt(i);
                    unseen.Remove(t);
                    CombatLog.Post($"<color=#888888>MSL LOCK LOST</color>  {t.Designation}");
                }
                else unseen[t] = u;
            }
        }

        /// <summary>
        /// Alt 커서 (데스크톱, 미사일 무장): 누르는 동안 커서 표시 + 조종 정지.
        /// 보이는(IRST) 적 근처 클릭 = 락온 추가/해제, 빈 곳 클릭 = 락온된 적마다 1발씩 일제 발사.
        /// </summary>
        void UpdateMissileCursor()
        {
            bool want = weapons != null && weapons.Current == Weapon.Missile && KeyBindings.Held(KeyBindings.MissileCursor)
                        && Application.isFocused && (input == null || !input.InputLocked);
            if (want != CursorModeActive)
            {
                CursorModeActive = want;
                if (input != null && input.KeyboardMouse != null) input.KeyboardMouse.CursorMode = want;
            }
            var mouse = Mouse.current;
            if (!CursorModeActive || mouse == null || !mouse.leftButton.wasPressedThisFrame || viewCamera == null) return;

            Vector2 pos = mouse.position.ReadValue();
            float radius = missileClickRadiusPx * Screen.height / 1080f;
            Targetable best = null;
            foreach (var t in MissileLockables())
            {
                Vector3 sp = viewCamera.WorldToScreenPoint(t.Position);
                if (sp.z <= 0f) continue;
                float d = Vector2.Distance(sp, pos);
                if (d < radius) { radius = d; best = t; }
            }
            if (best == null) weapons.FireMissile();
            else ToggleMissileLock(best);
        }
    }
}
