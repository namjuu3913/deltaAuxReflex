using System;
using DeltaAux.Flight;
using DeltaAux.Input;
using UnityEngine;

namespace DeltaAux.Combat
{
    public enum Weapon { Gun = 0, Rifle = 1, Missile = 2, Cannon = 3 }

    /// <summary>
    /// 기체 무기 (Godot player.gd 5장 + 에너지 검). 값 · 규칙은 Godot판과 같다.
    ///
    /// 발사 버튼 규칙: 락온 버튼을 누르고 있으면 선택한 무기 발사, 아니면 에너지 검 (락온을 막 뗀 0.25 s는 검 안 나감).
    ///   1 VULCAN  6연장 개틀링: 분당 6000발(스핀업 0.35 s 동안 발사 속도가 올라감), 1050 m/s, 사거리 1.8 km, 락온 1.5 km.
    ///             연속 4 s 사격하면 과열 → 4 s 사격 불가. 왼쪽 총구. 탄은 물리 스텝당 여러 발 (작은 분산)
    ///   2 RAILGUN 반자동(누를 때 1발), 초당 최대 5발, 탄창 15 / 재장전 5 s (빈 탄창 자동, R 수동). 오른쪽 총구. 피해 10 (SAM 사이트 3발)
    ///             3000 m/s(마하 ~9), 사거리 5 km, 락온 4 km. 발사 시 이온화 궤적 빛줄기
    ///   3 MISSILE 발사대 6칸(칸마다 8 s), 총 30발, 사거리 10 km, 기동 한계 35 G. 락온 목록(시선 + 락온 클릭으로 하나씩)의
    ///             적마다 1발 — 자동 락온 없음. 표적이 적 미사일이면 근접신관 자동 (요격)
    ///   4 CANNON  120 mm 활강포(전차포) 고폭탄: 1발 장전, 쏘면 자동 재장전 6 s (르클레르 자동장전기보다 조금 김).
    ///             피해 = 미사일 피해 (직격 전부, 폭발 반경 안은 거리에 따라 줄어듦). 착탄 · 사거리 끝 · 시한신관(락온 시)에서 폭발
    /// 에너지 검: 정면 35° 안 10 m 적 베기(10 피해), 45 m 안이면 110 m/s 돌진 후 베기. 부스트가 돌진보다 우선.
    /// </summary>
    [RequireComponent(typeof(ShipFlight))]
    [DefaultExecutionOrder(-30)]
    public sealed class ShipWeapons : MonoBehaviour
    {
        static readonly string[] Names = { "VULCAN", "RAILGUN", "MISSILE", "CANNON" };
        public const int WeaponCount = 4;

        [Header("Muzzles (기체 로컬, Godot 위치를 +Z 기수로)")]
        public Vector3 gunMuzzle = new Vector3(-0.9f, -0.35f, 2.2f);
        public Vector3 rifleMuzzle = new Vector3(0.9f, -0.35f, 2.2f);
        public Vector3 missileMuzzle = new Vector3(0f, -0.35f, 2.2f);
        public Vector3 cannonMuzzle = new Vector3(0f, 0.45f, 2.6f);

        [Header("Melee — Energy Sword")]
        public float meleeDamage = 10f;
        public float meleeCooldown = 0.7f;
        public float meleeReach = 10f;
        public float meleeLungeRange = 45f;
        public float meleeHalfAngleDeg = 35f;
        public float meleeLungeSpeed = 110f;
        public float meleeLungeTime = 0.6f;
        public float meleeActiveTime = 0.2f;
        [Tooltip("락온 버튼을 막 뗀 직후 이 시간 동안은 발사 버튼이 검으로 바뀌지 않음")]
        public float meleeReleaseGrace = 0.25f;

        [Header("1 - Vulcan (30 mm 개틀링 · 공중 폭발탄)")]
        [Tooltip("최대 발사 속도 (분당)")]
        public float gunRoundsPerMinute = 6000f;
        [Tooltip("총열이 최대 속도로 돌기까지 (s) — 그동안 발사 속도가 0 → 최대로 올라감")]
        public float gunSpinUpTime = 0.35f;
        [Tooltip("탄 분산 (원뿔 반각 °)")]
        public float gunDispersionDeg = 0.2f;
        [Tooltip("탄속 (m/s)")]
        public float gunMuzzleVelocity = 1500f;
        [Tooltip("탄이 날아가는 거리 (m)")]
        public float gunRange = 2600f;
        [Tooltip("발칸 락온 거리 (m)")]
        public float gunLockRange = 2000f;
        [Tooltip("공중 폭발탄: 근접신관 · 폭발 반경 (m) — 0이면 일반 철갑탄")]
        public float gunBurstRadius = 7f;
        [Tooltip("락온 중이면 예측 요격 시간에 터지도록 시한신관 프로그래밍 (AHEAD식)")]
        public bool gunProgrammedFuse = true;
        [SerializeField, HideInInspector] int gunSpecVersion;
        [Tooltip("한 발 피해 (분당 6000발 → 초당 25)")]
        public float gunDamage = 0.25f;
        [Tooltip("한 발 반동 (기체 질량 1 기준 충격량)")]
        public float gunRecoilPerRound = 0.02f;
        public float gunOverheatTime = 4f;
        public float gunOverheatCooldown = 4f;
        public float gunHeatCoolRate = 0.5f;

