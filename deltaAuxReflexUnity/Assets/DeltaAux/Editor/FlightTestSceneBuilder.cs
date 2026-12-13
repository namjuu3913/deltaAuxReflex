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
    /// 메뉴 DeltaAux → Build Flight Test Scene: 비행 · 전투 시험 씬(Assets/Scenes/FlightTest.unity)을 새로 만든다.
    ///   · 물리 레이어 (World / Player / Enemy / PlayerProjectile / EnemyProjectile) + 충돌 규칙
    ///   · 적 프리팹 (Assets/DeltaAux/Prefabs/EnemyBot, EnemyLauncher) — 모양은 임시 도형, 나중에 교체
    ///   · PlayerShip (Godot player.tscn과 같은 물리 · 무기 · 락온 · AI 개입 · EEG 수신) + 콕핏 카메라(VR 머리 추적)
    ///   · 전방위 모니터 콕핏 (CockpitDisplay: 360° 모니터 위 계기 창 3개 + AR 층), 좌석형 콕핏,
    ///     외장 장갑 자리 (ShipExterior 레이어 — 조종사 카메라에는 안 보임)
    ///   · 적 배치기 (봇 6 · 런처 2, F5 재배치) + 움직임 · 차폐 확인용 기준 블록 (맵 아님 — 새 맵이 생기면 삭제)
    /// 이미 있으면 덮어쓰기 전에 묻는다.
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
                !EditorUtility.DisplayDialog("Flight Test Scene", $"{ScenePath}를 새로 만들까요? (씬 안에서 바꾼 것은 사라집니다)", "새로 만들기", "취소"))
                return;
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

            EnsureLayers();
            // LLM 서버가 LAN의 http 주소 → Unity 6 기본값(https만)으로는 요청이 막힘
            PlayerSettings.insecureHttpOption = InsecureHttpOption.AlwaysAllowed;
            var bot = BuildBotPrefab();
            var launcher = BuildLauncherPrefab();

            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            var defaultCam = Object.FindFirstObjectByType<Camera>();
            if (defaultCam != null) Object.DestroyImmediate(defaultCam.gameObject);

            var combatAssets = CombatAssetsMenu.BuildAssets();   // 미사일 3종 · 후연 재질 · SAM 포대 프리팹
            BuildCombatSystems();
            BuildShip();
            CombatAssetsMenu.SetupScene(GameObject.Find("PlayerShip"), combatAssets);   // ThreatManager · 채프/플레어 · 시험 발사 (7/8/9)
            var spawner = new GameObject("EnemySpawner").AddComponent<EnemySpawner>();
            spawner.botPrefab = bot;
            spawner.launcherPrefab = launcher;
            BuildReferenceField();
            SceneLightingMenu.Night();   // 밤 (별 · 달빛)

            EditorSceneManager.SaveScene(scene, ScenePath);
            AddToBuildSettings(ScenePath);
            Debug.Log($"[DeltaAux] {ScenePath} 생성 — ▶ 재생 후 화면 클릭으로 조종 시작");
        }

        // ─────────────────────────────────────────────
        //  레이어 · 충돌 규칙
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
            // 탄 · 미사일은 레이캐스트로 맞히므로 물리 충돌은 전부 끔 (트리거 이벤트도 안 생김)
            for (int i = 0; i < 32; i++)
            {
                Physics.IgnoreLayerCollision(pp, i, true);
                Physics.IgnoreLayerCollision(ep, i, true);
            }
            // 기체 · 적 · 잔해끼리는 부딪힘
            Physics.IgnoreLayerCollision(player, world, false);
            Physics.IgnoreLayerCollision(player, enemy, false);
            Physics.IgnoreLayerCollision(enemy, enemy, false);
            Physics.IgnoreLayerCollision(enemy, world, false);
            // 패널 무대 · 외장 장갑 표시용 레이어는 물리와 무관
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
        //  재질 · 프리팹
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

        /// <summary>커스텀 셰이더 재질 (셰이더가 아직 컴파일 안 됐으면 null → 실행 시 Shader.Find).</summary>
        static Material ShaderMat(string name, string shaderName)
        {
            string path = $"{MatDir}/{name}.mat";
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m != null) return m;
            var sh = Shader.Find(shaderName);
            if (sh == null)
            {
                Debug.LogWarning($"[DeltaAux] 셰이더 {shaderName} 없음 — 재질 {name} 생략");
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
        //  씬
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
            // Godot player.tscn: RigidBody3D mass 1, 중력 0, 박스 2 × 0.6 × 4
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
            ship.AddComponent<HosasRebindMenu>();   // F1: HOSAS 손 지정 · 클릭 리바인딩
            ship.AddComponent<FlyByWire>();
            ship.AddComponent<ShipFlight>();
            ship.AddComponent<FbwModeController>();   // 기동 모드 × 보조 레이어 (Cruise/Normal/Extreme/Barebone × L1~L3)
            ship.AddComponent<ShipFlightDebugHUD>();
            var t = ship.AddComponent<Targetable>();
            t.kind = ContactKind.Player;
            t.faction = Faction.Player;
            ship.AddComponent<PlayerHull>();

            // 콕핏 (Godot: y 0.15, 기수 쪽 0.5 m, FOV 80, near 0.05). 리그 앞쪽 = 조준선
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

            // VR: 머리 추적을 콕핏 기준으로 (헤드셋 없으면 아무것도 안 함)
            var tpd = camGo.AddComponent<TrackedPoseDriver>();
            tpd.trackingType = TrackedPoseDriver.TrackingType.RotationAndPosition;
            tpd.positionInput = new InputActionProperty(new InputAction("HeadPosition", InputActionType.Value,
                "<XRHMD>/centerEyePosition", expectedControlType: "Vector3"));
            tpd.rotationInput = new InputActionProperty(new InputAction("HeadRotation", InputActionType.Value,
                "<XRHMD>/centerEyeRotation", expectedControlType: "Quaternion"));
            tpd.trackingStateInput = new InputActionProperty(new InputAction("HeadTrackingState", InputActionType.Value,
                "<XRHMD>/trackingState", expectedControlType: "Integer"));
            camGo.AddComponent<SeatedHeadOrigin>();   // 앉은 자세: 헤드셋 위치 → 좌석 눈 위치 (F7 재설정)

            var targeting = ship.AddComponent<ShipTargeting>();
            targeting.aimOrigin = rig.transform;
            targeting.viewCamera = cam;
            ship.AddComponent<ShipWeapons>();
            ship.AddComponent<CombatDebugHUD>();

            // AI · EEG (Godot player.tscn의 NilLink · BCIStateReceiver · OverrideLayers · TacticalAssistBridge · ThreatAdvisor)
            ship.AddComponent<NilLink>();
            ship.AddComponent<BCIStateReceiver>();
            ship.AddComponent<OverrideLayers>();
            ship.AddComponent<TacticalAssistBridge>();
            ship.AddComponent<ThreatAdvisor>();
            ship.AddComponent<BciLayerLink>();      // BCI 상태 × AI 레이어 (FOCUS/CALM/PANIC 임계값 · PANIC → OpenDecider 자동 회피)
            ship.AddComponent<TargetPriority>();
            ship.AddComponent<GazeTracker>();       // 아이트래커 UDP 4242 → 시선 조준
            ship.AddComponent<CockpitAudio>();      // 합성 경고음 · 탐지음
            ship.AddComponent<CombatAudio>();       // 무기 · 피격 · 폭발 (3D)
            ship.AddComponent<AmbientAudio>();      // 엔진 · 부스트 · 바람 · 조종석 험
            ship.AddComponent<SessionLogger>();     // session_logs/ (Godot판과 같은 형식)
            ship.AddComponent<AIStatusHUD>();

            // 전방위 모니터 콕핏 (360° 모니터 3.5 m — 모든 UI는 모니터 위에만) — 리그(기체)에 고정
            var display = ship.AddComponent<CockpitDisplay>();
            display.rig = rig.transform;
            display.viewCamera = cam;
            display.monitorMaterial = ShaderMat("PanoramicMonitor", PanoramicMonitor.ShaderName);
            BuildCockpitFrame(rig.transform);
            var sticks = ship.AddComponent<VirtualJoystickAnimator>();   // 좌석 조종간이 실제 HOSAS 입력을 따라 움직임
            sticks.cockpitRoot = rig.transform;
            ship.AddComponent<CockpitFbwSelector>().sticks = sticks;     // 왼손 베이스 위 FBW 수직 선택 메뉴 (왼손 버튼 3 / Tab)
            BuildExteriorPlaceholder(ship.transform);

            // 전술 HUD: 모니터 위 계기 창 + AR 층. OnGUI 디버그 표시는 기본 숨김 → Tab으로 켬
            var hud = ship.AddComponent<TacticalHud>();
            hud.layout = TacticalHud.HudLayout.Cockpit;
            hud.cockpit = display;
            hud.rig = rig.transform;
            hud.viewCamera = cam;
            // 전방위 모니터 · 중앙 HUD · 랩 콘솔 (Tools > Create VR HUD + Lap Console과 같음) — Scene 뷰에서 직접 고칠 수 있는 씬 오브젝트
            VrHudPanelsMenu.CreateUnder(rig.transform);
            ship.GetComponent<PilotInputDebugHUD>().visible = false;
            ship.GetComponent<ShipFlightDebugHUD>().visible = false;
            ship.GetComponent<CombatDebugHUD>().visible = false;
            ship.GetComponent<AIStatusHUD>().visible = false;
        }

        /// <summary>
        /// 콕핏 = 좌석 하나 (전방위 모니터 안에 떠 있는 형태) — 나머지는 전부 360° 모니터, 물리 계기 화면 없음.
        /// 높은 등받이 · 머리 받침, 두툼한 양 팔걸이 콘솔 + 조종간, 앞으로 뻗은 다리 받침 · 페달, 좌석 받침대.
        /// 임시 도형 — 좌석 모델이 생기면 교체. 조종사 눈 = 리그 원점.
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
            // 좌석
            Part("SeatPan", C, pad, new Vector3(0f, -0.80f, 0.04f), new Vector3(0.50f, 0.12f, 0.50f));
            Part("SeatBack", C, pad, new Vector3(0f, -0.36f, -0.30f), new Vector3(0.50f, 0.78f, 0.12f), new Vector3(-10f, 0f, 0f));
            Part("SeatShell", C, frame, new Vector3(0f, -0.34f, -0.39f), new Vector3(0.62f, 0.92f, 0.08f), new Vector3(-10f, 0f, 0f));
            Part("Headrest", C, pad, new Vector3(0f, 0.08f, -0.33f), new Vector3(0.34f, 0.24f, 0.10f), new Vector3(-10f, 0f, 0f));
            Part("WingL", C, frame, new Vector3(-0.30f, -0.32f, -0.27f), new Vector3(0.08f, 0.62f, 0.22f), new Vector3(-10f, -18f, 0f));
            Part("WingR", C, frame, new Vector3(0.30f, -0.32f, -0.27f), new Vector3(0.08f, 0.62f, 0.22f), new Vector3(-10f, 18f, 0f));
            // 팔걸이 콘솔 + 조종간 (왼손 · 오른손)
            foreach (float sx in new[] { -1f, 1f })
            {
                string side = sx < 0f ? "L" : "R";
                Part($"Console{side}", C, frame, new Vector3(0.40f * sx, -0.62f, 0.10f), new Vector3(0.20f, 0.26f, 0.62f));
                Part($"ConsoleTop{side}", C, pad, new Vector3(0.40f * sx, -0.48f, 0.02f), new Vector3(0.16f, 0.03f, 0.40f));
                Part($"GripBase{side}", C, frame, new Vector3(0.40f * sx, -0.47f, 0.32f), new Vector3(0.12f, 0.05f, 0.12f));
                Part($"Grip{side}", PrimitiveType.Cylinder, grip, new Vector3(0.40f * sx, -0.37f, 0.33f), new Vector3(0.05f, 0.09f, 0.05f), new Vector3(12f, 0f, 0f));
                Part($"GripHat{side}", C, grip, new Vector3(0.40f * sx, -0.27f, 0.35f), new Vector3(0.06f, 0.04f, 0.07f), new Vector3(12f, 0f, 0f));
            }
            // 다리 받침 · 페달 · 받침대
            Part("LegRest", C, frame, new Vector3(0f, -0.96f, 0.48f), new Vector3(0.42f, 0.08f, 0.46f), new Vector3(28f, 0f, 0f));
            Part("PedalL", C, grip, new Vector3(-0.13f, -1.12f, 0.80f), new Vector3(0.11f, 0.03f, 0.24f), new Vector3(-35f, 0f, 0f));
            Part("PedalR", C, grip, new Vector3(0.13f, -1.12f, 0.80f), new Vector3(0.11f, 0.03f, 0.24f), new Vector3(-35f, 0f, 0f));
            Part("Pedestal", C, frame, new Vector3(0f, -1.05f, -0.06f), new Vector3(0.26f, 0.38f, 0.30f));
        }

        /// <summary>외장 장갑 자리: ShipExterior 레이어 → 조종사 카메라에서 제외 (기체 모델이 생기면 여기에).</summary>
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
                while (p.magnitude < 60f && ++guard < 20);   // 출발점 주변은 비움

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
