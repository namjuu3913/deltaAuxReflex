using System.Collections;
using DeltaAux.Combat;
using DeltaAux.Flight;
using DeltaAux.Input;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DeltaAux.Tests
{
    /// <summary>Flight mode × assist layer FBW (FbwModeController) verification.</summary>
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
            // layer-independent: mechanical attitude stabilization + damping only, no gravity compensation, no GCAS · AI
            yield return Set(FlightMode.Barebone, layer);
            ship.Body.linearVelocity = new Vector3(10f, 0f, 0f);
            yield return Seconds(1.5f);
            Vector3 v = ship.Body.linearVelocity;
            Assert.Less(v.y, -1f, "gravity compensation off — falls");
            Assert.Greater(v.y, -7f, "fall speed limited by damping");
            Assert.Less(Mathf.Abs(v.x), 3f, "sideways velocity damped");
            Assert.AreEqual(0f, modes.Current.antiGravity, 1e-4f);
            Assert.AreEqual(0f, modes.Current.gcas, 1e-4f);
            Assert.AreEqual(1f, modes.Current.attitudeHold, 1e-4f, "mechanical attitude stabilization stays");
            Assert.IsFalse(modes.AllowsAiOverride || modes.AllowsAiEvasion || modes.AllowsLlm || modes.AllowsNil, "Barebone has no AI");
            Assert.IsFalse(modes.AiSystemsEnabled);
            Assert.IsNull(modes.ActiveAiLayer);
            Assert.IsFalse(modes.SetPanicEvasion(5f), "Barebone also refuses PANIC auto-evasion");
            Assert.AreEqual(layer, modes.BaseLayer, "the layer the pilot chose is remembered");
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
            Assert.Less(maxBank, 2f, "wings level even with roll input (roll 0°)");
            Assert.Greater(go.transform.up.y, 0.999f);
            Assert.Greater(Vector3.Angle(f0, go.transform.forward), 30f, "roll axis input → yaw turn about world Y");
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
            Assert.AreEqual(-45f, modes.LevelPitch, 3f, "pitch target 45° down");
            Assert.AreEqual(-45f, HullPitch(go.transform), 3f, "the ship actually noses down 45°");
            Assert.Less(maxBank, 2f, "roll locked at 0°");

            float y0 = go.transform.position.y;
            yield return Fly(new PilotCommand { surge = 1f }, 2f);
            Vector3 v = ship.Body.linearVelocity;
            Assert.Greater(v.magnitude, 20f, "fast translation");
            Assert.Less(Vector3.Angle(v, go.transform.forward), 8f, "3D translation along the nose");
            Assert.Less(go.transform.position.y, y0 - 10f, "descends since the nose is down");
            Assert.AreEqual(-45f, HullPitch(go.transform), 3f, "pitch held while moving");
            Assert.Less(Mathf.Abs(Bank(go.transform)), 2f);
        }

        /// <summary>
        /// Pitch input shaped like the mouse virtual stick: adds delta × sensitivity every tick with exponential return (same formula as KeyboardMouseSource).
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
            yield return MouseFlick(20f, 10);   // mouse up
            yield return Seconds(0.3f);
            float up = HullPitch(go.transform);
            Assert.Greater(up, p0 + 5f, "mouse up → nose up");
            Assert.AreEqual(modes.LevelPitch, up, 2f, "ship pitch = target pitch");
            yield return MouseFlick(-20f, 20);  // mouse down (twice as much)
            yield return Seconds(0.3f);
            Assert.Less(HullPitch(go.transform), up - 5f, "mouse down → nose down");
            Assert.Less(Mathf.Abs(Bank(go.transform)), 2f, "roll 0°");
            yield return Fly(new PilotCommand { pitch = 1f }, 1.5f);
            Assert.IsTrue(modes.PitchAtLimit, "limit indicated");
        }

        [UnityTest]
        public IEnumerator Normal_PitchLimitedTo65_RollStaysZero()
        {
            yield return Set(FlightMode.Normal, AssistLayer.L1_Minimal);
            yield return Fly(new PilotCommand { pitch = 1f }, 1.5f);
            yield return Seconds(0.5f);
            Assert.AreEqual(modes.normalPitchLimit, modes.LevelPitch, 0.5f, "pitch ±65° limit");
            Assert.AreEqual(modes.normalPitchLimit, HullPitch(go.transform), 2f, "ship pitch 65°");
            Assert.Less(Mathf.Abs(Bank(go.transform)), 2f, "roll 0°");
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
            Assert.Less(go.transform.up.y, -0.99f, "inverted");

            modes.SetFlightMode(FlightMode.Normal);
            float prev = Mathf.Abs(Bank(go.transform)), maxStep = 0f;
            yield return new WaitForFixedUpdate();
            Assert.Greater(Mathf.Abs(Bank(go.transform)), 170f, "doesn't flip in a single tick");
            for (float t = 0f; t < 1.5f; t += Time.fixedDeltaTime)
            {
                yield return new WaitForFixedUpdate();
                float b = Mathf.Abs(Bank(go.transform));
                maxStep = Mathf.Max(maxStep, Mathf.Abs(b - prev));
                prev = b;
            }
            Assert.Less(maxStep, 15f, "smooth (small roll change per tick)");
            Assert.Greater(go.transform.up.y, 0.99f, "returns to level");
            Assert.AreEqual(30f, go.transform.eulerAngles.y, 5f, "heading unchanged");
        }

        [UnityTest]
        public IEnumerator Normal_HoversWithoutInput()
        {
            yield return Set(FlightMode.Normal, AssistLayer.L1_Minimal);
            float y0 = go.transform.position.y;
            yield return Seconds(1.5f);
            Assert.Less(Mathf.Abs(go.transform.position.y - y0), 0.5f, "hovers with gravity compensation");
        }

        [UnityTest]
        public IEnumerator Extreme_SideDrift_StopsWhenReleased([Values(AssistLayer.L1_Minimal, AssistLayer.L3_ActiveAI)] AssistLayer layer)
        {
            yield return Set(FlightMode.Extreme, layer);
            yield return Fly(new PilotCommand { sway = 1f }, 0.5f);
            Assert.Greater(ship.Body.linearVelocity.x, 5f);
            yield return Seconds(2f);
            Assert.Less(Mathf.Abs(ship.Body.linearVelocity.x), 1f, "6DoF damping — sideways slide stops on release");
        }

        [UnityTest]
        public IEnumerator Extreme_RotationStopsAndHoldsAttitude_EvenInverted([Values(AssistLayer.L1_Minimal, AssistLayer.L2_Coop)] AssistLayer layer)
        {
            yield return Set(FlightMode.Extreme, layer);
            // roll until inverted (no attitude limits — unlike Normal, it flips)
            cmd = new PilotCommand { roll = 1f };
            while (go.transform.up.y > -0.9f) yield return new WaitForFixedUpdate();
            cmd = new PilotCommand { yaw = 1f, pitch = 0.5f };
            yield return Seconds(0.3f);
            cmd = default;   // stick released
            yield return Seconds(1.5f);
            Assert.Less(ship.Body.angularVelocity.magnitude, 0.05f, "stops instead of spinning on with inertia");
            Assert.AreEqual("HOLD", ship.FbwStatus);
            Quaternion held = go.transform.rotation;
            yield return Seconds(1.5f);
            Assert.Less(Quaternion.Angle(held, go.transform.rotation), 1f, "holds that exact attitude");
            Assert.Less(go.transform.up.y, 0f, "holds an inverted attitude too (doesn't roll back to level)");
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
            Assert.That(mid, Is.InRange(0.5f, 0.999f), "doesn't cut over in a single tick");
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
            Assert.AreEqual(2, layerEvents, "promotion + return");
        }

        [UnityTest]
        public IEnumerator AiLayers_L3LlmNil_L2Llm_L1None_PanicEvasionOnly()
        {
            foreach (var mode in new[] { FlightMode.Cruise, FlightMode.Normal, FlightMode.Extreme })
            {
                yield return Set(mode, AssistLayer.L1_Minimal);
                Assert.IsFalse(modes.AllowsLlm || modes.AllowsNil || modes.AllowsAiEvasion || modes.AllowsAiOverride, $"{mode} L1 = no AI");
                Assert.IsFalse(modes.InjectOverride(Vector3.right, Vector3.zero, 1f, 0.5f), $"{mode} L1 no override");

                yield return Set(mode, AssistLayer.L2_Coop);
                Assert.IsTrue(modes.AllowsLlm, $"{mode} L2 = LLM");
                Assert.IsFalse(modes.AllowsNil || modes.AllowsAiEvasion || modes.AllowsAiOverride, $"{mode} L2 = no NIL · evasion (normally)");

                yield return Set(mode, AssistLayer.L3_ActiveAI);
                Assert.IsTrue(modes.AllowsLlm && modes.AllowsNil && modes.AllowsAiEvasion && modes.AllowsAiOverride, $"{mode} L3 = LLM + NIL");

                // L1 · L2 PANIC: OpenDecider auto-evasion only (override · coop assist · LLM unchanged)
                foreach (var l in new[] { AssistLayer.L1_Minimal, AssistLayer.L2_Coop })
                {
                    yield return Set(mode, l);
                    Assert.IsTrue(modes.SetPanicEvasion(1f));
                    Assert.IsTrue(modes.PanicEvasionActive);
                    Assert.IsTrue(modes.AllowsAiEvasion && modes.EvasionPermitted && modes.AllowsNil, $"{mode} {l} PANIC → auto-evasion");
                    Assert.IsFalse(modes.AllowsAiOverride, $"{mode} {l} PANIC — not override");
                    Assert.AreEqual(0f, modes.AiAssistWeight, 1e-4f, "no coop assist");
                    Assert.AreEqual(l == AssistLayer.L2_Coop, modes.AllowsLlm, "LLM follows the layer");
                    Assert.AreEqual(l, modes.EffectiveLayer, "layer unchanged (not a temporary L3 promotion)");
                    yield return Seconds(1.2f);
                    Assert.IsFalse(modes.PanicEvasionActive, "turns off after the hold time");
                    Assert.IsFalse(modes.AllowsAiEvasion);
                }
            }
            yield return Set(FlightMode.Extreme, AssistLayer.L3_ActiveAI);
            Assert.IsTrue(modes.InjectOverride(Vector3.right, Vector3.zero, 1f, 0.5f), "Extreme L3 = active AI intervention");
            yield return Seconds(0.3f);
            Assert.Greater(ship.Body.linearVelocity.x, 1f, "the AI command must actually push the ship");
        }

        [UnityTest]
        public IEnumerator EnteringBarebone_ClearsPanicEvasionAndPanic()
        {
            yield return Set(FlightMode.Normal, AssistLayer.L2_Coop);
            ship.SetBioState(BioState.Panic);
            Assert.IsTrue(modes.SetPanicEvasion(10f));
            modes.SetTemporaryLayerOverride(AssistLayer.L3_ActiveAI, 10f);
            modes.SetFlightMode(FlightMode.Barebone);
            Assert.IsFalse(modes.PanicEvasionActive, "entering Barebone = PANIC evasion released");
            Assert.IsFalse(modes.IsLayerOverridden, "temporary promotion released too");
            Assert.AreEqual(BioState.Calm, ship.Bio, "PANIC forcibly cleared");
            Assert.AreEqual(BioState.Calm, ship.RawBio, "no stale PANIC after leaving");
            // during Barebone, PANIC fed again by BCI · mockup isn't applied
            ship.SetBioState(BioState.Panic);
            Assert.AreEqual(BioState.Calm, ship.Bio);
            Assert.IsTrue(ship.BciSuspended);
            Assert.IsFalse(ship.RequestAiBoost(Vector3.left, 0.5f), "no AI evade boost");
            // on leaving: the remembered layer + BCI again
            yield return Set(FlightMode.Normal, AssistLayer.L2_Coop);
            Assert.AreEqual(AssistLayer.L2_Coop, modes.EffectiveLayer);
            Assert.AreEqual(BioState.Panic, ship.Bio, "BCI applies again after leaving Barebone");
        }

        // ─────────────────────────────────────────────
        //  Max speed · PANIC bonus
        // ─────────────────────────────────────────────

        [UnityTest]
        public IEnumerator TopSpeed_300_PanicPlus60_BareboneAlways360(
            [Values(FlightMode.Cruise, FlightMode.Normal, FlightMode.Extreme)] FlightMode mode)
        {
            yield return Set(mode, AssistLayer.L1_Minimal);
            ship.AdjustSpeedLimit(100);   // setting = max 300
            Assert.AreEqual(300f, ship.speedLimitMax, 1e-3f, "base max speed");
            Assert.AreEqual(60f, ship.panicSpeedBonus, 1e-3f);
            Assert.AreEqual(300f, ship.TopSpeed, 1e-3f);
            Assert.AreEqual(300f, ship.EffectiveSpeedLimit, 1e-3f);

            ship.SetBioState(BioState.Focus);
            Assert.AreEqual(300f, ship.EffectiveSpeedLimit, 1e-3f, "FOCUS doesn't change max speed");
            ship.SetBioState(BioState.Panic);
            Assert.AreEqual(360f, ship.TopSpeed, 1e-3f, "PANIC = 300 + 60");
            Assert.AreEqual(360f, ship.EffectiveSpeedLimit, 1e-3f);
            ship.AdjustSpeedLimit(-20);   // setting 100
            Assert.AreEqual(160f, ship.EffectiveSpeedLimit, 1e-3f, "PANIC = current setting + 60");
            ship.SetBioState(BioState.Calm);
            Assert.AreEqual(100f, ship.EffectiveSpeedLimit, 1e-3f);

            // Barebone: always + 60 without PANIC
            ship.AdjustSpeedLimit(100);
            modes.SetFlightMode(FlightMode.Barebone);
            Assert.AreEqual(360f, ship.TopSpeed, 1e-3f, "Barebone always 360");
            Assert.AreEqual(360f, ship.EffectiveSpeedLimit, 1e-3f);
            ship.SetBioState(BioState.Panic);
            Assert.AreEqual(360f, ship.TopSpeed, 1e-3f, "Barebone adds + 60 only once even with PANIC");
        }

        [UnityTest]
        public IEnumerator Panic_SurgeReaches360_NotFaster()
        {
            yield return Set(FlightMode.Extreme, AssistLayer.L1_Minimal);
            ship.AdjustSpeedLimit(100);
            ship.SetBioState(BioState.Panic);
            yield return Fly(new PilotCommand { surge = 1f }, 12f);
            Assert.That(ship.Speed, Is.InRange(330f, 360f * 1.03f), "near the PANIC max speed of 360");
        }

        // ─────────────────────────────────────────────
        //  Ground Skim (AGL hysteresis)
        // ─────────────────────────────────────────────

        GameObject ground;

        /// <summary>World layer floor (top surface y = 0). The ship goes to y 60 first (so it doesn't start inside the floor).</summary>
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
            if (!MakeGround()) Assert.Ignore("No World layer");
            yield return Set(mode, AssistLayer.L1_Minimal);
            int changes = 0;
            modes.OnGroundSkimChanged += _ => changes++;
            yield return Teleport(60f);
            Assert.IsFalse(modes.GroundSkimActive, "AGL 60 → off");
            Assert.AreEqual(60f, modes.GroundAltitude, 1f, "raycast AGL");
            yield return Teleport(30f);
            Assert.IsFalse(modes.GroundSkimActive, "25 < AGL 30 < 40: still off when descending from above (hysteresis)");
            yield return Teleport(20f);
            Assert.IsTrue(modes.GroundSkimActive, "AGL ≤ 25 → enter");
            yield return Teleport(30f);
            Assert.IsTrue(modes.GroundSkimActive, "stays on climbing back to 30 from below (must exceed 40 to exit)");
            yield return Teleport(45f);
            Assert.IsFalse(modes.GroundSkimActive, "AGL ≥ 40 → off");
            Assert.AreEqual(2, changes, "1 entry + 1 exit (no flicker at the boundary)");
            Object.Destroy(ground);
        }

        /// <summary>
        /// During Ground Skim, approaching an upslope ahead fast (30°, normal y 0.87 — a slope that looks like 'floor') doesn't turn GCAS off.
        /// Previously it looked only at the altitude directly below, cleared GCAS and flew straight into the hill.
        /// </summary>
        [UnityTest]
        public IEnumerator GroundSkim_RisingSlopeAhead_GcasStaysOn()
        {
            if (!MakeGround()) Assert.Ignore("No World layer");
            var ramp = GameObject.CreatePrimitive(PrimitiveType.Cube);
            ramp.layer = ground.layer;
            ramp.transform.position = new Vector3(0f, 0f, 60f);
            ramp.transform.rotation = Quaternion.Euler(-30f, 0f, 0f);   // slope rising toward +z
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
            Assert.IsTrue(sawGcas, "GCAS must block an upslope ahead even while skimming");
        }

        [UnityTest]
        public IEnumerator GroundSkim_NotInCruise()
        {
            if (!MakeGround()) Assert.Ignore("No World layer");
            yield return Set(FlightMode.Cruise, AssistLayer.L1_Minimal);
            yield return Teleport(10f);
            Assert.IsFalse(modes.GroundSkimActive, "Cruise has no Ground Skim");
            Assert.IsFalse(modes.SkimAllowedInMode);
            // Cruise → Normal near the ground: enters immediately, off again on Cruise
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
            if (!MakeGround()) Assert.Ignore("No World layer");
            yield return Set(mode, AssistLayer.L1_Minimal);
            yield return Teleport(15f);
            yield return Seconds(0.6f);   // Ground Skim blending
            Assert.IsTrue(modes.GroundSkimActive);
            float y0 = go.transform.position.y;
            // full pitch · roll + forward: ship level, altitude unchanged, horizontal translation
            yield return Fly(new PilotCommand { pitch = -1f, roll = 1f, surge = 1f }, 2f);
            Assert.Greater(go.transform.up.y, 0.995f, "ship held level (no pitch · roll)");
            Assert.AreEqual(0f, modes.LevelPitch, 1f, "pitch target 0°");
            Assert.IsTrue(modes.PitchLocked, "HUD: PITCH LOCK shown");
            Assert.Less(Mathf.Abs(go.transform.position.y - y0), 2f, "pitch · gaze don't change altitude");
            Vector3 v = ship.Body.linearVelocity;
            Assert.Greater(new Vector2(v.x, v.z).magnitude, 15f, "moves forward horizontally");
            Assert.IsTrue(modes.GroundSkimActive);
            Object.Destroy(ground);
        }

        [UnityTest]
        public IEnumerator GroundSkim_DescendKey_AscendKeyExits([Values(FlightMode.Normal, FlightMode.Extreme, FlightMode.Barebone)] FlightMode mode)
        {
            if (!MakeGround()) Assert.Ignore("No World layer");
            yield return Set(mode, AssistLayer.L1_Minimal);
            yield return Teleport(20f);
            yield return Seconds(0.6f);
            Assert.IsTrue(modes.GroundSkimActive);
            float y0 = go.transform.position.y;
            yield return Fly(new PilotCommand { heave = -1f }, 0.4f);
            Assert.Less(go.transform.position.y, y0 - 1f, "descends only with the down key");
            // normal exit with the up key (off above 40 m)
            cmd = new PilotCommand { heave = 1f };
            float t0 = Time.time;
            while (modes.GroundSkimActive && Time.time - t0 < 6f) yield return new WaitForFixedUpdate();
            cmd = default;
            Assert.IsFalse(modes.GroundSkimActive, "exit with the up key");
            Assert.GreaterOrEqual(modes.GroundAltitude, modes.SkimExitAltitude - 0.5f);
            Object.Destroy(ground);
        }

        [UnityTest]
        public IEnumerator GroundSkim_ExtremeTilted_LevelsSmoothly_BareboneHovers()
        {
            if (!MakeGround()) Assert.Ignore("No World layer");
            yield return Set(FlightMode.Extreme, AssistLayer.L1_Minimal);
            yield return Teleport(60f);
            var tilted = Quaternion.Euler(-30f, 0f, 40f);
            ship.Body.rotation = tilted;
            go.transform.rotation = tilted;
            go.GetComponent<FlyByWire>().ResetController();   // remembers the banked attitude → the attitude it would hold without Ground Skim
            yield return new WaitForFixedUpdate();
            Assert.IsFalse(modes.GroundSkimActive);
            Assert.Less(go.transform.up.y, 0.9f, "AGL 60: banked attitude held");
            yield return Teleport(18f);
            Assert.IsTrue(modes.GroundSkimActive);
            Assert.Less(go.transform.up.y, 0.9f, "doesn't snap level in a single tick");
            yield return Seconds(1.5f);
            Assert.Greater(go.transform.up.y, 0.995f, "Ground Skim → level");

            // Barebone: no gravity compensation, but altitude held by the Ground Skim ground effect
            modes.SetFlightMode(FlightMode.Barebone);
            yield return Seconds(0.6f);
            float y0 = go.transform.position.y;
            yield return Seconds(2f);
            Assert.Less(Mathf.Abs(go.transform.position.y - y0), 1.5f, "Barebone Ground Skim — floats on ground effect");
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
            Assert.Less(Mathf.Abs(v.x), v.z * 0.15f, "velocity vector aligned with the nose");
        }

        [UnityTest]
        public IEnumerator Cruise_IgnoresLeftStick_ThrustFollowsThrottleSlider()
        {
            yield return Set(FlightMode.Cruise, AssistLayer.L1_Minimal);
            modes.invertThrottleSlider = false;
            float vMax = ship.speedLimitMax;

            // left stick X · Y · Z all max + slider 20 % (raw -0.6 → InverseLerp 0.2)
            var c = new PilotCommand { sway = 1f, heave = 1f, surge = -1f, hasThrottleSlider = true, throttleSliderRaw = -0.6f };
            yield return Fly(c, 3.5f);
            Vector3 v = ship.Body.linearVelocity;
            Assert.AreEqual(0.2f, modes.CruiseThrottle, 1e-3f);
            Assert.Less(Mathf.Abs(v.x), 0.5f, "sideways translation blocked");
            Assert.Less(Mathf.Abs(v.y), 0.5f, "vertical translation blocked");
            float v20 = v.z;
            Assert.That(v20, Is.InRange(0.2f * vMax * 0.9f, 0.2f * vMax * 1.05f), "moves forward at throttle speed even with the stick pulled (surge -1)");

            // slider 40 % → twice the speed
            c.throttleSliderRaw = -0.2f;
            yield return Fly(c, 3.5f);
            Assert.AreEqual(0.4f, modes.CruiseThrottle, 1e-3f);
            Assert.That(ship.Body.linearVelocity.z / v20, Is.InRange(1.85f, 2.15f), "forward speed proportional to throttle");

            // inverted: raw -0.6 → 0.8
            modes.invertThrottleSlider = true;
            cmd = new PilotCommand { hasThrottleSlider = true, throttleSliderRaw = -0.6f };
            yield return new WaitForFixedUpdate();
            Assert.AreEqual(0.8f, modes.ThrottleInput, 1e-3f);

            // no slider → debugCruiseThrottle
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
            // switch with the stick still pushed (ignored in Cruise), slider at max (invert off → 1) — very different from the speed ratio
            cmd = new PilotCommand { surge = 1f, hasThrottleSlider = true, throttleSliderRaw = 1f };
            modes.invertThrottleSlider = false;
            modes.SetFlightMode(FlightMode.Cruise);
            yield return new WaitForFixedUpdate();
            yield return new WaitForFixedUpdate();
            float expect = v0 / ship.speedLimitMax;
            Assert.AreEqual(expect, modes.CruiseThrottle, 0.05f, "starts from the current speed ratio at entry");
            float t1 = Time.time;
            yield return Seconds(0.1f);
            // it merges toward the slider max so it accelerates, but only within the Cruise accel limit (cruiseMaxAccel)
            float dtv = Time.time - t1 + 2f * Time.fixedDeltaTime;
            Assert.Less(Mathf.Abs(ship.Body.linearVelocity.z - v0), modes.shared.cruiseMaxAccel * dtv * 1.15f, "no abrupt acceleration right after entry");
            yield return Seconds(modes.shared.blendTime);
            Assert.AreEqual(1f, modes.CruiseThrottle, 1e-3f, "slider value once blending ends");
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
            Assert.LessOrEqual(maxG, 11f * 1.05f, "maneuver limit 11g");
            Assert.Greater(maxG, 9f, "full pull turns near the limit");
            Assert.Greater(ship.Body.linearVelocity.magnitude, 150f, "speed kept while turning (like an airplane)");
        }

        [UnityTest]
        public IEnumerator CruiseL3_BankedTurnIsNotLeveledWhenStickReleased()
        {
            yield return Set(FlightMode.Cruise, AssistLayer.L3_ActiveAI);
            yield return Fly(new PilotCommand { roll = 1f }, 0.25f);   // bank hard
            yield return Seconds(0.5f);
            float bank0 = Mathf.Atan2(go.transform.right.y, go.transform.up.y) * Mathf.Rad2Deg;
            Assert.Greater(Mathf.Abs(bank0), 20f);
            yield return Seconds(3f);
            float bank1 = Mathf.Atan2(go.transform.right.y, go.transform.up.y) * Mathf.Rad2Deg;
            Assert.AreEqual(bank0, bank1, 3f, "banked attitude held after release (auto level doesn't intervene)");
        }

        [UnityTest]
        public IEnumerator Gcas_StopsShipBeforeWall()
        {
            int world = LayerMask.NameToLayer(CombatLayers.World);
            if (world < 0) Assert.Ignore("No World layer");
            wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
            wall.layer = world;
            wall.transform.position = new Vector3(0f, 0f, 70f);
            wall.transform.localScale = new Vector3(40f, 40f, 20f);   // front face z = 60
            yield return Set(FlightMode.Normal, AssistLayer.L1_Minimal);
            bool fired = false;
            modes.OnGCASActivated += _ => fired = true;
            yield return Fly(new PilotCommand { surge = 1f }, 5f);
            Assert.IsTrue(fired, "OnGCASActivated");
            Assert.Less(go.transform.position.z, 50f, "must stop before the wall (wall front face z 60)");
        }
    }
}
