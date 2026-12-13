using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 콕핏 곡면 패널 하나의 그리기 면.
    ///   Screen Space - Camera 캔버스 ← 전용 직교 카메라 → RenderTexture (밉맵 없음 · MSAA 4x 기본)
    /// 캔버스 단위 = RenderTexture 픽셀. 카메라는 HudPanel 레이어만 보고, 패널마다 멀리 떨어진 "무대"에 있어
    /// 서로 · 월드와 섞이지 않는다. 결과 텍스처는 CurvedDisplayMesh가 HudPanel 셰이더로 곡면에 붙인다.
    /// </summary>
    public sealed class HudPanelSurface : HudSurface
    {
        public readonly RenderTexture texture;
        public readonly Camera camera;
        public readonly Canvas canvas;
        public readonly int width, height;
        readonly GameObject stage;

        public HudPanelSurface(string name, int width, int height, int layer, Vector3 stagePosition, int msaa = 4)
        {
            this.width = width;
            this.height = height;
            texture = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32)
            {
                name = name + " RT",
                useMipMap = false,
                autoGenerateMips = false,
                antiAliasing = Mathf.ClosestPowerOfTwo(Mathf.Clamp(msaa, 1, 8)),
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 4,
            };
            texture.Create();

            stage = new GameObject(name + " Stage") { layer = layer };
            stage.transform.position = stagePosition;
            DeltaAux.Flight.FloatingOrigin.Exempt(stage.transform);   // 월드와 무관한 원격 무대 — 월드 이동에서 뺌

            var camGo = new GameObject("PanelCamera") { layer = layer };
            camGo.transform.SetParent(stage.transform, false);
            camera = camGo.AddComponent<Camera>();
            camera.orthographic = true;
            camera.orthographicSize = height * 0.5f;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0f, 0f, 0f, 0f);   // 투명 → 패널 셰이더가 알파로 합성
            camera.cullingMask = 1 << layer;
            camera.nearClipPlane = 0.01f;
            camera.farClipPlane = 4f;
            camera.depth = -50f;
            camera.allowHDR = false;
            camera.allowMSAA = true;
            camera.useOcclusionCulling = false;
            camera.targetTexture = texture;

            var go = new GameObject(name + " Canvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler)) { layer = layer };
            go.transform.SetParent(stage.transform, false);
            canvas = go.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceCamera;
            canvas.worldCamera = camera;
            canvas.planeDistance = 1f;
            canvas.pixelPerfect = false;
            var scaler = go.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
            scaler.scaleFactor = 1f;
            var r = (RectTransform)go.transform;
            InitContent(r, new Vector2(width, height));
        }

        public override void Destroy()
        {
            base.Destroy();
            if (camera != null) camera.targetTexture = null;
            if (stage != null) Object.Destroy(stage);
            if (texture != null)
            {
                texture.Release();
                Object.Destroy(texture);
            }
        }
    }
}
