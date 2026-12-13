using DeltaAux.Combat;
using NUnit.Framework;
using UnityEngine;

namespace DeltaAux.Tests.EditMode
{
    /// <summary>지상 방공 순수 계산: SPAAG 1차 리드 · MANPADS 플레어 확률(각도 · 스로틀) · 위협 분류.</summary>
    public sealed class AirDefenseMathTests
    {
        const float G = 9.81f;

        /// <summary>항력 있는 직선 탄도: t초 동안 간 거리 s(t) = ln(1 + k·v₀·t) / k.</summary>
        static float Travel(float v0, float k, float t) => k > 1e-7f ? Mathf.Log(1f + k * v0 * t) / k : v0 * t;

        [Test]
        public void SpaagLead_CrossingTarget_InterceptOnBulletPath()
        {
            Vector3 muzzle = new Vector3(0f, 3f, 0f);
            Vector3 tPos = new Vector3(-400f, 500f, 1200f), tVel = new Vector3(120f, 0f, -60f);
            const float v0 = 1000f, k = 0.00035f;
            var lead = SpaagSite.FirstOrderLead(muzzle, tPos, tVel, v0, k, G);
            Assert.IsTrue(lead.valid);
            // 1차 예측: 만나는 점 = 지금 위치 + 속도 × 비행 시간 (가속도 0)
            Assert.Less(Vector3.Distance(lead.interceptPoint, tPos + tVel * lead.timeOfFlight), 0.01f);
            // 탄이 그 시간에 실제로 그 거리를 감 (항력 포함)
            float dist = Vector3.Distance(muzzle, lead.interceptPoint);
            Assert.AreEqual(dist, Travel(v0, k, lead.timeOfFlight), 1.5f, "비행 시간 · 거리 일치");
            // 낙차 보정: 겨눔점은 만나는 점보다 ½gt² 위
            Assert.AreEqual(0.5f * G * lead.timeOfFlight * lead.timeOfFlight, lead.aimPoint.y - lead.interceptPoint.y, 0.05f);
            // 리드: 표적이 가는 쪽으로 겨눔
            Assert.Greater(Vector3.Dot(lead.aimPoint - tPos, tVel.normalized), 0f);
            Assert.Greater(Vector3.Angle(lead.aimDirection, tPos - muzzle), 1f, "정조준이 아니라 앞을 겨눔");
        }

        [Test]
        public void SpaagLead_StationaryTarget_OnlyGravityCompensation()
        {
            Vector3 muzzle = Vector3.zero, tPos = new Vector3(0f, 800f, 1000f);
            var lead = SpaagSite.FirstOrderLead(muzzle, tPos, Vector3.zero, 1000f, 0f, G);
            Assert.IsTrue(lead.valid);
            Assert.Less(Vector3.Distance(lead.interceptPoint, tPos), 0.01f);
            Assert.AreEqual(tPos.magnitude / 1000f, lead.timeOfFlight, 0.002f);
        }

        [Test]
        public void SpaagLead_OutOfReach_Invalid()
        {
            // 탄보다 빨리 멀어지는 표적 → 해 없음
            var lead = SpaagSite.FirstOrderLead(Vector3.zero, new Vector3(0f, 0f, 1000f), new Vector3(0f, 0f, 1500f), 1000f, 0f, G);
            Assert.IsFalse(lead.valid);
        }

        [Test]
        public void ManpadsFlare_RearFullThrottle_Lowest_SideIdle_Highest()
        {
            var d = MissileData.CreateManpads();
            try
            {
                const float ratio = 0.6f;
                float rearFull = d.FlareChance(ratio, 1f, 0f);
                float rearIdle = d.FlareChance(ratio, 0f, 0f);
                float sideFull = d.FlareChance(ratio, 1f, 90f);
                float sideIdle = d.FlareChance(ratio, 0f, 90f);
                float legacy = d.flareSeduceChance * (1f - d.flareResistance) * Mathf.Clamp01(ratio * 1.25f);
                Assert.Less(rearFull, legacy, "꼬리 · 최대 추력: 기본보다 잘 안 속음");
                Assert.Greater(sideIdle, legacy, "측면 · 저추력: 기본보다 잘 속음");
                Assert.Less(rearFull, rearIdle, "스로틀 ↓ → 확률 ↑");
                Assert.Less(sideFull, sideIdle);
                Assert.Less(rearFull, sideFull, "측면 → 확률 ↑");
                Assert.Less(rearIdle, sideIdle);
                Assert.That(sideIdle, Is.InRange(0f, 1f));
            }
            finally { Object.DestroyImmediate(d); }
        }

        [Test]
        public void IrSrm_FlareChance_UnchangedByAspectAndThrottle()
        {
            var d = MissileData.CreateIr();   // 각도 · 스로틀 가중치 0 → 예전 식 그대로
            try
            {
                float legacy = d.flareSeduceChance * (1f - d.flareResistance) * Mathf.Clamp01(0.5f * 1.25f);
                foreach (float a in new[] { 0f, 45f, 90f, 180f })
                foreach (float th in new[] { 0f, 0.5f, 1f })
                    Assert.AreEqual(legacy, d.FlareChance(0.5f, th, a), 1e-5f);
            }
            finally { Object.DestroyImmediate(d); }
        }

        [Test]
        public void ManpadsData_ShortHotBurn_HighG_ThickSmoke_IrCategory()
        {
            var m = MissileData.CreateManpads();
            var ir = MissileData.CreateIr();
            try
            {
                Assert.AreEqual(SeekerType.InfraRed, m.seeker);
                Assert.AreEqual(ThreatCategory.MANPADS_IR, m.threatCategory);
                Assert.Less(m.boostTime + m.sustainTime, ir.boostTime + ir.sustainTime, "짧은 연소");
                Assert.Greater(m.boostAccel, ir.boostAccel, "초기 가속 큼");
                Assert.GreaterOrEqual(m.maxG, 30f, "높은 G");
                Assert.Greater(m.exhaust.boostSmokePerMeter, ir.exhaust.boostSmokePerMeter, "짙은 연기");
                Assert.Greater(m.exhaust.boostSmokeColor.a, 0.7f);
            }
            finally
            {
                Object.DestroyImmediate(m);
                Object.DestroyImmediate(ir);
            }
        }

        [Test]
        public void ThreatInfo_Groups()
        {
            Assert.IsTrue(new ThreatInfo { Category = ThreatCategory.MANPADS_IR }.IsInfrared);
            Assert.IsTrue(new ThreatInfo { Category = ThreatCategory.IR_Missile }.IsInfrared);
            Assert.IsFalse(new ThreatInfo { Category = ThreatCategory.MANPADS_IR }.IsRadarGuided);
            Assert.IsTrue(new ThreatInfo { Category = ThreatCategory.AAA_Radar }.IsGunfire);
            Assert.IsTrue(new ThreatInfo { Category = ThreatCategory.AAA_Optical }.IsGunfire);
            Assert.IsFalse(new ThreatInfo { Category = ThreatCategory.SAM_Heavy }.IsGunfire);
            // 직렬화된 기존 값이 밀리지 않음 (새 값은 끝에)
            Assert.AreEqual(4, (int)ThreatCategory.CIWS_Fire);
            Assert.Greater((int)ThreatCategory.MANPADS_IR, (int)ThreatCategory.CIWS_Fire);
        }
    }
}