        [Header("락온 없는 조준 (자유 조준)")]
        [Tooltip("락온 없이 쏠 때 기체 속도 상속을 보정해 조준점(시선/기수 레이가 맞은 곳)으로 탄을 보냄")]
        public bool compensateInheritedVelocity = true;
        [Tooltip("조준 레이가 아무것도 안 맞을 때 탄을 모을 거리 (m)")]
        public float freeAimConvergence = 1000f;

        [Header("2 - Railgun")]
        public float rifleFireInterval = 0.2f;
        public int rifleMagazineSize = 15;
        public float rifleReloadTime = 5f;
        [Tooltip("레일건 탄속 (m/s) — 실험용 함포 레일건 수준 (마하 ~9)")]
        public float railMuzzleVelocity = 3000f;
        [Tooltip("탄이 날아가는 거리 (m)")]
        public float railRange = 5000f;
        [Tooltip("레일건 락온 거리 (m)")]
        public float railLockRange = 4000f;
        [Tooltip("한 발 피해 — SAM 사이트(체력 30)를 3발에 격파")]
        public float rifleDamage = 10f;
        [SerializeField, HideInInspector] int railSpecVersion;
        public float rifleRecoilImpulse = 2f;
        [Tooltip("발사 궤적 빛줄기 길이 (m) · 색")]
        public float railTrailLength = 600f;
        public Color railTrailColor = new Color(0.65f, 0.75f, 1f, 0.8f);

        [Header("4 - Cannon (120 mm 활강포 · 고폭탄)")]
        [Tooltip("재장전 시간 (s) — 르클레르 자동장전기(~5 s)보다 조금 김")]
        public float cannonReloadTime = 6f;
        [Tooltip("포탄 탄속 (m/s)")]
        public float cannonMuzzleVelocity = 1600f;
        [Tooltip("포탄이 날아가는 거리 (m) — 끝나면 공중 폭발")]
        public float cannonRange = 4000f;
        [Tooltip("포 락온 거리 (m)")]
        public float cannonLockRange = 3500f;
        [Tooltip("폭발 반경 (m)")]
        public float cannonBlastRadius = 12f;
        [Tooltip("폭발 반경 끝에서의 피해 비율 (중심 = 1)")]
        [Range(0f, 1f)] public float cannonEdgeDamageFraction = 0.4f;
        [Tooltip("락온 중이면 예측 요격 시각에 터지도록 시한신관 프로그래밍")]
        public bool cannonProgrammedFuse = true;
        [Tooltip("반동 (기체 질량 1 기준 충격량)")]
        public float cannonRecoilImpulse = 8f;
        public Color cannonFlashColor = new Color(1f, 0.75f, 0.35f, 0.9f);
        public Color cannonBlastColor = new Color(1f, 0.55f, 0.15f, 0.95f);
        /// <summary>한 발 피해 = 미사일 피해 (missile.damage).</summary>
        public float CannonDamage => missile != null ? missile.damage : 1000f;

        [Header("3 - Missile")]
        [Header("CIWS (발칸 자동 방어 — 음성 명령 toggle_ciws)")]
        [Tooltip("CIWS 교전 거리 (m). 발칸 사거리보다 길면 발칸 사거리")]
        public float ciwsRange = 2000f;
        [Tooltip("발칸 팔이 겨눌 수 있는 기수 기준 최대 각도 (°)")]
        [Range(10f, 180f)] public float ciwsMaxAngleDeg = 100f;
        [Tooltip("CIWS 조준 선회 속도 (°/s)")]
        public float ciwsSlewDeg = 240f;
        [Tooltip("조준 오차가 이 안(°)이면 사격")]
        public float ciwsFireConeDeg = 2f;

        public int missileSlots = 6;
        public int missileTotal = 30;
        public float missileSlotCooldown = 8f;
        public MissileSpec missile = MissileSpec.Player();
        [Tooltip("미사일 사거리 (m) — 이만큼 날아가면 자폭. 락온 거리는 ShipTargeting.missileLockRange")]
        public float missileRange = 10000f;

        // ── 상태 (HUD) ──
        public Weapon Current { get; private set; } = Weapon.Gun;
        public float GunHeat { get; private set; }
        public float GunOverheatLeft { get; private set; }
        public int RifleAmmo { get; private set; }
        public float RifleReloadLeft { get; private set; }
        /// <summary>포 장전 남은 시간 (0 = 발사 가능).</summary>
        public float CannonReloadLeft { get; private set; }
        public bool CannonReady => CannonReloadLeft <= 0f;
        public int MissilesLeft { get; private set; }
        public bool IsLunging => lungeLeft > 0f;
        public bool IsFireMode => fireMode;
        public string WeaponName => Names[(int)Current];

        public event Action<Weapon> WeaponChanged;
        public event Action<Weapon> WeaponFired;
        public event Action<bool> MeleeSwung;                 // 돌진 여부
        public event Action<Targetable> MeleeHit;
        public event Action<HomingMissile> MissileFired;
        /// <summary>실탄이 나감 (무기, 이번 물리 스텝 발수) — 발칸은 스텝당 여러 발.</summary>
        public event Action<Weapon, int> RoundsFired;

