using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 메인 콘솔 페이지에 붙이는 인터페이스 (페이지 루트 오브젝트의 MonoBehaviour가 구현).
    /// 페이지 내용 · 버튼은 자유 — 보일 때 · 숨을 때 알림만 받는다.
    /// </summary>
    public interface ILapConsolePage
    {
        string PageTitle { get; }
        void OnPageShown(LapConsoleScreen screen);
        void OnPageHidden();
    }

    /// <summary>
    /// 메인 콘솔 하단의 조작형 디스플레이: 탭(Button) ↔ 페이지(RectTransform) 한 쌍씩.
    /// 캔버스에 GraphicRaycaster가 있어 VR 레이 · 터치 입력 모듈을 붙이면 탭 · 페이지 버튼이 바로 동작한다
    /// (EventSystem + XR UI 입력 모듈은 아직 없음 — ShowPage를 코드 · 단축키에서 불러도 됨).
    /// 새 페이지: 이 컴포넌트의 pageArea 아래에 RectTransform을 만들고 RegisterPage(page, tab) — 또는 에디터에서 pages · tabs 목록에 추가.
    /// 물리 레이(Collider) 상호작용이 필요하면 interactionCollider를 쓰기로 — 기체 Rigidbody에 합쳐지지 않게 트리거 · 별도 레이어로.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class LapConsoleScreen : MonoBehaviour
    {
        [Tooltip("탭 버튼이 놓이는 줄")]
        public RectTransform tabBar;
        [Tooltip("페이지가 놓이는 영역")]
        public RectTransform pageArea;
        [Tooltip("페이지 (tabs와 같은 순서)")]
        public List<RectTransform> pages = new List<RectTransform>();
        [Tooltip("탭 버튼 (pages와 같은 순서, 비어도 됨)")]
        public List<Button> tabs = new List<Button>();
        public int startPage;
        [Tooltip("물리 레이용 (선택) — 비워 두면 GraphicRaycaster만")]
        public Collider interactionCollider;

        public static readonly Color TabOn = new Color(0.55f, 0.95f, 1f, 0.55f), TabOff = new Color(1f, 1f, 1f, 0.1f);

        /// <summary>지금 페이지 번호 (-1 = 없음).</summary>
        public int CurrentPage { get; private set; } = -1;
        public event Action<int> PageChanged;

        void Awake()
        {
            for (int i = 0; i < tabs.Count; i++) Hook(tabs[i], i);
        }

        void Start()
        {
            if (CurrentPage < 0 && pages.Count > 0) ShowPage(Mathf.Clamp(startPage, 0, pages.Count - 1));
        }

        void Hook(Button b, int i)
        {
            if (b != null) b.onClick.AddListener(() => ShowPage(i));   // 실행 중 리스너 (씬에 저장 안 됨)
        }

        /// <summary>페이지 하나 추가 (탭은 선택). 반환 = 페이지 번호.</summary>
        public int RegisterPage(RectTransform page, Button tab = null)
        {
            pages.Add(page);
            while (tabs.Count < pages.Count - 1) tabs.Add(null);
            tabs.Add(tab);
            int i = pages.Count - 1;
            if (Application.isPlaying) Hook(tab, i);
            if (page != null) page.gameObject.SetActive(i == CurrentPage);
            return i;
        }

        public void ShowPage(int index)
        {
            if (index < 0 || index >= pages.Count) return;
            int prev = CurrentPage;
            if (prev == index && pages[index] != null && pages[index].gameObject.activeSelf) return;
            CurrentPage = index;
            for (int i = 0; i < pages.Count; i++)
            {
                var p = pages[i];
                if (p == null) continue;
                bool on = i == index;
                if (!on && i == prev) Page(p)?.OnPageHidden();
                if (p.gameObject.activeSelf != on) p.gameObject.SetActive(on);
            }
            for (int i = 0; i < tabs.Count; i++)
            {
                var g = tabs[i] != null ? tabs[i].targetGraphic : null;
                if (g != null) g.color = i == index ? TabOn : TabOff;
            }
            if (pages[index] != null) Page(pages[index])?.OnPageShown(this);
            PageChanged?.Invoke(index);
        }

        public void NextPage() => ShowPage(pages.Count == 0 ? -1 : (CurrentPage + 1) % pages.Count);

        static ILapConsolePage Page(RectTransform p) => p.GetComponent<ILapConsolePage>();
    }
}
