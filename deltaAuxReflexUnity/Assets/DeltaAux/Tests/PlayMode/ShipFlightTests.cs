using System.Collections;
using DeltaAux.Flight;
using DeltaAux.Input;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>
    /// Flight direction · sign checks (verifies the Unity ↔ FBW core frame conversion with real physics).
    /// Window → General → Test Runner → PlayMode → Run All.
    /// </summary>
    public sealed class ShipFlightTests
    {
        GameObject go;
        ShipFlight ship;
        PilotCommand cmd;

        [SetUp]
        public void SetUp()
        {
            go = new GameObject("TestShip");
            var rb = go.AddComponent<Rigidbody>();
            rb.mass = 1f;
            go.AddComponent<BoxCollider>().size = new Vector3(2f, 0.6f, 4f);
            go.AddComponent<FlyByWire>();
            ship = go.AddComponent<ShipFlight>();
            cmd = default;
            ship.CommandProvider = () => cmd;
        }

        [TearDown]
        public void TearDown()
        {
            Object.Destroy(go);
        }

        static IEnumerator Seconds(float s)
        {
            float end = Time.time + s;
            while (Time.time < end) yield return new WaitForFixedUpdate();
        }

        IEnumerator Fly(PilotCommand c, float seconds)
        {
            cmd = c;
            yield return Seconds(seconds);
            cmd = default;
        }

        /// <summary>
        /// The ship does not spin wildly after hitting a wall at an angle (collision rotation limit).
        /// With the cap at 0 (off), the same collision must spin it a lot — confirms the test scene actually reproduces the problem.
        /// </summary>
        [UnityTest]
        public IEnumerator Collision_DoesNotSpinShip([Values(0f, 1.2f)] float limit)
        {
            ship.collisionSpinLimit = limit;
            ship.Body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
            wall.transform.position = new Vector3(0f, 0f, 25f);
            wall.transform.localScale = new Vector3(80f, 80f, 10f);
            go.transform.rotation = Quaternion.Euler(10f, 35f, 20f);   // at an angle, corner first
            yield return new WaitForFixedUpdate();
            ship.Body.linearVelocity = new Vector3(0f, 0f, 150f);
            ship.Body.angularVelocity = Vector3.zero;

            float maxW = 0f;
            for (int i = 0; i < 60; i++)
            {
                yield return new WaitForFixedUpdate();
                maxW = Mathf.Max(maxW, ship.Body.angularVelocity.magnitude);
            }
            Object.Destroy(wall);

            if (limit > 0f) Assert.Less(maxW, limit + 1.5f, $"max rotation after collision {maxW:0.00} rad/s — cap {limit} + FBW recovery margin");
            else Assert.Greater(maxW, 3f, $"without the limit the same collision must spin a lot (reproduction check), max {maxW:0.00} rad/s");
        }

        [UnityTest]
        public IEnumerator PitchUp_RaisesNose([Values(true, false)] bool fbw)
        {
            ship.fbw.Enabled = fbw;
            yield return Fly(new PilotCommand { pitch = 1f }, 0.4f);
            Assert.Greater(go.transform.forward.y, 0.2f, "nose should rise");
        }

        [UnityTest]
        public IEnumerator YawRight_TurnsRight([Values(true, false)] bool fbw)
        {
            ship.fbw.Enabled = fbw;
            yield return Fly(new PilotCommand { yaw = 1f }, 0.4f);
            Assert.Greater(go.transform.forward.x, 0.2f, "nose should turn right");
        }

        [UnityTest]
        public IEnumerator RollRight_DropsRightWing([Values(true, false)] bool fbw)
        {
            ship.fbw.Enabled = fbw;
            yield return Fly(new PilotCommand { roll = 1f }, 0.3f);
            Assert.Less(go.transform.right.y, -0.2f, "right wing should drop");
        }

        [UnityTest]
        public IEnumerator Translation_MovesInCommandedDirection()
        {
            yield return Fly(new PilotCommand { surge = 1f }, 0.5f);
            Assert.Greater(ship.Body.linearVelocity.z, 5f, "forward");
            ship.ResetFlight();
            yield return Fly(new PilotCommand { sway = 1f }, 0.5f);
            Assert.Greater(ship.Body.linearVelocity.x, 5f, "right");
            ship.ResetFlight();
            yield return Fly(new PilotCommand { heave = 1f }, 0.5f);
            Assert.Greater(ship.Body.linearVelocity.y, 5f, "up");
        }

        [UnityTest]
        public IEnumerator ReleasedStick_HoldsAttitude()
        {
            yield return Fly(new PilotCommand { pitch = 1f, yaw = 0.5f }, 0.3f);
            yield return Seconds(2f);
            Assert.AreEqual("HOLD", ship.FbwStatus);
            Assert.Less(ship.Body.angularVelocity.magnitude, 0.05f, "rotation should stop");
            Quaternion held = go.transform.rotation;
            yield return Seconds(1f);
            Assert.Less(Quaternion.Angle(held, go.transform.rotation), 1f, "attitude held");
        }

        [UnityTest]
        public IEnumerator Surge_StopsAtSpeedLimit()
        {
            yield return Fly(new PilotCommand { surge = 1f }, 8f);
            Assert.AreEqual(30f, ship.SpeedLimit);
            Assert.That(ship.Speed, Is.InRange(25f, 30f * 1.03f), "should settle near the 30 m/s top speed");
        }

        [UnityTest]
        public IEnumerator SideDrift_StopsWhenReleased()
        {
            yield return Fly(new PilotCommand { sway = 1f }, 1f);
            yield return Seconds(3f);
            Assert.Less(Mathf.Abs(ship.Body.linearVelocity.x), 1f, "sideways slip should be stopped by SAS");
        }

        [UnityTest]
        public IEnumerator Boost_AddsBoostSpeedInHeldDirection()
        {
            yield return Fly(new PilotCommand { sway = 1f, boost = true }, 0.2f);
            Assert.Greater(ship.Body.linearVelocity.x, ship.boostSpeed * 0.9f, "+40 m/s to the right");
        }

        [UnityTest]
        public IEnumerator AiBoost_RefusedWhilePilotBoosts_UnlessPanic()
        {
            cmd = new PilotCommand { boost = true };
            yield return new WaitForFixedUpdate();
            Assert.IsFalse(ship.RequestAiBoost(Vector3.left, 0.5f), "rejected during pilot boost (pilot first)");
            ship.SetBioState(BioState.Panic);
            string basis = null;
            ship.AiOverrodePilot += b => basis = b;
            Assert.IsTrue(ship.RequestAiBoost(Vector3.left, 0.5f), "accepted in PANIC");
            Assert.IsNotNull(basis, "should leave an override basis");
        }
    }
}
