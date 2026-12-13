using DeltaAux.Input;
using NUnit.Framework;
using UnityEngine;

namespace DeltaAux.Tests
{
    /// <summary>Maneuver (rotation) sensitivity multiplier — pilot rotation axes only, within -1..1.</summary>
    public sealed class ManeuverSensitivityTests
    {
        [Test]
        public void Default_LeavesCommandUnchanged()
        {
            var c = new PilotCommand { pitch = 0.4f, yaw = -0.3f, roll = 0.2f, surge = 0.7f };
            ManeuverSensitivity.Default.Apply(ref c);
            Assert.AreEqual(0.4f, c.pitch, 1e-5f);
            Assert.AreEqual(-0.3f, c.yaw, 1e-5f);
            Assert.AreEqual(0.2f, c.roll, 1e-5f);
            Assert.AreEqual(0.7f, c.surge, 1e-5f);
        }

        [Test]
        public void OverallTimesAxis_ScalesRotationOnly_ClampedToOne()
        {
            var s = new ManeuverSensitivity { overall = 0.5f, pitch = 2f, yaw = 1f, roll = 0.5f };
            var c = new PilotCommand { pitch = 0.4f, yaw = -0.8f, roll = 1f, sway = 0.9f, heave = -0.6f };
            s.Apply(ref c);
            Assert.AreEqual(0.4f, c.pitch, 1e-5f, "0.4 × 0.5 × 2");
            Assert.AreEqual(-0.4f, c.yaw, 1e-5f, "-0.8 × 0.5 × 1");
            Assert.AreEqual(0.25f, c.roll, 1e-5f, "1 × 0.5 × 0.5 = 1/4 of the max rotation rate");
            Assert.AreEqual(0.9f, c.sway, 1e-5f, "translation axes unchanged");
            Assert.AreEqual(-0.6f, c.heave, 1e-5f);

            var hi = new ManeuverSensitivity { overall = 2f, pitch = 2f, yaw = 2f, roll = 2f };
            var d = new PilotCommand { pitch = 0.5f, yaw = -0.9f };
            hi.Apply(ref d);
            Assert.AreEqual(1f, d.pitch, 1e-5f, "capped at 1 (max rotation rate stays the ship's)");
            Assert.AreEqual(-1f, d.yaw, 1e-5f);
        }

        [Test]
        public void Clamped_FixesOutOfRangeZeroAndNaN()
        {
            var s = new ManeuverSensitivity { overall = 5f, pitch = 0f, yaw = float.NaN, roll = 0.1f }.Clamped();
            Assert.AreEqual(ManeuverSensitivity.Max, s.overall);
            Assert.AreEqual(1f, s.pitch, "0 = default before serialization → 1");
            Assert.AreEqual(1f, s.yaw);
            Assert.AreEqual(ManeuverSensitivity.Min, s.roll);
            Assert.AreEqual(new Vector3(2f, 2f, 0.5f), s.Gain);
        }

        [Test]
        public void JsonRoundTrip_KeepsValues()
        {
            var s = new ManeuverSensitivity { overall = 1.25f, pitch = 0.75f, yaw = 1.5f, roll = 0.5f };
            var back = JsonUtility.FromJson<ManeuverSensitivity>(JsonUtility.ToJson(s)).Clamped();
            Assert.IsTrue(s.Equals(back), back.ToString());
        }
    }
}