        /// <summary>발칸 총열 회전 0..1 (스핀업).</summary>
        public float GunSpin { get; private set; }

        /// <summary>예전 CIWS 우선순위 — 지금은 받기만 하고 쓰지 않음 (CIWS는 날아오는 적 미사일만). 브리지 · 로그 호환용.</summary>
        public enum CiwsPriority { Auto, Missile, Aircraft }
        /// <summary>
        /// CIWS: 켜져 있으면 조종사가 발칸을 쏘지 않는 동안 AI가 발칸으로 <b>나에게 날아오는 적 미사일만</b> 자동 요격
        /// (같은 탄 · 열 · 과열). 적 기체 · 지상 목표는 절대 쏘지 않음.
        /// </summary>
        public bool CiwsActive { get; private set; }
        public CiwsPriority CiwsMode { get; private set; }
        public Targetable CiwsTarget { get; private set; }
        public bool CiwsFiring { get; private set; }
        public event Action<bool, CiwsPriority> CiwsChanged;
        Vector3 ciwsAim;

        public void SetCiws(bool active, CiwsPriority priority = CiwsPriority.Auto)
        {
            CiwsActive = active;
            CiwsMode = priority;
            if (!active) { CiwsTarget = null; CiwsFiring = false; }
            ciwsAim = transform.forward;
            CombatLog.Post(active
                ? "<color=#77ddff>CIWS ON</color>  VULCAN AUTO  INCOMING MISSILES ONLY"
                : "<color=#888888>CIWS OFF</color>");
            CiwsChanged?.Invoke(active, priority);
        }

        ShipFlight ship;
        ShipTargeting targeting;
        PilotInput input;
        EnergySwordFx sword;
        float gunRoundAccum;
        float fireCd, rifleCd, meleeCd, meleeActiveLeft, lungeLeft, fireGraceLeft;
        bool shootWasPressed, meleePress, fireMode;
        Targetable lungeTarget;
        Vector3 lungeEntryVelocity;
        float[] slotCd;

        // ── 무기별 값 ──
        public float SpeedOf(Weapon w) => w switch
        {
            Weapon.Rifle => railMuzzleVelocity,
            Weapon.Cannon => cannonMuzzleVelocity,
            _ => gunMuzzleVelocity,
        };
        public float RangeOf(Weapon w) => w switch
        {
            Weapon.Missile => targeting != null ? Mathf.Min(targeting.missileLockRange, targeting.irstRange) : 2000f,
            Weapon.Rifle => railRange,
            Weapon.Cannon => cannonRange,
            _ => gunRange,
        };
        public float LifetimeOf(Weapon w) => RangeOf(w) / SpeedOf(w);
        public float BulletSpeed => SpeedOf(Current);
        public float LockRange => Current switch
        {
            Weapon.Missile => targeting != null ? Mathf.Min(targeting.missileLockRange, targeting.irstRange) : 2000f,
            Weapon.Rifle => railLockRange,
            Weapon.Cannon => cannonLockRange,
            _ => gunLockRange,
        };
        public Vector3 ActiveMuzzleLocal => Current switch
        {
            Weapon.Rifle => rifleMuzzle,
            Weapon.Cannon => cannonMuzzle,
            _ => gunMuzzle,
        };
        public Vector3 ActiveMuzzleWorld => transform.TransformPoint(ActiveMuzzleLocal);

        /// <summary>씬에 저장된 예전 발칸 값(탄속 1050 m/s · 사거리 1.8 km)을 30 mm 공중 폭발탄 값으로 한 번 올림.</summary>
        void UpgradeGunSpec()
        {
            if (gunSpecVersion >= 1) return;
            gunSpecVersion = 1;
            if (gunMuzzleVelocity <= 1050f) gunMuzzleVelocity = 1500f;
            if (gunRange <= 1800f) gunRange = 2600f;
            if (gunLockRange <= 1500f) gunLockRange = 2000f;
            if (gunBurstRadius <= 0f) gunBurstRadius = 7f;
        }

        /// <summary>씬에 저장된 예전 레일건 피해(4)를 SAM 3발 격파 값(10)으로 한 번 올림.</summary>
        void UpgradeRailSpec()
        {
            if (railSpecVersion >= 1) return;
            railSpecVersion = 1;
            if (rifleDamage <= 4f) rifleDamage = 10f;
        }

        void OnValidate()
        {
            UpgradeGunSpec();
            UpgradeRailSpec();
        }

        void Awake()
        {
            UpgradeGunSpec();
            UpgradeRailSpec();
            ship = GetComponent<ShipFlight>();
            targeting = GetComponent<ShipTargeting>();
            input = GetComponent<PilotInput>();
            sword = GetComponentInChildren<EnergySwordFx>();
            ResetWeapons();
            ship.SpeedLimitSuspended = () => IsLunging;
            var hull = GetComponent<PlayerHull>();
            if (hull != null) hull.Respawned += ResetWeapons;
            CombatLayers.CheckLayers();
        }

        void Start()
        {
            if (targeting == null) targeting = GetComponent<ShipTargeting>();
            if (sword == null) sword = GetComponentInChildren<EnergySwordFx>();
        }

