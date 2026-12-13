using DeltaAux.Combat;
using DeltaAux.Flight;
using DeltaAux.Input;
using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.AI
{
    /// <summary>
    /// Temporary AI · EEG status display + tactical log hookup (the HUD log part of Godot player.gd).
    ///   top right (below the flight display): NIL link · RTT, EEG link · state · basis, intervention layer summary, Layer 2 state, last evade decision
    ///   F6: toggle AI intervention (to compare with pilot-only flight)
    /// Hidden with Tab (debug toggle).
    /// </summary>
    public sealed class AIStatusHUD : MonoBehaviour
    {
        public bool visible = true;

        ShipFlight ship;
        PilotInput input;
        NilLink nil;
        BCIStateReceiver eeg;
        OverrideLayers layers;
        TacticalAssistBridge bridge;
        ThreatAdvisor advisor;
        GUIStyle label;

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            input = GetComponent<PilotInput>();
            nil = GetComponent<NilLink>();
            eeg = GetComponent<BCIStateReceiver>();
            layers = GetComponent<OverrideLayers>();
            bridge = GetComponent<TacticalAssistBridge>();
            advisor = GetComponent<ThreatAdvisor>();

            if (nil != null) nil.StatusChanged += on => CombatLog.Post($"<color=#77ddff>NIL LINK</color>  {(on ? "online" : "<color=#ffcc44>offline</color>")}");
            if (eeg != null)
            {
                eeg.LinkChanged += on => CombatLog.Post($"<color=#77ddff>EEG LINK</color>  {(on ? "online" : "<color=#ffcc44>lost</color>")}");
                eeg.OverrideChanged += (on, why) => { if (on) CombatLog.Post($"<color=#ff5544>EEG OVERRIDE BASIS</color>  {why}"); };
            }
            if (layers != null)
                layers.LayerEvent += (layer, on, why) => CombatLog.Post($"<color=#cc99ff>AI LAYER</color>  {layer} {(on ? "ON" : "off")}{(on && why != "" ? "  — " + why : "")}");
            if (advisor != null)
                advisor.BreakExecuted += b => CombatLog.Post(b.executed
                    ? $"<color=#ff5544>AI BREAK</color>  {b.dist:0}m  ({b.armedBy})"
                    : "<color=#888888>AI BREAK skipped</color>  pilot boosting");
            ship.AiOverrodePilot += basis => CombatLog.Post($"<color=#ff5544>AI OVERRIDE</color>  pilot boost overridden — {basis}");
        }

        void Update()
        {
            if (input != null && input.Current.toggleDebug) visible = !visible;
            if (DeltaAux.Input.KeyBindings.Pressed(DeltaAux.Input.KeyBindings.ToggleAi) && bridge != null)
            {
                bridge.aiEnabled = !bridge.aiEnabled;
                if (!bridge.aiEnabled) bridge.CancelAssist();
                CombatLog.Post($"<color=#cc99ff>AI</color>  intervention {(bridge.aiEnabled ? "ENABLED" : "DISABLED (pilot only)")}  (F6)");
            }
        }

        void OnGUI()
        {
            if (!visible) return;
            label ??= new GUIStyle(GUI.skin.label) { fontSize = 13, richText = true, alignment = TextAnchor.UpperRight };
            float w = 520f, x = Screen.width - w - 14f, y = 130f;
            if (nil != null)
                Line(ref y, x, w, nil.Online ? $"NIL <color=#77ff99>online</color>  rtt {nil.LastRttMs:0} ms" : "NIL <color=#ffcc44>offline</color>");
            if (eeg != null)
                Line(ref y, x, w, eeg.Online
                    ? $"EEG {eeg.Label}  panic {eeg.Panic:0.00}  load {eeg.Load:0.00}{(eeg.Calibrated ? "" : "  <color=#ffcc44>uncal</color>")}{(eeg.OverrideEligible ? "  <color=#ff5544>OVERRIDE</color>" : "")}"
                    : "EEG <color=#888888>no link</color>");
            if (layers != null) Line(ref y, x, w, $"basis: {layers.Describe()}");
            if (bridge != null)
            {
                string st = bridge.Status();
                Line(ref y, x, w, st != "" ? st : "AI standby  (F6 off)");
            }
            if (advisor != null && advisor.LastDecision != null)
            {
                var d = advisor.LastDecision;
                Line(ref y, x, w, $"evade p {d.evadeProb:0.00} / thr {d.threshold:0.00}  {(d.evade ? "<color=#ff5544>EVADE</color>" : "hold")}");
            }
        }

        void Line(ref float y, float x, float w, string text)
        {
            GUI.Label(new Rect(x, y, w, 20), text, label);
            y += 19f;
        }
    }
}
