using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// 외부 AI(전술 AI · NIL · 위협 판단)가 FBW 파이프라인에 개입하는 통로. FbwModeController가 구현.
    ///
    /// 주입한 값은 duration 동안 유지되고, 실제 반영 정도는 매 틱 현재 모드 × 레이어의 aiOverride 가중치로 정해진다
    /// (L1 · Barebone = 0 → 무시, Extreme L3 = 치명적 위협일 때만). 그래서 주입 중에 레이어가 바뀌어도 자연스럽게 따라감.
    /// 조종사 우선: 오버라이드 명령은 조종사가 조작 중인 축은 건드리지 않음 (회피 추력은 힘으로 더해지는 안전 채널).
    ///
    /// 축 규약: translate = (sway +오른쪽, heave +위, surge +전진), rotate = (pitch +기수 올림, yaw +우선회, roll +우롤), -1..1.
    /// </summary>
    public interface IFbwAiHook
    {
        /// <summary>지금 AI 오버라이드가 반영되는가 (가중치 0.5 이상).</summary>
        bool AllowsAiOverride { get; }

        /// <summary>
        /// 회피 추력: worldDir 방향으로 accel(m/s²)만큼 강제 가속. critical = 치명적 위협 근거
        /// (Extreme L3에서도 반영). 반환 = 지금 반영되는가.
        /// </summary>
        bool InjectAvoidance(Vector3 worldDir, float accel, float duration, bool critical = false, string source = "AI");

        /// <summary>추력 · 자세 명령 오버라이드 (authority 0..1 = 조종사 입력과 섞는 비율). 반환 = 지금 반영되는가.</summary>
        bool InjectOverride(Vector3 translate, Vector3 rotate, float authority, float duration, bool critical = false, string source = "AI");

        /// <summary>치명적 위협 플래그 (직격 · 충돌 직전). Extreme L3의 AI 순간 개입 근거.</summary>
        void ReportCriticalThreat(float duration, string reason);

        /// <summary>주입한 회피 · 오버라이드를 모두 취소.</summary>
        void ClearAiInjection();
    }
}
