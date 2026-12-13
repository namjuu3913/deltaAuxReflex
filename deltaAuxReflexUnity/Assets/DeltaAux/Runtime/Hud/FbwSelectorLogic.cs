using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.Hud
{
    /// <summary>Column of the FBW selector menu (closed / mode column / layer column).</summary>
    public enum SelectorColumn { Closed, Mode, Layer }

    /// <summary>Result of one selector menu step — mode · layer to apply (null = unchanged), whether the menu closed.</summary>
    public struct SelectorResult
    {
        public FlightMode? mode;
        public AssistLayer? layer;
        public bool closed;
        public bool Applies => mode.HasValue || layer.HasValue;
    }

    /// <summary>
    /// Vertical FBW selector menu state machine (separate from UI · input — testable). Top → bottom = safe · high assist → manual · high risk.
    ///   mode column : CRUISE · NORMAL · EXTREME · BAREBONE. Opens focused on the current mode.
    ///             ▲▼ one row (stops at the ends), ▶ select → layer column (BAREBONE has no layers, so it applies · closes immediately), ◀ cancel · close
    ///   layer column: L3 LLM+NIL · L2 LLM · L1 NONE. Enters focused on the current layer.
    ///             ▲▼ one row, ▶ confirm (applies mode + layer, then closes), ◀ back to the mode column without changes
    /// Hat input: ▲▼ one row on press + one row every repeatInterval (0.22 s) while held, ◀▶ once on press only.
    /// A hat already held when the menu opens must be released once first (the toggle button and the hat share the same thumb).
    /// </summary>
    public sealed class FbwSelectorLogic
    {
        /// <summary>Mode column (top → bottom).</summary>
        public static readonly FlightMode[] Modes = { FlightMode.Cruise, FlightMode.Normal, FlightMode.Extreme, FlightMode.Barebone };
        /// <summary>Layer column (top → bottom: high assist → manual).</summary>
        public static readonly AssistLayer[] Layers = { AssistLayer.L3_ActiveAI, AssistLayer.L2_Coop, AssistLayer.L1_Minimal };

        /// <summary>Whether this mode selects an AI layer (not Barebone, where AI is off).</summary>
        public static bool HasLayers(FlightMode m) => m != FlightMode.Barebone;

        public float repeatInterval = 0.22f;
        /// <summary>The hat must exceed this magnitude to count as a direction.</summary>
        public float threshold = 0.5f;

        public SelectorColumn Column { get; private set; } = SelectorColumn.Closed;
        public bool IsOpen => Column != SelectorColumn.Closed;
        /// <summary>Focused row in the current column (index into Modes or Layers).</summary>
        public int Focus { get; private set; }
        /// <summary>Mode picked in the mode column (while in the layer column).</summary>
        public FlightMode PendingMode { get; private set; }
        /// <summary>Actual mode · layer when opened (the UI's 'active' marker).</summary>
        public FlightMode ActiveMode { get; private set; }
        public AssistLayer ActiveLayer { get; private set; }
        public int ItemCount => Column == SelectorColumn.Layer ? Layers.Length : Modes.Length;
        /// <summary>Mode focused in the mode column (or picked, in the layer column) — for the layer column preview.</summary>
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

        /// <summary>One hat frame (values -1..1). The result holds the mode · layer to apply / whether it closed.</summary>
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
                // ▲ = row above (-1), ▼ = row below (+1): on press + repeat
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
            if (!edge) return r;   // ◀▶: once on press only
            return dir.x > 0 ? Right() : Left();
        }

        /// <summary>▲ = up (-1), ▼ = down (+1). A vertical list, so it stops at the ends instead of wrapping.</summary>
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
                    // Barebone: no AI layers → apply only the mode immediately (the pilot's chosen layer is still remembered)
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
                r.closed = true;   // cancel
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
