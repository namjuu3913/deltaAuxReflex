using System.Collections;
using DeltaAux.Flight;
using DeltaAux.Input;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>
    /// 비행 방향 · 부호 검증 (Unity ↔ FBW 코어 좌표 변환이 맞는지 실제 물리로 확인).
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
        /// 비스듬히 벽에 부딪혀도 기체가 마구 돌지 않음 (충돌 회전 제한).
        /// 상한 0(끔)이면 같은 충돌로 크게 돌아야 함 — 시험 장면이 실제로 문제를 재현하는지 확인.
        /// </summary>
        [UnityTest]
        public IEnumerator Collision_DoesNotSpinShip([Values(0f, 1.2f)] float limit)
        {
            ship.collisionSpinLimit = limit;
            ship.Body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
            wall.transform.position = new Vector3(0f, 0f, 25f);
            wall.transform.localScale = new Vector3(80f, 80f, 10f);
            go.transform.rotation = Quaternion.Euler(10f, 35f, 20f);   // 모서리부터 비스듬히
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

            if (limit > 0f) Assert.Less(maxW, limit + 1.5f, $"충돌 후 최대 회전 {maxW:0.00} rad/s — 상한 {limit} + FBW 복원 여유");
            else Assert.Greater(maxW, 3f, $"제한 없이 같은 충돌이면 크게 돌아야 함 (재현 확인), 최대 {maxW:0.00} rad/s");
        }

        [UnityTest]
        public IEnumerator PitchUp_RaisesNose([Values(true, false)] bool fbw)
        {
            ship.fbw.Enabled = fbw;
            yield return Fly(new PilotCommand { pitch = 1f }, 0.4f);
            Assert.Greater(go.transform.forward.y, 0.2f, "기수가 올라가야 함");
        }

        [UnityTest]
        public IEnumerator YawRight_TurnsRight([Values(true, false)] bool fbw)
        {
            ship.fbw.Enabled = fbw;
            yield return Fly(new PilotCommand { yaw = 1f }, 0.4f);
            Assert.Greater(go.transform.forward.x, 0.2f, "기수가 오른쪽으로 돌아야 함");
        }

        [UnityTest]
        public IEnumerator RollRight_DropsRightWing([Values(true, false)] bool fbw)
        {
            ship.fbw.Enabled = fbw;
            yield return Fly(new PilotCommand { roll = 1f }, 0.3f);
            Assert.Less(go.transform.right.y, -0.2f, "오른쪽 날개가 내려가야 함");
        }

        [UnityTest]
        public IEnumerator Translation_MovesInCommandedDirection()
        {
            yield return Fly(new PilotCommand { surge = 1f }, 0.5f);
            Assert.Greater(ship.Body.linearVelocity.z, 5f, "전진");
            ship.ResetFlight();
            yield return Fly(new PilotCommand { sway = 1f }, 0.5f);
            Assert.Greater(ship.Body.linearVelocity.x, 5f, "오른쪽");
            ship.ResetFlight();
            yield return Fly(new PilotCommand { heave = 1f }, 0.5f);
            Assert.Greater(ship.Body.linearVelocity.y, 5f, "위");
        }

        [UnityTest]
        public IEnumerator ReleasedStick_HoldsAttitude()
        {
            yield return Fly(new PilotCommand { pitch = 1f, yaw = 0.5f }, 0.3f);
            yield return Seconds(2f);
            Assert.AreEqual("HOLD", ship.FbwStatus);
            Assert.Less(ship.Body.angularVelocity.magnitude, 0.05f, "회전이 멈춰야 함");
            Quaternion held = go.transform.rotation;
            yield return Seconds(1f);
            Assert.Less(Quaternion.Angle(held, go.transform.rotation), 1f, "자세 유지");
        }

        [UnityTest]
        public IEnumerator Surge_StopsAtSpeedLimit()
        {
            yield return Fly(new PilotCommand { surge = 1f }, 8f);
            Assert.AreEqual(30f, ship.SpeedLimit);
            Assert.That(ship.Speed, Is.InRange(25f, 30f * 1.03f), "최고속 30 m/s 근처에서 멈춰야 함");
        }

        [UnityTest]
        public IEnumerator SideDrift_StopsWhenReleased()
        {
            yield return Fly(new PilotCommand { sway = 1f }, 1f);
            yield return Seconds(3f);
            Assert.Less(Mathf.Abs(ship.Body.linearVelocity.x), 1f, "옆 미끄러짐은 SAS로 멈춰야 함");
        }

        [UnityTest]
        public IEnumerator Boost_AddsBoostSpeedInHeldDirection()
        {
            yield return Fly(new PilotCommand { sway = 1f, boost = true }, 0.2f);
            Assert.Greater(ship.Body.linearVelocity.x, ship.boostSpeed * 0.9f, "오른쪽으로 +40 m/s");
        }

        [UnityTest]
        public IEnumerator AiBoost_RefusedWhilePilotBoosts_UnlessPanic()
        {
            cmd = new PilotCommand { boost = true };
            yield return new WaitForFixedUpdate();
            Assert.IsFalse(ship.RequestAiBoost(Vector3.left, 0.5f), "조종사 부스트 중엔 거절 (조종사 우선)");
            ship.SetBioState(BioState.Panic);
            string basis = null;
            ship.AiOverrodePilot += b => basis = b;
            Assert.IsTrue(ship.RequestAiBoost(Vector3.left, 0.5f), "PANIC이면 수락");
            Assert.IsNotNull(basis, "오버라이드 근거를 남겨야 함");
        }
    }
}