        /// <summary>탄약 · 쿨다운 · 근접 상태 초기화 (리스폰).</summary>
        public void ResetWeapons()
        {
            slotCd = new float[missileSlots];
            MissilesLeft = missileTotal;
            RifleAmmo = rifleMagazineSize;
            RifleReloadLeft = 0f;
            CannonReloadLeft = 0f;
            GunHeat = GunOverheatLeft = GunSpin = gunRoundAccum = 0f;
            fireCd = rifleCd = meleeCd = meleeActiveLeft = lungeLeft = 0f;
            lungeTarget = null;
            if (targeting != null)
            {
                targeting.Release();
                targeting.ClearMissileLocks();
            }
            if (sword != null) sword.Hide();
        }

        // ── one-shot 입력 (Update) ──
        void Update()
        {
            var c = ship.Command;
            if (c.weaponSelect != PilotWeapon.None) Select((Weapon)((int)c.weaponSelect - 1));
            if (c.weaponCycle != 0) Select((Weapon)(((int)Current + c.weaponCycle % WeaponCount + WeaponCount) % WeaponCount));
            if (c.reload && Current == Weapon.Rifle) StartRifleReload();
            if (c.fireMissile) FireMissile();
        }

        public void Select(Weapon w)
        {
            if (w == Current) return;
            Current = w;
            if (targeting != null) targeting.Release();
            shootWasPressed = true;   // 전환 직후 누르고 있던 버튼으로 소총이 바로 나가지 않게
            CombatLog.Post($"<color=#77ddff>WEAPON</color>  {(int)w + 1} {Names[(int)w]}  RNG {RangeOf(w):0}m");
            WeaponChanged?.Invoke(w);
        }

        // ── 방아쇠 (물리 스텝) ──
        void FixedUpdate()
        {
            float dt = Time.fixedDeltaTime;
            var c = ship.Command;
            bool locked = input != null && input.InputLocked;
            bool pressed = c.shoot && !locked && (targeting == null || !targeting.CursorModeActive);

            fireCd = Mathf.Max(fireCd - dt, 0f);
            rifleCd = Mathf.Max(rifleCd - dt, 0f);
            for (int i = 0; i < slotCd.Length; i++) slotCd[i] = Mathf.Max(slotCd[i] - dt, 0f);
            TickRifleReload(dt);
            TickCannonReload(dt);
            TickMelee(dt);

            bool justPressed = pressed && !shootWasPressed;   // 물리 스텝 기준 엣지
            shootWasPressed = pressed;
            fireMode = c.lockOn && !locked;
            if (fireMode) fireGraceLeft = meleeReleaseGrace;
            else
            {
                fireGraceLeft = Mathf.Max(fireGraceLeft - dt, 0f);
                // (미사일 락온 추가는 락온 버튼 — ShipTargeting. 락온 버튼 + 발사 = 일제 발사)
                if (justPressed && fireGraceLeft <= 0f)
                {
                    meleePress = true;
                    StartMelee();
                }
            }
            if (!pressed) meleePress = false;

            bool gunFiring = false;
            if (fireMode && !meleePress)
            {
                switch (Current)
                {
                    case Weapon.Gun:
                        gunFiring = pressed && GunOverheatLeft <= 0f;
                        if (gunFiring)
                        {
                            SpinGun(dt, true);
                            Vector3 muzzle = transform.TransformPoint(gunMuzzle);
                            // 시한신관: 락온 중이면 예측 요격 시각에 (생성 스텝은 안 움직이므로 한 스텝 더)
                            float fuse = gunProgrammedFuse && targeting != null && targeting.HasLead && targeting.LeadTime > 0f
                                ? targeting.LeadTime + Time.fixedDeltaTime : 0f;
                            FireVulcan(dt, AimFrom(muzzle), fuse);
                        }
                        break;
                    case Weapon.Rifle:
                        if (justPressed && rifleCd <= 0.001f && RifleReloadLeft <= 0f)
                        {
                            if (RifleAmmo > 0) Fire(Weapon.Rifle);
                            if (RifleAmmo <= 0) StartRifleReload();   // 빈 탄창 → 자동 재장전
                        }
                        break;
                    case Weapon.Missile:
                        if (justPressed) FireMissile();
                        break;
                    case Weapon.Cannon:
                        if (justPressed) FireCannon();
                        break;
                }
            }
            // CIWS: 조종사가 발칸을 안 쏘는 동안만 (근접 공격 중엔 안 함)
            bool pilotGun = gunFiring;
            CiwsFiring = false;
            if (!pilotGun && CiwsActive && GunOverheatLeft <= 0f && !IsLunging && meleeActiveLeft <= 0f)
                gunFiring = CiwsFiring = CiwsStep(dt);
            else if (!CiwsActive) CiwsTarget = null;
            if (!pilotGun && !CiwsFiring) SpinGun(dt, false);
            TickGunHeat(dt, gunFiring);
        }

