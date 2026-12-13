using System.Collections;
using DeltaAux.Combat;
using DeltaAux.Flight;
using DeltaAux.Input;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>
    /// Weapons · lock-on · enemies · missiles verification (ships and enemies are built in code in an empty scene and checked with real physics).
    /// Layers are only assigned when the layer names exist, so it works without them.
    /// </summary>
    public sealed class CombatTests
    {
        GameObject ship;
        ShipWeapons weapons;
        ShipTargeting targeting;
        PlayerHull hull;
        PilotCommand cmd;

        static void SetLayer(GameObject go, string name)
        {
            int l = LayerMask.NameToLayer(name);
            if (l >= 0) go.layer = l;
        }

        [SetUp]
        public void SetUp()
        {
            ship = new GameObject("TestShip");
            SetLayer(ship, CombatLayers.Player);
            var rb = ship.AddComponent<Rigidbody>();
            rb.mass = 1f;
            ship.AddComponent<BoxCollider>().size = new Vector3(2f, 0.6f, 4f);
            ship.AddComponent<FlyByWire>();
            var flight = ship.AddComponent<ShipFlight>();
            cmd = default;
            flight.CommandProvider = () => cmd;
            var t = ship.AddComponent<Targetable>();
            t.kind = ContactKind.Player;
            t.faction = Faction.Player;
            hull = ship.AddComponent<PlayerHull>();

            var rig = new GameObject("Rig");
            rig.transform.SetParent(ship.transform, false);
            rig.transform.localPosition = new Vector3(0f, 0.15f, 0.5f);
            var cam = new GameObject("Cam").AddComponent<Camera>();
            cam.transform.SetParent(rig.transform, false);
            cam.fieldOfView = 80f;

            targeting = ship.AddComponent<ShipTargeting>();
            targeting.aimOrigin = rig.transform;
            targeting.viewCamera = cam;
            weapons = ship.AddComponent<ShipWeapons>();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var t in Object.FindObjectsByType<Targetable>(FindObjectsSortMode.None))
                Object.Destroy(t.gameObject);
            if (ship != null) Object.Destroy(ship);
            BulletSystem.Instance.Clear();
        }

        /// <summary>Stationary target bot (player tracking off: damping 0, distance conditions disabled).</summary>
        static EnemyBot Bot(Vector3 pos, Vector3 velocity, float health = 1f)
        {
            var go = new GameObject("Bot");
            SetLayer(go, CombatLayers.Enemy);
            var rb = go.AddComponent<Rigidbody>();
            rb.useGravity = false;
            go.AddComponent<SphereCollider>().radius = 1.5f;
            go.AddComponent<Targetable>().kind = ContactKind.Bot;
            var bot = go.AddComponent<EnemyBot>();
            bot.maxHealth = health;
            bot.ResetHealth();
            bot.approachForce = bot.orbitForce = bot.evadeForce = bot.distanceSpring = 0f;
            rb.linearDamping = 0f;
            go.transform.position = pos;
            rb.linearVelocity = velocity;
            return bot;
        }

        static IEnumerator Seconds(float s)
        {
            float end = Time.time + s;
            while (Time.time < end) yield return new WaitForFixedUpdate();
        }

        static IEnumerator Until(System.Func<bool> cond, float timeout)
        {
            float end = Time.time + timeout;
            while (!cond() && Time.time < end) yield return new WaitForFixedUpdate();
        }

        /// <summary>Dropping flares · chaff doesn't damage my own ship (bug where the flare light Quad's collider lingered for one physics step and collided).</summary>
        [UnityTest]
        public IEnumerator Countermeasures_DoNotDamageOwnShip()
        {
            var disp = ship.AddComponent<CountermeasureDispenser>();
            disp.pilotControls = false;
            float before = hull.Hull;
            for (int i = 0; i < 4; i++)
            {
                disp.DropFlare();
                disp.DropChaff();
                yield return Seconds(0.4f);
            }
            Assert.AreEqual(before, hull.Hull, 1e-3f, $"countermeasure hit own ship: {hull.LastImpactWith}");
            foreach (var c in Countermeasure.All) Object.Destroy(c.gameObject);
        }

        /// <summary>CIWS only engages incoming enemy missiles — doesn't shoot enemy ships even with 'aircraft' priority.</summary>
        [UnityTest]
        public IEnumerator Ciws_OnlyEngagesIncomingMissiles()
        {
            var bot = Bot(new Vector3(0f, 0f, 400f), Vector3.zero, 1000f);
            weapons.SetCiws(true, ShipWeapons.CiwsPriority.Aircraft);
            bool aimedAtBot = false;
            float end = Time.time + 0.8f;
            while (Time.time < end)
            {
                yield return new WaitForFixedUpdate();
                aimedAtBot |= weapons.CiwsTarget != null || weapons.CiwsFiring;
            }
            Assert.IsFalse(aimedAtBot, "enemy ships aren't CIWS targets");

            var m = HomingMissile.Launch(MissileSpec.Enemy(), Faction.Enemy, new Vector3(20f, 0f, 900f),
                Quaternion.LookRotation(Vector3.back), ship.GetComponent<Targetable>(), Vector3.zero);
            var mt = m.GetComponent<Targetable>();
            yield return Until(() => weapons.CiwsTarget != null, 3f);
            Assert.AreSame(mt, weapons.CiwsTarget, "aims at the missile coming at me");
            Object.Destroy(bot.gameObject);
        }

        [Test]
        public void InterceptTime_SolvesLeadTriangle()
        {
            Vector3 r = new Vector3(0f, 0f, 300f), v = new Vector3(40f, 0f, 0f);
            float s = 600f;
            float t = Ballistics.InterceptTime(r, v, s);
            Assert.Greater(t, 0f);
            Assert.AreEqual(s * t, (r + v * t).magnitude, 0.01f, "the round must be at the same place as the target at that time");
            Assert.Less(Ballistics.InterceptTime(r, new Vector3(0f, 0f, 700f), s), 0f, "no solution if receding faster than the round");
        }

        [UnityTest]
        public IEnumerator LockOn_AcquiresTargetInCone_NotOutside()
        {
            var ahead = Bot(new Vector3(0f, 0f, 150f), Vector3.zero);
            var side = Bot(new Vector3(150f, 0f, 20f), Vector3.zero);
            cmd = new PilotCommand { lockOn = true };
            yield return Seconds(0.1f);
            Assert.AreEqual(ahead.GetComponent<Targetable>(), targeting.LockTarget, "locks the enemy ahead");
            Assert.IsTrue(targeting.HasLead);
            Object.Destroy(ahead.gameObject);
            yield return Seconds(0.1f);
            Assert.IsNull(targeting.LockTarget, "enemies outside the zone (23.6°) aren't locked");
            Assert.IsNotNull(side);
        }

        [UnityTest]
        public IEnumerator Gun_WithLeadHitsCrossingTarget()
        {
            var bot = Bot(new Vector3(0f, 0f, 150f), new Vector3(25f, 0f, 0f));
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Until(() => bot == null, 2f);
            Assert.IsTrue(bot == null, "lead aiming must hit a 25 m/s crossing target");
        }

        [UnityTest]
        public IEnumerator Gun_WithoutLock_SwingsSwordInstead()
        {
            var bot = Bot(new Vector3(0f, 0f, 30f), Vector3.zero, health: 5f);
            cmd = new PilotCommand { shoot = true };   // no lock button → sword
            yield return Until(() => bot == null, 1.5f);
            Assert.IsTrue(bot == null, "charge and slash an enemy within 45 m (10 damage)");
            Assert.AreEqual(0, BulletSystem.Instance.Count, "guns must not fire");
        }

        [UnityTest]
        public IEnumerator Vulcan_SpinsUp_FiresAtGatlingRate_LockRange2000()
        {
            Assert.AreEqual(2000f, weapons.LockRange, "Vulcan lock range 2 km");
            Assert.AreEqual(2600f, weapons.RangeOf(Weapon.Gun));
            Assert.AreEqual(1500f, weapons.BulletSpeed, "30 mm muzzle velocity");
            int rounds = 0;
            weapons.RoundsFired += (w, n) => { if (w == Weapon.Gun) rounds += n; };
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Seconds(0.1f);
            int early = rounds;
            yield return Seconds(0.9f);
            Assert.Greater(rounds, 60, "6000 rpm class fire rate (dozens of rounds per second)");
            Assert.Less(early, 10, "spin-up — slow at first");
            Assert.Greater(weapons.GunSpin, 0.99f);
            cmd = default;
            yield return Seconds(0.2f);
            Assert.Less(weapons.GunSpin, 1f, "barrels spin down on release");
        }

        [UnityTest]
        public IEnumerator Railgun_HypervelocityHitsAt3km_LockRange4000()
        {
            weapons.Select(Weapon.Rifle);
            Assert.AreEqual(4000f, weapons.LockRange, "railgun lock range 4 km");
            Assert.AreEqual(3000f, weapons.BulletSpeed, "railgun muzzle velocity");
            var bot = Bot(new Vector3(0f, 0f, 3000f), Vector3.zero, health: 4f);
            cmd = new PilotCommand { lockOn = true };
            yield return Seconds(0.1f);
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Until(() => bot == null, 1.5f);
            Assert.IsTrue(bot == null, "hits a 3 km target in a little over 1 second");
        }

        [UnityTest]
        public IEnumerator Rifle_EmptiesMagazineThenReloads()
        {
            weapons.Select(Weapon.Rifle);
            weapons.rifleReloadTime = 0.5f;
            cmd = new PilotCommand { lockOn = true };   // so it doesn't start pressed right after switching weapons
            yield return Seconds(0.05f);
            for (int i = 0; i < weapons.rifleMagazineSize; i++)
            {
                cmd = new PilotCommand { lockOn = true, shoot = true };
                yield return Seconds(0.25f);
                cmd = new PilotCommand { lockOn = true };
                yield return Seconds(0.05f);
            }
            Assert.AreEqual(0, weapons.RifleAmmo);
            Assert.Greater(weapons.RifleReloadLeft, 0f, "empty magazine → auto reload");
            yield return Seconds(0.6f);
            Assert.AreEqual(weapons.rifleMagazineSize, weapons.RifleAmmo);
        }

        // ── 4 CANNON (120 mm smoothbore · HE) ──

        [Test]
        public void Cannon_Spec_Reload6s_DamageEqualsMissile()
        {
            Assert.AreEqual(Weapon.Cannon, (Weapon)((int)PilotWeapon.Cannon - 1), "input 4 = weapon Cannon");
            Assert.AreEqual(6f, weapons.cannonReloadTime, "reload 6 s (a bit longer than the Leclerc)");
            Assert.Greater(weapons.cannonBlastRadius, 0f, "has a blast radius");
            Assert.AreEqual(weapons.missile.damage, weapons.CannonDamage, "damage = missile damage");
            weapons.missile.damage = 321f;
            Assert.AreEqual(321f, weapons.CannonDamage, "cannon damage follows changes to missile damage");
            weapons.Select(Weapon.Cannon);
            Assert.AreEqual("CANNON", weapons.WeaponName);
            Assert.AreEqual(weapons.cannonLockRange, weapons.LockRange);
            Assert.AreEqual(weapons.cannonMuzzleVelocity, weapons.BulletSpeed);
        }

        [UnityTest]
        public IEnumerator Cannon_OneRoundThenReloads_NoFireWhileLoading()
        {
            weapons.Select(Weapon.Cannon);
            int rounds = 0;
            weapons.RoundsFired += (w, n) => { if (w == Weapon.Cannon) rounds += n; };
            cmd = new PilotCommand { lockOn = true };   // so it doesn't start pressed right after switching
            yield return Seconds(0.05f);
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Seconds(0.05f);
            Assert.AreEqual(1, rounds, "one press = 1 round");
            Assert.IsFalse(weapons.CannonReady);
            Assert.Greater(weapons.CannonReloadLeft, 5.8f, "6 s reload starts right after firing");

            cmd = new PilotCommand { lockOn = true };
            yield return Seconds(0.05f);
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Seconds(0.05f);
            Assert.AreEqual(1, rounds, "doesn't fire while reloading");

            weapons.ResetWeapons();
            weapons.cannonReloadTime = 0.3f;
            cmd = new PilotCommand { lockOn = true };
            yield return Seconds(0.05f);
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Seconds(0.05f);
            cmd = new PilotCommand { lockOn = true };
            yield return Seconds(0.4f);
            Assert.IsTrue(weapons.CannonReady, "loaded once the reload time passes");
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Seconds(0.05f);
            Assert.AreEqual(2, rounds, "1 more round after reloading");
        }

        [UnityTest]
        public IEnumerator Cannon_DirectHit_KillsTargetWithMissileDamage()
        {
            weapons.Select(Weapon.Cannon);
            weapons.missile.damage = 100f;
            var bot = Bot(new Vector3(0f, 0f, 800f), Vector3.zero, health: 99f);
            cmd = new PilotCommand { lockOn = true };
            yield return Seconds(0.1f);
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Until(() => bot == null, 1.5f);
            Assert.IsTrue(bot == null, "direct hit = missile damage (100) → destroys health 99");
        }

        [UnityTest]
        public IEnumerator Cannon_Blast_DamagesNearbyWithFalloff_NotOutsideRadius()
        {
            const float dmg = 100f, radius = 12f, edge = 0.4f;
            var direct = Bot(new Vector3(0f, 0f, 500f), Vector3.zero, health: 1000f);
            var near = Bot(new Vector3(6f, 0f, 500f), Vector3.zero, health: 1000f);    // off the shell's path, inside the radius
            var far = Bot(new Vector3(20f, 0f, 500f), Vector3.zero, health: 1000f);    // outside the radius
            yield return new WaitForFixedUpdate();
            BulletSystem.Instance.FireShell(new Vector3(0f, 0f, 400f), Vector3.forward, Vector3.zero, 1600f, 2f,
                dmg, Faction.Player, CombatLayers.PlayerShotMask, "cannon", radius, edge, 0f, Color.white);
            yield return Seconds(0.3f);

            Assert.AreEqual(1000f - dmg, direct.Health, 0.01f, "direct hit = full damage (not hit twice by the blast)");
            float d = Vector3.Distance(new Vector3(0f, 0f, 498.5f), near.transform.position);   // impact point = sphere surface
            float want = dmg * Mathf.Lerp(1f, edge, d / radius);
            Assert.AreEqual(1000f - want, near.Health, 1.5f, "inside the radius: damage reduced by distance");
            Assert.Less(near.Health, 1000f);
            Assert.Greater(near.Health, direct.Health, "side target takes less than the direct hit");
            Assert.AreEqual(1000f, far.Health, "no damage outside the radius");
            Assert.AreEqual(0, BulletSystem.Instance.Count, "the shell disappears on exploding");
        }

        [UnityTest]
        public IEnumerator Cannon_DetonatesAtEndOfRange()
        {
            // 0.1 s · 1000 m/s → self-destructs at 80~100 m (doesn't move on the spawn step), a target at 90 m · 5 m to the side is within the 12 m radius
            var bot = Bot(new Vector3(5f, 0f, 90f), Vector3.zero, health: 1000f);
            yield return new WaitForFixedUpdate();
            BulletSystem.Instance.FireShell(Vector3.zero, Vector3.forward, Vector3.zero, 1000f, 0.1f,
                100f, Faction.Player, CombatLayers.PlayerShotMask, "cannon", 12f, 0.4f, 0f, Color.white);
            yield return Seconds(0.3f);
            Assert.Less(bot.Health, 1000f, "explodes at the end of its range → damages a nearby target");
            Assert.AreEqual(0, BulletSystem.Instance.Count);
        }

        [UnityTest]
        public IEnumerator Missile_KillsLockedTarget()
        {
            weapons.Select(Weapon.Missile);
            var bot = Bot(new Vector3(30f, 10f, 400f), new Vector3(-15f, 0f, 0f), health: 6f);
            // pressing the lock button adds enemies within 8° of the gaze (nose), so only check there's no auto-lock without the button
            cmd = default;
            yield return Seconds(0.1f);
            Assert.IsNull(targeting.LockTarget, "missiles have no auto-lock");
            Assert.AreEqual(0, targeting.MissileLocks.Count, "nothing enters the list without the button");
            Assert.IsNull(weapons.FireMissile(), "no launch with an empty lock list");
            Assert.IsTrue(targeting.AddMissileLock(bot.GetComponent<Targetable>()), "look + lock button = added to the list");
            Assert.IsNotNull(weapons.FireMissile(), "launches at the locked target");
            Assert.AreEqual(weapons.missileTotal - 1, weapons.MissilesLeft);
            yield return Until(() => bot == null, 5f);
            Assert.IsTrue(bot == null, "missile hit");
        }

        [UnityTest]
        public IEnumerator EnemyMissile_DamagesHull()
        {
            var launcherGo = new GameObject("Launcher");
            SetLayer(launcherGo, CombatLayers.Enemy);
            launcherGo.AddComponent<Rigidbody>().useGravity = false;
            launcherGo.AddComponent<SphereCollider>().radius = 2.6f;
            launcherGo.AddComponent<Targetable>().kind = ContactKind.Launcher;
            launcherGo.transform.SetPositionAndRotation(new Vector3(0f, 0f, 200f), Quaternion.LookRotation(Vector3.back));
            var launcher = launcherGo.AddComponent<EnemyLauncher>();
            launcher.UseLauncherDefaults();
            launcher.launchInterval = 999f;
            launcher.firstLaunchDelay = 999f;
            yield return null;
            Assert.IsNotNull(launcher.Launch());
            float before = hull.Hull;
            yield return Until(() => hull.Hull < before, 6f);
            Assert.AreEqual(before - 25f, hull.Hull, 0.01f, "1 enemy missile = 25");
        }

        [UnityTest]
        public IEnumerator Bullets_ShootDownIncomingMissile()
        {
            var m = HomingMissile.Launch(MissileSpec.Enemy(), Faction.Enemy, new Vector3(20f, 0f, 250f),
                Quaternion.LookRotation(Vector3.back), ship.GetComponent<Targetable>(), Vector3.zero);
            bool shot = false;
            m.ShotDown += _ => shot = true;
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Until(() => shot || m == null, 4f);
            Assert.IsTrue(shot, "enemy missiles can be locked too → intercepted with lead fire");
            Assert.AreEqual(hull.maxHull, hull.Hull);
        }

        /// <summary>Player missile: fired at a locked enemy missile, the proximity fuze grows automatically and intercepts. Maneuver limit 35 G · range 10 km.</summary>
        [UnityTest]
        public IEnumerator Missile_InterceptsIncomingMissile_ProximityFuze_35G()
        {
            weapons.Select(Weapon.Missile);
            var enemy = HomingMissile.Launch(MissileSpec.Enemy(), Faction.Enemy, new Vector3(12f, 0f, 900f),
                Quaternion.LookRotation(Vector3.back), ship.GetComponent<Targetable>(), Vector3.zero);
            bool shot = false;
            enemy.ShotDown += _ => shot = true;
            yield return Seconds(0.1f);
            Assert.IsTrue(targeting.AddMissileLock(enemy.GetComponent<Targetable>()), "incoming missiles can go on the lock list too");
            var mine = weapons.FireMissile();
            Assert.IsNotNull(mine);
            Assert.AreEqual(10000f, mine.MaxDistance, "range 10 km");
            Assert.AreEqual(mine.spec.antiMissileProximityRadius, mine.FuzeRadius, "target is a missile → proximity fuze automatically");
            Assert.AreEqual(35f, mine.spec.maxG, "maneuver limit 35 G");
            Assert.LessOrEqual(mine.TurnRate, 35f * 9.81f / Mathf.Max(mine.Speed, 1f) + 1e-4f, "turn rate ≤ 35 G / speed");
            yield return Until(() => shot, 6f);
            Assert.IsTrue(shot, "intercepted with the proximity fuze");
            Assert.AreEqual(hull.maxHull, hull.Hull);
        }

        /// <summary>Large SAM coming head-on (command guided, beyond 2 km) — intercepted with 30 mm airburst rounds.</summary>
        [UnityTest]
        public IEnumerator Airburst_ShootsDownHeadOnSam()
        {
            var d = MissileData.CreateHeavySam();
            d.guidanceDelay = 100f;            // flies straight without guidance (no site — lost target self-destruct off too)
            d.lostTargetSelfDestruct = 0f;
            d.boostTime = 0f; d.sustainTime = 0f; d.gravity = false; d.dragK = 0f; d.minSpeed = 0f;
            var m = MissileController.Launch(d, Faction.Enemy, new Vector3(3f, 2f, 2400f),
                Quaternion.LookRotation(Vector3.back), new Vector3(0f, 0f, -450f), null);
            bool shot = false;
            m.ShotDown += _ => shot = true;
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Until(() => shot || m == null, 4f);
            Assert.IsTrue(shot, "head-on SAM (closing ~2 km/s) intercepted with airburst rounds");
            Assert.AreEqual(hull.maxHull, hull.Hull);
        }
    }
}
