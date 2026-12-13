using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// Layer 2 — AI 기동 보조 (Godot TacticalAssistBridge 자리). 아직 구현 없음, ShipFlight가 연결 지점만 가짐.
    /// 조종사 입력이 우선이고, 끄면 조종사 입력이 그대로 FBW로 간다.
    /// </summary>
    public interface IFlightAssist
    {
        /// <summary>조종사 입력(의미 기준 -1..1)을 받아 FBW로 보낼 명령을 돌려준다.</summary>
        void Blend(Vector3 pilotTranslate, Vector3 pilotRotate, float dt, out Vector3 translate, out Vector3 rotate);

        /// <summary>충돌 회피가 이 월드 방향 이동을 막고 있는가 — 부스트가 장애물로 돌진하지 않게.</summary>
        bool IsBlockingDirection(Vector3 worldDir);
    }
}
