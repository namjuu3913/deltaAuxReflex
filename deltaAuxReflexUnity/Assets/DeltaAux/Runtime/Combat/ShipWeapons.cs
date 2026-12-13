using System;
using DeltaAux.Flight;
using DeltaAux.Input;
using UnityEngine;

namespace DeltaAux.Combat
{
    public enum Weapon { Gun = 0, Rifle = 1, Missile = 2, Cannon = 3 }

    /// <summary>
    /// Ship weapons (Godot player.gd chapter 5 + energy sword). Values · rules are the same as the Godot version.
    ///
    /// Fire button rule: with the lock button held it fires the selected weapon, otherwise the energy sword (no sword for 0.25 s right after releasing lock).
    ///   1 VULCAN  6-barrel Gatling: 6000 rpm (fire rate ramps up during a 0.35 s spin-up), 1050 m/s, range 1.8 km, lock 1.5 km.
    ///             4 s of continuous fire overheats → no fire for 4 s. Left muzzle. Several rounds per physics step (small dispersion)
    ///   2 RAILGUN semi-auto (1 round per press), max 5 rounds/s, magazine 15 / reload 5 s (automatic when empty, R manual). Right muzzle. Damage 10 (SAM site in 3 rounds)
    ///             3000 m/s (Mach ~9), range 5 km, lock 4 km. Ionization trail beam when firing
    ///   3 MISSILE 6 launcher slots (8 s per slot), 30 rounds total, range 10 km, maneuver limit 35 G. One round per enemy in the
    ///             lock list (added one by one with gaze + lock click) — no auto-lock. Proximity fuze automatically if the target is an enemy missile (interception)
    ///   4 CANNON  120 mm smoothbore (tank gun) HE: 1 round loaded, auto reload 6 s after firing (a bit longer than the Leclerc autoloader).
    ///             Damage = missile damage (full on direct hit, reduced by distance within the blast radius). Explodes on impact · at end of range · by time fuze (when locked)
    /// Energy sword: slashes an enemy within 10 m inside a 35° frontal cone (10 damage); within 45 m, charges at 110 m/s then slashes. Boost wins over the charge.
    /// </summary>
    [RequireComponent(typeof(ShipFlight))]
    [DefaultExecutionOrder(-30)]
    public sealed class ShipWeapons : MonoBehaviour
    {
        static readonly string[] Names = { "VULCAN", "RAILGUN", "MISSILE", "CANNON" };
        public const int WeaponCount = 4;

        [Header("Muzzles (ship local, Godot positions with +Z as the nose)")]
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
        [Tooltip("Right after releasing the lock button, the fire button doesn't switch to the sword for this long")]
        public float meleeReleaseGrace = 0.25f;

        [Header("1 - Vulcan (30 mm Gatling · airburst rounds)")]
        [Tooltip("Max fire rate (per minute)")]
        public float gunRoundsPerMinute = 6000f;
        [Tooltip("Time until the barrels reach full speed (s) — fire rate ramps from 0 → max meanwhile")]
        public float gunSpinUpTime = 0.35f;
        [Tooltip("Round dispersion (cone half angle °)")]
        public float gunDispersionDeg = 0.2f;
        [Tooltip("Muzzle velocity (m/s)")]
        public float gunMuzzleVelocity = 1500f;
        [Tooltip("Distance the rounds travel (m)")]
        public float gunRange = 2600f;
        [Tooltip("Vulcan lock range (m)")]
        public float gunLockRange = 2000f;
        [Tooltip("Airburst rounds: proximity fuze · blast radius (m) — 0 = regular AP rounds")]
        public float gunBurstRadius = 7f;
        [Tooltip("When locked, program the time fuze to burst at the predicted intercept time (AHEAD style)")]
        public bool gunProgrammedFuse = true;
        [SerializeField, HideInInspector] int gunSpecVersion;
        [Tooltip("Damage per round (6000 rpm → 25 per second)")]
        public float gunDamage = 0.25f;
        [Tooltip("Recoil per round (impulse relative to ship mass 1)")]
        public float gunRecoilPerRound = 0.02f;
        public float gunOverheatTime = 4f;
        public float gunOverheatCooldown = 4f;
        public float gunHeatCoolRate = 0.5f;

