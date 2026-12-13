using System.Collections;
using DeltaAux.Combat;
using DeltaAux.Flight;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    public sealed class FloatingOriginTests
    {
        GameObject ship, marker, botGo;

        [TearDown]
        public void TearDown()
        {
            foreach (var go in new[] { ship, marker, botGo })
                if (go != null) Object.Destroy(go);
            BulletSystem.Instance.Clear();
        }

        [UnityTest]
        public IEnumerator FarFromOrigin_ShiftsWorld_KeepsRelativeLayout_AndCaches()
        {
            Vector3 startOffset = FloatingOrigin.Offset;
            ship = new GameObject("FO Ship");
            ship.SetActive(false);
            var rb = ship.AddComponent<Rigidbody>();
            rb.useGravity = false;
            rb.isKinematic = true;
            rb.interpolation = RigidbodyInterpolation.Interpolate;
            ship.transform.position = new Vector3(2500f, 300f, -1800f);
            ship.SetActive(true);

            marker = new GameObject("FO Marker");   // 월드 고정물 (지형 대신)
            marker.transform.position = new Vector3(2600f, 50f, -1700f);

            botGo = new GameObject("FO Bot");
            botGo.SetActive(false);
            botGo.AddComponent<Rigidbody>().useGravity = false;
            botGo.AddComponent<SphereCollider>().radius = 1f;
            botGo.AddComponent<Targetable>();
            var bot = botGo.AddComponent<EnemyBot>();
            bot.approachForce = bot.orbitForce = bot.evadeForce = bot.distanceSpring = 0f;
            botGo.transform.position = new Vector3(2400f, 300f, -1900f);
            botGo.SetActive(true);
            yield return null;
            Vector3 home = bot.HomePosition;
            var fo = ship.AddComponent<FloatingOrigin>();   // 귀환 지점이 잡힌 뒤에 켬
            fo.threshold = 1000f;

            Vector3 got = Vector3.zero;
            int calls = 0;
            void OnShift(Vector3 d) { got = d; calls++; }
            FloatingOrigin.Shifted += OnShift;
            int before = FloatingOrigin.ShiftCount;
            Vector3 relMarker = marker.transform.position - ship.transform.position;
            yield return null;   // LateUpdate에서 옮김
            yield return null;
            FloatingOrigin.Shifted -= OnShift;

            Assert.AreEqual(before + 1, FloatingOrigin.ShiftCount, "한 번 옮김");
            Assert.AreEqual(1, calls);
            Assert.AreEqual(new Vector3(-2500f, 0f, 1800f), got, "수평만, 기체 위치만큼");
            Assert.Less(new Vector2(ship.transform.position.x, ship.transform.position.z).magnitude, 1f, "기체가 원점 근처로");
            Assert.AreEqual(300f, ship.transform.position.y, 1e-3f, "높이는 그대로");
            Assert.Less((marker.transform.position - ship.transform.position - relMarker).magnitude, 1e-3f, "상대 배치 유지");
            Assert.Less((bot.HomePosition - (home + got)).magnitude, 1e-3f, "저장해 둔 귀환 지점도 같이 이동");
            Assert.Less((FloatingOrigin.Offset - startOffset - new Vector3(2500f, 0f, -1800f)).magnitude, 1e-2f, "누적 이동량");
            Assert.Less((FloatingOrigin.ToTrue(marker.transform.position) - (startOffset + new Vector3(2600f, 50f, -1700f))).magnitude, 1e-2f, "실제 좌표 복원");
            Vector4 g = Shader.GetGlobalVector(FloatingOrigin.OffsetId);
            Assert.AreEqual(FloatingOrigin.Offset.x, g.x, 1e-2f, "셰이더 전역");

            Assert.AreEqual(RigidbodyInterpolation.None, rb.interpolation, "옮긴 직후엔 보간 잠깐 끔");
            for (int i = 0; i < 3; i++) yield return new WaitForFixedUpdate();
            yield return null;
            Assert.AreEqual(RigidbodyInterpolation.Interpolate, rb.interpolation, "물리 스텝 뒤 보간 복구");

            yield return null;
            Assert.AreEqual(before + 1, FloatingOrigin.ShiftCount, "원점 근처에선 다시 안 옮김");
        }

        [UnityTest]
        public IEnumerator Shift_MovesInFlightBullets()
        {
            ship = new GameObject("FO Ship");
            var fo = ship.AddComponent<FloatingOrigin>();
            fo.threshold = 100000f;   // 자동으로는 안 옮김
            var bs = BulletSystem.Instance;
            bs.Fire(new Vector3(10f, 5f, 10f), Vector3.forward, Vector3.zero, 100f, 5f, 1f, Faction.Player, 0, "test");
            yield return new WaitForFixedUpdate();
            Vector3 p0 = bs.DebugBulletPosition(0);
            fo.Shift(new Vector3(-1000f, 0f, 500f));
            Vector3 p1 = bs.DebugBulletPosition(0);
            Assert.Less((p1 - (p0 + new Vector3(-1000f, 0f, 500f))).magnitude, 1e-3f, "날아가는 탄도 같이 이동");
        }
    }
}