        // ── CIWS (발칸 자동) ──
        /// <summary>표적을 골라 발칸 조준을 선회 속도로 돌리고, 오차 안이면 이번 스텝 사격. 쐈으면 true.</summary>
        bool CiwsStep(float dt)
        {
            Vector3 muzzle = transform.TransformPoint(gunMuzzle);
            var t = CiwsPick(muzzle);
            if (t != CiwsTarget) { CiwsTarget = t; if (ciwsAim == Vector3.zero) ciwsAim = transform.forward; }
            if (t == null) { ciwsAim = Vector3.RotateTowards(ciwsAim, transform.forward, ciwsSlewDeg * Mathf.Deg2Rad * dt, 0f); return false; }

            Vector3 rel = t.Velocity - ship.Body.linearVelocity;
            Vector3 delayed = t.Position + t.Velocity * dt;   // 생성 스텝: 탄은 월드에 멈춰 있고 표적만 움직임
            float hitTime = Ballistics.InterceptTime(delayed - muzzle, rel, gunMuzzleVelocity);
            if (hitTime <= 0f || hitTime > LifetimeOf(Weapon.Gun)) return false;
            Vector3 want = (delayed + rel * hitTime - muzzle).normalized;
            if (ciwsAim == Vector3.zero) ciwsAim = transform.forward;
            ciwsAim = Vector3.RotateTowards(ciwsAim, want, ciwsSlewDeg * Mathf.Deg2Rad * dt, 0f);
            if (Vector3.Angle(ciwsAim, want) > ciwsFireConeDeg) return false;

            SpinGun(dt, true);
            FireVulcan(dt, ciwsAim, gunProgrammedFuse ? hitTime + dt : 0f);
            return true;
        }

        /// <summary>
        /// CIWS 표적: 발칸 사거리 · 팔 각도 · 시야 안에서 <b>나에게 날아오는 적 미사일만</b> — 나를 노리거나(유도 표적 = 나),
        /// 표적을 잃었어도 나에게 다가오는 중인 것. 충돌까지 가장 빠른 것부터 (거리 ÷ 접근 속도).
        /// 적 기체 · 지상 목표 · 나를 지나쳐 멀어지는 미사일은 쏘지 않음.
        /// </summary>
        Targetable CiwsPick(Vector3 muzzle)
        {
            float range = Mathf.Min(ciwsRange, gunRange);
            Vector3 myVel = ship != null && ship.Body != null ? ship.Body.linearVelocity : Vector3.zero;
            Targetable best = null;
            float bestScore = float.MaxValue;
            var all = Targetable.All;
            for (int i = 0; i < all.Count; i++)
            {
                var t = all[i];
                if (t == null || !t.IsAlive || t.faction != Faction.Enemy || !t.IsMissile) continue;
                Vector3 d = t.Position - muzzle;
                float dist = d.magnitude;
                if (dist > range) continue;
                if (Vector3.Angle(transform.forward, d) > ciwsMaxAngleDeg) continue;
                float closing = dist > 0.01f ? Vector3.Dot(t.Velocity - myVel, -d / dist) : 0f;   // 나에게 다가오는 속도
                bool targetsMe = t.Missile != null && t.Missile.target != null && t.Missile.target.transform == transform;
                if (!targetsMe && closing <= 1f) continue;   // 나를 노리지도, 다가오지도 않음
                float score = closing > 1f ? dist / closing : dist / 1f;   // 충돌까지 예상 시간
                if (score >= bestScore) continue;
                if (targeting != null && !targeting.HasLineOfSight(t)) continue;
                bestScore = score;
                best = t;
            }
            return best;
        }

        void SpinGun(float dt, bool firing)
        {
            float rate = 1f / Mathf.Max(gunSpinUpTime, 0.01f);
            GunSpin = Mathf.Clamp01(GunSpin + (firing ? rate : -rate * 0.5f) * dt);   // 멈출 땐 천천히 감속
            if (!firing) gunRoundAccum = 0f;
        }

        /// <summary>발칸: 이번 스텝에 나갈 발수 = 발사 속도(스핀업 반영) × dt, 남는 소수는 다음 스텝으로.</summary>
        void FireVulcan(float dt, Vector3 dir, float fuse)
        {
            gunRoundAccum += gunRoundsPerMinute / 60f * Mathf.Max(GunSpin, 0.15f) * dt;
            int n = Mathf.FloorToInt(gunRoundAccum);
            if (n <= 0) return;
            gunRoundAccum -= n;
            Vector3 muzzle = transform.TransformPoint(gunMuzzle);
            Quaternion q = Quaternion.LookRotation(dir);
            float spread = Mathf.Tan(gunDispersionDeg * Mathf.Deg2Rad);
            for (int i = 0; i < n; i++)
            {
                Vector2 j = UnityEngine.Random.insideUnitCircle * spread;
                Vector3 d = (q * new Vector3(j.x, j.y, 1f)).normalized;
                // 같은 스텝의 탄은 진행 방향으로 조금씩 앞당겨 놓아 한 점에 겹치지 않게 (스텝 안 발사 시각 차)
                Vector3 o = muzzle + d * (gunMuzzleVelocity * dt * i / n);
                if (gunBurstRadius > 0f)
                    BulletSystem.Instance.FireAirburst(o, d, ship.Body.linearVelocity, gunMuzzleVelocity, LifetimeOf(Weapon.Gun),
                        gunDamage, Faction.Player, CombatLayers.PlayerShotMask, "bullet", gunBurstRadius, fuse, 0.1f, 9f);
                else
                    BulletSystem.Instance.Fire(o, d, ship.Body.linearVelocity, gunMuzzleVelocity, LifetimeOf(Weapon.Gun),
                        gunDamage, Faction.Player, CombatLayers.PlayerShotMask, "bullet", 0.07f, 9f);
            }
            ship.Body.AddForce(-transform.forward * gunRecoilPerRound * n, ForceMode.Impulse);
            RoundsFired?.Invoke(Weapon.Gun, n);
            WeaponFired?.Invoke(Weapon.Gun);
        }

