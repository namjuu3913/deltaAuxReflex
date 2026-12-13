using System.IO;
using DeltaAux.Combat;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// 미사일 · 방공 무기체계 에셋과 씬 연결.
    ///   DeltaAux → Combat → Build Missile Assets
    ///       Assets/DeltaAux/Missiles/  IR-SRM · ARH-MRM · SAM-H (MissileData — 이미 있으면 값은 그대로 두고 프리팹만 다시 연결)
    ///                                  FxSmoke.mat · FxGlow.mat (URP Particles/Unlit, 소프트 파티클 끔) · SoftDot 텍스처
    ///                                  MANPADS (휴대용 IR — 짙은 흰 연기)
    ///       Assets/DeltaAux/Prefabs/   Missile_IR-SRM · Missile_ARH-MRM · Missile_SAM-H · Missile_MANPADS (몸체 + 후연) · SamSite · Spaag · Manpads
    ///   DeltaAux → Combat → Add Threat Systems To Player
    ///       PlayerShip에 SignatureProfile · ThreatManager · CountermeasureDispenser, 씬에 MissileTestTrigger, CombatFx에 연기 재질
    /// </summary>
    public static class CombatAssetsMenu
    {
        const string MissileDir = "Assets/DeltaAux/Missiles";
        const string PrefabDir = "Assets/DeltaAux/Prefabs";
        const string MatDir = "Assets/DeltaAux/Materials";

        public struct Assets
        {
            public MissileData ir, arh, sam, manpads;
            public Material smoke, glow;
            public GameObject samSite, spaag, manpadsSite;
        }

        [MenuItem("DeltaAux/Combat/Build Missile Assets")]
        static void BuildMenu()
        {
            var a = BuildAssets();
            Selection.activeObject = a.arh;
            Debug.Log($"[DeltaAux] 미사일 에셋 → {MissileDir}, 프리팹 → {PrefabDir}");
        }

        public static Assets BuildAssets()
        {
            Directory.CreateDirectory(MissileDir);
            Directory.CreateDirectory(PrefabDir);
            var a = new Assets();

            string texPath = $"{MissileDir}/SoftDot.asset";
            var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(texPath);
            if (tex == null)
            {
                tex = Object.Instantiate(FxMaterials.SoftDot);
                tex.name = "SoftDot";
                AssetDatabase.CreateAsset(tex, texPath);
            }
            a.smoke = LoadOrCreateMat($"{MissileDir}/FxSmoke.mat", false, tex);
            a.glow = LoadOrCreateMat($"{MissileDir}/FxGlow.mat", true, tex);

            a.ir = LoadOrCreateData("IR-SRM", MissileData.CreateIr);
            a.arh = LoadOrCreateData("ARH-MRM", MissileData.CreateArh);
            a.sam = LoadOrCreateData("SAM-H", MissileData.CreateHeavySam);
            a.manpads = LoadOrCreateData("MANPADS", MissileData.CreateManpads);
            foreach (var d in new[] { a.ir, a.arh, a.sam, a.manpads })
            {
                d.prefab = BuildMissilePrefab(d, a.smoke, a.glow);
                EditorUtility.SetDirty(d);
            }
            a.samSite = BuildSamSitePrefab(a.sam);
            a.spaag = BuildSpaagPrefab();
            a.manpadsSite = BuildManpadsPrefab(a.manpads);
            AssetDatabase.SaveAssets();
            return a;
        }

        static Material LoadOrCreateMat(string path, bool additive, Texture tex)
        {
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m != null) return m;
            m = FxMaterials.Make(additive, tex);
            AssetDatabase.CreateAsset(m, path);
            return m;
        }

        static MissileData LoadOrCreateData(string name, System.Func<MissileData> make)
        {
            string path = $"{MissileDir}/{name}.asset";
            var d = AssetDatabase.LoadAssetAtPath<MissileData>(path);
            if (d != null) return d;   // 조정한 값 보존
            d = make();
            d.name = name;
            AssetDatabase.CreateAsset(d, path);
            return d;
        }

        /// <summary>미사일 모양 + 후연 프리팹 (로직은 MissileController.Launch가 붙임).</summary>
        static GameObject BuildMissilePrefab(MissileData d, Material smoke, Material glow)
        {
            var root = new GameObject($"Missile_{d.name}");
            var bodyMat = BodyMat(d);
            var body = Prim(PrimitiveType.Cylinder, root.transform, bodyMat);
            body.name = "Body";
            body.localRotation = Quaternion.Euler(90f, 0f, 0f);
            body.localScale = new Vector3(d.radius * 2f, d.length * 0.5f, d.radius * 2f);
            var nose = Prim(PrimitiveType.Sphere, root.transform, bodyMat);
            nose.name = "Nose";
            nose.localPosition = new Vector3(0f, 0f, d.length * 0.5f);
            nose.localScale = new Vector3(d.radius * 2f, d.radius * 2f, d.radius * 5f);
            for (int i = 0; i < 4; i++)
            {
                var fin = Prim(PrimitiveType.Cube, root.transform, bodyMat);
                fin.name = "Fin";
                fin.localRotation = Quaternion.Euler(0f, 0f, 45f + i * 90f);
                fin.localPosition = fin.localRotation * new Vector3(0f, d.radius * 2.2f, 0f) + new Vector3(0f, 0f, -d.length * 0.4f);
                fin.localScale = new Vector3(d.radius * 0.25f, d.radius * 2.6f, d.length * 0.12f);
            }
            var ex = new GameObject("Exhaust");
            ex.transform.SetParent(root.transform, false);
            ex.transform.localPosition = new Vector3(0f, 0f, -d.length * 0.5f);
            var fx = ex.AddComponent<MissileExhaustFx>();
            fx.settings = d.exhaust;
            fx.CreateParts(smoke, glow);
            string path = $"{PrefabDir}/Missile_{d.name}.prefab";
            var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
            Object.DestroyImmediate(root);
            return prefab;
        }

        static Material BodyMat(MissileData d)
        {
            string path = $"{MissileDir}/MissileBody_{d.name}.mat";
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m != null) return m;
            m = CombatFx.MakeUnlit(d.bodyColor, false);
            AssetDatabase.CreateAsset(m, path);
            return m;
        }

        static GameObject BuildSamSitePrefab(MissileData sam)
        {
            var mat = AssetDatabase.LoadAssetAtPath<Material>($"{MatDir}/LauncherHull.mat");
            if (mat == null)
            {
                mat = CombatFx.MakeUnlit(new Color(0.42f, 0.44f, 0.38f), false);
                AssetDatabase.CreateAsset(mat, $"{MissileDir}/SamHull.mat");
            }
            var root = new GameObject("SamSite");
            int el = LayerMask.NameToLayer(CombatLayers.Enemy);
            if (el >= 0) root.layer = el;
            var t = root.AddComponent<Targetable>();
            t.kind = ContactKind.Launcher;
            t.faction = Faction.Enemy;
            var bc = root.AddComponent<BoxCollider>();
            bc.center = new Vector3(0f, 2f, 0f);
            bc.size = new Vector3(8f, 4f, 8f);
            var site = root.AddComponent<SamSite>();
            site.missile = sam;
            site.BuildModel(mat);

            var rg = new GameObject("Radar");
            rg.transform.SetParent(root.transform, false);
            rg.transform.localPosition = new Vector3(0f, 6f, 0f);
            var radar = rg.AddComponent<RadarSensor>();
            radar.faction = Faction.Enemy;
            radar.maxRange = site.radarRange;
            radar.azimuthHalfDeg = 180f;
            radar.elevationHalfDeg = 88f;
            radar.notchSpeed = 35f;
            radar.searchInterval = 1f;

            var cg = new GameObject("CIWS");
            cg.transform.SetParent(root.transform, false);
            cg.transform.localPosition = new Vector3(3f, 3.5f, -3f);
            var gun = cg.AddComponent<BallisticWeapon>();
            gun.faction = Faction.Enemy;
            cg.AddComponent<CiwsTurret>().gun = gun;
            SamSite.BuildTurretModel(cg.transform, mat);

            var prefab = PrefabUtility.SaveAsPrefabAsset(root, $"{PrefabDir}/SamSite.prefab");
            Object.DestroyImmediate(root);
            return prefab;
        }

        static Material HullMat(string name, Color c)
        {
            string path = $"{MissileDir}/{name}.mat";
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m != null) return m;
            m = CombatFx.MakeUnlit(c, false);
            AssetDatabase.CreateAsset(m, path);
            return m;
        }

        static GameObject GroundUnitRoot(string name, Vector3 colCenter, Vector3 colSize)
        {
            var root = new GameObject(name);
            int el = LayerMask.NameToLayer(CombatLayers.Enemy);
            if (el >= 0) root.layer = el;
            var t = root.AddComponent<Targetable>();
            t.kind = ContactKind.Launcher;
            t.faction = Faction.Enemy;
            var bc = root.AddComponent<BoxCollider>();
            bc.center = colCenter;
            bc.size = colSize;
            return root;
        }

        /// <summary>자주 대공포: 차체 + 2축 포탑(Turret Y 선회 · Mount 고각) + 쌍열 포신(총구마다 BallisticWeapon) + 사격 통제 레이더.</summary>
        static GameObject BuildSpaagPrefab()
        {
            var mat = HullMat("SpaagHull", new Color(0.4f, 0.43f, 0.35f));
            var dark = HullMat("SpaagDark", new Color(0.22f, 0.23f, 0.2f));
            var root = GroundUnitRoot("Spaag", new Vector3(0f, 1.6f, 0f), new Vector3(3.6f, 3.2f, 6.6f));
            var site = root.AddComponent<SpaagSite>();
            site.BuildModel(mat, dark);

            var rg = new GameObject("FireControlRadar");
            rg.transform.SetParent(site.turret, false);
            rg.transform.localPosition = new Vector3(0f, 1.6f, -1f);
            var radar = rg.AddComponent<RadarSensor>();
            radar.faction = Faction.Enemy;
            radar.maxRange = Mathf.Max(site.radarSearchRange, site.engagementRange);
            radar.azimuthHalfDeg = 180f;
            radar.elevationHalfDeg = 88f;
            radar.notchSpeed = site.radarNotchSpeed;
            radar.searchInterval = 0.5f;

            foreach (var m in site.muzzles)
            {
                var gun = m.gameObject.AddComponent<BallisticWeapon>();
                gun.faction = Faction.Enemy;
                gun.muzzle = m;
            }
            var prefab = PrefabUtility.SaveAsPrefabAsset(root, $"{PrefabDir}/Spaag.prefab");
            Object.DestroyImmediate(root);
            return prefab;
        }

        /// <summary>MANPADS 사수 (작은 파괴 가능 지상 유닛, 패시브 IR — 레이더 없음).</summary>
        static GameObject BuildManpadsPrefab(MissileData manpads)
        {
            var mat = HullMat("ManpadsBody", new Color(0.38f, 0.42f, 0.32f));
            var dark = HullMat("SpaagDark", new Color(0.22f, 0.23f, 0.2f));
            var root = GroundUnitRoot("Manpads", new Vector3(0f, 0.9f, 0f), new Vector3(1.6f, 1.8f, 1.6f));
            var site = root.AddComponent<ManpadsSite>();
            site.missile = manpads;
            site.BuildModel(mat, dark);
            var prefab = PrefabUtility.SaveAsPrefabAsset(root, $"{PrefabDir}/Manpads.prefab");
            Object.DestroyImmediate(root);
            return prefab;
        }

        static Transform Prim(PrimitiveType type, Transform parent, Material mat)
        {
            var go = GameObject.CreatePrimitive(type);
            Object.DestroyImmediate(go.GetComponent<Collider>());
            go.transform.SetParent(parent, false);
            var r = go.GetComponent<MeshRenderer>();
            r.sharedMaterial = mat;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            return go.transform;
        }

        // ─────────────────────────────────────────────
        //  씬 연결
        // ─────────────────────────────────────────────

        [MenuItem("DeltaAux/Combat/Add Threat Systems To Player")]
        static void AddToPlayerMenu()
        {
            if (EditorApplication.isPlaying)
            {
                EditorUtility.DisplayDialog("Threat Systems", "플레이 모드에서는 씬에 저장되지 않습니다. 재생을 멈춘 뒤 실행하세요.", "확인");
                return;
            }
            var player = GameObject.Find("PlayerShip");
            if (player == null)
            {
                EditorUtility.DisplayDialog("Threat Systems", "씬에 PlayerShip이 없습니다.", "확인");
                return;
            }
            SetupScene(player, BuildAssets());
            EditorSceneManager.MarkSceneDirty(player.scene);
            Selection.activeGameObject = player;
            Debug.Log("[DeltaAux] PlayerShip에 ThreatManager · SignatureProfile · CountermeasureDispenser, 씬에 MissileTestTrigger 추가 — 재생 후 7/8/9 시험 발사, C/X 채프/플레어");
        }

        /// <summary>플레이어 · 씬에 위협 시스템 연결 (Build Flight Test Scene도 씀).</summary>
        public static void SetupScene(GameObject player, Assets a)
        {
            Ensure<SignatureProfile>(player);
            Ensure<ThreatManager>(player);
            Ensure<CountermeasureDispenser>(player);

            var fx = Object.FindFirstObjectByType<CombatFx>();
            if (fx != null)
            {
                Undo.RecordObject(fx, "Combat FX materials");
                fx.smokeMaterial = a.smoke;
                fx.glowMaterial = a.glow;
                EditorUtility.SetDirty(fx);
            }

            var trig = Object.FindFirstObjectByType<MissileTestTrigger>();
            if (trig == null)
            {
                var go = new GameObject("MissileTestTrigger");
                Undo.RegisterCreatedObjectUndo(go, "Missile Test Trigger");
                trig = go.AddComponent<MissileTestTrigger>();
            }
            Undo.RecordObject(trig, "Missile Test Trigger");
            trig.irMissile = a.ir;
            trig.arhMissile = a.arh;
            trig.samMissile = a.sam;
            EditorUtility.SetDirty(trig);
        }

        static T Ensure<T>(GameObject go) where T : Component
        {
            var c = go.GetComponent<T>();
            return c != null ? c : Undo.AddComponent<T>(go);
        }
    }
}
