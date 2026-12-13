using DeltaAux.Flight;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>
    /// 지금 AI가 조종에 개입 중인지 (Godot player._ai_override_text). HUD SYS · 효과음 ai_override가 같은 판정을 쓴다.
    ///   EVADE 방향 = AI 회피 부스트 / 회피 오버라이드,  AVOID 거리 = 충돌 방지,  ASSIST % = 일반 보조
    /// </summary>
    public static class AiOverrideStatus
    {
        /// <summary>개입 내용 ("" = 개입 없음).</summary>
        public static string Text(ShipFlight ship, TacticalAssistBridge bridge)
        {
            if (ship != null && ship.IsAiBoosting) return "EVADE " + DirName(ship.AiBoostDirection);
            if (bridge == null) return "";
            if (bridge.IsEvading) return bridge.TaskLabel.ToUpperInvariant().Replace("_", " ");
            if (bridge.AvoidDanger > 0.3f) return $"AVOID {bridge.AvoidDistance:0}m";
            if (bridge.EffectiveAuthority > 0.05f) return $"ASSIST {Mathf.RoundToInt(bridge.EffectiveAuthority * 100f)}%";
            return "";
        }

        /// <summary>기체 로컬 방향 → 이름 (가장 큰 축, +Z = 전방).</summary>
        public static string DirName(Vector3 d)
        {
            var a = new Vector3(Mathf.Abs(d.x), Mathf.Abs(d.y), Mathf.Abs(d.z));
            if (a.x >= a.y && a.x >= a.z) return d.x > 0f ? "RIGHT" : "LEFT";
            if (a.y >= a.z) return d.y > 0f ? "UP" : "DOWN";
            return d.z > 0f ? "FORWARD" : "BACK";
        }
    }
}
