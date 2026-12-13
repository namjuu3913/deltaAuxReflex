using DeltaAux.Combat;
using NUnit.Framework;
using UnityEngine;

namespace DeltaAux.Tests.EditMode
{
    /// <summary>락온 없는 조준: 기체 속도를 상속한 탄이 조준점에 가는지 (직선 탄도 — BulletSystem은 중력 · 항력 없음).</summary>
    public sealed class FreeAimCompensationTests
    {
        const float Dt = 0.02f;

        /// <summary>BulletSystem처럼 적분 (생성 스텝은 제자리 — 정지한 점엔 영향 없음): 매 스텝 vel·dt. 조준점까지 최근접 거리.</summary>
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
            Vector3 point = new Vector3(0f, 0f, 1000f);                 // 지상 표적 (정지)
            Vector3 shipVel = Quaternion.Euler(0f, 25f, 0f) * Vector3.forward * 300f;   // 기수와 25° 어긋난 속도
            const float speed = 1500f;

            float naive = MissDistance(muzzle, (point - muzzle).normalized, shipVel, speed, point);
            Vector3 dir = ShipWeapons.InheritCompensatedDir(muzzle, point, shipVel, speed);
            float comp = MissDistance(muzzle, dir, shipVel, speed, point);

            Assert.Greater(naive, 30f, $"보정 없으면 크게 빗나감 ({naive:0.0} m)");
            Assert.Less(comp, 1f, $"보정하면 조준점 통과 ({comp:0.00} m)");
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
