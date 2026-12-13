using DeltaAux.AI;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 전방위 모니터 콕핏 — 조종사를 감싸는 360° 모니터(반경 monitorRadius 3.5 m 구) 하나에 모든 UI를 띄운다.
    /// 떠 있는 패널은 없다. 모니터 · UI는 기체(콕핏 리그)에 고정되어 머리를 따라다니지 않는다.
    ///
    ///   ① 중앙 HUD (피치 테이프 · 헤딩 · 롤 링 · 조준선 · 무장/탄약 · SYS · 경보) — 모니터 정면에 실제 각도 1:1 (Godot와 같은 크기),
    ///      ② AR 층의 앞면에 함께 그려져 표적 마커 · 리드와 정확히 겹친다.
    ///   ② AR 층 — 기체 고정 큐브 6면(월드 공간 캔버스)을 면마다 원근 카메라 → RenderTexture로 찍고,
    ///      모니터 셰이더가 방향으로 샘플 → 중앙 HUD · 표적 마커 · 조준 · 시선 레티클이 모니터 위 실제 방향에.
    ///   씬 편집: Tools > Create VR HUD + Lap Console이 모니터(PanoramicMonitor) · 중앙 HUD · 랩 콘솔을 씬 오브젝트로 만듦.
    ///      씬 모니터가 있으면 그것을 쓰고, 씬 중앙 HUD가 있으면 런타임 중앙 HUD는 안 그림.
    ///   ③ 좌 · 우 계기 창 — 씬에 편집용 패널이 있으면 그것, 없으면 런타임 창
    ///      (Screen Space - Camera 캔버스 → 직교 카메라 → RenderTexture(밉맵 없음 · MSAA 4x) → 모니터 아래 줄 -18° · +18°, pitch -32°).
    ///   ③ 모니터 면 — 세로 직사각형 패널 띠 + 위아래 돔 · 기존 스타일 각도계(헤딩 레일 1줄 360° · 피치 테이프 2줄, 월드 수평 고정) · 경계 빛 선 · 피격 파동 · 글리치 · 경고 파동 (PanoramicMonitor)
    ///   ④ 터널비전 — 패닉(EEG/Bio) · 고G → 모니터 주변부부터 암전, UI도 함께 어두워짐
    ///   ⑤ 조종사 카메라는 ShipExterior(외장 장갑) · HudPanel(UI 무대) 레이어를 보지 않음 → 전장이 360° 열림
    /// F7 = 지금 머리 위치로 모니터 중심 다시 맞춤 (VR 착석 위치 보정).
    /// </summary>
    [DefaultExecutionOrder(90)]
    public sealed class CockpitDisplay : MonoBehaviour
    {
        public const string PanelLayerName = "HudPanel";
        public const string ExteriorLayerName = "ShipExterior";

        [Tooltip("디스플레이를 붙일 콕핏 리그 (기체 고정). 비우면 카메라의 부모")]
        public Transform rig;
        public Camera viewCamera;
        [Tooltip("렌더 거리 (m) = 메인 카메라 far clip. 이보다 먼 지형 · 적은 안 그려짐 (IRST 범위 10 km와 같게)")]
        [Min(1000f)] public float viewDistance = 10000f;
        [Tooltip("리그 기준 조종사 눈 위치 (모니터 구의 중심). F7로 현재 머리 위치에 맞춤")]
        public Vector3 eyeOffset = Vector3.zero;

        [Header("360° 전방위 모니터")]
        public float monitorRadius = 3.5f;
        public Material monitorMaterial;

        [Header("계기 창 (모니터 위 각도 사각형: 중심 yaw · pitch, 가로 · 세로 °)")]
        public Vector4 leftWindow = new Vector4(-18f, -32f, 16f, 17.6f);
        public Vector4 rightWindow = new Vector4(18f, -32f, 16f, 17.6f);
        [Tooltip("계기 창 해상도 (픽셀/°)")]
        public float windowPixelsPerDeg = 60f;
        [Range(1, 8)] public int windowMsaa = 4;

        [Header("AR 층 (큐브 6면)")]
        [Tooltip("옆 · 뒤 · 위 · 아래 면 RenderTexture 크기 — 1024면 약 11 px/°")]
        public int arResolution = 1024;
        [Tooltip("앞면(중앙 HUD가 그려지는 면) RenderTexture 크기 — 2048이면 약 22 px/°")]
        public int arFrontResolution = 2048;
        [Range(1, 8)] public int arMsaa = 2;
        [Tooltip("AR 캔버스 거리 (m, 무대 안) — 투영 단위에만 영향")]
        public float arDistance = 50f;
        [Tooltip("면 경계 여유 (1.04 = 면마다 2° 남짓 더 찍음)")]
        public float arFovMargin = 1.04f;

        [Header("G · 패닉 연출")]
        [Tooltip("이 G부터 G 표시가 경고색")] public float gOnset = 12f;
        [Range(0f, 1f)] public float panicGlitch = 0.22f;

        /// <summary>AR 면 방향 (모니터 기준): 0 앞 · 1 오른쪽 · 2 뒤 · 3 왼쪽 · 4 위 · 5 아래. 셰이더 ArLayer와 같은 규약.</summary>
        public static readonly Quaternion[] FaceRotations =
        {
            Quaternion.identity, Quaternion.Euler(0f, 90f, 0f), Quaternion.Euler(0f, 180f, 0f),
            Quaternion.Euler(0f, -90f, 0f), Quaternion.Euler(-90f, 0f, 0f), Quaternion.Euler(90f, 0f, 0f),
        };

        public HudPanelSurface Left { get; private set; }
        public HudPanelSurface Right { get; private set; }
        /// <summary>AR 면 6개 (투영 기준 = 모니터 중심, 캔버스 = UI 무대).</summary>
        public HudSpace[] ArFaces { get; private set; }
        public RenderTexture[] ArTextures { get; private set; }
        public Camera[] ArCameras { get; private set; }
        public PanoramicMonitor Monitor { get; private set; }
        /// <summary>모니터 중심 (조종사 눈) — 리그 자식.</summary>
        public Transform Pivot { get; private set; }
        public bool Built { get; private set; }
        /// <summary>씬에 놓인 편집용 3패널 (있으면 런타임 계기 창 대신).</summary>
        public CockpitPanels ScenePanels { get; private set; }
        /// <summary>런타임 계기 창(모니터 합성)을 쓰는지.</summary>
        public bool HasWindows => Left != null;

        /// <summary>조종사가 받는 가속도 (G, 0.15 s 저역 통과).</summary>
        public float GLoad { get; private set; }
        /// <summary>패닉 정도 0..1 (EEG 수신 중이면 EEG panic, 아니면 Bio-FSM).</summary>
        public float PanicLevel { get; private set; }
        /// <summary>테스트 · 디버그: 0 이상이면 G 계산 대신 이 값.</summary>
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
                return l >= 0 ? l : 31;   // 레이어 설정 전(테스트)이면 빈 31번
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
            // 카메라가 아직 RT를 물고 있으면 Release 때 에러 → 먼저 떼어 냄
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

        /// <summary>모니터 · 계기 창 · AR 층을 만든다 (여러 번 불러도 한 번만).</summary>
        public void EnsureBuilt()
        {
            if (Built) return;
            if (viewCamera == null) viewCamera = GetComponentInChildren<Camera>();
            if (rig == null) rig = viewCamera != null && viewCamera.transform.parent != null ? viewCamera.transform.parent : transform;
            Built = true;
            // VR 앉은 자세: 헤드셋 위치(바닥 기준)를 좌석 눈 위치에 맞춤 (헤드셋 없으면 아무것도 안 함)
            if (viewCamera != null && viewCamera.GetComponent<UnityEngine.InputSystem.XR.TrackedPoseDriver>() != null
                && viewCamera.GetComponent<DeltaAux.Input.SeatedHeadOrigin>() == null)
                viewCamera.gameObject.AddComponent<DeltaAux.Input.SeatedHeadOrigin>();
            // 렌더 거리 = viewDistance (카메라에 저장된 값 · IRST 범위로 늘리지 않음)
            if (viewCamera != null)
                viewCamera.farClipPlane = viewDistance;
            // 시선 조준선은 구형 모니터 면 위에 직접 (AR 큐브 면 대신)
            if (GetComponent<GazeReticleView>() == null) gameObject.AddComponent<GazeReticleView>();

            // 씬에 모니터가 있으면 그것을 씀 (에디터에서 보며 UI를 배치한 기준). 없으면 새로 만듦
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
                Pivot.SetParent(rig, false);   // 기체 고정 (카메라 자식 아님 → 머리를 따라다니지 않음)
                Pivot.localPosition = eyeOffset;
                Pivot.localRotation = Quaternion.identity;
            }

            int layer = PanelLayer;
            int k = stageCount++;
            // 씬에 편집용 패널(Tools > Create VR HUD + Lap Console)이 있으면 그것이 좌 · 우 계기 창 → 런타임 창은 만들지 않음
            ScenePanels = rig.GetComponentInChildren<CockpitPanels>(true);
            if (ScenePanels == null)
            {
                // UI 무대: 월드와 멀리, 서로 떨어지게 (카메라 far가 짧아 섞이지 않음)
                Left = MakeWindow("Left", leftWindow, layer, new Vector3(0f, -20000f, 4000f * k + 200f));
                Right = MakeWindow("Right", rightWindow, layer, new Vector3(0f, -20000f, 4000f * k + 400f));
            }
            BuildArLayer(layer, new Vector3(0f, -20000f, 4000f * k + 2000f));

            if (Monitor == null)
            {
                var mon = new GameObject("PanoramicMonitor", typeof(MeshFilter), typeof(MeshRenderer));
                mon.layer = rig.gameObject.layer;
                mon.SetActive(false);   // OnEnable 전에 설정값 넣기
                mon.transform.SetParent(Pivot, false);
                Monitor = mon.AddComponent<PanoramicMonitor>();
                Monitor.radius = monitorRadius;
                Monitor.material = monitorMaterial;   // 실행 중 값은 PropertyBlock → 재질 공유해도 됨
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
            DeltaAux.Flight.FloatingOrigin.Exempt(arStage.transform);   // 월드와 무관한 원격 무대 — 월드 이동에서 뺌
            ArFaces = new HudSpace[FaceRotations.Length];
            ArTextures = new RenderTexture[FaceRotations.Length];
            ArCameras = new Camera[FaceRotations.Length];
            float fov = 2f * Mathf.Atan(arFovMargin) * Mathf.Rad2Deg;

            for (int i = 0; i < FaceRotations.Length; i++)
            {
                // 투영 기준: 모니터 중심에서 그 면 방향 (기체 고정)
                var refT = new GameObject($"AR Ref {i}").transform;
                refT.gameObject.layer = Pivot.gameObject.layer;
                refT.SetParent(Pivot, false);
                refT.localRotation = FaceRotations[i];

                // 캔버스 · 카메라: 무대 원점에서 같은 방향 (6면이 한 무대 → 면 경계를 넘는 마커도 이어짐)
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
                cam.targetTexture = rt;   // RT 카메라 → XR 눈에는 안 그림 (URP에선 stereoTargetEye 대신)

                ArFaces[i] = new HudSpace(refT, face, cam, arDistance);
                ArTextures[i] = rt;
                ArCameras[i] = cam;
            }
        }

        /// <summary>모니터에 UI 텍스처 · 창 위치 연결 (PropertyBlock — 재질 에셋은 그대로).</summary>
        public void BindMonitor()
        {
            if (Monitor == null) return;
            var b = Monitor.Block;
            // 좌 · 우 런타임 창 (씬 편집 패널이 있으면 없음). 중앙 HUD는 씬 캔버스 또는 AR 앞면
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

        /// <summary>UI 표시 켜기/끄기 (모니터 효과는 그대로).</summary>
        public void SetUiVisible(bool v)
        {
            if (Monitor != null)
            {
                Monitor.Block.SetFloat(WindowsOnId, v && HasWindows ? 1f : 0f);
                Monitor.Block.SetFloat(ArOnId, v ? 1f : 0f);
            }
            if (ScenePanels != null) ScenePanels.SetVisible(v);
        }

        /// <summary>지금 머리(카메라) 위치를 모니터 중심으로.</summary>
        public void Recenter()
        {
            if (viewCamera == null || rig == null) return;
            eyeOffset = rig.InverseTransformPoint(viewCamera.transform.position);
            if (Pivot != null) Pivot.localPosition = eyeOffset;
            if (ScenePanels != null && ScenePanels.transform.parent == rig) ScenePanels.transform.localPosition = eyeOffset;   // 모니터 UI도 함께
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
            if (ship != null && ship.BciSuspended) panic = 0f;   // Barebone: BCI 꺼짐 — 패닉 연출 없음
            else if (bci != null && bci.IsActive) panic = bci.Panic;
            else panic = ship == null ? 0f : ship.Bio == BioState.Panic ? 1f : ship.Bio == BioState.Focus ? 0.25f : 0f;
            PanicLevel = Mathf.Clamp01(panic);

            // 패닉 진입 순간: 글리치 · 파동 한 번 터뜨림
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
