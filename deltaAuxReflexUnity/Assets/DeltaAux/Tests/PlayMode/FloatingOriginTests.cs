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

            marker = new GameObject("FO Marker");   // world fixture (instead of terrain)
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
            var fo = ship.AddComponent<FloatingOrigin>();   // enabled after the home position is set
            fo.threshold = 1000f;

            Vector3 got = Vector3.zero;
            int calls = 0;
            void OnShift(Vector3 d) { got = d; calls++; }
            FloatingOrigin.Shifted += OnShift;
            int before = FloatingOrigin.ShiftCount;
            Vector3 relMarker = marker.transform.position - ship.transform.position;
            yield return null;   // shifted in LateUpdate
            yield return null;
            FloatingOrigin.Shifted -= OnShift;

            Assert.AreEqual(before + 1, FloatingOrigin.ShiftCount, "shifted once");
            Assert.AreEqual(1, calls);
            Assert.AreEqual(new Vector3(-2500f, 0f, 1800f), got, "horizontal only, by the ship's position");
            Assert.Less(new Vector2(ship.transform.position.x, ship.transform.position.z).magnitude, 1f, "ship near the origin");
            Assert.AreEqual(300f, ship.transform.position.y, 1e-3f, "height unchanged");
            Assert.Less((marker.transform.position - ship.transform.position - relMarker).magnitude, 1e-3f, "relative layout preserved");
            Assert.Less((bot.HomePosition - (home + got)).magnitude, 1e-3f, "stored home position moves too");
            Assert.Less((FloatingOrigin.Offset - startOffset - new Vector3(2500f, 0f, -1800f)).magnitude, 1e-2f, "accumulated offset");
            Assert.Less((FloatingOrigin.ToTrue(marker.transform.position) - (startOffset + new Vector3(2600f, 50f, -1700f))).magnitude, 1e-2f, "true coordinates restored");
            Vector4 g = Shader.GetGlobalVector(FloatingOrigin.OffsetId);
            Assert.AreEqual(FloatingOrigin.Offset.x, g.x, 1e-2f, "shader global");

            Assert.AreEqual(RigidbodyInterpolation.None, rb.interpolation, "interpolation briefly off right after the shift");
            for (int i = 0; i < 3; i++) yield return new WaitForFixedUpdate();
            yield return null;
            Assert.AreEqual(RigidbodyInterpolation.Interpolate, rb.interpolation, "interpolation restored after the physics step");

            yield return null;
            Assert.AreEqual(before + 1, FloatingOrigin.ShiftCount, "no further shift near the origin");
        }

        [UnityTest]
        public IEnumerator Shift_MovesInFlightBullets()
        {
            ship = new GameObject("FO Ship");
            var fo = ship.AddComponent<FloatingOrigin>();
            fo.threshold = 100000f;   // no automatic shift
            var bs = BulletSystem.Instance;
            bs.Fire(new Vector3(10f, 5f, 10f), Vector3.forward, Vector3.zero, 100f, 5f, 1f, Faction.Player, 0, "test");
            yield return new WaitForFixedUpdate();
            Vector3 p0 = bs.DebugBulletPosition(0);
            fo.Shift(new Vector3(-1000f, 0f, 500f));
            Vector3 p1 = bs.DebugBulletPosition(0);
            Assert.Less((p1 - (p0 + new Vector3(-1000f, 0f, 500f))).magnitude, 1e-3f, "rounds in flight move too");
        }
    }
}
