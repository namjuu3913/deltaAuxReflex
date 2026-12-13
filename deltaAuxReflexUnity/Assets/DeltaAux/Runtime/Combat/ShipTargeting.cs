using System;
using System.Collections.Generic;
using DeltaAux.Flight;
using DeltaAux.Input;
using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.Combat
{
    /// <summary>
    /// Lock-on · radar (IRST) · missile multi-lock · lead aiming (Godot player.gd chapter 4 + radar part).
    ///
    /// The aiming reference is the nose (aimOrigin = front of the cockpit rig) and it is judged by angle, not screen → in VR the reticle
    /// stays fixed to the ship even when you turn your head. Same size as the Godot screen-based values:
    ///   lock zone = circle 26% of screen height (FOV 80) ≈ 23.6° cone from the nose.
    /// Radar (IRST) is based on the all-around monitor: any direction over 360° within detection range + not occluded (terrain etc.) is detected.
    ///
    /// While the lock button (right click · right stick button 3 · VR right grip) is held:
    ///   guns · rifle → auto-lock enemies (including enemy missiles) in the zone, within range and in line of sight + compute the lead point
    ///   missiles → no auto-lock
    /// Missile multi-lock (max 6): with missiles selected, each press of the lock button adds one enemy (enemy ship or enemy missile)
    ///   within missileGazePickDeg of the gaze (VR head · eye tracker, otherwise the nose) → fire while holding lock = salvo, one round per locked enemy.
    ///   Also Alt cursor clicks / AI priority (SetMissileLocks). Released if unseen by IRST for more than 2 seconds.
    /// </summary>
    [DefaultExecutionOrder(-40)]
    public sealed class ShipTargeting : MonoBehaviour
    {
        [Tooltip("Aiming reference (cockpit rig). Forward (+Z) = reticle direction")]
        public Transform aimOrigin;
        [Tooltip("Camera for IRST line-of-sight checks (pilot view)")]
        public Camera viewCamera;

        [Header("Lock-On")]
        [Tooltip("Lock zone half angle (°) — Godot lock_zone_size 0.26 @ FOV 80")]
        public float lockConeDeg = 23.6f;
        public bool lockEnemyMissiles = true;

        [Header("Radar (IRST)")]
        [Tooltip("Radar detection range (m) — all-around monitor 360°")]
        public float irstRange = 10000f;
        [Tooltip("Missile lock range (m, at most the radar detection range)")]
        public float missileLockRange = 10000f;
        [SerializeField, HideInInspector] int rangeSpecVersion;
        [Tooltip("Missiles: when the lock button is pressed, add the enemy within this angle (°) of the gaze direction to the lock list")]
        public float missileGazePickDeg = 8f;

        [Header("Missile multi-lock")]
        [Tooltip("Alt cursor click radius (px, at 1080p — scales with resolution)")]
        public float missileClickRadiusPx = 36f;
        [Tooltip("Keep a missile lock target for this long (s) after it disappears from IRST")]
        public float missileLockMemory = 2f;

        public Targetable LockTarget { get; private set; }
        public Vector3 LeadPoint { get; private set; }
        public bool HasLead { get; private set; }
        /// <summary>Predicted round flight time used for the lead (s, 0 if none) — time fuze of the Vulcan airburst rounds.</summary>
        public float LeadTime { get; private set; }
        public bool LockHeld { get; private set; }
        public IReadOnlyList<Targetable> MissileLocks => missileLocks;
        public bool CursorModeActive { get; private set; }
        /// <summary>Where the guns point during gaze aiming · with no lock. null = straight ahead of the nose.</summary>
        public Vector3? FreeAimPoint { get; private set; }
        /// <summary>Whether the last lock was by gaze ("gaze") or right click ("rightclick") — session log.</summary>
        public string LastLockSource { get; private set; } = "";
        public GazeTracker Gaze => gaze;

        public event Action<Targetable> TargetLocked;
        /// <summary>One added to the missile lock list (gaze + lock button).</summary>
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
        // lock zone reference: the actual gaze direction during gaze aiming (looking away releases the lock), otherwise the nose
        Vector3 ZoneOrigin => IsGazeAiming ? gaze.Origin : AimPos;
        Vector3 ZoneDir => IsGazeAiming ? gaze.GazeDirection : AimFwd;

        /// <summary>Gaze aiming active (button + eye tracker signal).</summary>
        public bool IsGazeAiming => gaze != null && gaze.IsActive;

        /// <summary>Missiles selected: lock button = add the enemy in the gaze direction to the lock list (max 6), lock button + fire = salvo.</summary>
        public bool IsGazeMissileSelect => weapons != null && weapons.Current == Weapon.Missile && !CursorModeActive;

        // gaze lock reference: the gaze signal direction (VR head · eye tracker) if present, otherwise the nose
        public Vector3 PickOrigin => gaze != null && gaze.HasSignal ? gaze.Origin : AimPos;
        public Vector3 PickDir => gaze != null && gaze.HasSignal ? gaze.RawDirection : AimFwd;
        public float MissileRange => Mathf.Min(missileLockRange, irstRange);
        bool prevLockKey;

        /// <summary>Raises old ranges saved in the scene (radar 5 km · missile lock 2 km) to 10 km once.</summary>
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
            // regardless of the order components were added in code (may not have existed yet at Awake)
            if (weapons == null) weapons = GetComponent<ShipWeapons>();
            if (input == null) input = GetComponent<PilotInput>();
            if (gaze == null) gaze = GetComponent<GazeTracker>();
            if (gaze != null) gaze.SnapTarget = () => Targetable.Valid(LockTarget) ? LockTarget.Position : (Vector3?)null;
        }

        // ─────────────────────────────────────────────
        //  Physics step: lock + lead (before weapons — affects this step's firing direction)
        // ─────────────────────────────────────────────
        void FixedUpdate()
        {
            var cmd = ship != null ? ship.Command : default;
            bool locked = input != null && input.InputLocked;
            // lock mode: right click, or during gaze aiming (auto-lock enemies around the gaze)
            LockHeld = (cmd.lockOn || IsGazeAiming) && !locked && !CursorModeActive;
            FreeAimPoint = null;

            if (!LockHeld)
            {
                Release();
                ApplyFreeAim();
                return;
            }
            // missiles: no auto-lock — only enemies looked at by gaze (otherwise nose) with the lock button pressed go into the lock list (Update)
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

        /// <summary>Lockable: alive + in range + inside the zone (cone) + in line of sight.</summary>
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
        /// Gun direction without a lock: during gaze aiming, the first point the gaze ray hits (otherwise a point at lock range) — rounds go where you look.
        /// Left/right guns converge on that point despite the parallax from the eyes. Without gaze, straight ahead of the nose.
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
        /// Gaze missile lock candidate: among enemies visible on radar, within missile range · not yet locked,
        /// the closest within missileGazePickDeg of the gaze direction (this is added when the lock button is pressed).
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

        /// <summary>Ray from the aiming reference to the target — the first hit must be that target (debris occlusion).</summary>
        public bool HasLineOfSight(Targetable t)
        {
            Vector3 from = AimPos;
            Vector3 to = t.Position - from;
            if (!Physics.Raycast(from, to, out var hit, to.magnitude + 5f, CombatLayers.SightMask, QueryTriggerInteraction.Collide))
                return true;   // nothing hit (target has no collider) → nothing occluding either
            return Targetable.Of(hit.collider) == t;
        }

        /// <summary>
        /// Lead aim point: rounds inherit the ship's velocity, so solve |r + v·t| = s·t with relative velocity.
        /// Rounds fly from the step after spawning, so the target is moved ahead by one step of delay first. During that step the round is stationary in the world,
        /// so the target moves by its own velocity, not the relative velocity (using relative velocity is off by ship speed × dt ≈ 6 m).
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
            if (ReferenceEquals(LockTarget, null)) return;   // destroyed targets must be released too (Unity's == null is true for destroyed objects)
            LockTarget = null;
            TargetUnlocked?.Invoke();
        }

        public Vector3 AimDirection => AimFwd;
        public Vector3 AimPosition => AimPos;

        // ─────────────────────────────────────────────
        //  Render frame: radar · missile lock upkeep · Alt cursor
        // ─────────────────────────────────────────────
        void Update()
        {
            // gaze off during the missile Alt cursor (same as Godot)
            if (gaze != null) gaze.Suppressed = CursorModeActive;
            ScanIrst();
            WatchIncoming();
            PruneMissileLocks(Time.deltaTime);
            UpdateMissileCursor();
            // missiles: each press of the lock button adds one enemy in the gaze direction
            bool key = ship != null && ship.Command.lockOn && (input == null || !input.InputLocked) && !CursorModeActive;
            if (key && !prevLockKey && IsGazeMissileSelect)
            {
                var c = GazeMissileCandidate();
                if (c != null) AddMissileLock(c);
                else if (missileLocks.Count < MaxMissileLocks) CombatLog.Post("<color=#ffcc44>MSL: NO TARGET IN GAZE</color>");
            }
            prevLockKey = key;
        }

        /// <summary>Adds to the missile lock list (unchanged if already there, ignored if full). true if added.</summary>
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

        /// <summary>IRST: on the all-around monitor (360°) + within detection range + not occluded. Enemy ships only (enemy missile warnings are separate).</summary>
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

        /// <summary>Missile-lockable targets: enemy ships visible on radar (IRST) + enemy missiles within radar range · in line of sight (interception).</summary>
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

        /// <summary>Enemy missiles chasing me: warn when first seen, notify when evaded · intercepted.</summary>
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

        /// <summary>Number of enemy missiles chasing me (HUD warning).</summary>
        public int IncomingCount()
        {
            int n = 0;
            foreach (var t in Targetable.All)
                if (t.IsMissile && t.faction == Faction.Enemy && t.IsAlive && t.Missile.target != null
                    && t.Missile.target.transform == transform)
                    n++;
            return n;
        }

        // ─── Missile multi-lock ───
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

        /// <summary>Sets the whole missile lock list (AI priority auto-lock). Enemy ships only, up to the slot count · rounds left.</summary>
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
        /// Alt cursor (desktop, missiles selected): shows the cursor + pauses flight control while held.
        /// Click near a visible (IRST) enemy = add/remove lock, click empty space = salvo, one round per locked enemy.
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
