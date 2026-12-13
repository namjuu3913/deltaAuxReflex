using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// Interface for main console pages (implemented by a MonoBehaviour on the page root object).
    /// Page content · buttons are free-form — it only receives show · hide notifications.
    /// </summary>
    public interface ILapConsolePage
    {
        string PageTitle { get; }
        void OnPageShown(LapConsoleScreen screen);
        void OnPageHidden();
    }

    /// <summary>
    /// Interactive display at the bottom of the main console: tab (Button) ↔ page (RectTransform) pairs.
    /// The canvas has a GraphicRaycaster, so attaching a VR ray · touch input module makes tab · page buttons work immediately
    /// (no EventSystem + XR UI input module yet — ShowPage can also be called from code · hotkeys).
    /// New page: create a RectTransform under this component's pageArea and call RegisterPage(page, tab) — or add it to the pages · tabs lists in the editor.
    /// If physics ray (Collider) interaction is needed, use interactionCollider — as a trigger on a separate layer so it does not merge into the ship Rigidbody.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class LapConsoleScreen : MonoBehaviour
    {
        [Tooltip("Row holding the tab buttons")]
        public RectTransform tabBar;
        [Tooltip("Area holding the pages")]
        public RectTransform pageArea;
        [Tooltip("Pages (same order as tabs)")]
        public List<RectTransform> pages = new List<RectTransform>();
        [Tooltip("Tab buttons (same order as pages, may be empty)")]
        public List<Button> tabs = new List<Button>();
        public int startPage;
        [Tooltip("For physics rays (optional) — leave empty for GraphicRaycaster only")]
        public Collider interactionCollider;

        public static readonly Color TabOn = new Color(0.55f, 0.95f, 1f, 0.55f), TabOff = new Color(1f, 1f, 1f, 0.1f);

        /// <summary>Current page index (-1 = none).</summary>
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
            if (b != null) b.onClick.AddListener(() => ShowPage(i));   // runtime listener (not saved in the scene)
        }

        /// <summary>Adds one page (tab optional). Returns the page index.</summary>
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
