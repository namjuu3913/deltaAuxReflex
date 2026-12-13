using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// HUD를 그리는 면 하나 = 캔버스 + 벡터 펜 + 글자 풀.
    ///   · HudSpace        기체 고정 · 멀리 띄운 월드 공간 평면 (시준형 HUD · AR 큐브 면)
    ///   · HudPanelSurface 전용 직교 카메라가 RenderTexture로 찍는 Screen Space - Camera 캔버스 (콕핏 곡면 패널)
    /// 좌표는 캔버스 단위, 원점 = 캔버스 중앙, y 위가 +. TacticalHud는 그리기 대상만 바꿔 같은 코드로 그린다.
    /// </summary>
    public abstract class HudSurface
    {
        public RectTransform root { get; private set; }
        public HudPen pen { get; private set; }
        public Material overlay { get; private set; }

        Font font;
        readonly List<Text> texts = new List<Text>();
        int used;

        /// <summary>캔버스 크기 (단위).</summary>
        public Vector2 Size => root != null ? root.rect.size : Vector2.zero;

        /// <summary>파생 클래스가 캔버스를 만든 뒤 호출: 펜 · 글자 재질 · 폰트 준비.</summary>
        protected void InitContent(RectTransform canvasRoot, Vector2 penSize)
        {
            root = canvasRoot;
            overlay = new Material(OverlayBase()) { name = "HudOverlay" };
            overlay.SetInt("unity_GUIZTestMode", (int)CompareFunction.Always);   // 항상 다른 물체 위
            overlay.renderQueue = (int)RenderQueue.Overlay;

            var penGo = new GameObject("Pen", typeof(RectTransform), typeof(CanvasRenderer), typeof(HudPen));
            penGo.layer = root.gameObject.layer;
            var prt = (RectTransform)penGo.transform;
            prt.SetParent(root, false);
            prt.sizeDelta = penSize;
            pen = penGo.GetComponent<HudPen>();
            pen.material = overlay;
            pen.raycastTarget = false;
            OnGraphicCreated(pen);

            // Godot HUD와 같은 시스템 고정폭 폰트 (외부 파일 없음). 없으면 Unity 기본 폰트
            font = Font.CreateDynamicFontFromOSFont(new[] { "Consolas", "Cascadia Mono", "DejaVu Sans Mono", "Courier New" }, 16);
            if (font == null) font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        }

        /// <summary>펜 · 글자 재질의 바탕 (기본 = UI 기본 재질). 구면 면은 곡면 UI 셰이더.</summary>
        protected virtual Material OverlayBase() => Canvas.GetDefaultCanvasMaterial();

        /// <summary>펜 · 글자 오브젝트를 만들 때마다 (구면 면은 메시 쪼개기를 붙임).</summary>
        protected virtual void OnGraphicCreated(Graphic g) { }

        public void SetVisible(bool v)
        {
            if (root != null && root.gameObject.activeSelf != v) root.gameObject.SetActive(v);
        }

        /// <summary>프레임 시작: 펜 · 글자 비움.</summary>
        public void Begin()
        {
            pen.Begin();
            used = 0;
        }

        /// <summary>프레임 끝: 안 쓴 글자 숨김 · 메시 갱신.</summary>
        public void End()
        {
            for (int i = used; i < texts.Count; i++)
                if (texts[i].enabled) texts[i].enabled = false;
            pen.End();
        }

        static int CountLines(string s)
        {
            int n = 0;
            foreach (char ch in s) if (ch == '\n') n++;
            return n;
        }

        public Text Text(Vector2 pos, string s, int size, Color c, TextAnchor anchor = TextAnchor.MiddleCenter, float width = 400f, FontStyle style = FontStyle.Normal)
        {
            Text t;
            if (used < texts.Count) t = texts[used];
            else
            {
                var go = new GameObject("T", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text), typeof(Outline));
                go.layer = root.gameObject.layer;
                go.transform.SetParent(root, false);
                t = go.GetComponent<Text>();
                t.font = font;
                t.material = overlay;
                t.supportRichText = true;
                t.raycastTarget = false;
                t.horizontalOverflow = HorizontalWrapMode.Overflow;
                t.verticalOverflow = VerticalWrapMode.Overflow;
                var o = go.GetComponent<Outline>();
                o.effectColor = new Color(0f, 0f, 0f, 0.55f);   // Godot 글자 외곽선 (반투명 검정)
                o.effectDistance = new Vector2(1.6f, -1.6f);
                OnGraphicCreated(t);
                texts.Add(t);
            }
            used++;
            t.enabled = true;
            t.text = s;
            t.fontSize = Mathf.Max(size, 4);
            t.fontStyle = style;
            t.lineSpacing = 1f;
            t.color = c;
            t.alignment = anchor;
            var rt = t.rectTransform;
            rt.sizeDelta = new Vector2(width, size * 1.4f * (1 + CountLines(s)));
            // 앵커 위치에 맞춰 상자를 놓음 (pos = 그 정렬의 기준점)
            Vector2 piv = anchor switch
            {
                TextAnchor.UpperLeft => new Vector2(0f, 1f), TextAnchor.UpperCenter => new Vector2(0.5f, 1f), TextAnchor.UpperRight => new Vector2(1f, 1f),
                TextAnchor.MiddleLeft => new Vector2(0f, 0.5f), TextAnchor.MiddleRight => new Vector2(1f, 0.5f),
                TextAnchor.LowerLeft => new Vector2(0f, 0f), TextAnchor.LowerCenter => new Vector2(0.5f, 0f), TextAnchor.LowerRight => new Vector2(1f, 0f),
                _ => new Vector2(0.5f, 0.5f),
            };
            rt.pivot = piv;
            rt.anchoredPosition = pos;
            return t;
        }

        /// <summary>그 레이어를 쓰는 오브젝트 전부 정리 (테스트 · 재빌드).</summary>
        public virtual void Destroy()
        {
            if (root != null) Object.Destroy(root.gameObject);
            if (overlay != null) Object.Destroy(overlay);
        }
    }
}
