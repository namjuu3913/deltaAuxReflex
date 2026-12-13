using System.Collections.Generic;
using DeltaAux.AI;
using DeltaAux.Audio;
using DeltaAux.Combat;
using DeltaAux.Flight;
using DeltaAux.Hud;
using DeltaAux.Session;
using DeltaAux.Input;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.XR;
using UnityEngine.Rendering;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// Menu DeltaAux → Build Flight Test Scene: creates a fresh flight · combat test scene (Assets/Scenes/FlightTest.unity).
    ///   · physics layers (World / Player / Enemy / PlayerProjectile / EnemyProjectile) + collision rules
    ///   · enemy prefabs (Assets/DeltaAux/Prefabs/EnemyBot, EnemyLauncher) — placeholder shapes, to be replaced later
    ///   · PlayerShip (same physics · weapons · lock-on · AI intervention · EEG receiver as Godot player.tscn) + cockpit camera (VR head tracking)
    ///   · all-around monitor cockpit (CockpitDisplay: 3 instrument windows + AR layer on the 360° monitor), seat cockpit,
    ///     exterior armor slot (ShipExterior layer — invisible to the pilot camera)
    ///   · enemy spawner (6 bots · 2 launchers, F5 re-place) + reference blocks for checking motion · occlusion (not a map — delete once a new map exists)
    /// Asks before overwriting if it already exists.
    /// </summary>
    public static class FlightTestSceneBuilder
    {
        const string ScenePath = "Assets/Scenes/FlightTest.unity";
        const string MatDir = "Assets/DeltaAux/Materials";
        const string PrefabDir = "Assets/DeltaAux/Prefabs";

        [MenuItem("DeltaAux/Build Flight Test Scene")]
        public static void Build()
        {
            if (AssetDatabase.LoadAssetAtPath<SceneAsset>(ScenePath) != null &&
                !EditorUtility.DisplayDialog("Flight Test Scene", $"Create {ScenePath} from scratch? (changes made inside the scene will be lost)", "Create new", "Cancel"))
                return;
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

            EnsureLayers();
            // a self-hosted LLM server is often plain http on the LAN → Unity 6's default (https only) would block requests
            PlayerSettings.insecureHttpOption = InsecureHttpOption.AlwaysAllowed;
            var bot = BuildBotPrefab();
            var launcher = BuildLauncherPrefab();

            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            var defaultCam = Object.FindFirstObjectByType<Camera>();
            if (defaultCam != null) Object.DestroyImmediate(defaultCam.gameObject);

            var combatAssets = CombatAssetsMenu.BuildAssets();   // 3 missile types · smoke materials · SAM site prefab
            BuildCombatSystems();
            BuildShip();
            CombatAssetsMenu.SetupScene(GameObject.Find("PlayerShip"), combatAssets);   // ThreatManager · chaff/flares · test launches (7/8/9)
            var spawner = new GameObject("EnemySpawner").AddComponent<EnemySpawner>();
            spawner.botPrefab = bot;
            spawner.launcherPrefab = launcher;
            BuildReferenceField();
            SceneLightingMenu.Night();   // night (stars · moonlight)

            EditorSceneManager.SaveScene(scene, ScenePath);
            AddToBuildSettings(ScenePath);
            Debug.Log($"[DeltaAux] Created {ScenePath} — ▶ press Play, then click the screen to start flying");
        }

        // ─────────────────────────────────────────────
        //  Layers · collision rules
        // ─────────────────────────────────────────────
        static readonly string[] Layers =
        {
            CombatLayers.World, CombatLayers.Player, CombatLayers.Enemy,
            CombatLayers.PlayerProjectile, CombatLayers.EnemyProjectile,
            CockpitDisplay.PanelLayerName, CockpitDisplay.ExteriorLayerName,
        };

        static void EnsureLayers()
        {
            var tm = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/TagManager.asset")[0]);
            var layers = tm.FindProperty("layers");
            foreach (var name in Layers)
            {
                if (LayerMask.NameToLayer(name) >= 0) continue;
                for (int i = 6; i < 32; i++)
                {
                    var p = layers.GetArrayElementAtIndex(i);
                    if (!string.IsNullOrEmpty(p.stringValue)) continue;
                    p.stringValue = name;
                    break;
                }
            }
            tm.ApplyModifiedPropertiesWithoutUndo();

            int world = LayerMask.NameToLayer(CombatLayers.World), player = LayerMask.NameToLayer(CombatLayers.Player),
                enemy = LayerMask.NameToLayer(CombatLayers.Enemy), pp = LayerMask.NameToLayer(CombatLayers.PlayerProjectile),
                ep = LayerMask.NameToLayer(CombatLayers.EnemyProjectile);
            // rounds · missiles hit via raycasts, so all physics collisions are off (no trigger events either)
            for (int i = 0; i < 32; i++)
            {
                Physics.IgnoreLayerCollision(pp, i, true);
                Physics.IgnoreLayerCollision(ep, i, true);
            }
            // ships · enemies · debris collide with each other
            Physics.IgnoreLayerCollision(player, world, false);
            Physics.IgnoreLayerCollision(player, enemy, false);
            Physics.IgnoreLayerCollision(enemy, enemy, false);
            Physics.IgnoreLayerCollision(enemy, world, false);
            // panel stage · exterior armor display layers are unrelated to physics
            int panel = LayerMask.NameToLayer(CockpitDisplay.PanelLayerName), ext = LayerMask.NameToLayer(CockpitDisplay.ExteriorLayerName);
            for (int i = 0; i < 32; i++)
            {
                if (panel >= 0) Physics.IgnoreLayerCollision(panel, i, true);
                if (ext >= 0) Physics.IgnoreLayerCollision(ext, i, true);
            }
            AssetDatabase.SaveAssets();
        }

        static int L(string name) => LayerMask.NameToLayer(name);

        // ─────────────────────────────────────────────
        //  Materials · prefabs
        // ─────────────────────────────────────────────
        static Material LitMat(string name, Color color, float metallic, float smooth)
        {
            string path = $"{MatDir}/{name}.mat";
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m != null) return m;
            var shader = GraphicsSettings.currentRenderPipeline != null
                ? GraphicsSettings.currentRenderPipeline.defaultShader : Shader.Find("Standard");
            m = new Material(shader);
            m.color = color;
            if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", metallic);
            if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smooth);
            return Save(m, path);
        }

        static Material UnlitMat(string name, Color color, bool transparent)
        {
            string path = $"{MatDir}/{name}.mat";
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            return m != null ? m : Save(CombatFx.MakeUnlit(color, transparent), path);
        }

        static Material Save(Material m, string path)
        {
            System.IO.Directory.CreateDirectory(MatDir);
            AssetDatabase.CreateAsset(m, path);
            return m;
        }

        /// <summary>Custom shader material (null if the shader is not compiled yet → Shader.Find at runtime).</summary>
        static Material ShaderMat(string name, string shaderName)
        {
            string path = $"{MatDir}/{name}.mat";
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m != null) return m;
            var sh = Shader.Find(shaderName);
            if (sh == null)
            {
                Debug.LogWarning($"[DeltaAux] Shader {shaderName} not found — skipping material {name}");
                return null;
            }
            return Save(new Material(sh), path);
        }

        static GameObject Visual(string name, PrimitiveType type, Transform parent, Vector3 pos, Vector3 scale, Material mat)
        {
            var v = GameObject.CreatePrimitive(type);
            v.name = name;
            Object.DestroyImmediate(v.GetComponent<Collider>());
            v.transform.SetParent(parent, false);
            v.transform.localPosition = pos;
            v.transform.localScale = scale;
            v.GetComponent<MeshRenderer>().sharedMaterial = mat;
            return v;
        }

        static GameObject EnemyRoot(string name, float mass, float colliderRadius, ContactKind kind)
        {
            var go = new GameObject(name);
            go.layer = L(CombatLayers.Enemy);
            var rb = go.AddComponent<Rigidbody>();
            rb.mass = mass;
            rb.useGravity = false;
            rb.linearDamping = 2f;
            rb.freezeRotation = true;
            rb.interpolation = RigidbodyInterpolation.Interpolate;
            go.AddComponent<SphereCollider>().radius = colliderRadius;
            go.AddComponent<Targetable>().kind = kind;
            return go;
        }

        static EnemyBot BuildBotPrefab()
        {
            var go = EnemyRoot("EnemyBot", 1f, 1.5f, ContactKind.Bot);
            go.AddComponent<EnemyBot>();
            Visual("Body", PrimitiveType.Sphere, go.transform, Vector3.zero, Vector3.one * 3f, LitMat("EnemyHull", new Color(0.32f, 0.34f, 0.38f), 0.7f, 0.65f));
            Visual("Eye", PrimitiveType.Sphere, go.transform, new Vector3(0f, 0f, 1.3f), Vector3.one * 1f, UnlitMat("EnemyEye", new Color(1f, 0.2f, 0.15f), false));
            return SavePrefab(go, "EnemyBot").GetComponent<EnemyBot>();
        }

        static EnemyLauncher BuildLauncherPrefab()
        {
            var go = EnemyRoot("EnemyLauncher", 4f, 2.6f, ContactKind.Launcher);
            go.AddComponent<EnemyLauncher>().UseLauncherDefaults();
            var hull = LitMat("LauncherHull", new Color(0.28f, 0.26f, 0.24f), 0.8f, 0.6f);
            Visual("Hull", PrimitiveType.Sphere, go.transform, Vector3.zero, Vector3.one * 4.8f, hull);
            Visual("Eye", PrimitiveType.Sphere, go.transform, new Vector3(0f, 0f, 2.2f), Vector3.one * 1.2f, UnlitMat("EnemyEye", new Color(1f, 0.2f, 0.15f), false));
            Visual("PodL", PrimitiveType.Cube, go.transform, new Vector3(-2.7f, 0.8f, 0f), new Vector3(1.2f, 1.2f, 3.2f), hull);
            Visual("PodR", PrimitiveType.Cube, go.transform, new Vector3(2.7f, 0.8f, 0f), new Vector3(1.2f, 1.2f, 3.2f), hull);
            return SavePrefab(go, "EnemyLauncher").GetComponent<EnemyLauncher>();
        }

        static GameObject SavePrefab(GameObject go, string name)
        {
            System.IO.Directory.CreateDirectory(PrefabDir);
            var prefab = PrefabUtility.SaveAsPrefabAsset(go, $"{PrefabDir}/{name}.prefab");
            Object.DestroyImmediate(go);
            return prefab;
        }

        // ─────────────────────────────────────────────
        //  Scene
        // ─────────────────────────────────────────────
        static void BuildCombatSystems()
        {
            var sys = new GameObject("CombatSystems");
            var fx = sys.AddComponent<CombatFx>();
            fx.bulletMaterial = UnlitMat("Bullet", new Color(1f, 0.85f, 0.4f), false);
            fx.explosionMaterial = UnlitMat("Explosion", new Color(1f, 0.6f, 0.2f, 0.9f), true);
            fx.beamMaterial = UnlitMat("LaserBeam", new Color(0.55f, 0.9f, 1f, 1f), true);
            sys.AddComponent<BulletSystem>();
        }

        static void BuildShip()
        {
            // Godot player.tscn: RigidBody3D mass 1, gravity 0, box 2 × 0.6 × 4
            var ship = new GameObject("PlayerShip");
            ship.tag = "Player";
            ship.layer = L(CombatLayers.Player);
            var rb = ship.AddComponent<Rigidbody>();
            rb.mass = 1f;
            rb.useGravity = false;
            rb.interpolation = RigidbodyInterpolation.Interpolate;
            rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            ship.AddComponent<BoxCollider>().size = new Vector3(2f, 0.6f, 4f);

            ship.AddComponent<PilotInput>();
            ship.AddComponent<PilotInputDebugHUD>();
            ship.AddComponent<HosasRebindMenu>();   // F1: HOSAS hand assignment · click rebinding
            ship.AddComponent<FlyByWire>();
            ship.AddComponent<ShipFlight>();
            ship.AddComponent<FbwModeController>();   // flight mode × assist layer (Cruise/Normal/Extreme/Barebone × L1~L3)
            ship.AddComponent<ShipFlightDebugHUD>();
            var t = ship.AddComponent<Targetable>();
            t.kind = ContactKind.Player;
            t.faction = Faction.Player;
            ship.AddComponent<PlayerHull>();

            // cockpit (Godot: y 0.15, 0.5 m toward the nose, FOV 80, near 0.05). Rig forward = reticle
            var rig = new GameObject("CockpitRig");
            rig.layer = ship.layer;
            rig.transform.SetParent(ship.transform, false);
            rig.transform.localPosition = new Vector3(0f, 0.15f, 0.5f);
            rig.AddComponent<EnergySwordFx>();

            var camGo = new GameObject("CockpitCamera");
            camGo.tag = "MainCamera";
            camGo.transform.SetParent(rig.transform, false);
            var cam = camGo.AddComponent<Camera>();
            cam.fieldOfView = 80f;
            cam.nearClipPlane = 0.05f;
            cam.farClipPlane = 5000f;
            camGo.AddComponent<AudioListener>();

            // VR: head tracking relative to the cockpit (does nothing without a headset)
            var tpd = camGo.AddComponent<TrackedPoseDriver>();
            tpd.trackingType = TrackedPoseDriver.TrackingType.RotationAndPosition;
            tpd.positionInput = new InputActionProperty(new InputAction("HeadPosition", InputActionType.Value,
                "<XRHMD>/centerEyePosition", expectedControlType: "Vector3"));
            tpd.rotationInput = new InputActionProperty(new InputAction("HeadRotation", InputActionType.Value,
                "<XRHMD>/centerEyeRotation", expectedControlType: "Quaternion"));
            tpd.trackingStateInput = new InputActionProperty(new InputAction("HeadTrackingState", InputActionType.Value,
                "<XRHMD>/trackingState", expectedControlType: "Integer"));
            camGo.AddComponent<SeatedHeadOrigin>();   // seated: headset position → seat eye position (F7 recenter)

            var targeting = ship.AddComponent<ShipTargeting>();
            targeting.aimOrigin = rig.transform;
            targeting.viewCamera = cam;
            ship.AddComponent<ShipWeapons>();
            ship.AddComponent<CombatDebugHUD>();

            // AI · EEG (NilLink · BCIStateReceiver · OverrideLayers · TacticalAssistBridge · ThreatAdvisor from Godot player.tscn)
            ship.AddComponent<NilLink>();
            ship.AddComponent<BCIStateReceiver>();
            ship.AddComponent<OverrideLayers>();
            ship.AddComponent<TacticalAssistBridge>();
            ship.AddComponent<ThreatAdvisor>();
            ship.AddComponent<BciLayerLink>();      // BCI state × AI layer (FOCUS/CALM/PANIC thresholds · PANIC → OpenDecider auto-evade)
            ship.AddComponent<TargetPriority>();
            ship.AddComponent<GazeTracker>();       // eye tracker UDP 4242 → gaze aiming
            ship.AddComponent<CockpitAudio>();      // synthesized warning · detection tones
            ship.AddComponent<CombatAudio>();       // weapons · hits · explosions (3D)
            ship.AddComponent<AmbientAudio>();      // engine · boost · wind · cockpit hum
            ship.AddComponent<SessionLogger>();     // session_logs/ (same format as the Godot version)
            ship.AddComponent<AIStatusHUD>();

            // all-around monitor cockpit (360° monitor at 3.5 m — all UI on the monitor only) — fixed to the rig (ship)
            var display = ship.AddComponent<CockpitDisplay>();
            display.rig = rig.transform;
            display.viewCamera = cam;
            display.monitorMaterial = ShaderMat("PanoramicMonitor", PanoramicMonitor.ShaderName);
            BuildCockpitFrame(rig.transform);
            var sticks = ship.AddComponent<VirtualJoystickAnimator>();   // seat sticks follow the real HOSAS input
            sticks.cockpitRoot = rig.transform;
            ship.AddComponent<CockpitFbwSelector>().sticks = sticks;     // vertical FBW selector menu above the left-hand base (left-hand button 3 / Tab)
            BuildExteriorPlaceholder(ship.transform);

            // tactical HUD: instrument windows + AR layer on the monitor. OnGUI debug display hidden by default → toggle with Tab
            var hud = ship.AddComponent<TacticalHud>();
            hud.layout = TacticalHud.HudLayout.Cockpit;
            hud.cockpit = display;
            hud.rig = rig.transform;
            hud.viewCamera = cam;
            // all-around monitor · central HUD · lap console (same as Tools > Create VR HUD + Lap Console) — scene objects editable directly in the Scene view
            VrHudPanelsMenu.CreateUnder(rig.transform);
            ship.GetComponent<PilotInputDebugHUD>().visible = false;
            ship.GetComponent<ShipFlightDebugHUD>().visible = false;
            ship.GetComponent<CombatDebugHUD>().visible = false;
            ship.GetComponent<AIStatusHUD>().visible = false;
        }

        /// <summary>
        /// Cockpit = a single seat (floating inside the all-around monitor) — everything else is the 360° monitor, no physical instrument screens.
        /// High backrest · headrest, thick armrest consoles on both sides + sticks, leg rest · pedals extending forward, seat pedestal.
        /// Placeholder shapes — replace once a seat model exists. Pilot eye = rig origin.
        /// </summary>
        static void BuildCockpitFrame(Transform rig)
        {
            var frame = LitMat("CockpitFrame", new Color(0.16f, 0.17f, 0.19f), 0.6f, 0.45f);
            var pad = LitMat("CockpitPad", new Color(0.28f, 0.29f, 0.31f), 0.1f, 0.25f);
            var grip = LitMat("CockpitGrip", new Color(0.09f, 0.09f, 0.1f), 0.2f, 0.5f);
            var root = new GameObject("CockpitSeat").transform;
            root.gameObject.layer = rig.gameObject.layer;
            root.SetParent(rig, false);
            void Part(string n, PrimitiveType type, Material m, Vector3 pos, Vector3 scale, Vector3 euler = default)
            {
                var v = Visual(n, type, root, pos, scale, m);
                v.layer = rig.gameObject.layer;
                v.transform.localRotation = Quaternion.Euler(euler);
                v.GetComponent<MeshRenderer>().shadowCastingMode = ShadowCastingMode.Off;
            }
            var C = PrimitiveType.Cube;
            // seat
            Part("SeatPan", C, pad, new Vector3(0f, -0.80f, 0.04f), new Vector3(0.50f, 0.12f, 0.50f));
            Part("SeatBack", C, pad, new Vector3(0f, -0.36f, -0.30f), new Vector3(0.50f, 0.78f, 0.12f), new Vector3(-10f, 0f, 0f));
            Part("SeatShell", C, frame, new Vector3(0f, -0.34f, -0.39f), new Vector3(0.62f, 0.92f, 0.08f), new Vector3(-10f, 0f, 0f));
            Part("Headrest", C, pad, new Vector3(0f, 0.08f, -0.33f), new Vector3(0.34f, 0.24f, 0.10f), new Vector3(-10f, 0f, 0f));
            Part("WingL", C, frame, new Vector3(-0.30f, -0.32f, -0.27f), new Vector3(0.08f, 0.62f, 0.22f), new Vector3(-10f, -18f, 0f));
            Part("WingR", C, frame, new Vector3(0.30f, -0.32f, -0.27f), new Vector3(0.08f, 0.62f, 0.22f), new Vector3(-10f, 18f, 0f));
            // armrest consoles + sticks (left · right hand)
            foreach (float sx in new[] { -1f, 1f })
            {
                string side = sx < 0f ? "L" : "R";
                Part($"Console{side}", C, frame, new Vector3(0.40f * sx, -0.62f, 0.10f), new Vector3(0.20f, 0.26f, 0.62f));
                Part($"ConsoleTop{side}", C, pad, new Vector3(0.40f * sx, -0.48f, 0.02f), new Vector3(0.16f, 0.03f, 0.40f));
                Part($"GripBase{side}", C, frame, new Vector3(0.40f * sx, -0.47f, 0.32f), new Vector3(0.12f, 0.05f, 0.12f));
                Part($"Grip{side}", PrimitiveType.Cylinder, grip, new Vector3(0.40f * sx, -0.37f, 0.33f), new Vector3(0.05f, 0.09f, 0.05f), new Vector3(12f, 0f, 0f));
                Part($"GripHat{side}", C, grip, new Vector3(0.40f * sx, -0.27f, 0.35f), new Vector3(0.06f, 0.04f, 0.07f), new Vector3(12f, 0f, 0f));
            }
            // leg rest · pedals · pedestal
            Part("LegRest", C, frame, new Vector3(0f, -0.96f, 0.48f), new Vector3(0.42f, 0.08f, 0.46f), new Vector3(28f, 0f, 0f));
            Part("PedalL", C, grip, new Vector3(-0.13f, -1.12f, 0.80f), new Vector3(0.11f, 0.03f, 0.24f), new Vector3(-35f, 0f, 0f));
            Part("PedalR", C, grip, new Vector3(0.13f, -1.12f, 0.80f), new Vector3(0.11f, 0.03f, 0.24f), new Vector3(-35f, 0f, 0f));
            Part("Pedestal", C, frame, new Vector3(0f, -1.05f, -0.06f), new Vector3(0.26f, 0.38f, 0.30f));
        }

        /// <summary>Exterior armor slot: ShipExterior layer → excluded from the pilot camera (put the ship model here once it exists).</summary>
        static void BuildExteriorPlaceholder(Transform ship)
        {
            var root = new GameObject("Exterior (hidden from pilot)").transform;
            root.SetParent(ship, false);
            int ext = L(CockpitDisplay.ExteriorLayerName);
            root.gameObject.layer = ext;
            var v = Visual("HullPlaceholder", PrimitiveType.Cube, root, Vector3.zero, new Vector3(2f, 0.6f, 4f), LitMat("EnemyHull", new Color(0.32f, 0.34f, 0.38f), 0.7f, 0.65f));
            v.layer = ext;
        }

        static void BuildReferenceField()
        {
            var mat = LitMat("ReferenceBlock", new Color(0.55f, 0.6f, 0.68f), 0f, 0.3f);
            var root = new GameObject("ReferenceBlocks (test only)");
            var rng = new System.Random(7);
            int world = L(CombatLayers.World);
            for (int i = 0; i < 400; i++)
            {
                Vector3 p;
                int guard = 0;
                do p = new Vector3(R(rng, -1200, 1200), R(rng, -400, 400), R(rng, -1200, 1200));
                while (p.magnitude < 60f && ++guard < 20);   // keep the area around the start clear

                var b = GameObject.CreatePrimitive(PrimitiveType.Cube);
                b.name = $"Block{i:000}";
                b.layer = world;
                b.transform.SetParent(root.transform, false);
                b.transform.localPosition = p;
                b.transform.localRotation = Quaternion.Euler(R(rng, 0, 360), R(rng, 0, 360), R(rng, 0, 360));
                float s = R(rng, 4, 40);
                b.transform.localScale = new Vector3(s, s * R(rng, 0.4f, 1.6f), s * R(rng, 0.4f, 1.6f));
                b.GetComponent<MeshRenderer>().sharedMaterial = mat;
                b.isStatic = true;
            }
        }

        static float R(System.Random r, float lo, float hi) => lo + (float)r.NextDouble() * (hi - lo);

        static void AddToBuildSettings(string path)
        {
            var list = new List<EditorBuildSettingsScene>(EditorBuildSettings.scenes);
            if (list.Exists(s => s.path == path)) return;
            list.Insert(0, new EditorBuildSettingsScene(path, true));
            EditorBuildSettings.scenes = list.ToArray();
        }
    }
}
