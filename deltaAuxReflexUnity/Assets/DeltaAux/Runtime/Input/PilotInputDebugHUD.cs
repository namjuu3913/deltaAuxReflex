using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.Input
{
    /// <summary>
    /// On-screen input check (desktop window only, not visible inside the VR headset).
    ///   F8  toggle display
    ///   F9  start HOTAS left/right identification → confirmed by pulling the right-hand stick trigger
    ///   F10 print every control name of connected joysticks to the Console
    /// Dot in the circle = rotation (right hand) / translation (left hand) input, bars = roll · heave.
    /// </summary>
    [RequireComponent(typeof(PilotInput))]
    public sealed class PilotInputDebugHUD : MonoBehaviour
    {
        public bool visible = true;

        PilotInput input;
        string lastOneShot = "-";
        float lastOneShotTime = -10f;
        GUIStyle label;

        void Awake()
        {
            input = GetComponent<PilotInput>();
            input.CommandUpdated += OnCommand;
        }

        void OnDestroy()
        {
            if (input != null) input.CommandUpdated -= OnCommand;
        }

        void Update()
        {
            if (KeyBindings.Pressed(KeyBindings.InputDebug)) visible = !visible;
            if (KeyBindings.Pressed(KeyBindings.HotasIdentify) && input.Hotas != null)
            {
                input.Hotas.BeginIdentify();
                Debug.Log("[HOTAS] Pull the trigger on the right-hand stick.");
            }
            if (KeyBindings.Pressed(KeyBindings.HotasDump))
                Debug.Log("[HOTAS] Joystick control list\n" + HotasDuoSource.DescribeDevices());
        }

        void OnCommand(PilotCommand c)
        {
            string e = null;
            if (c.fireMissile) e = "FIRE MISSILE";
            else if (c.aiPriority) e = "AI PRIORITY";
            else if (c.reload) e = "RELOAD";
            else if (c.toggleDebug) e = "TOGGLE DEBUG";
            else if (c.weaponSelect != PilotWeapon.None) e = "WEAPON " + c.weaponSelect;
            else if (c.weaponCycle != 0) e = "WEAPON NEXT";
            else if (c.speedLimitStep != 0) e = "SPEED LIMIT " + (c.speedLimitStep > 0 ? "+" : "-");
            else if (c.bioMock != BioMock.None) e = "BIO " + c.bioMock;
            if (e != null)
            {
                lastOneShot = e;
                lastOneShotTime = Time.unscaledTime;
            }
        }

        void OnGUI()
        {
            if (!visible || input == null) return;
            label ??= new GUIStyle(GUI.skin.label) { fontSize = 13, richText = true };

            var c = input.Current;
            const float x0 = 12f, w = 520f;
            GUI.Box(new Rect(x0 - 6, 6, w + 12, 380), GUIContent.none);
            float y = 12f;

            Line(ref y, $"<b>PILOT INPUT</b>   active: <b>{input.ActiveSource}</b>   idle {input.SecondsSinceInput:0.0}s");
            foreach (var src in input.Sources)
                Line(ref y, $"  {(src.IsConnected ? "●" : "○")} {src.Name}");

            if (input.KeyboardMouse != null)
                Line(ref y, $"  cursor: {(input.KeyboardMouse.CursorCaptured ? "captured (flying)" : "free — click to fly")}");

            if (input.Hotas != null)
            {
                var h = input.Hotas;
                if (h.Identifying) Line(ref y, "  <color=yellow>HOTAS: pull the right-hand stick trigger</color>");
                if (h.Right == null) Line(ref y, "  <color=#ffcc44>HOTAS: no joystick (F10 = device list)</color>");
                if (h.Right != null)
                {
                    Line(ref y, $"  R stick #{h.Right.Device.deviceId}: {h.Right.Device.displayName}  btn {h.Right.PressedButtons()}");
                    Line(ref y, $"     {h.Right.RawAxes()}");
                }
                if (h.Left != null)
                {
                    Line(ref y, $"  L stick #{h.Left.Device.deviceId}: {h.Left.Device.displayName}  btn {h.Left.PressedButtons()}");
                    Line(ref y, $"     {h.Left.RawAxes()}");
                }
            }

            y += 4;
            float pad = 70f;
            Pad(new Rect(x0, y, pad, pad), new Vector2(c.yaw, c.pitch), "yaw/pitch");
            Pad(new Rect(x0 + pad + 16, y, pad, pad), new Vector2(c.sway, c.surge), "sway/surge");
            Bar(new Rect(x0 + 2 * (pad + 16), y + 10, 110, 14), c.roll, "roll");
            Bar(new Rect(x0 + 2 * (pad + 16), y + 40, 110, 14), c.heave, "heave");
            y += pad + 22;

            string held = (c.shoot ? "SHOOT " : "") + (c.lockOn ? "LOCK " : "") + (c.boost ? "BOOST " : "") + (c.gazeAim ? "GAZE " : "");
            Line(ref y, $"held: {(held.Length > 0 ? held : "-")}");
            if (c.hasSpeedLimitAxis) Line(ref y, $"throttle (speed limit): {c.speedLimitAxis:0.00}");
            bool fresh = Time.unscaledTime - lastOneShotTime < 1.5f;
            Line(ref y, $"last: {(fresh ? "<color=lime>" + lastOneShot + "</color>" : lastOneShot)}");
            Line(ref y, "<size=11>F8 display · F9 HOTAS left/right identify · F10 joystick control list</size>");
        }

        void Line(ref float y, string text)
        {
            GUI.Label(new Rect(12f, y, 600f, 20f), text, label);
            y += 18f;
        }

        void Pad(Rect r, Vector2 v, string name)
        {
            GUI.Box(r, GUIContent.none);
            var p = new Vector2(r.center.x + v.x * r.width * 0.5f, r.center.y - v.y * r.height * 0.5f);
            GUI.Box(new Rect(p.x - 4, p.y - 4, 8, 8), GUIContent.none);
            GUI.Label(new Rect(r.x, r.yMax, r.width + 20, 18), $"<size=10>{name}</size>", label);
        }

        void Bar(Rect r, float v, string name)
        {
            GUI.Box(r, GUIContent.none);
            float half = r.width * 0.5f;
            float len = Mathf.Abs(v) * half;
            var fill = v >= 0 ? new Rect(r.x + half, r.y + 2, len, r.height - 4) : new Rect(r.x + half - len, r.y + 2, len, r.height - 4);
            GUI.Box(fill, GUIContent.none);
            GUI.Label(new Rect(r.xMax + 6, r.y - 2, 60, 18), $"<size=10>{name} {v:+0.00;-0.00}</size>", label);
        }
    }
}