        /// <summary>
        /// 발사 방향. 락온이면 리드점. 락온이 없으면 겨눈 점(시선 레이가 맞은 곳, 아니면 기수/조준 방향 레이가 맞은 곳 ·
        /// 안 맞으면 freeAimConvergence 거리)에 탄이 가도록 기체 속도 상속을 보정 — 기동 중엔 속도 벡터와 기수가
        /// 어긋나 탄이 옆으로 흘러감 (300 m/s · 20° 어긋남 → 1 km에서 ~60 m).
        /// </summary>
        Vector3 AimFrom(Vector3 muzzle)
        {
            if (targeting != null && targeting.HasLead) return (targeting.LeadPoint - muzzle).normalized;
            Vector3 point;
            if (targeting != null && targeting.FreeAimPoint.HasValue) point = targeting.FreeAimPoint.Value;
            else
            {
                Vector3 from = targeting != null ? targeting.AimPosition : muzzle;
                Vector3 dir = targeting != null ? targeting.AimDirection : transform.forward;
                float range = RangeOf(Current);
                point = Physics.Raycast(from, dir, out var hit, range, CombatLayers.SightMask, QueryTriggerInteraction.Collide)
                    ? hit.point : from + dir * Mathf.Min(freeAimConvergence, range);
            }
            if (!compensateInheritedVelocity || ship == null || ship.Body == null) return (point - muzzle).normalized;
            return InheritCompensatedDir(muzzle, point, ship.Body.linearVelocity, BulletSpeed);
        }

        /// <summary>
        /// 정지한 점을 맞히는 발사 방향: 탄 속도 = 기체 속도 + dir·speed 이므로 탄 기준으론 점이 -기체속도로 움직임.
        /// (탄은 생성 스텝에 월드 위치에 머무는데, 정지한 점도 안 움직이므로 지연 보정 없음.)
        /// </summary>
        public static Vector3 InheritCompensatedDir(Vector3 muzzle, Vector3 point, Vector3 shipVel, float speed)
        {
            Vector3 rel = -shipVel;
            float t = Ballistics.InterceptTime(point - muzzle, rel, speed);
            Vector3 aim = t > 0f ? point + rel * t : point;
            Vector3 d = aim - muzzle;
            return d.sqrMagnitude > 1e-6f ? d.normalized : (point - muzzle).normalized;
        }

        // ── 레일건 ──
        void Fire(Weapon w)
        {
            rifleCd = rifleFireInterval;
            RifleAmmo--;
            Vector3 muzzle = transform.TransformPoint(rifleMuzzle);
            Vector3 dir = AimFrom(muzzle);
            BulletSystem.Instance.Fire(muzzle, dir, ship.Body.linearVelocity, railMuzzleVelocity, LifetimeOf(Weapon.Rifle),
                rifleDamage, Faction.Player, CombatLayers.PlayerShotMask, "rifle", 0.22f, 40f);
            // 이온화 궤적: 총구에서 앞으로 가늘어지며 사라지는 빛줄기 (명중 판정과 무관한 연출)
            CombatFx.Beam(muzzle, muzzle + dir * railTrailLength, railTrailColor, 0.18f, 0.3f);
            ship.Body.AddForce(-transform.forward * rifleRecoilImpulse, ForceMode.Impulse);
            RoundsFired?.Invoke(Weapon.Rifle, 1);
            WeaponFired?.Invoke(w);
        }

        // ── 120 mm 활강포 ──
        /// <summary>장전돼 있으면 고폭탄 1발 → 자동 재장전. 쐈으면 true.</summary>
        public bool FireCannon()
        {
            if (CannonReloadLeft > 0f)
            {
                CombatLog.Post($"<color=#888888>CANNON LOADING {CannonReloadLeft:0.0}s</color>");
                return false;
            }
            Vector3 muzzle = transform.TransformPoint(cannonMuzzle);
            Vector3 dir = Current == Weapon.Cannon ? AimFrom(muzzle) : transform.forward;
            // 시한신관: 락온 중이면 예측 요격 시각에 (생성 스텝은 안 움직이므로 한 스텝 더)
            float fuse = cannonProgrammedFuse && Current == Weapon.Cannon && targeting != null && targeting.HasLead && targeting.LeadTime > 0f
                ? targeting.LeadTime + Time.fixedDeltaTime : 0f;
            BulletSystem.Instance.FireShell(muzzle, dir, ship.Body.linearVelocity, cannonMuzzleVelocity, LifetimeOf(Weapon.Cannon),
                CannonDamage, Faction.Player, CombatLayers.PlayerShotMask, "cannon", cannonBlastRadius, cannonEdgeDamageFraction,
                fuse, cannonBlastColor, 0.35f, 3f);
            CombatFx.Explosion(muzzle + dir * 1.5f, cannonFlashColor, 2.5f, 0.12f, sound: false);   // 포구 화염 (포성은 CombatAudio)
            ship.Body.AddForce(-dir * cannonRecoilImpulse, ForceMode.Impulse);
            CannonReloadLeft = cannonReloadTime;
            CombatLog.Post($"<color=#ffaa33>CANNON</color>  FIRE  RELOAD {cannonReloadTime:0}s");
            RoundsFired?.Invoke(Weapon.Cannon, 1);
            WeaponFired?.Invoke(Weapon.Cannon);
            return true;
        }