        [Header("Aiming without lock (free aim)")]
        [Tooltip("When firing without a lock, compensate for inherited ship velocity so rounds go to the aim point (where the gaze/nose ray hits)")]
        public bool compensateInheritedVelocity = true;
        [Tooltip("Distance at which rounds converge when the aim ray hits nothing (m)")]
        public float freeAimConvergence = 1000f;

        [Header("2 - Railgun")]
        public float rifleFireInterval = 0.2f;
        public int rifleMagazineSize = 15;
        public float rifleReloadTime = 5f;
        [Tooltip("Railgun muzzle velocity (m/s) — experimental naval railgun level (Mach ~9)")]
        public float railMuzzleVelocity = 3000f;
        [Tooltip("Distance the rounds travel (m)")]
        public float railRange = 5000f;
        [Tooltip("Railgun lock range (m)")]
        public float railLockRange = 4000f;
        [Tooltip("Damage per round — destroys a SAM site (health 30) in 3 rounds")]
        public float rifleDamage = 10f;
        [SerializeField, HideInInspector] int railSpecVersion;
        public float rifleRecoilImpulse = 2f;
        [Tooltip("Firing trail beam length (m) · color")]
        public float railTrailLength = 600f;
        public Color railTrailColor = new Color(0.65f, 0.75f, 1f, 0.8f);

        [Header("4 - Cannon (120 mm smoothbore · HE)")]
        [Tooltip("Reload time (s) — a bit longer than the Leclerc autoloader (~5 s)")]
        public float cannonReloadTime = 6f;
        [Tooltip("Shell muzzle velocity (m/s)")]
        public float cannonMuzzleVelocity = 1600f;
        [Tooltip("Distance the shell travels (m) — airburst at the end")]
        public float cannonRange = 4000f;
        [Tooltip("Cannon lock range (m)")]
        public float cannonLockRange = 3500f;
        [Tooltip("Blast radius (m)")]
        public float cannonBlastRadius = 12f;
        [Tooltip("Damage fraction at the blast radius edge (center = 1)")]
        [Range(0f, 1f)] public float cannonEdgeDamageFraction = 0.4f;
        [Tooltip("When locked, program the time fuze to burst at the predicted intercept time")]
        public bool cannonProgrammedFuse = true;
        [Tooltip("Recoil (impulse relative to ship mass 1)")]
        public float cannonRecoilImpulse = 8f;
        public Color cannonFlashColor = new Color(1f, 0.75f, 0.35f, 0.9f);
        public Color cannonBlastColor = new Color(1f, 0.55f, 0.15f, 0.95f);
        /// <summary>Damage per round = missile damage (missile.damage).</summary>
        public float CannonDamage => missile != null ? missile.damage : 1000f;

        [Header("3 - Missile")]
        [Header("CIWS (Vulcan auto defense — voice command toggle_ciws)")]
        [Tooltip("CIWS engagement range (m). Capped at the Vulcan range if longer")]
        public float ciwsRange = 2000f;
        [Tooltip("Max angle from the nose the Vulcan arm can aim (°)")]
        [Range(10f, 180f)] public float ciwsMaxAngleDeg = 100f;
        [Tooltip("CIWS aim slew rate (°/s)")]
        public float ciwsSlewDeg = 240f;
        [Tooltip("Fire when the aiming error is within this (°)")]
        public float ciwsFireConeDeg = 2f;

        public int missileSlots = 6;
        public int missileTotal = 30;
        public float missileSlotCooldown = 8f;
        public MissileSpec missile = MissileSpec.Player();
        [Tooltip("Missile range (m) — self-destructs after flying this far. Lock range is ShipTargeting.missileLockRange")]
        public float missileRange = 10000f;

