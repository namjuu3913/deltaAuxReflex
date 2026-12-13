using System;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>위협 종류 (RWR 기호 · FBW 회피 규칙).</summary>
    /// <remarks>새 값은 끝에만 추가 (MissileData 에셋이 정수로 저장).</remarks>
    public enum ThreatCategory
    {
        RadarLock, ARH_Missile, IR_Missile, SAM_Heavy, CIWS_Fire,
        /// <summary>자주 대공포(SPAAG) 사격 통제 레이더 락온 · 레이더 조준 사격 — RWR "AAA".</summary>
        AAA_Radar,
        /// <summary>SPAAG 광학 조준 사격 — RWR 경보 없음. 근접 탄(예광탄 · 충격파)으로만 앎.</summary>
        AAA_Optical,
        /// <summary>휴대용 적외선 대공 미사일 (MANPADS) — 발사 전 경보 없음, 모터 연소 중 IRST가 화염을 잡음 → RWR "IR".</summary>
        MANPADS_IR,
    }

    /// <summary>권장 회피 기동.</summary>
    public enum EvasionManeuver
    {
        None,
        /// <summary>빔: 위협 시선에 수직 (도플러 노치 — 레이더 유도에 유효).</summary>
        Beam,
        /// <summary>드래그: 위협 반대로 달아나 미사일 에너지를 소진시킴 (활공 · 원거리).</summary>
        Drag,
        /// <summary>급선회: 충돌 직전 시선 수직으로 최대 기동.</summary>
        Break,
        /// <summary>지형 하강: 저고도 클러터 · 지형 마스킹 (대형 SAM · 레이더).</summary>
        Descend,
        /// <summary>사거리 밖으로 이탈 (CIWS).</summary>
        Extend,
        /// <summary>사선 측면 요동 (대공포): 탄 비행 시간마다 좌우로 위치를 바꿔 리드 예측을 깨뜨림.</summary>
        Jink,
    }

    /// <summary>탐지 경로.</summary>
    [Flags]
    public enum ThreatDetection
    {
        None = 0,
        /// <summary>레이더 경보 수신기 — 레이더 송신(락온 · ARH 탐색기 · 지령 유도 포대)을 감지.</summary>
        Rwr = 1,
        /// <summary>미사일 접근 경보 (자외선/적외선) — 모터가 타는 미사일, 또는 아주 가까운 미사일.</summary>
        Maws = 2,
        /// <summary>시뮬레이션 전지 시점 (센서 무시 옵션).</summary>
        Truth = 4,
        /// <summary>적외선 탐색 · 추적 (IRST, RWR에 통합) — 모터가 타는 미사일의 화염. 발사 전 적외선 조준은 못 잡음.</summary>
        Irst = 8,
        /// <summary>눈 · 콕핏 센서 — 근접 탄(예광탄 · 충격파). 레이더 없는 광학 사격을 아는 유일한 경로.</summary>
        Visual = 16,
    }

    /// <summary>
    /// 위협 하나 (ThreatManager가 매 물리 스텝 갱신). FBW 자동 회피 · AI 전술 판단(OpenDecider) · RWR/HUD가 읽는다.
    /// 방향 · 권장 회피는 기체 로컬 좌표 (+X 오른쪽, +Y 위, +Z 앞).
    /// </summary>
    [Serializable]
    public struct ThreatInfo
    {
        /// <summary>위협원 (미사일 · 레이더 · CIWS 포탑).</summary>
        public Transform ThreatSource;
        public ThreatCategory Category;
        /// <summary>기체 기준 위협 방향 (로컬, 단위 벡터).</summary>
        public Vector3 Direction;
        /// <summary>월드 기준 위협 방향 (단위 벡터).</summary>
        public Vector3 WorldDirection;
        public float Distance;
        /// <summary>접근 속도 (m/s, +는 가까워짐).</summary>
        public float ClosingSpeed;
        /// <summary>예상 충돌까지 (s). 접근 중이 아니면 +∞. 레이더 락온 · CIWS는 각각 발사 시 도달 추정.</summary>
        public float TimeToImpact;
        /// <summary>미사일 모터 연소 중 (false = 활공 — 에너지만 남음).</summary>
        public bool IsMotorBurning;
        /// <summary>권장 회피 방향 (로컬, 단위 벡터) — 빔이면 시선 수직 수평, 하강이면 아래 성분 포함.</summary>
        public Vector3 RecommendedEvasion;
        public EvasionManeuver RecommendedManeuver;
        /// <summary>지형 하강 권고 (저공으로 클러터 · 지형 마스킹).</summary>
        public bool RecommendTerrainDescent;
        /// <summary>미사일이 자체 레이더로 나를 추적 중 (ARH Pitbull) 또는 포대가 지령 유도 중.</summary>
        public bool IsActiveTerminal;
        public ThreatDetection DetectedBy;
        /// <summary>위협 미사일 (레이더 · CIWS면 null).</summary>
        public MissileBase Missile;
        /// <summary>위협 레이더 (미사일 · CIWS면 null).</summary>
        public RadarSensor Radar;
        /// <summary>처음 감지한 시각 (Time.time).</summary>
        public float FirstSeen;
        /// <summary>위협도 0..1 (TTI · 종류 · 연소 상태) — 정렬 기준.</summary>
        public float Urgency;

        public bool IsMissile => Missile != null;
        public bool IsRadarGuided => Category == ThreatCategory.ARH_Missile || Category == ThreatCategory.SAM_Heavy || Category == ThreatCategory.RadarLock;
        /// <summary>대공포 사격 (레이더 · 광학).</summary>
        public bool IsGunfire => Category == ThreatCategory.AAA_Radar || Category == ThreatCategory.AAA_Optical || Category == ThreatCategory.CIWS_Fire;
        /// <summary>적외선 유도 미사일 (플레어로 기만).</summary>
        public bool IsInfrared => Category == ThreatCategory.IR_Missile || Category == ThreatCategory.MANPADS_IR;

        public override string ToString() =>
            $"{Category} {(ThreatSource != null ? ThreatSource.name : "?")} d={Distance:0}m vc={ClosingSpeed:0} tti={(float.IsInfinity(TimeToImpact) ? "inf" : TimeToImpact.ToString("0.0"))}s " +
            $"{(IsMotorBurning ? "BURN" : "COAST")} -> {RecommendedManeuver}{(RecommendTerrainDescent ? "+DESC" : "")}";
    }
}
