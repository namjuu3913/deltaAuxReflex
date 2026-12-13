using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>
    /// Whether the AI is currently intervening in control (Godot player._ai_override_text). HUD SYS and the ai_override sound use the same check.
    ///   EVADE direction = AI evade boost / evade override,  AVOID distance = collision avoidance,  ASSIST % = general assist
    /// </summary>
    public static class AiOverrideStatus
    {
        /// <summary>What is being done ("" = no intervention).</summary>
        public static string Text(ShipFlight ship, TacticalAssistBridge bridge)
        {
            if (ship != null && ship.IsAiBoosting) return "EVADE " + DirName(ship.AiBoostDirection);
            if (bridge == null) return "";
            if (bridge.IsEvading) return bridge.TaskLabel.ToUpperInvariant().Replace("_", " ");
            if (bridge.AvoidDanger > 0.3f) return $"AVOID {bridge.AvoidDistance:0}m";
            if (bridge.EffectiveAuthority > 0.05f) return $"ASSIST {Mathf.RoundToInt(bridge.EffectiveAuthority * 100f)}%";
            return "";
        }

        /// <summary>Hull-local direction → name (largest axis, +Z = forward).</summary>
        public static string DirName(Vector3 d)
        {
            var a = new Vector3(Mathf.Abs(d.x), Mathf.Abs(d.y), Mathf.Abs(d.z));
            if (a.x >= a.y && a.x >= a.z) return d.x > 0f ? "RIGHT" : "LEFT";
            if (a.y >= a.z) return d.y > 0f ? "UP" : "DOWN";
            return d.z > 0f ? "FORWARD" : "BACK";
        }
    }
}