        // ── State (HUD) ──
        public Weapon Current { get; private set; } = Weapon.Gun;
        public float GunHeat { get; private set; }
        public float GunOverheatLeft { get; private set; }
        public int RifleAmmo { get; private set; }
        public float RifleReloadLeft { get; private set; }
        /// <summary>Time left until the cannon is loaded (0 = ready to fire).</summary>
        public float CannonReloadLeft { get; private set; }
        public bool CannonReady => CannonReloadLeft <= 0f;
        public int MissilesLeft { get; private set; }
        public bool IsLunging => lungeLeft > 0f;
        public bool IsFireMode => fireMode;
        public string WeaponName => Names[(int)Current];

        public event Action<Weapon> WeaponChanged;
        public event Action<Weapon> WeaponFired;
        public event Action<bool> MeleeSwung;                 // whether it was a charge
        public event Action<Targetable> MeleeHit;
        public event Action<HomingMissile> MissileFired;
        /// <summary>Live rounds fired (weapon, rounds this physics step) — the Vulcan fires several per step.</summary>
        public event Action<Weapon, int> RoundsFired;

        /// <summary>Vulcan barrel spin 0..1 (spin-up).</summary>
        public float GunSpin { get; private set; }

        /// <summary>Legacy CIWS priority — now only received, not used (CIWS only engages incoming enemy missiles). For bridge · log compatibility.</summary>
        public enum CiwsPriority { Auto, Missile, Aircraft }
        /// <summary>
        /// CIWS: when on, while the pilot isn't firing the Vulcan the AI automatically intercepts <b>only enemy missiles coming at me</b> with the Vulcan
        /// (same rounds · heat · overheat). Never shoots enemy ships · ground targets.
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

        // ── Per-weapon values ──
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

        /// <summary>Raises old Vulcan values saved in the scene (1050 m/s · 1.8 km range) to the 30 mm airburst values once.</summary>
        void UpgradeGunSpec()
        {
            if (gunSpecVersion >= 1) return;
            gunSpecVersion = 1;
            if (gunMuzzleVelocity <= 1050f) gunMuzzleVelocity = 1500f;
            if (gunRange <= 1800f) gunRange = 2600f;
            if (gunLockRange <= 1500f) gunLockRange = 2000f;
            if (gunBurstRadius <= 0f) gunBurstRadius = 7f;
        }

        /// <summary>Raises the old railgun damage saved in the scene (4) to the 3-round SAM kill value (10) once.</summary>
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

        /// <summary>Resets ammo · cooldowns · melee state (respawn).</summary>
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

        // ── One-shot input (Update) ──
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
            shootWasPressed = true;   // so a button held through the switch doesn't fire the rifle immediately
            CombatLog.Post($"<color=#77ddff>WEAPON</color>  {(int)w + 1} {Names[(int)w]}  RNG {RangeOf(w):0}m");
            WeaponChanged?.Invoke(w);
        }

        // ── Trigger (physics step) ──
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

            bool justPressed = pressed && !shootWasPressed;   // edge per physics step
            shootWasPressed = pressed;
            fireMode = c.lockOn && !locked;
            if (fireMode) fireGraceLeft = meleeReleaseGrace;
            else
            {
                fireGraceLeft = Mathf.Max(fireGraceLeft - dt, 0f);
                // (missile locks are added with the lock button — ShipTargeting. Lock button + fire = salvo)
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
                            // time fuze: when locked, at the predicted intercept time (one extra step since it doesn't move on the spawn step)
                            float fuse = gunProgrammedFuse && targeting != null && targeting.HasLead && targeting.LeadTime > 0f
                                ? targeting.LeadTime + Time.fixedDeltaTime : 0f;
                            FireVulcan(dt, AimFrom(muzzle), fuse);
                        }
                        break;
                    case Weapon.Rifle:
                        if (justPressed && rifleCd <= 0.001f && RifleReloadLeft <= 0f)
                        {
                            if (RifleAmmo > 0) Fire(Weapon.Rifle);
                            if (RifleAmmo <= 0) StartRifleReload();   // empty magazine → auto reload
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
            // CIWS: only while the pilot isn't firing the Vulcan (not during melee)
            bool pilotGun = gunFiring;
            CiwsFiring = false;
            if (!pilotGun && CiwsActive && GunOverheatLeft <= 0f && !IsLunging && meleeActiveLeft <= 0f)
                gunFiring = CiwsFiring = CiwsStep(dt);
            else if (!CiwsActive) CiwsTarget = null;
            if (!pilotGun && !CiwsFiring) SpinGun(dt, false);
            TickGunHeat(dt, gunFiring);
        }

