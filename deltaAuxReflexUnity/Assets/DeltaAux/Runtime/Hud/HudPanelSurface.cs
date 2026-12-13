using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// Drawing surface for one curved cockpit panel.
    ///   Screen Space - Camera canvas ← dedicated orthographic camera → RenderTexture (no mipmaps · MSAA 4x by default)
    /// Canvas units = RenderTexture pixels. The camera only sees the HudPanel layer, and each panel sits on a distant "stage",
    /// so panels never mix with each other or the world. CurvedDisplayMesh maps the result texture onto the curve with the HudPanel shader.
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
            DeltaAux.Flight.FloatingOrigin.Exempt(stage.transform);   // remote stage unrelated to the world — excluded from world shifts

            var camGo = new GameObject("PanelCamera") { layer = layer };
            camGo.transform.SetParent(stage.transform, false);
            camera = camGo.AddComponent<Camera>();
            camera.orthographic = true;
            camera.orthographicSize = height * 0.5f;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0f, 0f, 0f, 0f);   // transparent → the panel shader composites by alpha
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
