using System.Collections;
using DeltaAux.Combat;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>미사일 사거리: 시간이 아니라 날아간 거리로 자폭 (플레이어 = 락온 거리 × 여유, 적 = 4 km).</summary>
    public class MissileRangeTests
    {
        [Test]
        public void Specs_PlayerTwiceAsFast_EnemySelfDestructsAt4km()
        {
            var p = MissileSpec.Player();
            Assert.AreEqual(440f, p.maxSpeed, "플레이어 미사일 속도 2배 (220 → 440)");
            Assert.AreEqual(320f, p.acceleration);
            Assert.AreEqual(p.maxSpeed / p.turnSpeed, 220f / 4f, 1e-3f, "선회 반경은 그대로");
            Assert.AreEqual(4000f, MissileSpec.Enemy().maxDistance, "적 미사일 4 km 자폭");
        }

        [UnityTest]
        public IEnumerator Missile_DetonatesAfterMaxDistance_NotTime()
        {
            var spec = MissileSpec.Enemy();
            spec.initialSpeed = spec.maxSpeed = 500f;
            spec.lifetime = 0.01f;   // 거리 제한이 있으면 시간은 안 봄
            var m = HomingMissile.Launch(spec, Faction.Enemy, new Vector3(0f, 5000f, 0f), Quaternion.identity, null, Vector3.zero, 120f);
            Assert.AreEqual(120f, m.MaxDistance);
            yield return new WaitForFixedUpdate();
            yield return new WaitForFixedUpdate();
            Assert.IsFalse(m.Done, "시간(0.01 s)이 지나도 거리 전이면 계속 비행");
            float t = 0f;
            while (!m.Done && t < 2f)
            {
                yield return new WaitForFixedUpdate();
                t += Time.fixedDeltaTime;
            }
            Assert.IsTrue(m.Done, "120 m 날아가면 자폭");
            Assert.AreEqual(120f, m.Traveled, 500f * Time.fixedDeltaTime + 1e-3f);
            if (m != null) Object.Destroy(m.gameObject);
        }

        [UnityTest]
        public IEnumerator Missiles_SelfDestructAfter5sWithoutTarget()
        {
            var hm = HomingMissile.Launch(MissileSpec.Enemy(), Faction.Enemy, new Vector3(0f, 5000f, 0f), Quaternion.identity, null, Vector3.zero);
            var d = ScriptableObject.CreateInstance<MissileData>();
            d.guidanceDelay = 0.1f;
            d.exhaust.pointLight = false;
            d.minSpeed = 0f;
            var mc = MissileController.Launch(d, Faction.Enemy, new Vector3(50f, 5000f, 0f), Quaternion.identity, Vector3.zero, null);
            yield return Wait(4.5f);
            Assert.IsTrue(hm != null && !hm.Done, "5초 전에는 계속 비행");
            Assert.IsTrue(mc != null && !mc.Done);
            yield return Wait(1f);
            Assert.IsTrue(hm == null || hm.Done, "표적 없이 5초 → 자폭 (HomingMissile)");
            Assert.IsTrue(mc == null || mc.Done, "표적 없이 5초 → 자폭 (MissileController)");
        }

        static IEnumerator Wait(float s)
        {
            float t = 0f;
            while (t < s) { yield return new WaitForFixedUpdate(); t += Time.fixedDeltaTime; }
        }
    }
}