        void TickCannonReload(float dt)
        {
            if (CannonReloadLeft <= 0f) return;
            CannonReloadLeft -= dt;
            if (CannonReloadLeft > 0f) return;
            CannonReloadLeft = 0f;
            CombatLog.Post("<color=#77ddff>CANNON</color>  LOADED");
        }

        void TickGunHeat(float dt, bool firing)
        {
            if (GunOverheatLeft > 0f)
            {
                GunOverheatLeft -= dt;
                if (GunOverheatLeft <= 0f)
                {
                    GunOverheatLeft = 0f;
                    GunHeat = 0f;
                    CombatLog.Post("<color=#77ddff>GUN</color>  COOLED");
                }
                return;
            }
            if (firing)
            {
                GunHeat += dt / Mathf.Max(gunOverheatTime, 0.01f);
                if (GunHeat >= 1f)
                {
                    GunHeat = 1f;
                    GunOverheatLeft = gunOverheatCooldown;
                    CombatLog.Post($"<color=#ff5533>GUN OVERHEAT</color>  {gunOverheatCooldown:0}s");
                }
            }
            else GunHeat = Mathf.Max(GunHeat - gunHeatCoolRate * dt, 0f);
        }

        public bool StartRifleReload()
        {
            if (RifleReloadLeft > 0f || RifleAmmo >= rifleMagazineSize) return false;
            RifleReloadLeft = rifleReloadTime;
            CombatLog.Post($"<color=#ffaa33>RIFLE</color>  RELOADING  {rifleReloadTime:0}s");
            return true;
        }

        void TickRifleReload(float dt)
        {
            if (RifleReloadLeft <= 0f) return;
            RifleReloadLeft -= dt;
            if (RifleReloadLeft > 0f) return;
            RifleReloadLeft = 0f;
            RifleAmmo = rifleMagazineSize;
            CombatLog.Post($"<color=#77ddff>RIFLE</color>  RELOADED  {RifleAmmo}");
        }

        // ── 미사일 ──
        /// <summary>미사일 락온 목록의 대상마다 1발 (목록이 비면 발사 안 함). 반환: 처음 발사된 미사일 (없으면 null).</summary>
        public HomingMissile FireMissile()
        {
            var targets = new System.Collections.Generic.List<Targetable>();
            if (targeting != null)
                foreach (var t in targeting.MissileLocks)
                    if (Targetable.Valid(t)) targets.Add(t);
            if (targets.Count == 0)
            {
                CombatLog.Post("<color=#ffcc44>MISSILE: NO LOCK</color>");
                return null;
            }
            if (MissilesLeft <= 0)
            {
                CombatLog.Post("<color=#888888>MISSILE: EMPTY</color>");
                return null;
            }
            HomingMissile first = null;
            int fired = 0;
            foreach (var t in targets)
            {
                int slot = Array.FindIndex(slotCd, cd => cd <= 0f);
                if (slot < 0 || MissilesLeft <= 0) break;
                var m = LaunchMissile(t, slot);
                slotCd[slot] = missileSlotCooldown;
                MissilesLeft--;
                fired++;
                first ??= m;
            }
            if (fired == 0)
            {
                float min = float.MaxValue;
                foreach (var cd in slotCd) min = Mathf.Min(min, cd);
                CombatLog.Post($"<color=#888888>MISSILE RELOADING {min:0.0}s</color>");
                return null;
            }
            CombatLog.Post($"<color=#ffaa33>FOX 2 x{fired}</color>  MSL {MissilesLeft}/{missileTotal}");
            return first;
        }

        public enum MissileShot { Fired, NoTarget, Empty, Reloading }

        /// <summary>
        /// 지정 대상 하나에 한 발 (음성 명령 등 락온 목록 밖에서). 칸 쿨다운 · 남은 발수는 FireMissile 과 같음.
        /// </summary>
        public MissileShot FireMissileAt(Targetable target, out HomingMissile fired)
        {
            fired = null;
            if (!Targetable.Valid(target)) return MissileShot.NoTarget;
            if (MissilesLeft <= 0)
            {
                CombatLog.Post("<color=#888888>MISSILE: EMPTY</color>");
                return MissileShot.Empty;
            }
            int slot = Array.FindIndex(slotCd, cd => cd <= 0f);
            if (slot < 0)
            {
                float min = float.MaxValue;
                foreach (var cd in slotCd) min = Mathf.Min(min, cd);
                CombatLog.Post($"<color=#888888>MISSILE RELOADING {min:0.0}s</color>");
                return MissileShot.Reloading;
            }
            fired = LaunchMissile(target, slot);
            slotCd[slot] = missileSlotCooldown;
            MissilesLeft--;
            CombatLog.Post($"<color=#ffaa33>FOX 2</color>  {target.Designation}  MSL {MissilesLeft}/{missileTotal}");
            return MissileShot.Fired;
        }

