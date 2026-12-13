using System.Collections;
using DeltaAux.Combat;
using DeltaAux.Flight;
using DeltaAux.Input;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>기동 모드 × 보조 레이어 FBW (FbwModeController) 검증.</summary>
    public sealed class FbwModeTests
    {
        GameObject go, wall;
        ShipFlight ship;
        FbwModeController modes;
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
            modes = go.AddComponent<FbwModeController>();
            ship.modes = modes;
            cmd = default;
            ship.CommandProvider = () => cmd;
        }

        [TearDown]
        public void TearDown()
        {
            Object.Destroy(go);
            if (wall != null) Object.Destroy(wall);
            if (ground != null) Object.Destroy(ground);
        }

        static IEnumerator Seconds(float s)
        {
            float end = Time.time + s;
            while (Time.time < end) yield return new WaitForFixedUpdate();
        }

        IEnumerator Set(FlightMode m, AssistLayer l)
        {
            modes.SetFlightMode(m);
            modes.SetAssistLayer(l);
            yield return Seconds(modes.shared.blendTime + 0.1f);
            ship.ResetFlight();
            yield return new WaitForFixedUpdate();
        }

        IEnumerator Fly(PilotCommand c, float seconds)
        {
            cmd = c;
            yield return Seconds(seconds);
            cmd = default;
        }

        [UnityTest]
        public IEnumerator Barebone_SameProfileEveryLayer_FallsDamped_NoGcasNoAi(
            [Values(AssistLayer.L1_Minimal, AssistLayer.L2_Coop, AssistLayer.L3_ActiveAI)] AssistLayer layer)
        {
            // 레이어와 무관: 기계식 자세 안정화 + 감쇠만, 중력 상쇄 없음, GCAS · AI 없음
            yield return Set(FlightMode.Barebone, layer);
            ship.Body.linearVelocity = new Vector3(10f, 0f, 0f);
            yield return Seconds(1.5f);
            Vector3 v = ship.Body.linearVelocity;
            Assert.Less(v.y, -1f, "중력 상쇄 꺼짐 — 떨어짐");
            Assert.Greater(v.y, -7f, "감쇠로 낙하 속도 제한");
            Assert.Less(Mathf.Abs(v.x), 3f, "옆 속도 감쇠");
            Assert.AreEqual(0f, modes.Current.antiGravity, 1e-4f);
            Assert.AreEqual(0f, modes.Current.gcas, 1e-4f);
            Assert.AreEqual(1f, modes.Current.attitudeHold, 1e-4f, "기계식 자세 안정화는 유지");
            Assert.IsFalse(modes.AllowsAiOverride || modes.AllowsAiEvasion || modes.AllowsLlm || modes.AllowsNil, "Barebone은 AI 없음");
            Assert.IsFalse(modes.AiSystemsEnabled);
            Assert.IsNull(modes.ActiveAiLayer);
            Assert.IsFalse(modes.SetPanicEvasion(5f), "Barebone은 PANIC 자동 회피도 거절");
            Assert.AreEqual(layer, modes.BaseLayer, "조종사가 고른 레이어는 기억");
        }

        static float Bank(Transform t) => Mathf.Atan2(t.right.y, t.up.y) * Mathf.Rad2Deg;

        [UnityTest]
        public IEnumerator Normal_RollInput_YawsAroundWorldUp_StaysLevel()
        {
            yield return Set(FlightMode.Normal, AssistLayer.L1_Minimal);
            Vector3 f0 = go.transform.forward;
            float maxBank = 0f;
            cmd = new PilotCommand { roll = 1f };
            for (float t = 0f; t < 0.6f; t += Time.fixedDeltaTime)
            {
                yield return new WaitForFixedUpdate();
                maxBank = Mathf.Max(maxBank, Mathf.Abs(Bank(go.transform)));
            }
            cmd = default;
            yield return Seconds(0.5f);
            Assert.Less(maxBank, 2f, "롤 입력에도 날개 수평 (롤 0°)");
            Assert.Greater(go.transform.up.y, 0.999f);
            Assert.Greater(Vector3.Angle(f0, go.transform.forward), 30f, "롤 축 입력 → 월드 Y축 요 선회");
            Assert.AreEqual("LEVEL", ship.FbwStatus);
        }

        static float HullPitch(Transform t) => Mathf.Asin(Mathf.Clamp(t.forward.y, -1f, 1f)) * Mathf.Rad2Deg;

        [UnityTest]
        public IEnumerator Normal_PitchStickPitchesHull_RollStaysZero_SurgeFollowsNose()
        {
            yield return Set(FlightMode.Normal, AssistLayer.L1_Minimal);
            cmd = new PilotCommand { pitch = -1f };
            float maxBank = 0f;
            while (modes.LevelPitch > -45f)
            {
                yield return new WaitForFixedUpdate();
                maxBank = Mathf.Max(maxBank, Mathf.Abs(Bank(go.transform)));
            }
            cmd = default;
            yield return Seconds(0.5f);
            Assert.AreEqual(-45f, modes.LevelPitch, 3f, "피치 목표 45° 아래");
            Assert.AreEqual(-45f, HullPitch(go.transform), 3f, "기체가 실제로 45° 기수 내림");
            Assert.Less(maxBank, 2f, "롤은 0° 고정");

            float y0 = go.transform.position.y;
            yield return Fly(new PilotCommand { surge = 1f }, 2f);
            Vector3 v = ship.Body.linearVelocity;
            Assert.Greater(v.magnitude, 20f, "고속 이동");
            Assert.Less(Vector3.Angle(v, go.transform.forward), 8f, "기수 방향으로 3D 이동");
            Assert.Less(go.transform.position.y, y0 - 10f, "기수가 아래라 내려감");
            Assert.AreEqual(-45f, HullPitch(go.transform), 3f, "이동 중에도 피치 유지");
            Assert.Less(Mathf.Abs(Bank(go.transform)), 2f);
        }

        /// <summary>
        /// 마우스 가상 스틱과 같은 모양의 피치 입력: 매 틱 delta × 감도를 더하고 지수 복귀 (KeyboardMouseSource와 같은 식).
        /// </summary>
        IEnumerator MouseFlick(float deltaPerTick, int ticks, float sens = 0.015f, float recenter = 10f)
        {
            float stick = 0f;
            for (int i = 0; i < ticks + 30; i++)
            {
                if (i < ticks) stick = Mathf.Clamp(stick + deltaPerTick * sens, -1f, 1f);
                cmd = new PilotCommand { pitch = Mathf.Abs(stick) > 0.03f ? stick : 0f };
                yield return new WaitForFixedUpdate();
                stick = Mathf.Lerp(stick, 0f, 1f - Mathf.Exp(-recenter * Time.fixedDeltaTime));
            }
            cmd = default;
        }

        [UnityTest]
        public IEnumerator Normal_MousePitchPulses_PitchHull_BothWays_RollZero()
        {
            yield return Set(FlightMode.Normal, AssistLayer.L1_Minimal);
            Assert.IsFalse(modes.PitchLocked);
            float p0 = HullPitch(go.transform);
            yield return MouseFlick(20f, 10);   // 마우스 위로
            yield return Seconds(0.3f);
            float up = HullPitch(go.transform);
            Assert.Greater(up, p0 + 5f, "마우스 위 → 기수 올림");
            Assert.AreEqual(modes.LevelPitch, up, 2f, "기체 피치 = 목표 피치");
            yield return MouseFlick(-20f, 20);  // 마우스 아래로 (두 배)
            yield return Seconds(0.3f);
            Assert.Less(HullPitch(go.transform), up - 5f, "마우스 아래 → 기수 내림");
            Assert.Less(Mathf.Abs(Bank(go.transform)), 2f, "롤 0°");
            yield return Fly(new PilotCommand { pitch = 1f }, 1.5f);
            Assert.IsTrue(modes.PitchAtLimit, "한계 표시");
        }

        [UnityTest]
        public IEnumerator Normal_PitchLimitedTo65_RollStaysZero()
        {
            yield return Set(FlightMode.Normal, AssistLayer.L1_Minimal);
            yield return Fly(new PilotCommand { pitch = 1f }, 1.5f);
            yield return Seconds(0.5f);
            Assert.AreEqual(modes.normalPitchLimit, modes.LevelPitch, 0.5f, "피치 ±65° 한계");
            Assert.AreEqual(modes.normalPitchLimit, HullPitch(go.transform), 2f, "기체 피치 65°");
            Assert.Less(Mathf.Abs(Bank(go.transform)), 2f, "롤 0°");
        }

        [UnityTest]
        public IEnumerator ExtremeInverted_ToNormal_LevelsSmoothly()
        {
            yield return Set(FlightMode.Extreme, AssistLayer.L1_Minimal);
            var inverted = Quaternion.Euler(0f, 30f, 180f);
            ship.Body.rotation = inverted;
            go.transform.rotation = inverted;
            ship.Body.angularVelocity = Vector3.zero;
            yield return new WaitForFixedUpdate();
            Assert.Less(go.transform.up.y, -0.99f, "배면");

            modes.SetFlightMode(FlightMode.Normal);
            float prev = Mathf.Abs(Bank(go.transform)), maxStep = 0f;
            yield return new WaitForFixedUpdate();
            Assert.Greater(Mathf.Abs(Bank(go.transform)), 170f, "한 틱 만에 뒤집히지 않음");
            for (float t = 0f; t < 1.5f; t += Time.fixedDeltaTime)
            {
                yield return new WaitForFixedUpdate();
                float b = Mathf.Abs(Bank(go.transform));
                maxStep = Mathf.Max(maxStep, Mathf.Abs(b - prev));
                prev = b;
            }
            Assert.Less(maxStep, 15f, "부드럽게 (틱당 롤 변화 작음)");
            Assert.Greater(go.transform.up.y, 0.99f, "수평 복귀");
            Assert.AreEqual(30f, go.transform.eulerAngles.y, 5f, "헤딩은 그대로");
        }

        [UnityTest]
        public IEnumerator Normal_HoversWithoutInput()
        {
            yield return Set(FlightMode.Normal, AssistLayer.L1_Minimal);
            float y0 = go.transform.position.y;
            yield return Seconds(1.5f);
            Assert.Less(Mathf.Abs(go.transform.position.y - y0), 0.5f, "중력 상쇄로 호버링");
        }

        [UnityTest]
        public IEnumerator Extreme_SideDrift_StopsWhenReleased([Values(AssistLayer.L1_Minimal, AssistLayer.L3_ActiveAI)] AssistLayer layer)
        {
            yield return Set(FlightMode.Extreme, layer);
            yield return Fly(new PilotCommand { sway = 1f }, 0.5f);
            Assert.Greater(ship.Body.linearVelocity.x, 5f);
            yield return Seconds(2f);
            Assert.Less(Mathf.Abs(ship.Body.linearVelocity.x), 1f, "6DoF 감쇠 — 손 떼면 옆 미끄러짐 멈춤");
        }

        [UnityTest]
        public IEnumerator Extreme_RotationStopsAndHoldsAttitude_EvenInverted([Values(AssistLayer.L1_Minimal, AssistLayer.L2_Coop)] AssistLayer layer)
        {
            yield return Set(FlightMode.Extreme, layer);
            // 롤로 배면까지 (자세 제한 없음 — Normal과 달리 뒤집힘)
            cmd = new PilotCommand { roll = 1f };
            while (go.transform.up.y > -0.9f) yield return new WaitForFixedUpdate();
            cmd = new PilotCommand { yaw = 1f, pitch = 0.5f };
            yield return Seconds(0.3f);
            cmd = default;   // 스틱 놓음
            yield return Seconds(1.5f);
            Assert.Less(ship.Body.angularVelocity.magnitude, 0.05f, "관성으로 계속 돌지 않고 멈춤");
            Assert.AreEqual("HOLD", ship.FbwStatus);
            Quaternion held = go.transform.rotation;
            yield return Seconds(1.5f);
            Assert.Less(Quaternion.Angle(held, go.transform.rotation), 1f, "그 자세 그대로 유지");
            Assert.Less(go.transform.up.y, 0f, "배면 자세도 유지 (수평으로 되돌리지 않음)");
        }

        [UnityTest]
        public IEnumerator ModeChange_BlendsSmoothly()
        {
            yield return Set(FlightMode.Normal, AssistLayer.L1_Minimal);
            int modeEvents = 0;
            modes.OnFlightModeChanged += _ => modeEvents++;
            modes.SetFlightMode(FlightMode.Barebone);
            yield return new WaitForFixedUpdate();
            yield return new WaitForFixedUpdate();
            float mid = modes.Current.antiGravity;
            Assert.That(mid, Is.InRange(0.5f, 0.999f), "한 틱 만에 끊기지 않음");
            Assert.IsTrue(modes.IsBlending);
            yield return Seconds(modes.shared.blendTime + 0.1f);
            Assert.AreEqual(0f, modes.Current.antiGravity, 1e-4f);
            Assert.AreEqual(1, modeEvents);
        }

        [UnityTest]
        public IEnumerator TemporaryLayerOverride_RevertsAfterDuration()
        {
            yield return Set(FlightMode.Normal, AssistLayer.L1_Minimal);
            int layerEvents = 0;
            modes.OnAssistLayerChanged += _ => layerEvents++;
            modes.SetTemporaryLayerOverride(AssistLayer.L3_ActiveAI, 0.5f);
            Assert.AreEqual(AssistLayer.L3_ActiveAI, modes.EffectiveLayer);
            Assert.AreEqual(AssistLayer.L1_Minimal, modes.BaseLayer);
            yield return Seconds(0.8f);
            Assert.AreEqual(AssistLayer.L1_Minimal, modes.EffectiveLayer);
            Assert.AreEqual(2, layerEvents, "승격 + 복귀");
        }

        [UnityTest]
        public IEnumerator AiLayers_L3LlmNil_L2Llm_L1None_PanicEvasionOnly()
        {
            foreach (var mode in new[] { FlightMode.Cruise, FlightMode.Normal, FlightMode.Extreme })
            {
                yield return Set(mode, AssistLayer.L1_Minimal);
                Assert.IsFalse(modes.AllowsLlm || modes.AllowsNil || modes.AllowsAiEvasion || modes.AllowsAiOverride, $"{mode} L1 = AI 없음");
                Assert.IsFalse(modes.InjectOverride(Vector3.right, Vector3.zero, 1f, 0.5f), $"{mode} L1 오버라이드 없음");

                yield return Set(mode, AssistLayer.L2_Coop);
                Assert.IsTrue(modes.AllowsLlm, $"{mode} L2 = LLM");
                Assert.IsFalse(modes.AllowsNil || modes.AllowsAiEvasion || modes.AllowsAiOverride, $"{mode} L2 = NIL · 회피 없음 (평시)");

                yield return Set(mode, AssistLayer.L3_ActiveAI);
                Assert.IsTrue(modes.AllowsLlm && modes.AllowsNil && modes.AllowsAiEvasion && modes.AllowsAiOverride, $"{mode} L3 = LLM + NIL");

                // L1 · L2 PANIC: OpenDecider 자동 회피만 (오버라이드 · 협조 보조 · LLM은 그대로)
                foreach (var l in new[] { AssistLayer.L1_Minimal, AssistLayer.L2_Coop })
                {
                    yield return Set(mode, l);
                    Assert.IsTrue(modes.SetPanicEvasion(1f));
                    Assert.IsTrue(modes.PanicEvasionActive);
                    Assert.IsTrue(modes.AllowsAiEvasion && modes.EvasionPermitted && modes.AllowsNil, $"{mode} {l} PANIC → 자동 회피");
                    Assert.IsFalse(modes.AllowsAiOverride, $"{mode} {l} PANIC — 오버라이드는 아님");
                    Assert.AreEqual(0f, modes.AiAssistWeight, 1e-4f, "협조 보조 없음");
                    Assert.AreEqual(l == AssistLayer.L2_Coop, modes.AllowsLlm, "LLM은 레이어대로");
                    Assert.AreEqual(l, modes.EffectiveLayer, "레이어는 그대로 (임시 L3 승격 아님)");
                    yield return Seconds(1.2f);
                    Assert.IsFalse(modes.PanicEvasionActive, "유지 시간이 지나면 꺼짐");
                    Assert.IsFalse(modes.AllowsAiEvasion);
                }
            }
            yield return Set(FlightMode.Extreme, AssistLayer.L3_ActiveAI);
            Assert.IsTrue(modes.InjectOverride(Vector3.right, Vector3.zero, 1f, 0.5f), "Extreme L3 = AI 적극 개입");
            yield return Seconds(0.3f);
            Assert.Greater(ship.Body.linearVelocity.x, 1f, "AI 명령이 실제로 기체를 밀어야 함");
        }

        [UnityTest]
        public IEnumerator EnteringBarebone_ClearsPanicEvasionAndPanic()
        {
            yield return Set(FlightMode.Normal, AssistLayer.L2_Coop);
            ship.SetBioState(BioState.Panic);
            Assert.IsTrue(modes.SetPanicEvasion(10f));
            modes.SetTemporaryLayerOverride(AssistLayer.L3_ActiveAI, 10f);
            modes.SetFlightMode(FlightMode.Barebone);
            Assert.IsFalse(modes.PanicEvasionActive, "Barebone 진입 = PANIC 회피 해제");
            Assert.IsFalse(modes.IsLayerOverridden, "임시 승격도 해제");
            Assert.AreEqual(BioState.Calm, ship.Bio, "PANIC 강제 해제");
            Assert.AreEqual(BioState.Calm, ship.RawBio, "나간 뒤에도 옛 PANIC이 남지 않음");
            // Barebone 중 BCI · 목업이 다시 PANIC을 넣어도 적용 안 됨
            ship.SetBioState(BioState.Panic);
            Assert.AreEqual(BioState.Calm, ship.Bio);
            Assert.IsTrue(ship.BciSuspended);
            Assert.IsFalse(ship.RequestAiBoost(Vector3.left, 0.5f), "AI 회피 부스트 없음");
            // 나가면 기억된 레이어 + 다시 BCI
            yield return Set(FlightMode.Normal, AssistLayer.L2_Coop);
            Assert.AreEqual(AssistLayer.L2_Coop, modes.EffectiveLayer);
            Assert.AreEqual(BioState.Panic, ship.Bio, "Barebone을 나가면 BCI 다시 반영");
        }

        // ─────────────────────────────────────────────
        //  최고 속력 · PANIC 보너스
        // ─────────────────────────────────────────────

        [UnityTest]
        public IEnumerator TopSpeed_300_PanicPlus60_BareboneAlways360(
            [Values(FlightMode.Cruise, FlightMode.Normal, FlightMode.Extreme)] FlightMode mode)
        {
            yield return Set(mode, AssistLayer.L1_Minimal);
            ship.AdjustSpeedLimit(100);   // 설정 = 최대 300
            Assert.AreEqual(300f, ship.speedLimitMax, 1e-3f, "기본 최고 속력");
            Assert.AreEqual(60f, ship.panicSpeedBonus, 1e-3f);
            Assert.AreEqual(300f, ship.TopSpeed, 1e-3f);
            Assert.AreEqual(300f, ship.EffectiveSpeedLimit, 1e-3f);

            ship.SetBioState(BioState.Focus);
            Assert.AreEqual(300f, ship.EffectiveSpeedLimit, 1e-3f, "FOCUS는 최고 속력을 바꾸지 않음");
            ship.SetBioState(BioState.Panic);
            Assert.AreEqual(360f, ship.TopSpeed, 1e-3f, "PANIC = 300 + 60");
            Assert.AreEqual(360f, ship.EffectiveSpeedLimit, 1e-3f);
            ship.AdjustSpeedLimit(-20);   // 설정 100
            Assert.AreEqual(160f, ship.EffectiveSpeedLimit, 1e-3f, "PANIC = 지금 설정 + 60");
            ship.SetBioState(BioState.Calm);
            Assert.AreEqual(100f, ship.EffectiveSpeedLimit, 1e-3f);

            // Barebone: PANIC 없이 상시 + 60
            ship.AdjustSpeedLimit(100);
            modes.SetFlightMode(FlightMode.Barebone);
            Assert.AreEqual(360f, ship.TopSpeed, 1e-3f, "Barebone 상시 360");
            Assert.AreEqual(360f, ship.EffectiveSpeedLimit, 1e-3f);
            ship.SetBioState(BioState.Panic);
            Assert.AreEqual(360f, ship.TopSpeed, 1e-3f, "Barebone은 PANIC이 겹쳐도 + 60 한 번만");
        }

        [UnityTest]
        public IEnumerator Panic_SurgeReaches360_NotFaster()
        {
            yield return Set(FlightMode.Extreme, AssistLayer.L1_Minimal);
            ship.AdjustSpeedLimit(100);
            ship.SetBioState(BioState.Panic);
            yield return Fly(new PilotCommand { surge = 1f }, 12f);
            Assert.That(ship.Speed, Is.InRange(330f, 360f * 1.03f), "PANIC 최고 속력 360 근처");
        }

        // ─────────────────────────────────────────────
        //  Ground Skim (AGL 히스테리시스)
        // ─────────────────────────────────────────────

        GameObject ground;

        /// <summary>World 레이어 바닥 (윗면 y = 0). 기체는 먼저 y 60으로 (바닥 속에서 시작하지 않게).</summary>
        bool MakeGround()
        {
            int world = LayerMask.NameToLayer(CombatLayers.World);
            if (world < 0) return false;
            ship.Body.position = go.transform.position = new Vector3(0f, 60f, 0f);
            ground = GameObject.CreatePrimitive(PrimitiveType.Cube);
            ground.layer = world;
            ground.transform.position = new Vector3(0f, -5f, 0f);
            ground.transform.localScale = new Vector3(4000f, 10f, 4000f);
            Physics.SyncTransforms();
            return true;
        }

        IEnumerator Teleport(float y)
        {
            Vector3 p = new Vector3(go.transform.position.x, y, go.transform.position.z);
            ship.Body.position = p;
            go.transform.position = p;
            ship.Body.linearVelocity = Vector3.zero;
            Physics.SyncTransforms();
            yield return new WaitForFixedUpdate();
            yield return new WaitForFixedUpdate();
        }

        [UnityTest]
        public IEnumerator GroundSkim_Hysteresis_EnterBelow25_ExitAbove40([Values(FlightMode.Normal, FlightMode.Extreme, FlightMode.Barebone)] FlightMode mode)
        {
            if (!MakeGround()) Assert.Ignore("World 레이어 없음");
            yield return Set(mode, AssistLayer.L1_Minimal);
            int changes = 0;
            modes.OnGroundSkimChanged += _ => changes++;
            yield return Teleport(60f);
            Assert.IsFalse(modes.GroundSkimActive, "AGL 60 → 해제");
            Assert.AreEqual(60f, modes.GroundAltitude, 1f, "레이캐스트 AGL");
            yield return Teleport(30f);
            Assert.IsFalse(modes.GroundSkimActive, "25 < AGL 30 < 40: 위에서 내려오면 아직 해제 (히스테리시스)");
            yield return Teleport(20f);
            Assert.IsTrue(modes.GroundSkimActive, "AGL ≤ 25 → 진입");
            yield return Teleport(30f);
            Assert.IsTrue(modes.GroundSkimActive, "아래에서 30까지 올라와도 유지 (40 넘어야 해제)");
            yield return Teleport(45f);
            Assert.IsFalse(modes.GroundSkimActive, "AGL ≥ 40 → 해제");
            Assert.AreEqual(2, changes, "진입 1번 + 해제 1번 (경계에서 깜빡임 없음)");
            Object.Destroy(ground);
        }

        /// <summary>
        /// Ground Skim 중 앞쪽 오르막(30°, 법선 y 0.87 — '바닥'처럼 보이는 경사)으로 빠르게 다가가면 GCAS가 꺼지지 않음.
        /// 예전엔 바로 아래 고도만 보고 GCAS를 지워 언덕에 그대로 박았음.
        /// </summary>
        [UnityTest]
        public IEnumerator GroundSkim_RisingSlopeAhead_GcasStaysOn()
        {
            if (!MakeGround()) Assert.Ignore("World 레이어 없음");
            var ramp = GameObject.CreatePrimitive(PrimitiveType.Cube);
            ramp.layer = ground.layer;
            ramp.transform.position = new Vector3(0f, 0f, 60f);
            ramp.transform.rotation = Quaternion.Euler(-30f, 0f, 0f);   // +z 쪽으로 올라가는 경사
            ramp.transform.localScale = new Vector3(400f, 2f, 400f);
            Physics.SyncTransforms();
            yield return Set(FlightMode.Normal, AssistLayer.L1_Minimal);
            yield return Teleport(15f);
            Assert.IsTrue(modes.GroundSkimActive);

            bool sawGcas = false;
            for (int i = 0; i < 6 && !sawGcas; i++)
            {
                ship.Body.linearVelocity = new Vector3(0f, 0f, 150f);
                yield return new WaitForFixedUpdate();
                sawGcas |= modes.GcasActive;
            }
            Object.Destroy(ramp);
            Object.Destroy(ground);
            Assert.IsTrue(sawGcas, "앞쪽 오르막은 스킴 중에도 GCAS가 막아야 함");
        }

        [UnityTest]
        public IEnumerator GroundSkim_NotInCruise()
        {
            if (!MakeGround()) Assert.Ignore("World 레이어 없음");
            yield return Set(FlightMode.Cruise, AssistLayer.L1_Minimal);
            yield return Teleport(10f);
            Assert.IsFalse(modes.GroundSkimActive, "Cruise는 Ground Skim 없음");
            Assert.IsFalse(modes.SkimAllowedInMode);
            // 지면 가까이서 Cruise → Normal: 바로 진입, 다시 Cruise면 해제
            modes.SetFlightMode(FlightMode.Normal);
            yield return new WaitForFixedUpdate();
            Assert.IsTrue(modes.GroundSkimActive);
            modes.SetFlightMode(FlightMode.Cruise);
            yield return new WaitForFixedUpdate();
            Assert.IsFalse(modes.GroundSkimActive);
            Object.Destroy(ground);
        }

        [UnityTest]
        public IEnumerator GroundSkim_HullLevel_PitchAndLookCannotChangeAltitude([Values(FlightMode.Normal, FlightMode.Extreme, FlightMode.Barebone)] FlightMode mode)
        {
            if (!MakeGround()) Assert.Ignore("World 레이어 없음");
            yield return Set(mode, AssistLayer.L1_Minimal);
            yield return Teleport(15f);
            yield return Seconds(0.6f);   // Ground Skim 보간
            Assert.IsTrue(modes.GroundSkimActive);
            float y0 = go.transform.position.y;
            // 피치 · 롤 끝까지 + 전진: 기체는 수평, 고도 그대로, 이동은 수평
            yield return Fly(new PilotCommand { pitch = -1f, roll = 1f, surge = 1f }, 2f);
            Assert.Greater(go.transform.up.y, 0.995f, "기체 수평 고정 (피치 · 롤 불가)");
            Assert.AreEqual(0f, modes.LevelPitch, 1f, "피치 목표 0°");
            Assert.IsTrue(modes.PitchLocked, "HUD: PITCH LOCK 표시");
            Assert.Less(Mathf.Abs(go.transform.position.y - y0), 2f, "피치 · 시선으로 고도가 안 바뀜");
            Vector3 v = ship.Body.linearVelocity;
            Assert.Greater(new Vector2(v.x, v.z).magnitude, 15f, "수평으로 전진");
            Assert.IsTrue(modes.GroundSkimActive);
            Object.Destroy(ground);
        }

        [UnityTest]
        public IEnumerator GroundSkim_DescendKey_AscendKeyExits([Values(FlightMode.Normal, FlightMode.Extreme, FlightMode.Barebone)] FlightMode mode)
        {
            if (!MakeGround()) Assert.Ignore("World 레이어 없음");
            yield return Set(mode, AssistLayer.L1_Minimal);
            yield return Teleport(20f);
            yield return Seconds(0.6f);
            Assert.IsTrue(modes.GroundSkimActive);
            float y0 = go.transform.position.y;
            yield return Fly(new PilotCommand { heave = -1f }, 0.4f);
            Assert.Less(go.transform.position.y, y0 - 1f, "하강 키로만 내려감");
            // 상승 키로 정상 탈출 (40 m 넘으면 해제)
            cmd = new PilotCommand { heave = 1f };
            float t0 = Time.time;
            while (modes.GroundSkimActive && Time.time - t0 < 6f) yield return new WaitForFixedUpdate();
            cmd = default;
            Assert.IsFalse(modes.GroundSkimActive, "상승 키로 탈출");
            Assert.GreaterOrEqual(modes.GroundAltitude, modes.SkimExitAltitude - 0.5f);
            Object.Destroy(ground);
        }

        [UnityTest]
        public IEnumerator GroundSkim_ExtremeTilted_LevelsSmoothly_BareboneHovers()
        {
            if (!MakeGround()) Assert.Ignore("World 레이어 없음");
            yield return Set(FlightMode.Extreme, AssistLayer.L1_Minimal);
            yield return Teleport(60f);
            var tilted = Quaternion.Euler(-30f, 0f, 40f);
            ship.Body.rotation = tilted;
            go.transform.rotation = tilted;
            go.GetComponent<FlyByWire>().ResetController();   // 기울어진 자세를 기억 → Ground Skim이 아니면 그대로 유지할 자세
            yield return new WaitForFixedUpdate();
            Assert.IsFalse(modes.GroundSkimActive);
            Assert.Less(go.transform.up.y, 0.9f, "AGL 60: 기울어진 자세 유지");
            yield return Teleport(18f);
            Assert.IsTrue(modes.GroundSkimActive);
            Assert.Less(go.transform.up.y, 0.9f, "한 틱 만에 수평으로 튀지 않음");
            yield return Seconds(1.5f);
            Assert.Greater(go.transform.up.y, 0.995f, "Ground Skim → 수평");

            // Barebone: 중력 상쇄가 없지만 Ground Skim 지면 효과로 고도 유지
            modes.SetFlightMode(FlightMode.Barebone);
            yield return Seconds(0.6f);
            float y0 = go.transform.position.y;
            yield return Seconds(2f);
            Assert.Less(Mathf.Abs(go.transform.position.y - y0), 1.5f, "Barebone Ground Skim — 지면 효과로 떠 있음");
            Object.Destroy(ground);
        }

        [UnityTest]
        public IEnumerator Cruise_AlignsVelocityToNose()
        {
            yield return Set(FlightMode.Cruise, AssistLayer.L1_Minimal);
            ship.Body.linearVelocity = new Vector3(20f, 0f, 20f);
            yield return Fly(new PilotCommand { surge = 1f }, 1.5f);
            Vector3 v = ship.Body.linearVelocity;
            Assert.Greater(v.z, 5f);
            Assert.Less(Mathf.Abs(v.x), v.z * 0.15f, "속도 벡터가 기수 방향으로 정렬");
        }

        [UnityTest]
        public IEnumerator Cruise_IgnoresLeftStick_ThrustFollowsThrottleSlider()
        {
            yield return Set(FlightMode.Cruise, AssistLayer.L1_Minimal);
            modes.invertThrottleSlider = false;
            float vMax = ship.speedLimitMax;

            // 왼쪽 스틱 X · Y · Z 전부 최대 + 슬라이더 20 % (raw -0.6 → InverseLerp 0.2)
            var c = new PilotCommand { sway = 1f, heave = 1f, surge = -1f, hasThrottleSlider = true, throttleSliderRaw = -0.6f };
            yield return Fly(c, 3.5f);
            Vector3 v = ship.Body.linearVelocity;
            Assert.AreEqual(0.2f, modes.CruiseThrottle, 1e-3f);
            Assert.Less(Mathf.Abs(v.x), 0.5f, "좌우 평행이동 차단");
            Assert.Less(Mathf.Abs(v.y), 0.5f, "상하 평행이동 차단");
            float v20 = v.z;
            Assert.That(v20, Is.InRange(0.2f * vMax * 0.9f, 0.2f * vMax * 1.05f), "스틱을 당겨도(surge -1) 쓰로틀 속도로 전진");

            // 슬라이더 40 % → 속도 2배
            c.throttleSliderRaw = -0.2f;
            yield return Fly(c, 3.5f);
            Assert.AreEqual(0.4f, modes.CruiseThrottle, 1e-3f);
            Assert.That(ship.Body.linearVelocity.z / v20, Is.InRange(1.85f, 2.15f), "전진 속도가 쓰로틀에 비례");

            // 반전: raw -0.6 → 0.8
            modes.invertThrottleSlider = true;
            cmd = new PilotCommand { hasThrottleSlider = true, throttleSliderRaw = -0.6f };
            yield return new WaitForFixedUpdate();
            Assert.AreEqual(0.8f, modes.ThrottleInput, 1e-3f);

            // 슬라이더 없음 → debugCruiseThrottle
            cmd = default;
            modes.debugCruiseThrottle = 0.35f;
            yield return new WaitForFixedUpdate();
            Assert.IsFalse(modes.ThrottleFromSlider);
            Assert.AreEqual(0.35f, modes.ThrottleInput, 1e-3f);
        }

        [UnityTest]
        public IEnumerator EnteringCruise_ThrottleMergesFromCurrentSpeed()
        {
            yield return Set(FlightMode.Normal, AssistLayer.L1_Minimal);
            yield return Fly(new PilotCommand { surge = 1f }, 3f);
            float v0 = ship.Body.linearVelocity.z;
            Assert.Greater(v0, 20f);
            // 스틱은 그대로 민 채 전환 (Cruise에선 무시됨), 슬라이더는 최대 (반전 끔 → 1) — 속도 비율과 크게 다름
            cmd = new PilotCommand { surge = 1f, hasThrottleSlider = true, throttleSliderRaw = 1f };
            modes.invertThrottleSlider = false;
            modes.SetFlightMode(FlightMode.Cruise);
            yield return new WaitForFixedUpdate();
            yield return new WaitForFixedUpdate();
            float expect = v0 / ship.speedLimitMax;
            Assert.AreEqual(expect, modes.CruiseThrottle, 0.05f, "진입 순간엔 지금 속도 비율에서 시작");
            float t1 = Time.time;
            yield return Seconds(0.1f);
            // 슬라이더 최대로 합류하므로 가속은 하지만 Cruise 가감속 한계(cruiseMaxAccel) 안에서만
            float dtv = Time.time - t1 + 2f * Time.fixedDeltaTime;
            Assert.Less(Mathf.Abs(ship.Body.linearVelocity.z - v0), modes.shared.cruiseMaxAccel * dtv * 1.15f, "진입 직후 급가속 없음");
            yield return Seconds(modes.shared.blendTime);
            Assert.AreEqual(1f, modes.CruiseThrottle, 1e-3f, "보간이 끝나면 슬라이더 값");
        }

        [UnityTest]
        public IEnumerator Cruise_FullPullStaysWithin11G()
        {
            yield return Set(FlightMode.Cruise, AssistLayer.L1_Minimal);
            modes.debugCruiseThrottle = 0.8f;   // 200 m/s
            yield return Seconds(0.5f);
            ship.Body.linearVelocity = go.transform.forward * 200f;
            yield return new WaitForFixedUpdate();
            cmd = new PilotCommand { pitch = 1f };
            float maxG = 0f;
            for (float t = 0f; t < 2f; t += Time.fixedDeltaTime)
            {
                yield return new WaitForFixedUpdate();
                maxG = Mathf.Max(maxG, modes.TurnG);
            }
            cmd = default;
            Assert.LessOrEqual(maxG, 11f * 1.05f, "기동 한계 11g");
            Assert.Greater(maxG, 9f, "끝까지 당기면 한계 가까이 선회");
            Assert.Greater(ship.Body.linearVelocity.magnitude, 150f, "선회 중에도 속력 유지 (비행기처럼)");
        }

        [UnityTest]
        public IEnumerator CruiseL3_BankedTurnIsNotLeveledWhenStickReleased()
        {
            yield return Set(FlightMode.Cruise, AssistLayer.L3_ActiveAI);
            yield return Fly(new PilotCommand { roll = 1f }, 0.25f);   // 크게 기울임
            yield return Seconds(0.5f);
            float bank0 = Mathf.Atan2(go.transform.right.y, go.transform.up.y) * Mathf.Rad2Deg;
            Assert.Greater(Mathf.Abs(bank0), 20f);
            yield return Seconds(3f);
            float bank1 = Mathf.Atan2(go.transform.right.y, go.transform.up.y) * Mathf.Rad2Deg;
            Assert.AreEqual(bank0, bank1, 3f, "손을 떼도 기울인 자세 유지 (자동 수평이 끼어들지 않음)");
        }

        [UnityTest]
        public IEnumerator Gcas_StopsShipBeforeWall()
        {
            int world = LayerMask.NameToLayer(CombatLayers.World);
            if (world < 0) Assert.Ignore("World 레이어 없음");
            wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
            wall.layer = world;
            wall.transform.position = new Vector3(0f, 0f, 70f);
            wall.transform.localScale = new Vector3(40f, 40f, 20f);   // 앞면 z = 60
            yield return Set(FlightMode.Normal, AssistLayer.L1_Minimal);
            bool fired = false;
            modes.OnGCASActivated += _ => fired = true;
            yield return Fly(new PilotCommand { surge = 1f }, 5f);
            Assert.IsTrue(fired, "OnGCASActivated");
            Assert.Less(go.transform.position.z, 50f, "벽 앞에서 멈춰야 함 (벽 앞면 z 60)");
        }
    }
}
