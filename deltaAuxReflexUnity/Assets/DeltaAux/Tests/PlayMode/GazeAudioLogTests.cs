using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DeltaAux.Audio;
using DeltaAux.Combat;
using DeltaAux.Flight;
using DeltaAux.Input;
using DeltaAux.Session;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>시선 조준 · 합성 효과음 · 세션 로그 (4c). 아이트래커는 Feed()로, 로그는 임시 폴더에.</summary>
    public sealed class GazeAudioLogTests
    {
        GameObject ship;
        ShipTargeting targeting;
        ShipWeapons weapons;
        GazeTracker gaze;
        Camera cam;
        PilotCommand cmd;
        string tempDir;

        void Build(bool audio = false, bool logger = false)
        {
            ship = new GameObject("TestShip");
            ship.SetActive(false);
            int pl = LayerMask.NameToLayer(CombatLayers.Player);
            if (pl >= 0) ship.layer = pl;
            ship.AddComponent<Rigidbody>().mass = 1f;
            ship.AddComponent<BoxCollider>().size = new Vector3(2f, 0.6f, 4f);
            ship.AddComponent<FlyByWire>();
            ship.AddComponent<ShipFlight>().CommandProvider = () => cmd;
            var t = ship.AddComponent<Targetable>();
            t.kind = ContactKind.Player;
            t.faction = Faction.Player;
            ship.AddComponent<PlayerHull>();
            var rig = new GameObject("Rig");
            rig.transform.SetParent(ship.transform, false);
            rig.transform.localPosition = new Vector3(0f, 0.15f, 0.5f);
            cam = new GameObject("Cam").AddComponent<Camera>();
            cam.transform.SetParent(rig.transform, false);
            cam.fieldOfView = 80f;
            cam.farClipPlane = 5000f;
            targeting = ship.AddComponent<ShipTargeting>();
            targeting.aimOrigin = rig.transform;
            targeting.viewCamera = cam;
            weapons = ship.AddComponent<ShipWeapons>();
            gaze = ship.AddComponent<GazeTracker>();
            gaze.readXrDevices = false;   // 헤드셋이 연결돼 있어도 테스트 시선만
            gaze.receive = false;
            if (audio) ship.AddComponent<CockpitAudio>();
            if (logger)
            {
                tempDir = Path.Combine(Path.GetTempPath(), "deltaaux_logtest_" + System.Guid.NewGuid().ToString("N"));
                ship.AddComponent<SessionLogger>().overrideDir = tempDir;
            }
            ship.SetActive(true);
            cmd = default;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var t in Object.FindObjectsByType<Targetable>(FindObjectsSortMode.None)) Object.Destroy(t.gameObject);
            if (ship != null) Object.Destroy(ship);
            BulletSystem.Instance.Clear();
        }

        static Targetable Bot(Vector3 pos)
        {
            var go = new GameObject("Bot");
            go.SetActive(false);
            int el = LayerMask.NameToLayer(CombatLayers.Enemy);
            if (el >= 0) go.layer = el;
            go.AddComponent<Rigidbody>().useGravity = false;
            go.AddComponent<SphereCollider>().radius = 1.5f;
            var t = go.AddComponent<Targetable>();
            var e = go.AddComponent<EnemyBot>();
            e.approachForce = e.orbitForce = e.evadeForce = e.distanceSpring = 0f;
            go.transform.position = pos;
            go.SetActive(true);
            return t;
        }

        /// <summary>그 월드 점을 보고 있다는 시선 패킷 (0~1, 위가 0).</summary>
        void LookAt(Vector3 world)
        {
            Vector3 vp = cam.WorldToViewportPoint(world);
            gaze.Feed(new Vector2(vp.x, 1f - vp.y));
        }

        IEnumerator Frames(int n, System.Action each = null)
        {
            for (int i = 0; i < n; i++)
            {
                each?.Invoke();
                yield return new WaitForFixedUpdate();
                yield return null;
            }
        }

        [UnityTest]
        public IEnumerator Gaze_LocksWhatThePilotLooksAt_NotTheNose()
        {
            Build();
            var ahead = Bot(new Vector3(0f, 0f, 150f));
            var side = Bot(Quaternion.Euler(0f, 35f, 0f) * Vector3.forward * 150f);   // 기수 영역(23.6°) 밖
            cmd = new PilotCommand { gazeAim = true };
            yield return Frames(20, () => LookAt(side.Position));
            Assert.IsTrue(gaze.IsActive, "버튼 + 신호 → 시선 조준");
            Assert.AreEqual(side, targeting.LockTarget, "시선 주변 적 자동 락온 (우클릭 없이)");
            Assert.AreEqual("gaze", targeting.LastLockSource);
            Assert.IsTrue(gaze.IsSnapped, "조준 서클이 대상에 붙음");
            cmd = new PilotCommand { lockOn = true };   // 시선 없이 우클릭 → 기수 기준
            yield return Frames(10);
            Assert.AreEqual(ahead, targeting.LockTarget);
            Assert.AreEqual("rightclick", targeting.LastLockSource);
        }

        [UnityTest]
        public IEnumerator Gaze_NoSignal_FallsBackToNose()
        {
            Build();
            var ahead = Bot(new Vector3(0f, 0f, 150f));
            cmd = new PilotCommand { gazeAim = true, lockOn = true };   // 패킷 없음
            yield return Frames(10);
            Assert.IsFalse(gaze.IsActive);
            Assert.AreEqual(ahead, targeting.LockTarget);
        }

        [UnityTest]
        public IEnumerator Gaze_MissileWeapon_LockKeyAddsLookedAtTarget_FireSalvo()
        {
            Build();
            Bot(new Vector3(0f, 0f, 400f));
            var right = Bot(Quaternion.Euler(0f, 30f, 0f) * Vector3.forward * 400f);
            var left = Bot(Quaternion.Euler(0f, -25f, 0f) * Vector3.forward * 400f);
            weapons.Select(Weapon.Missile);

            // 보기만 하면 후보만 (락온 안 됨)
            cmd = default;
            yield return Frames(12, () => LookAt(right.Position));   // IRST가 잡을 때까지
            Assert.IsTrue(targeting.IsGazeMissileSelect);
            Assert.AreEqual(right, targeting.GazeMissileCandidate());
            Assert.AreEqual(0, targeting.MissileLocks.Count, "보기만 해서는 락온 안 됨");

            // 락온 키 = 보고 있는 적 추가
            cmd = new PilotCommand { lockOn = true };
            yield return Frames(3, () => LookAt(right.Position));
            CollectionAssert.Contains(targeting.MissileLocks.ToList(), right, "시선 + 락온 키 = 락온");
            Assert.AreEqual(1, targeting.MissileLocks.Count, "누르고 있는 동안 한 번만");

            // 다른 적을 보고 다시 누름 → 추가 (최대 6)
            cmd = default;
            yield return Frames(3, () => LookAt(left.Position));
            Assert.AreEqual(left, targeting.GazeMissileCandidate(), "이미 락온한 적은 후보에서 빠짐");
            cmd = new PilotCommand { lockOn = true };
            yield return Frames(3, () => LookAt(left.Position));
            Assert.AreEqual(2, targeting.MissileLocks.Count);
            CollectionAssert.Contains(targeting.MissileLocks.ToList(), left);
            Assert.AreEqual(weapons.missileTotal, weapons.MissilesLeft, "아직 발사 안 함");

            // 락온 키를 누른 채 발사 = 락온된 적마다 1발씩 일제히
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Frames(3, () => LookAt(left.Position));
            Assert.AreEqual(weapons.missileTotal - 2, weapons.MissilesLeft, "2발 일제 발사");
        }

        [UnityTest]
        public IEnumerator Gaze_MissileLocks_CapAtSix()
        {
            Build();
            var bots = new List<Targetable>();
            for (int i = 0; i < 7; i++) bots.Add(Bot(Quaternion.Euler(0f, -36f + i * 12f, 0f) * Vector3.forward * 500f));
            weapons.Select(Weapon.Missile);
            yield return Frames(5);
            int added = 0;
            foreach (var b in bots) if (targeting.AddMissileLock(b)) added++;
            Assert.AreEqual(targeting.MaxMissileLocks, added);
            Assert.AreEqual(6, targeting.MissileLocks.Count, "최대 6");
        }

        [UnityTest]
        public IEnumerator Audio_IncomingMissile_PlaysLaunchAndWarningLoop()
        {
            Build(audio: true);
            var played = new List<string>();
            ship.GetComponent<CockpitAudio>().SoundPlayed += (id, cat) => played.Add(id);
            HomingMissile.Launch(MissileSpec.Enemy(), Faction.Enemy, new Vector3(0f, 0f, 600f),
                Quaternion.LookRotation(Vector3.back), ship.GetComponent<Targetable>(), Vector3.zero);
            yield return Frames(5);
            CollectionAssert.Contains(played, "msl_launch");
            CollectionAssert.Contains(played, "msl_warn start");
        }

        [UnityTest]
        public IEnumerator SessionLog_WritesGodotCompatibleFiles()
        {
            Build(logger: true);
            var bot = Bot(new Vector3(0f, 0f, 150f));
            cmd = new PilotCommand { lockOn = true, shoot = true };
            yield return Frames(30);
            var logger = ship.GetComponent<SessionLogger>();
            string stamp = logger.Stamp;
            Object.Destroy(ship);   // 종료 → 요약 · 파일 닫기
            ship = null;
            yield return null;

            string framesPath = Path.Combine(tempDir, $"session_{stamp}_frames.csv");
            string eventsPath = Path.Combine(tempDir, $"session_{stamp}_events.csv");
            Assert.IsTrue(File.Exists(framesPath));
            Assert.IsTrue(File.Exists(Path.Combine(tempDir, $"session_{stamp}_summary.txt")));
            var lines = File.ReadAllLines(framesPath);
            Assert.Greater(lines.Length, 2, "30 Hz 샘플");
            int cols = lines[0].Split(',').Length;
            Assert.AreEqual(58, cols, "Godot frames.csv와 같은 열 수");
            Assert.AreEqual(cols, lines[1].Split(',').Length, "행의 열 수 = 머리글");
            var ev = File.ReadAllText(eventsPath);
            StringAssert.Contains(",clock,", ev);
            StringAssert.Contains(",lock,", ev);
            StringAssert.Contains(",shot,GUN", ev);
            StringAssert.Contains(",end,", ev);
            Assert.IsNotNull(bot);
            Directory.Delete(tempDir, true);
        }
    }
}
