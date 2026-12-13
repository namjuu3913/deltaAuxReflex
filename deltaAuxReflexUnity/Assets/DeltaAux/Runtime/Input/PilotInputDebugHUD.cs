using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.Input
{
    /// <summary>
    /// 입력 확인용 화면 표시 (데스크톱 창에만 보임, VR 헤드셋 안에는 안 보임).
    ///   F8  표시 켜기/끄기
    ///   F9  HOTAS 좌우 식별 시작 → 오른손 스틱 트리거를 당기면 확정
    ///   F10 연결된 조이스틱의 모든 컨트롤 이름을 Console에 출력
    /// 원 안의 점 = 회전(오른손) / 이동(왼손) 입력, 막대 = roll · heave.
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
                Debug.Log("[HOTAS] 오른손 스틱의 트리거를 당겨 주세요.");
            }
            if (KeyBindings.Pressed(KeyBindings.HotasDump))
                Debug.Log("[HOTAS] 조이스틱 컨트롤 목록\n" + HotasDuoSource.DescribeDevices());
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
                if (h.Identifying) Line(ref y, "  <color=yellow>HOTAS: 오른손 스틱 트리거를 당기세요</color>");
                if (h.Right == null) Line(ref y, "  <color=#ffcc44>HOTAS: 조이스틱 없음 (F10 = 장치 목록)</color>");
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
            Line(ref y, "<size=11>F8 표시 · F9 HOTAS 좌우 식별 · F10 조이스틱 컨트롤 목록</size>");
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