        // ── CIWS (Vulcan auto) ──
        /// <summary>Picks a target, slews the Vulcan aim at the slew rate, and fires this step if within the error. true if fired.</summary>
        bool CiwsStep(float dt)
        {
            Vector3 muzzle = transform.TransformPoint(gunMuzzle);
            var t = CiwsPick(muzzle);
            if (t != CiwsTarget) { CiwsTarget = t; if (ciwsAim == Vector3.zero) ciwsAim = transform.forward; }
            if (t == null) { ciwsAim = Vector3.RotateTowards(ciwsAim, transform.forward, ciwsSlewDeg * Mathf.Deg2Rad * dt, 0f); return false; }

            Vector3 rel = t.Velocity - ship.Body.linearVelocity;
            Vector3 delayed = t.Position + t.Velocity * dt;   // spawn step: the round stays put in the world and only the target moves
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
        /// CIWS targets: within Vulcan range · arm angle · line of sight, <b>only enemy missiles coming at me</b> — aimed at me (guidance target = me),
        /// or approaching me even after losing their target. Soonest to impact first (distance ÷ closing speed).
        /// Enemy ships · ground targets · missiles that passed me and are receding are not engaged.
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
                float closing = dist > 0.01f ? Vector3.Dot(t.Velocity - myVel, -d / dist) : 0f;   // speed approaching me
                bool targetsMe = t.Missile != null && t.Missile.target != null && t.Missile.target.transform == transform;
                if (!targetsMe && closing <= 1f) continue;   // neither aimed at me nor approaching
                float score = closing > 1f ? dist / closing : dist / 1f;   // estimated time to impact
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
            GunSpin = Mathf.Clamp01(GunSpin + (firing ? rate : -rate * 0.5f) * dt);   // spins down slowly when stopping
            if (!firing) gunRoundAccum = 0f;
        }

        /// <summary>Vulcan: rounds this step = fire rate (with spin-up) × dt, leftover fraction carried to the next step.</summary>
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
                // rounds in the same step are staggered slightly forward along the travel direction so they don't stack on one point (firing time differences within the step)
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
        /// Firing direction. Locked: the lead point. Without lock: compensates inherited ship velocity so rounds reach the aimed point (where the gaze ray hits, otherwise where the nose/aim ray hits ·
        /// freeAimConvergence distance if nothing is hit) — while maneuvering the velocity vector and nose
        /// diverge and rounds drift sideways (300 m/s · 20° off → ~60 m at 1 km).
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
        /// Firing direction to hit a stationary point: round velocity = ship velocity + dir·speed, so relative to the round the point moves at -ship velocity.
        /// (The round stays at its world position on the spawn step, and the stationary point doesn't move either, so no delay correction.)
        /// </summary>
        public static Vector3 InheritCompensatedDir(Vector3 muzzle, Vector3 point, Vector3 shipVel, float speed)
        {
            Vector3 rel = -shipVel;
            float t = Ballistics.InterceptTime(point - muzzle, rel, speed);
            Vector3 aim = t > 0f ? point + rel * t : point;
            Vector3 d = aim - muzzle;
            return d.sqrMagnitude > 1e-6f ? d.normalized : (point - muzzle).normalized;
        }

        // ── Railgun ──
        void Fire(Weapon w)
        {
            rifleCd = rifleFireInterval;
            RifleAmmo--;
            Vector3 muzzle = transform.TransformPoint(rifleMuzzle);
            Vector3 dir = AimFrom(muzzle);
            BulletSystem.Instance.Fire(muzzle, dir, ship.Body.linearVelocity, railMuzzleVelocity, LifetimeOf(Weapon.Rifle),
                rifleDamage, Faction.Player, CombatLayers.PlayerShotMask, "rifle", 0.22f, 40f);
            // ionization trail: a light beam tapering forward from the muzzle and fading (effect only, unrelated to hit detection)
            CombatFx.Beam(muzzle, muzzle + dir * railTrailLength, railTrailColor, 0.18f, 0.3f);
            ship.Body.AddForce(-transform.forward * rifleRecoilImpulse, ForceMode.Impulse);
            RoundsFired?.Invoke(Weapon.Rifle, 1);
            WeaponFired?.Invoke(w);
        }

