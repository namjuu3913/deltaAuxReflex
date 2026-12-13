using DeltaAux.AI;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.Hud
{
    /// <summary>
    /// All-around monitor cockpit — every UI element is shown on one 360° monitor surrounding the pilot (a sphere of radius monitorRadius 3.5 m).
    /// There are no floating panels. The monitor · UI are fixed to the ship (cockpit rig) and do not follow the head.
    ///
    ///   ① central HUD (pitch tape · heading · roll ring · reticle · weapon/ammo · SYS · warnings) — at true 1:1 angles straight ahead on the monitor (same size as Godot),
    ///      drawn together on the front face of ② the AR layer so it lines up exactly with target markers · lead.
    ///   ② AR layer — 6 faces of a ship-fixed cube (world space canvases), each captured by a perspective camera → RenderTexture,
    ///      sampled by direction in the monitor shader → central HUD · target markers · aiming · gaze reticle appear in their true direction on the monitor.
    ///   Scene editing: Tools > Create VR HUD + Lap Console creates the monitor (PanoramicMonitor) · central HUD · lap console as scene objects.
    ///      A scene monitor is used if present; with a scene central HUD the runtime central HUD is not drawn.
    ///   ③ left · right instrument windows — the scene's editable panels if present, otherwise runtime windows
    ///      (Screen Space - Camera canvas → orthographic camera → RenderTexture (no mipmaps · MSAA 4x) → bottom row of the monitor at -18° · +18°, pitch -32°).
    ///   ③ monitor surface — vertical rectangular panel strips + top/bottom domes · classic-style angle gauges (heading rail 1 row 360° · pitch tape 2 rows, world-horizon fixed) · edge light lines · hit ripples · glitch · warning ripples (PanoramicMonitor)
    ///   ④ tunnel vision — panic (EEG/Bio) · high G → blackout from the monitor edges inward, UI dims too
    ///   ⑤ the pilot camera doesn't render the ShipExterior (exterior armor) · HudPanel (UI stage) layers → the battlefield is open over 360°
    /// F7 = recenter the monitor on the current head position (VR seated position correction).
    /// </summary>
    [DefaultExecutionOrder(90)]
    public sealed class CockpitDisplay : MonoBehaviour
    {
        public const string PanelLayerName = "HudPanel";
        public const string ExteriorLayerName = "ShipExterior";

        [Tooltip("Cockpit rig to attach the display to (fixed to the ship). Empty = the camera's parent")]
        public Transform rig;
        public Camera viewCamera;
        [Tooltip("Render distance (m) = main camera far clip. Terrain · enemies farther than this aren't drawn (same as the 10 km IRST range)")]
        [Min(1000f)] public float viewDistance = 10000f;
        [Tooltip("Pilot eye position relative to the rig (center of the monitor sphere). F7 matches it to the current head position")]
        public Vector3 eyeOffset = Vector3.zero;

        [Header("360° all-around monitor")]
        public float monitorRadius = 3.5f;
        public Material monitorMaterial;

        [Header("Instrument windows (angle rectangle on the monitor: center yaw · pitch, width · height °)")]
        public Vector4 leftWindow = new Vector4(-18f, -32f, 16f, 17.6f);
        public Vector4 rightWindow = new Vector4(18f, -32f, 16f, 17.6f);
        [Tooltip("Instrument window resolution (pixels/°)")]
        public float windowPixelsPerDeg = 60f;
        [Range(1, 8)] public int windowMsaa = 4;

        [Header("AR layer (6 cube faces)")]
        [Tooltip("RenderTexture size of the side · back · top · bottom faces — 1024 is about 11 px/°")]
        public int arResolution = 1024;
        [Tooltip("RenderTexture size of the front face (where the central HUD is drawn) — 2048 is about 22 px/°")]
        public int arFrontResolution = 2048;
        [Range(1, 8)] public int arMsaa = 2;
        [Tooltip("AR canvas distance (m, inside the stage) — only affects the projection scale")]
        public float arDistance = 50f;
        [Tooltip("Face border margin (1.04 = each face captures a little over 2° extra)")]
        public float arFovMargin = 1.04f;

        [Header("G · panic effects")]
        [Tooltip("G readout turns to warning color from this G")] public float gOnset = 12f;
        [Range(0f, 1f)] public float panicGlitch = 0.22f;

        /// <summary>AR face directions (monitor-relative): 0 front · 1 right · 2 back · 3 left · 4 up · 5 down. Same convention as the shader's ArLayer.</summary>
        public static readonly Quaternion[] FaceRotations =
        {
            Quaternion.identity, Quaternion.Euler(0f, 90f, 0f), Quaternion.Euler(0f, 180f, 0f),
            Quaternion.Euler(0f, -90f, 0f), Quaternion.Euler(-90f, 0f, 0f), Quaternion.Euler(90f, 0f, 0f),
        };

        public HudPanelSurface Left { get; private set; }
        public HudPanelSurface Right { get; private set; }
        /// <summary>The 6 AR faces (projection origin = monitor center, canvases = UI stage).</summary>
        public HudSpace[] ArFaces { get; private set; }
        public RenderTexture[] ArTextures { get; private set; }
        public Camera[] ArCameras { get; private set; }
        public PanoramicMonitor Monitor { get; private set; }
        /// <summary>Monitor center (pilot eye) — child of the rig.</summary>
        public Transform Pivot { get; private set; }
        public bool Built { get; private set; }
        /// <summary>Editable 3-panel set placed in the scene (used instead of runtime instrument windows if present).</summary>
        public CockpitPanels ScenePanels { get; private set; }
        /// <summary>Whether runtime instrument windows (composited on the monitor) are used.</summary>
        public bool HasWindows => Left != null;

        /// <summary>Acceleration felt by the pilot (G, 0.15 s low-pass).</summary>
        public float GLoad { get; private set; }
        /// <summary>Panic level 0..1 (EEG panic while receiving EEG, otherwise the Bio-FSM).</summary>
        public float PanicLevel { get; private set; }
        /// <summary>Tests · debugging: if 0 or more, this value instead of the computed G.</summary>
        public float GLoadOverride { get; set; } = -1f;

        static readonly int[] PanelIds = { Shader.PropertyToID("_PanelC"), Shader.PropertyToID("_PanelL"), Shader.PropertyToID("_PanelR") };
        static readonly int[] RectIds = { Shader.PropertyToID("_RectC"), Shader.PropertyToID("_RectL"), Shader.PropertyToID("_RectR") };
        static readonly int WindowsOnId = Shader.PropertyToID("_WindowsOn");
        static readonly int WindowMaskId = Shader.PropertyToID("_WindowMask");
        static readonly int ArOnId = Shader.PropertyToID("_ArOn");
        static readonly int ArScaleId = Shader.PropertyToID("_ArScale");
        public static int ArTexId(int i) => Shader.PropertyToID("_Ar" + i);

        ShipFlight ship;
        PlayerHull hull;
        BCIStateReceiver bci;
        Rigidbody body;
        Vector3 prevVel;
        bool havePrev;
        BioState prevBio;
        GameObject arStage;
        static int stageCount;

        public static int PanelLayer
        {
            get
            {
                int l = LayerMask.NameToLayer(PanelLayerName);
                return l >= 0 ? l : 31;   // before layers are set up (tests), the empty layer 31
            }
        }

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            hull = GetComponent<PlayerHull>();
            bci = GetComponent<BCIStateReceiver>();
            body = GetComponent<Rigidbody>();
            if (hull != null) hull.Damaged += OnDamaged;
        }

        void Start() => EnsureBuilt();

        void OnDestroy()
        {
            if (hull != null) hull.Damaged -= OnDamaged;
            Left?.Destroy();
            Right?.Destroy();
            if (ArFaces != null) foreach (var f in ArFaces) f?.Destroy();
            // releasing while a camera still holds the RT errors → detach it first
            if (ArCameras != null)
                foreach (var c in ArCameras)
                    if (c != null) c.targetTexture = null;
            if (ArTextures != null)
                foreach (var t in ArTextures)
                    if (t != null) { t.Release(); Destroy(t); }
            if (arStage != null) Destroy(arStage);
        }

        void OnDamaged(float amount, string source)
        {
            if (Monitor != null) Monitor.Hit(Mathf.Clamp(amount / 25f, 0.35f, 1f));
        }

        /// <summary>Builds the monitor · instrument windows · AR layer (only once even if called repeatedly).</summary>
        public void EnsureBuilt()
        {
            if (Built) return;
            if (viewCamera == null) viewCamera = GetComponentInChildren<Camera>();
            if (rig == null) rig = viewCamera != null && viewCamera.transform.parent != null ? viewCamera.transform.parent : transform;
            Built = true;
            // VR seated: match the headset position (floor-relative) to the seat eye position (does nothing without a headset)
            if (viewCamera != null && viewCamera.GetComponent<UnityEngine.InputSystem.XR.TrackedPoseDriver>() != null
                && viewCamera.GetComponent<DeltaAux.Input.SeatedHeadOrigin>() == null)
                viewCamera.gameObject.AddComponent<DeltaAux.Input.SeatedHeadOrigin>();
            // render distance = viewDistance (the value stored on the camera · not extended to the IRST range)
            if (viewCamera != null)
                viewCamera.farClipPlane = viewDistance;
            // gaze reticle drawn directly on the spherical monitor surface (instead of the AR cube faces)
            if (GetComponent<GazeReticleView>() == null) gameObject.AddComponent<GazeReticleView>();

            // use the scene monitor if present (the reference the UI was laid out against in the editor). Otherwise create one
            var sceneMonitor = rig.GetComponentInChildren<PanoramicMonitor>(true);
            if (sceneMonitor != null)
            {
                Monitor = sceneMonitor;
                Pivot = sceneMonitor.transform;
                eyeOffset = Pivot.parent == rig ? Pivot.localPosition : rig.InverseTransformPoint(Pivot.position);
            }
            else
            {
                var pv = new GameObject("CockpitDisplay");
                pv.layer = rig.gameObject.layer;
                Pivot = pv.transform;
                Pivot.SetParent(rig, false);   // fixed to the ship (not a child of the camera → doesn't follow the head)
                Pivot.localPosition = eyeOffset;
                Pivot.localRotation = Quaternion.identity;
            }

            int layer = PanelLayer;
            int k = stageCount++;
            // if the scene has editable panels (Tools > Create VR HUD + Lap Console), they are the left · right instrument windows → no runtime windows
            ScenePanels = rig.GetComponentInChildren<CockpitPanels>(true);
            if (ScenePanels == null)
            {
                // UI stage: far from the world and from each other (short camera far plane keeps them from mixing)
                Left = MakeWindow("Left", leftWindow, layer, new Vector3(0f, -20000f, 4000f * k + 200f));
                Right = MakeWindow("Right", rightWindow, layer, new Vector3(0f, -20000f, 4000f * k + 400f));
            }
            BuildArLayer(layer, new Vector3(0f, -20000f, 4000f * k + 2000f));

            if (Monitor == null)
            {
                var mon = new GameObject("PanoramicMonitor", typeof(MeshFilter), typeof(MeshRenderer));
                mon.layer = rig.gameObject.layer;
                mon.SetActive(false);   // set values before OnEnable
                mon.transform.SetParent(Pivot, false);
                Monitor = mon.AddComponent<PanoramicMonitor>();
                Monitor.radius = monitorRadius;
                Monitor.material = monitorMaterial;   // runtime values go through a PropertyBlock → sharing the material is fine
                mon.SetActive(true);
            }
            BindMonitor();

            if (viewCamera != null)
            {
                int mask = viewCamera.cullingMask & ~(1 << layer);
                int ext = LayerMask.NameToLayer(ExteriorLayerName);
                if (ext >= 0) mask &= ~(1 << ext);
                viewCamera.cullingMask = mask;
            }
            prevBio = ship != null ? ship.Bio : BioState.Calm;
        }

        HudPanelSurface MakeWindow(string name, Vector4 rect, int layer, Vector3 stagePos)
        {
            int w = Mathf.Clamp(Mathf.RoundToInt(rect.z * windowPixelsPerDeg), 64, 4096);
            int h = Mathf.Clamp(Mathf.RoundToInt(rect.w * windowPixelsPerDeg), 64, 4096);
            return new HudPanelSurface($"HudWindow {name}", w, h, layer, stagePos, windowMsaa);
        }

        void BuildArLayer(int layer, Vector3 stagePos)
        {
            arStage = new GameObject("HudAR Stage") { layer = layer };
            arStage.transform.position = stagePos;
            DeltaAux.Flight.FloatingOrigin.Exempt(arStage.transform);   // remote stage unrelated to the world — excluded from world shifts
            ArFaces = new HudSpace[FaceRotations.Length];
            ArTextures = new RenderTexture[FaceRotations.Length];
            ArCameras = new Camera[FaceRotations.Length];
            float fov = 2f * Mathf.Atan(arFovMargin) * Mathf.Rad2Deg;

            for (int i = 0; i < FaceRotations.Length; i++)
            {
                // projection origin: from the monitor center in that face's direction (fixed to the ship)
                var refT = new GameObject($"AR Ref {i}").transform;
                refT.gameObject.layer = Pivot.gameObject.layer;
                refT.SetParent(Pivot, false);
                refT.localRotation = FaceRotations[i];

                // canvas · camera: same direction from the stage origin (6 faces share one stage → markers crossing a face border continue)
                var face = new GameObject($"AR Face {i}") { layer = layer }.transform;
                face.SetParent(arStage.transform, false);
                face.localRotation = FaceRotations[i];

                int res = Mathf.Clamp(i == 0 ? arFrontResolution : arResolution, 128, 4096);
                var rt = new RenderTexture(res, res, 24, RenderTextureFormat.ARGB32)
                {
                    name = $"HudAR {i} RT",
                    useMipMap = false,
                    autoGenerateMips = false,
                    antiAliasing = Mathf.ClosestPowerOfTwo(Mathf.Clamp(arMsaa, 1, 8)),
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                };
                rt.Create();
                var camGo = new GameObject("ARCamera") { layer = layer };
                camGo.transform.SetParent(face, false);
                var cam = camGo.AddComponent<Camera>();
                cam.fieldOfView = fov;
                cam.aspect = 1f;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0f, 0f, 0f, 0f);
                cam.cullingMask = 1 << layer;
                cam.nearClipPlane = arDistance * 0.5f;
                cam.farClipPlane = arDistance * 2f;
                cam.depth = -50f;
                cam.allowHDR = false;
                cam.allowMSAA = true;
                cam.useOcclusionCulling = false;
                cam.targetTexture = rt;   // RT camera → not drawn into XR eyes (URP uses this instead of stereoTargetEye)

                ArFaces[i] = new HudSpace(refT, face, cam, arDistance);
                ArTextures[i] = rt;
                ArCameras[i] = cam;
            }
        }

        /// <summary>Hooks the UI textures · window positions to the monitor (PropertyBlock — the material asset is untouched).</summary>
        public void BindMonitor()
        {
            if (Monitor == null) return;
            var b = Monitor.Block;
            // left · right runtime windows (none if scene panels exist). Central HUD is the scene canvas or the AR front face
            var surfs = new[] { null, Left, Right };
            var rects = new[] { Vector4.zero, leftWindow, rightWindow };
            for (int i = 1; i < 3; i++)
                if (surfs[i] != null)
                {
                    b.SetTexture(PanelIds[i], surfs[i].texture);
                    b.SetVector(RectIds[i], rects[i]);
                }
            b.SetVector(WindowMaskId, new Vector4(0f, HasWindows ? 1f : 0f, HasWindows ? 1f : 0f, 0f));
            for (int i = 0; i < ArTextures.Length; i++) b.SetTexture(ArTexId(i), ArTextures[i]);
            b.SetFloat(ArScaleId, 1f / Mathf.Max(arFovMargin, 1f));
            b.SetFloat(WindowsOnId, HasWindows ? 1f : 0f);
            b.SetFloat(ArOnId, 1f);
        }

        /// <summary>Turn the UI display on/off (monitor effects stay).</summary>
        public void SetUiVisible(bool v)
        {
            if (Monitor != null)
            {
                Monitor.Block.SetFloat(WindowsOnId, v && HasWindows ? 1f : 0f);
                Monitor.Block.SetFloat(ArOnId, v ? 1f : 0f);
            }
            if (ScenePanels != null) ScenePanels.SetVisible(v);
        }

        /// <summary>Use the current head (camera) position as the monitor center.</summary>
        public void Recenter()
        {
            if (viewCamera == null || rig == null) return;
            eyeOffset = rig.InverseTransformPoint(viewCamera.transform.position);
            if (Pivot != null) Pivot.localPosition = eyeOffset;
            if (ScenePanels != null && ScenePanels.transform.parent == rig) ScenePanels.transform.localPosition = eyeOffset;   // monitor UI too
        }

        void FixedUpdate()
        {
            if (body == null) return;
            Vector3 v = body.linearVelocity;
            if (havePrev)
            {
                float g = (v - prevVel).magnitude / Mathf.Max(Time.fixedDeltaTime, 1e-4f) / 9.81f;
                GLoad = Mathf.Lerp(GLoad, g, 1f - Mathf.Exp(-Time.fixedDeltaTime / 0.15f));
            }
            prevVel = v;
            havePrev = true;
        }

        void Update()
        {
            if (DeltaAux.Input.KeyBindings.Pressed(DeltaAux.Input.KeyBindings.Recenter)) Recenter();
        }

        void LateUpdate()
        {
            if (!Built) return;
            float dt = Time.deltaTime;
            if (GLoadOverride >= 0f) GLoad = GLoadOverride;

            float panic;
            if (ship != null && ship.BciSuspended) panic = 0f;   // Barebone: BCI off — no panic effects
            else if (bci != null && bci.IsActive) panic = bci.Panic;
            else panic = ship == null ? 0f : ship.Bio == BioState.Panic ? 1f : ship.Bio == BioState.Focus ? 0.25f : 0f;
            PanicLevel = Mathf.Clamp01(panic);

            // at the moment panic starts: fire one glitch · ripple
            if (ship != null)
            {
                if (ship.Bio == BioState.Panic && prevBio != BioState.Panic && Monitor != null) Monitor.Hit(0.6f);
                prevBio = ship.Bio;
            }

            if (Monitor != null)
            {
                bool panicNow = PanicLevel >= 0.6f;
                Monitor.warnWave = Mathf.MoveTowards(Monitor.warnWave, panicNow ? PanicLevel : 0f, dt * 1.5f);
                Monitor.glitch = panicNow ? PanicLevel * panicGlitch : 0f;
            }
        }
    }
}
