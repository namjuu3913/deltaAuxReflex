using DeltaAux.Combat;
using NUnit.Framework;
using UnityEngine;

namespace DeltaAux.Tests.EditMode
{
    /// <summary>Aiming without lock-on: does a round inheriting the ship's velocity reach the aim point (straight trajectory — BulletSystem has no gravity · drag).</summary>
    public sealed class FreeAimCompensationTests
    {
        const float Dt = 0.02f;

        /// <summary>Integrates like BulletSystem (the spawn step stays in place — no effect for a stationary point): vel·dt each step. Closest distance to the aim point.</summary>
        static float MissDistance(Vector3 muzzle, Vector3 dir, Vector3 shipVel, float speed, Vector3 point)
        {
            Vector3 p = muzzle, v = shipVel + dir * speed;
            float best = float.MaxValue;
            for (int i = 0; i < 400; i++)
            {
                Vector3 step = v * Dt;
                Vector3 a = point - p;
                float k = Mathf.Clamp01(Vector3.Dot(a, step) / step.sqrMagnitude);
                best = Mathf.Min(best, (p + step * k - point).magnitude);
                p += step;
            }
            return best;
        }

        [Test]
        public void ManeuveringShip_CompensatedShotHitsAimPoint()
        {
            Vector3 muzzle = new Vector3(0f, 500f, 0f);
            Vector3 point = new Vector3(0f, 0f, 1000f);                 // ground target (stationary)
            Vector3 shipVel = Quaternion.Euler(0f, 25f, 0f) * Vector3.forward * 300f;   // velocity 25° off the nose
            const float speed = 1500f;

            float naive = MissDistance(muzzle, (point - muzzle).normalized, shipVel, speed, point);
            Vector3 dir = ShipWeapons.InheritCompensatedDir(muzzle, point, shipVel, speed);
            float comp = MissDistance(muzzle, dir, shipVel, speed, point);

            Assert.Greater(naive, 30f, $"misses badly without compensation ({naive:0.0} m)");
            Assert.Less(comp, 1f, $"passes through the aim point with compensation ({comp:0.00} m)");
        }

        [Test]
        public void StationaryShip_SameAsDirectAim()
        {
            Vector3 muzzle = Vector3.zero, point = new Vector3(100f, 50f, 800f);
            Vector3 dir = ShipWeapons.InheritCompensatedDir(muzzle, point, Vector3.zero, 1500f);
            Assert.Less(Vector3.Angle(dir, point - muzzle), 0.01f);
        }
    }
}
