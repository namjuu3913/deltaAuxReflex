using DeltaAux.Input;
using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// Flight status display (desktop window only, temporary — the real HUD is a separate VR world-space HUD).
    /// Top right: speed · top speed · FBW state · boost · Bio state. Screen center: aim cross.
    /// Hidden with Tab (debug toggle).
    /// </summary>
    [RequireComponent(typeof(ShipFlight))]
    public sealed class ShipFlightDebugHUD : MonoBehaviour
    {
        public bool visible = true;

        ShipFlight ship;
        PilotInput input;
        GUIStyle label, big;

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            input = GetComponent<PilotInput>();
        }

        void Update()
        {
            if (input != null && input.Current.toggleDebug) visible = !visible;
        }

        void OnGUI()
        {
            if (!visible || ship == null || ship.Body == null) return;
            label ??= new GUIStyle(GUI.skin.label) { fontSize = 14, richText = true, alignment = TextAnchor.UpperRight };
            big ??= new GUIStyle(label) { fontSize = 26, fontStyle = FontStyle.Bold };

            float w = 300f, x = Screen.width - w - 14f, y = 10f;
            GUI.Label(new Rect(x, y, w, 34), $"{ship.Speed:0} m/s", big);
            y += 34;
            string lim = Mathf.Approximately(ship.EffectiveSpeedLimit, ship.SpeedLimit)
                ? $"{ship.SpeedLimit:0}"
                : $"{ship.SpeedLimit:0} → {ship.EffectiveSpeedLimit:0}";
            Line(ref x, ref y, w, $"LIMIT {lim} m/s");
            Line(ref x, ref y, w, $"FBW <b>{ship.FbwStatus}</b>");
            string bio = ship.Bio switch
            {
                BioState.Panic => "<color=#ff5544>PANIC</color>",
                BioState.Focus => "<color=#ffcc44>FOCUS</color>",
                _ => "CALM",
            };
            Line(ref x, ref y, w, $"BIO {bio}  thrust x{ship.Bio.ThrustMultiplier():0.0}");
            Line(ref x, ref y, w, ship.IsBoosting
                ? "<color=#77ddff>BOOST</color>"
                : $"boost {ship.BoostTimeLeft:0.0}s");

            // aim cross (screen center)
            float cx = Screen.width * 0.5f, cy = Screen.height * 0.5f;
            GUI.Box(new Rect(cx - 10, cy - 1, 20, 2), GUIContent.none);
            GUI.Box(new Rect(cx - 1, cy - 10, 2, 20), GUIContent.none);
        }

        void Line(ref float x, ref float y, float w, string text)
        {
            GUI.Label(new Rect(x, y, w, 20), text, label);
            y += 19f;
        }
    }
}
