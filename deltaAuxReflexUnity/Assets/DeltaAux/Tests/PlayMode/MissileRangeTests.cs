using System.Collections;
using DeltaAux.Combat;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>Missile range: self-destructs by distance flown, not time (player = lock range × margin, enemy = 4 km).</summary>
    public class MissileRangeTests
    {
        [Test]
        public void Specs_PlayerTwiceAsFast_EnemySelfDestructsAt4km()
        {
            var p = MissileSpec.Player();
            Assert.AreEqual(440f, p.maxSpeed, "player missile speed doubled (220 → 440)");
            Assert.AreEqual(320f, p.acceleration);
            Assert.AreEqual(p.maxSpeed / p.turnSpeed, 220f / 4f, 1e-3f, "turn radius unchanged");
            Assert.AreEqual(4000f, MissileSpec.Enemy().maxDistance, "enemy missile self-destructs at 4 km");
        }

        [UnityTest]
        public IEnumerator Missile_DetonatesAfterMaxDistance_NotTime()
        {
            var spec = MissileSpec.Enemy();
            spec.initialSpeed = spec.maxSpeed = 500f;
            spec.lifetime = 0.01f;   // with a distance limit, time is ignored
            var m = HomingMissile.Launch(spec, Faction.Enemy, new Vector3(0f, 5000f, 0f), Quaternion.identity, null, Vector3.zero, 120f);
            Assert.AreEqual(120f, m.MaxDistance);
            yield return new WaitForFixedUpdate();
            yield return new WaitForFixedUpdate();
            Assert.IsFalse(m.Done, "keeps flying after the time (0.01 s) if the distance is not reached");
            float t = 0f;
            while (!m.Done && t < 2f)
            {
                yield return new WaitForFixedUpdate();
                t += Time.fixedDeltaTime;
            }
            Assert.IsTrue(m.Done, "self-destructs after flying 120 m");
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
            Assert.IsTrue(hm != null && !hm.Done, "keeps flying before 5 s");
            Assert.IsTrue(mc != null && !mc.Done);
            yield return Wait(1f);
            Assert.IsTrue(hm == null || hm.Done, "5 s without a target → self-destruct (HomingMissile)");
            Assert.IsTrue(mc == null || mc.Done, "5 s without a target → self-destruct (MissileController)");
        }

        static IEnumerator Wait(float s)
        {
            float t = 0f;
            while (t < s) { yield return new WaitForFixedUpdate(); t += Time.fixedDeltaTime; }
        }
    }
}
