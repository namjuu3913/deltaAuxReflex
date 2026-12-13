using DeltaAux.Combat;
using NUnit.Framework;
using UnityEngine;

namespace DeltaAux.Tests.EditMode
{
    /// <summary>Pure ground air defense math: SPAAG first-order lead · MANPADS flare probability (aspect · throttle) · threat classification.</summary>
    public sealed class AirDefenseMathTests
    {
        const float G = 9.81f;

        /// <summary>Straight trajectory with drag: distance covered in t seconds s(t) = ln(1 + k·v₀·t) / k.</summary>
        static float Travel(float v0, float k, float t) => k > 1e-7f ? Mathf.Log(1f + k * v0 * t) / k : v0 * t;

        [Test]
        public void SpaagLead_CrossingTarget_InterceptOnBulletPath()
        {
            Vector3 muzzle = new Vector3(0f, 3f, 0f);
            Vector3 tPos = new Vector3(-400f, 500f, 1200f), tVel = new Vector3(120f, 0f, -60f);
            const float v0 = 1000f, k = 0.00035f;
            var lead = SpaagSite.FirstOrderLead(muzzle, tPos, tVel, v0, k, G);
            Assert.IsTrue(lead.valid);
            // first-order prediction: intercept point = current position + velocity × time of flight (zero acceleration)
            Assert.Less(Vector3.Distance(lead.interceptPoint, tPos + tVel * lead.timeOfFlight), 0.01f);
            // the round actually covers that distance in that time (with drag)
            float dist = Vector3.Distance(muzzle, lead.interceptPoint);
            Assert.AreEqual(dist, Travel(v0, k, lead.timeOfFlight), 1.5f, "time of flight · distance agree");
            // drop compensation: the aim point is ½gt² above the intercept point
            Assert.AreEqual(0.5f * G * lead.timeOfFlight * lead.timeOfFlight, lead.aimPoint.y - lead.interceptPoint.y, 0.05f);
            // lead: aim where the target is going
            Assert.Greater(Vector3.Dot(lead.aimPoint - tPos, tVel.normalized), 0f);
            Assert.Greater(Vector3.Angle(lead.aimDirection, tPos - muzzle), 1f, "aims ahead, not directly at the target");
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
            // a target receding faster than the round → no solution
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
                Assert.Less(rearFull, legacy, "tail · max thrust: harder to decoy than the default");
                Assert.Greater(sideIdle, legacy, "side · low thrust: easier to decoy than the default");
                Assert.Less(rearFull, rearIdle, "throttle ↓ → probability ↑");
                Assert.Less(sideFull, sideIdle);
                Assert.Less(rearFull, sideFull, "side aspect → probability ↑");
                Assert.Less(rearIdle, sideIdle);
                Assert.That(sideIdle, Is.InRange(0f, 1f));
            }
            finally { Object.DestroyImmediate(d); }
        }

        [Test]
        public void IrSrm_FlareChance_UnchangedByAspectAndThrottle()
        {
            var d = MissileData.CreateIr();   // aspect · throttle weights 0 → same as the old formula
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
                Assert.Less(m.boostTime + m.sustainTime, ir.boostTime + ir.sustainTime, "short burn");
                Assert.Greater(m.boostAccel, ir.boostAccel, "higher initial acceleration");
                Assert.GreaterOrEqual(m.maxG, 30f, "high G");
                Assert.Greater(m.exhaust.boostSmokePerMeter, ir.exhaust.boostSmokePerMeter, "thick smoke");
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
            // existing serialized values do not shift (new values go at the end)
            Assert.AreEqual(4, (int)ThreatCategory.CIWS_Fire);
            Assert.Greater((int)ThreatCategory.MANPADS_IR, (int)ThreatCategory.CIWS_Fire);
        }
    }
}
