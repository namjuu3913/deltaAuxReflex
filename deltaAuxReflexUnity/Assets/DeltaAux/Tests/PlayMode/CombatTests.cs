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
    /// 무기 · 락온 · 적 · 미사일 검증 (빈 씬에서 코드로 기체와 적을 만들어 실제 물리로 확인).
    /// 레이어가 없어도 동작하도록 레이어 이름이 있을 때만 지정한다.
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

        /// <summary>움직이지 않는 표적 봇 (플레이어 추적 끔: 감쇠 0, 거리 조건 비활성).</summary>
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

        /// <summary>플레어 · 채프 투하로 내 기체가 데미지를 받지 않음 (플레어 불빛 Quad의 콜라이더가 한 물리 스텝 남아 부딪히던 버그).</summary>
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

        /// <summary>CIWS는 날아오는 적 미사일만 — 'aircraft' 우선순위를 줘도 적 기체는 쏘지 않음.</summary>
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
            Assert.IsFalse(aimedAtBot, "적 기체는 CIWS 표적이 아님");

            var m = HomingMissile.Launch(MissileSpec.Enemy(), Faction.Enemy, new Vector3(20f, 0f, 900f),
                Quaternion.LookRotation(Vector3.back), ship.GetComponent<Targetable>(), Vector3.zero);
            var mt = m.GetComponent<Targetable>();
            yield return Until(() => weapons.CiwsTarget != null, 3f);
            Assert.AreSame(mt, weapons.CiwsTarget, "나에게 날아오는 미사일을 겨눔");
            Object.Destroy(bot.gameObject);
        }

        [Test]
        public void InterceptTime_SolvesLeadTriangle()
        {
            Vector3 r = new Vector3(0f, 0f, 300f), v = new Vector3(40f, 0f, 0f);
            float s = 600f;
            float t = Ballistics.InterceptTime(r, v, s);
            Assert.Greater(t, 0f);
            Assert.AreEqual(s * t, (r + v * t).magnitude, 0.01f, "탄이 그 시각에 목표와 같은 곳에 있어야 함");
            Assert.Less(Ballistics.InterceptTime(r, new Vector3(0f, 0f, 700f), s), 0f, "탄보다 빨리 멀어지면 해 없음");
        }

        [UnityTest]
        public IEnumerator LockOn_AcquiresTargetInCone_NotOutside()
        {
            var ahead = Bot(new Vector3(0f, 0f, 150f), Vector3.zero);
            var side = Bot(new Vector3(150f, 0f, 20f), Vector3.zero);
            cmd = new PilotCommand { lockOn = true };
            yield return Seconds(0.1f);
            Assert.AreEqual(ahead.GetComponent<Targetable>(), targeting.LockTarget, "정면 적 락온");
            Assert.IsTrue(targeting.HasLead);
            Object.Destroy(ahead.gameObject);
            yield return Seconds(0.1f);
            Assert.IsNull(targeting.LockTarget, "영역(23.6°) 밖 적은 락온 안 됨");
            Assert.IsNotNull(side);
        }

        [UnityTest]
        public IEnumerator Gun_WithLeadHitsCrossingTarget()
        {
            var bot = Bot(new Vector3(0f, 0f, 150f), new Vector3(25f, 0f, 0f));
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Until(() => bot == null, 2f);
            Assert.IsTrue(bot == null, "리드 조준으로 25 m/s 횡단 목표를 맞혀야 함");
        }

        [UnityTest]
        public IEnumerator Gun_WithoutLock_SwingsSwordInstead()
        {
            var bot = Bot(new Vector3(0f, 0f, 30f), Vector3.zero, health: 5f);
            cmd = new PilotCommand { shoot = true };   // 락온 버튼 없음 → 검
            yield return Until(() => bot == null, 1.5f);
            Assert.IsTrue(bot == null, "45 m 안 적에게 돌진 후 베기 (10 피해)");
            Assert.AreEqual(0, BulletSystem.Instance.Count, "총은 나가지 않아야 함");
        }

        [UnityTest]
        public IEnumerator Vulcan_SpinsUp_FiresAtGatlingRate_LockRange2000()
        {
            Assert.AreEqual(2000f, weapons.LockRange, "발칸 락온 거리 2 km");
            Assert.AreEqual(2600f, weapons.RangeOf(Weapon.Gun));
            Assert.AreEqual(1500f, weapons.BulletSpeed, "30 mm 탄속");
            int rounds = 0;
            weapons.RoundsFired += (w, n) => { if (w == Weapon.Gun) rounds += n; };
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Seconds(0.1f);
            int early = rounds;
            yield return Seconds(0.9f);
            Assert.Greater(rounds, 60, "분당 6000발급 연사 (1초에 수십 발)");
            Assert.Less(early, 10, "스핀업 — 처음엔 천천히");
            Assert.Greater(weapons.GunSpin, 0.99f);
            cmd = default;
            yield return Seconds(0.2f);
            Assert.Less(weapons.GunSpin, 1f, "손 떼면 총열 감속");
        }

        [UnityTest]
        public IEnumerator Railgun_HypervelocityHitsAt3km_LockRange4000()
        {
            weapons.Select(Weapon.Rifle);
            Assert.AreEqual(4000f, weapons.LockRange, "레일건 락온 거리 4 km");
            Assert.AreEqual(3000f, weapons.BulletSpeed, "레일건 탄속");
            var bot = Bot(new Vector3(0f, 0f, 3000f), Vector3.zero, health: 4f);
            cmd = new PilotCommand { lockOn = true };
            yield return Seconds(0.1f);
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Until(() => bot == null, 1.5f);
            Assert.IsTrue(bot == null, "3 km 표적을 1초 남짓 만에 명중");
        }

        [UnityTest]
        public IEnumerator Rifle_EmptiesMagazineThenReloads()
        {
            weapons.Select(Weapon.Rifle);
            weapons.rifleReloadTime = 0.5f;
            cmd = new PilotCommand { lockOn = true };   // 무기 전환 직후 눌린 상태로 시작하지 않게
            yield return Seconds(0.05f);
            for (int i = 0; i < weapons.rifleMagazineSize; i++)
            {
                cmd = new PilotCommand { lockOn = true, shoot = true };
                yield return Seconds(0.25f);
                cmd = new PilotCommand { lockOn = true };
                yield return Seconds(0.05f);
            }
            Assert.AreEqual(0, weapons.RifleAmmo);
            Assert.Greater(weapons.RifleReloadLeft, 0f, "빈 탄창 → 자동 재장전");
            yield return Seconds(0.6f);
            Assert.AreEqual(weapons.rifleMagazineSize, weapons.RifleAmmo);
        }

        // ── 4 CANNON (120 mm 활강포 · 고폭탄) ──

        [Test]
        public void Cannon_Spec_Reload6s_DamageEqualsMissile()
        {
            Assert.AreEqual(Weapon.Cannon, (Weapon)((int)PilotWeapon.Cannon - 1), "입력 4 = 무기 Cannon");
            Assert.AreEqual(6f, weapons.cannonReloadTime, "재장전 6 s (르클레르보다 조금 김)");
            Assert.Greater(weapons.cannonBlastRadius, 0f, "폭발 범위 있음");
            Assert.AreEqual(weapons.missile.damage, weapons.CannonDamage, "피해 = 미사일 피해");
            weapons.missile.damage = 321f;
            Assert.AreEqual(321f, weapons.CannonDamage, "미사일 피해를 바꾸면 포 피해도 따라감");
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
            cmd = new PilotCommand { lockOn = true };   // 전환 직후 눌린 상태로 시작하지 않게
            yield return Seconds(0.05f);
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Seconds(0.05f);
            Assert.AreEqual(1, rounds, "한 번 누르면 1발");
            Assert.IsFalse(weapons.CannonReady);
            Assert.Greater(weapons.CannonReloadLeft, 5.8f, "쏘면 바로 6 s 재장전 시작");

            cmd = new PilotCommand { lockOn = true };
            yield return Seconds(0.05f);
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Seconds(0.05f);
            Assert.AreEqual(1, rounds, "장전 중엔 안 나감");

            weapons.ResetWeapons();
            weapons.cannonReloadTime = 0.3f;
            cmd = new PilotCommand { lockOn = true };
            yield return Seconds(0.05f);
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Seconds(0.05f);
            cmd = new PilotCommand { lockOn = true };
            yield return Seconds(0.4f);
            Assert.IsTrue(weapons.CannonReady, "재장전 시간이 지나면 장전 완료");
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Seconds(0.05f);
            Assert.AreEqual(2, rounds, "장전 후 다시 1발");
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
            Assert.IsTrue(bot == null, "직격 = 미사일 피해 (100) → 체력 99 격파");
        }

        [UnityTest]
        public IEnumerator Cannon_Blast_DamagesNearbyWithFalloff_NotOutsideRadius()
        {
            const float dmg = 100f, radius = 12f, edge = 0.4f;
            var direct = Bot(new Vector3(0f, 0f, 500f), Vector3.zero, health: 1000f);
            var near = Bot(new Vector3(6f, 0f, 500f), Vector3.zero, health: 1000f);    // 탄 진로 밖, 반경 안
            var far = Bot(new Vector3(20f, 0f, 500f), Vector3.zero, health: 1000f);    // 반경 밖
            yield return new WaitForFixedUpdate();
            BulletSystem.Instance.FireShell(new Vector3(0f, 0f, 400f), Vector3.forward, Vector3.zero, 1600f, 2f,
                dmg, Faction.Player, CombatLayers.PlayerShotMask, "cannon", radius, edge, 0f, Color.white);
            yield return Seconds(0.3f);

            Assert.AreEqual(1000f - dmg, direct.Health, 0.01f, "직격 = 피해 전부 (폭발로 두 번 받지 않음)");
            float d = Vector3.Distance(new Vector3(0f, 0f, 498.5f), near.transform.position);   // 착탄점 = 구 표면
            float want = dmg * Mathf.Lerp(1f, edge, d / radius);
            Assert.AreEqual(1000f - want, near.Health, 1.5f, "반경 안: 거리에 따라 줄어든 피해");
            Assert.Less(near.Health, 1000f);
            Assert.Greater(near.Health, direct.Health, "옆 표적은 직격보다 적게");
            Assert.AreEqual(1000f, far.Health, "반경 밖은 피해 없음");
            Assert.AreEqual(0, BulletSystem.Instance.Count, "포탄은 폭발하며 사라짐");
        }

        [UnityTest]
        public IEnumerator Cannon_DetonatesAtEndOfRange()
        {
            // 0.1 s · 1000 m/s → 80~100 m 지점에서 자폭 (생성 스텝은 안 움직임), 90 m · 옆 5 m 표적은 반경 12 m 안
            var bot = Bot(new Vector3(5f, 0f, 90f), Vector3.zero, health: 1000f);
            yield return new WaitForFixedUpdate();
            BulletSystem.Instance.FireShell(Vector3.zero, Vector3.forward, Vector3.zero, 1000f, 0.1f,
                100f, Faction.Player, CombatLayers.PlayerShotMask, "cannon", 12f, 0.4f, 0f, Color.white);
            yield return Seconds(0.3f);
            Assert.Less(bot.Health, 1000f, "사거리 끝에서 폭발 → 근처 표적 피해");
            Assert.AreEqual(0, BulletSystem.Instance.Count);
        }

        [UnityTest]
        public IEnumerator Missile_KillsLockedTarget()
        {
            weapons.Select(Weapon.Missile);
            var bot = Bot(new Vector3(30f, 10f, 400f), new Vector3(-15f, 0f, 0f), health: 6f);
            // 락온 버튼을 누르면 시선(기수) 8° 안의 적이 추가되므로, 버튼 없이 자동 락온이 없는지만 봄
            cmd = default;
            yield return Seconds(0.1f);
            Assert.IsNull(targeting.LockTarget, "미사일은 자동 락온 없음");
            Assert.AreEqual(0, targeting.MissileLocks.Count, "버튼 없이 목록에 안 들어감");
            Assert.IsNull(weapons.FireMissile(), "락온 목록이 비면 발사 안 함");
            Assert.IsTrue(targeting.AddMissileLock(bot.GetComponent<Targetable>()), "보고 락온 버튼 = 목록에 추가");
            Assert.IsNotNull(weapons.FireMissile(), "락온 대상에게 발사");
            Assert.AreEqual(weapons.missileTotal - 1, weapons.MissilesLeft);
            yield return Until(() => bot == null, 5f);
            Assert.IsTrue(bot == null, "미사일 명중");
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
            Assert.AreEqual(before - 25f, hull.Hull, 0.01f, "적 미사일 1발 = 25");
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
            Assert.IsTrue(shot, "적 미사일도 락온 → 리드 사격으로 요격");
            Assert.AreEqual(hull.maxHull, hull.Hull);
        }

        /// <summary>플레이어 미사일: 적 미사일을 락온해 쏘면 근접신관이 자동으로 커지고 요격. 기동 한계 35 G · 사거리 10 km.</summary>
        [UnityTest]
        public IEnumerator Missile_InterceptsIncomingMissile_ProximityFuze_35G()
        {
            weapons.Select(Weapon.Missile);
            var enemy = HomingMissile.Launch(MissileSpec.Enemy(), Faction.Enemy, new Vector3(12f, 0f, 900f),
                Quaternion.LookRotation(Vector3.back), ship.GetComponent<Targetable>(), Vector3.zero);
            bool shot = false;
            enemy.ShotDown += _ => shot = true;
            yield return Seconds(0.1f);
            Assert.IsTrue(targeting.AddMissileLock(enemy.GetComponent<Targetable>()), "다가오는 미사일도 락온 목록에");
            var mine = weapons.FireMissile();
            Assert.IsNotNull(mine);
            Assert.AreEqual(10000f, mine.MaxDistance, "사거리 10 km");
            Assert.AreEqual(mine.spec.antiMissileProximityRadius, mine.FuzeRadius, "표적이 미사일 → 근접신관 자동");
            Assert.AreEqual(35f, mine.spec.maxG, "기동 한계 35 G");
            Assert.LessOrEqual(mine.TurnRate, 35f * 9.81f / Mathf.Max(mine.Speed, 1f) + 1e-4f, "선회율 ≤ 35 G / 속도");
            yield return Until(() => shot, 6f);
            Assert.IsTrue(shot, "근접신관으로 요격");
            Assert.AreEqual(hull.maxHull, hull.Hull);
        }

        /// <summary>정면으로 오는 대형 SAM(지령 유도, 2 km 밖) — 30 mm 공중 폭발탄으로 요격.</summary>
        [UnityTest]
        public IEnumerator Airburst_ShootsDownHeadOnSam()
        {
            var d = MissileData.CreateHeavySam();
            d.guidanceDelay = 100f;            // 유도 없이 직진 (포대 없음 — 표적 상실 자폭도 끔)
            d.lostTargetSelfDestruct = 0f;
            d.boostTime = 0f; d.sustainTime = 0f; d.gravity = false; d.dragK = 0f; d.minSpeed = 0f;
            var m = MissileController.Launch(d, Faction.Enemy, new Vector3(3f, 2f, 2400f),
                Quaternion.LookRotation(Vector3.back), new Vector3(0f, 0f, -450f), null);
            bool shot = false;
            m.ShotDown += _ => shot = true;
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Until(() => shot || m == null, 4f);
            Assert.IsTrue(shot, "정면 SAM (상대속도 ~2 km/s) 공중 폭발탄으로 요격");
            Assert.AreEqual(hull.maxHull, hull.Hull);
        }
    }
}