        HomingMissile LaunchMissile(Targetable target, int slot)
        {
            float side = slot < missileSlots / 2 ? -1f : 1f;   // 좌 3 · 우 3, 칸마다 살짝 다른 위치
            Vector3 local = missileMuzzle + new Vector3(side * (0.6f + 0.25f * (slot % 3)), -0.2f, 0f);
            Vector3 pos = transform.TransformPoint(local);
            Quaternion rot = Quaternion.LookRotation(target.Position - pos, transform.up);
            var m = HomingMissile.Launch(missile, Faction.Player, pos, rot, target, ship.Body.linearVelocity, missileRange);
            MissileFired?.Invoke(m);
            return m;
        }

        /// <summary>지금 쏠 수 있는 발사대 칸 수 (남은 미사일 수 이하).</summary>
        public int ReadySlots
        {
            get
            {
                int free = 0;
                foreach (var cd in slotCd) if (cd <= 0f) free++;
                return Mathf.Min(free, MissilesLeft);
            }
        }

        /// <summary>칸별 상태 (HUD): 1 = 발사 가능, 0~1 = 쿨다운 진행률, -1 = 남은 미사일 없음.</summary>
        public float[] MissileSlotStates()
        {
            var o = new float[slotCd.Length];
            int budget = MissilesLeft;
            for (int i = 0; i < slotCd.Length; i++)
            {
                if (slotCd[i] > 0f) o[i] = 1f - slotCd[i] / Mathf.Max(missileSlotCooldown, 0.01f);
                else if (budget-- > 0) o[i] = 1f;
                else o[i] = -1f;
            }
            return o;
        }

        // ── 에너지 검 ──
        /// <summary>정면 원뿔 안 maxDist 이내, 가리지 않은 적 중 조준선에 가장 가까운 것.</summary>
        public Targetable FindMeleeTarget(float maxDist)
        {
            Vector3 fwd = targeting != null ? targeting.AimDirection : transform.forward;
            Targetable best = null;
            float bestA = meleeHalfAngleDeg;
            foreach (var t in Targetable.All)
            {
                if (!t.IsEnemyShip || !t.IsAlive) continue;
                Vector3 to = t.Position - transform.position;
                if (to.magnitude > maxDist) continue;
                float a = Vector3.Angle(fwd, to);
                if (a < bestA && (targeting == null || targeting.HasLineOfSight(t)))
                {
                    bestA = a;
                    best = t;
                }
            }
            return best;
        }

        public bool StartMelee()
        {
            if (meleeCd > 0f || IsLunging || ship.controlsSuspended) return false;
            meleeCd = meleeCooldown;
            if (!ship.IsBoosting && FindMeleeTarget(meleeReach) == null)
            {
                lungeTarget = FindMeleeTarget(meleeLungeRange);
                if (lungeTarget != null)
                {
                    lungeLeft = meleeLungeTime;
                    lungeEntryVelocity = ship.Body.linearVelocity;
                    if (sword != null) sword.ReadyPose();
                    MeleeSwung?.Invoke(true);
                    return true;
                }
            }
            BeginSwing();
            MeleeSwung?.Invoke(false);
            return true;
        }

        void BeginSwing()
        {
            meleeActiveLeft = meleeActiveTime;
            if (sword != null) sword.Swing();
        }

        /// <summary>돌진 종료: 들어갈 때의 속도로 되돌림 (적에게 그대로 들이받지 않게).</summary>
        void EndLunge()
        {
            lungeLeft = 0f;
            lungeTarget = null;
            ship.Body.AddForce((lungeEntryVelocity - ship.Body.linearVelocity) * ship.Body.mass, ForceMode.Impulse);
        }

        void TickMelee(float dt)
        {
            meleeCd = Mathf.Max(meleeCd - dt, 0f);
            if (IsLunging) TickLunge(dt);
            if (meleeActiveLeft <= 0f) return;
            meleeActiveLeft -= dt;
            var t = FindMeleeTarget(meleeReach);
            if (t == null) return;
            meleeActiveLeft = 0f;   // 한 번 휘두름에 한 명
            CombatLog.Post($"<color=#77ddff>SWORD HIT</color>  {t.Designation}");
            MeleeHit?.Invoke(t);
            t.GetComponent<IDamageable>()?.TakeDamage(meleeDamage, "sword");
        }

        void TickLunge(float dt)
        {
            lungeLeft -= dt;
            if (ship.IsBoosting)
            {
                lungeLeft = 0f;   // 부스트(조종사 · AI 회피)가 우선 — 속도는 건드리지 않음
                lungeTarget = null;
                if (sword != null) sword.Hide();
                return;
            }
            if (!Targetable.Valid(lungeTarget) || ship.controlsSuspended)
            {
                EndLunge();
                if (sword != null) sword.Hide();
                return;
            }
            Vector3 to = lungeTarget.Position - transform.position;
            Vector3 dir = to.normalized;
            bool blocked = ship.Assist != null && ship.Assist.IsBlockingDirection(dir);
            if (to.magnitude <= meleeReach || lungeLeft <= 0f || blocked)
            {
                EndLunge();   // 도착 / 시간 초과 / 막힘 → 베기
                BeginSwing();
                return;
            }
            Vector3 want = lungeTarget.Velocity + dir * meleeLungeSpeed;
            ship.Body.AddForce((want - ship.Body.linearVelocity) * ship.Body.mass, ForceMode.Impulse);
        }
    }
}