        // ── 120 mm smoothbore ──
        /// <summary>If loaded, fires 1 HE round → auto reload. true if fired.</summary>
        public bool FireCannon()
        {
            if (CannonReloadLeft > 0f)
            {
                CombatLog.Post($"<color=#888888>CANNON LOADING {CannonReloadLeft:0.0}s</color>");
                return false;
            }
            Vector3 muzzle = transform.TransformPoint(cannonMuzzle);
            Vector3 dir = Current == Weapon.Cannon ? AimFrom(muzzle) : transform.forward;
            // time fuze: when locked, at the predicted intercept time (one extra step since it doesn't move on the spawn step)
            float fuse = cannonProgrammedFuse && Current == Weapon.Cannon && targeting != null && targeting.HasLead && targeting.LeadTime > 0f
                ? targeting.LeadTime + Time.fixedDeltaTime : 0f;
            BulletSystem.Instance.FireShell(muzzle, dir, ship.Body.linearVelocity, cannonMuzzleVelocity, LifetimeOf(Weapon.Cannon),
                CannonDamage, Faction.Player, CombatLayers.PlayerShotMask, "cannon", cannonBlastRadius, cannonEdgeDamageFraction,
                fuse, cannonBlastColor, 0.35f, 3f);
            CombatFx.Explosion(muzzle + dir * 1.5f, cannonFlashColor, 2.5f, 0.12f, sound: false);   // muzzle flash (the gunshot is CombatAudio)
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

        // ── Missiles ──
        /// <summary>One round per target in the missile lock list (no launch if empty). Returns: the first missile launched (null if none).</summary>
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
        /// One round at a single specified target (outside the lock list, e.g. voice commands). Slot cooldown · rounds left same as FireMissile.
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
            float side = slot < missileSlots / 2 ? -1f : 1f;   // 3 left · 3 right, slightly different position per slot
            Vector3 local = missileMuzzle + new Vector3(side * (0.6f + 0.25f * (slot % 3)), -0.2f, 0f);
            Vector3 pos = transform.TransformPoint(local);
            Quaternion rot = Quaternion.LookRotation(target.Position - pos, transform.up);
            var m = HomingMissile.Launch(missile, Faction.Player, pos, rot, target, ship.Body.linearVelocity, missileRange);
            MissileFired?.Invoke(m);
            return m;
        }

        /// <summary>Number of launcher slots ready to fire now (at most the missiles left).</summary>
        public int ReadySlots
        {
            get
            {
                int free = 0;
                foreach (var cd in slotCd) if (cd <= 0f) free++;
                return Mathf.Min(free, MissilesLeft);
            }
        }

        /// <summary>Per-slot state (HUD): 1 = ready, 0~1 = cooldown progress, -1 = no missiles left.</summary>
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

        // ── Energy sword ──
        /// <summary>Among unoccluded enemies within maxDist inside the frontal cone, the one closest to the reticle.</summary>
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

        /// <summary>End of charge: restore the speed from when it started (so it doesn't ram straight into the enemy).</summary>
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
            meleeActiveLeft = 0f;   // one enemy per swing
            CombatLog.Post($"<color=#77ddff>SWORD HIT</color>  {t.Designation}");
            MeleeHit?.Invoke(t);
            t.GetComponent<IDamageable>()?.TakeDamage(meleeDamage, "sword");
        }

        void TickLunge(float dt)
        {
            lungeLeft -= dt;
            if (ship.IsBoosting)
            {
                lungeLeft = 0f;   // boost (pilot · AI evasion) wins — speed untouched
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
                EndLunge();   // arrived / timed out / blocked → slash
                BeginSwing();
                return;
            }
            Vector3 want = lungeTarget.Velocity + dir * meleeLungeSpeed;
            ship.Body.AddForce((want - ship.Body.linearVelocity) * ship.Body.mass, ForceMode.Impulse);
        }
    }
}
