using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Hud
{
    /// <summary>FBW 선택 메뉴의 열 (닫힘 / 모드 열 / 레이어 열).</summary>
    public enum SelectorColumn { Closed, Mode, Layer }

    /// <summary>선택 메뉴 한 번의 결과 — 적용할 모드 · 레이어 (null = 그대로), 메뉴 닫힘 여부.</summary>
    public struct SelectorResult
    {
        public FlightMode? mode;
        public AssistLayer? layer;
        public bool closed;
        public bool Applies => mode.HasValue || layer.HasValue;
    }

    /// <summary>
    /// 수직 FBW 선택 메뉴 상태 기계 (UI · 입력과 분리 — 테스트 가능). 위 → 아래 = 안전 · 고보조 → 수동 · 고위험.
    ///   모드 열  : CRUISE · NORMAL · EXTREME · BAREBONE. 열 때 지금 모드에 포커스.
    ///             ▲▼ 한 칸 (끝에서 멈춤), ▶ 선택 → 레이어 열 (BAREBONE은 레이어가 없어 바로 적용 · 닫힘), ◀ 취소 · 닫힘
    ///   레이어 열: L3 LLM+NIL · L2 LLM · L1 NONE. 들어갈 때 지금 레이어에 포커스.
    ///             ▲▼ 한 칸, ▶ 확정 (모드 + 레이어 적용 후 닫힘), ◀ 변경 없이 모드 열로
    /// 햇 입력: ▲▼ 누르는 순간 1칸 + 누르고 있으면 repeatInterval(0.22 s)마다 1칸, ◀▶ 누르는 순간 1번만.
    /// 열 때 이미 눌려 있던 햇은 한 번 놓아야 먹음 (토글 버튼과 햇이 같은 엄지라서).
    /// </summary>
    public sealed class FbwSelectorLogic
    {
        /// <summary>모드 열 (위 → 아래).</summary>
        public static readonly FlightMode[] Modes = { FlightMode.Cruise, FlightMode.Normal, FlightMode.Extreme, FlightMode.Barebone };
        /// <summary>레이어 열 (위 → 아래: 고보조 → 수동).</summary>
        public static readonly AssistLayer[] Layers = { AssistLayer.L3_ActiveAI, AssistLayer.L2_Coop, AssistLayer.L1_Minimal };

        /// <summary>이 모드가 AI 레이어를 고르는가 (Barebone = AI 꺼짐이라 아님).</summary>
        public static bool HasLayers(FlightMode m) => m != FlightMode.Barebone;

        public float repeatInterval = 0.22f;
        /// <summary>햇을 이 크기 넘게 눌러야 방향으로 봄.</summary>
        public float threshold = 0.5f;

        public SelectorColumn Column { get; private set; } = SelectorColumn.Closed;
        public bool IsOpen => Column != SelectorColumn.Closed;
        /// <summary>지금 열에서 포커스된 행 (Modes 또는 Layers 번호).</summary>
        public int Focus { get; private set; }
        /// <summary>모드 열에서 고른 모드 (레이어 열 동안).</summary>
        public FlightMode PendingMode { get; private set; }
        /// <summary>열 때의 실제 모드 · 레이어 (UI의 '적용 중' 표시).</summary>
        public FlightMode ActiveMode { get; private set; }
        public AssistLayer ActiveLayer { get; private set; }
        public int ItemCount => Column == SelectorColumn.Layer ? Layers.Length : Modes.Length;
        /// <summary>모드 열에서 포커스(또는 레이어 열이면 고른) 모드 — 레이어 열 미리보기용.</summary>
        public FlightMode PreviewMode => Column == SelectorColumn.Layer ? PendingMode : Modes[Mathf.Clamp(Focus, 0, Modes.Length - 1)];

        Vector2Int held;
        float repeatLeft;
        bool ignoreUntilRelease;

        public static int RowOf(FlightMode m) => Mathf.Max(System.Array.IndexOf(Modes, m), 0);
        public static int RowOf(AssistLayer l) => Mathf.Max(System.Array.IndexOf(Layers, l), 0);

        public void Open(FlightMode currentMode, AssistLayer currentLayer)
        {
            ActiveMode = currentMode;
            ActiveLayer = currentLayer;
            Column = SelectorColumn.Mode;
            Focus = RowOf(currentMode);
            held = Vector2Int.zero;
            repeatLeft = 0f;
            ignoreUntilRelease = true;
        }

        public void Close()
        {
            Column = SelectorColumn.Closed;
            held = Vector2Int.zero;
        }

        /// <summary>햇 한 프레임 (값 -1..1). 결과에 적용할 모드 · 레이어 / 닫힘이 담김.</summary>
        public SelectorResult Step(Vector2 hat, float dt)
        {
            var r = new SelectorResult();
            if (!IsOpen) return r;
            Vector2Int dir = Quantize(hat);
            if (ignoreUntilRelease)
            {
                if (dir != Vector2Int.zero) { held = dir; return r; }
                ignoreUntilRelease = false;
            }
            bool edge = dir != held;
            held = dir;
            if (dir == Vector2Int.zero) return r;

            if (dir.y != 0)
            {
                // ▲ = 위 행(-1), ▼ = 아래 행(+1): 누르는 순간 + 반복
                int delta = dir.y > 0 ? -1 : 1;
                if (edge)
                {
                    Move(delta);
                    repeatLeft = repeatInterval;
                }
                else
                {
                    repeatLeft -= dt;
                    while (repeatLeft <= 0f)
                    {
                        Move(delta);
                        repeatLeft += Mathf.Max(repeatInterval, 0.01f);
                    }
                }
                return r;
            }
            if (!edge) return r;   // ◀▶: 누르는 순간 1번만
            return dir.x > 0 ? Right() : Left();
        }

        /// <summary>▲ = 위(-1), ▼ = 아래(+1). 수직 목록이라 끝에서 순환하지 않고 멈춤.</summary>
        public void Move(int delta)
        {
            if (!IsOpen) return;
            Focus = Mathf.Clamp(Focus + delta, 0, ItemCount - 1);
        }

        public SelectorResult Right()
        {
            var r = new SelectorResult();
            if (Column == SelectorColumn.Mode)
            {
                PendingMode = Modes[Focus];
                if (!HasLayers(PendingMode))
                {
                    // Barebone: AI 레이어 없음 → 모드만 바로 적용 (조종사가 고른 레이어는 그대로 기억)
                    r.mode = PendingMode;
                    r.closed = true;
                    Close();
                    return r;
                }
                Column = SelectorColumn.Layer;
                Focus = RowOf(ActiveLayer);
                return r;
            }
            if (Column == SelectorColumn.Layer)
            {
                r.mode = PendingMode;
                r.layer = Layers[Focus];
                r.closed = true;
                Close();
            }
            return r;
        }

        public SelectorResult Left()
        {
            var r = new SelectorResult();
            if (Column == SelectorColumn.Layer)
            {
                Column = SelectorColumn.Mode;
                Focus = RowOf(PendingMode);
                return r;
            }
            if (Column == SelectorColumn.Mode)
            {
                r.closed = true;   // 취소
                Close();
            }
            return r;
        }

        Vector2Int Quantize(Vector2 v)
        {
            if (v.magnitude < threshold) return Vector2Int.zero;
            return Mathf.Abs(v.x) > Mathf.Abs(v.y)
                ? new Vector2Int(v.x > 0f ? 1 : -1, 0)
                : new Vector2Int(0, v.y > 0f ? 1 : -1);
        }
    }
}
