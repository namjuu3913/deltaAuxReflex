using System;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>탐색기 · 유도 방식.</summary>
    public enum SeekerType
    {
        /// <summary>패시브 적외선 (열추적) — 레이더 경보 없음, 플레어 · 추력 감소에 기만.</summary>
        InfraRed,
        /// <summary>능동 레이더 (ARH) — 중간 유도는 발사 플랫폼 데이터링크, Pitbull 거리에서 자체 레이더.</summary>
        ActiveRadar,
        /// <summary>지령 유도 (대형 SAM) — 끝까지 지상 포대 레이더 추적에 의존. 포대가 놓치면 유도 상실.</summary>
        CommandGuided,
    }

    /// <summary>미사일 레이더 탐색기 설정 (RadarSensor에 복사).</summary>
    [Serializable]
    public sealed class SeekerRadarSettings
    {
        public float range = 12000f;
        [Range(1f, 90f)] public float halfAngleDeg = 30f;
        public float notchSpeed = 45f;
        public float clutterAgl = 150f;
        [Range(0.05f, 1f)] public float clutterRangeFactor = 0.35f;
        [Range(0f, 1f)] public float clutterHoldPerSecond = 0.5f;
        [Range(0f, 1f)] public float chaffSeduceChance = 0.55f;
        [Range(0f, 1f)] public float chaffResistance = 0f;

        public void ApplyTo(RadarSensor r)
        {
            r.maxRange = range;
            r.azimuthHalfDeg = r.elevationHalfDeg = halfAngleDeg;
            r.notchSpeed = notchSpeed;
            r.clutterAgl = clutterAgl;
            r.clutterRangeFactor = clutterRangeFactor;
            r.clutterHoldPerSecond = clutterHoldPerSecond;
            r.chaffSeduceChance = chaffSeduceChance;
            r.chaffResistance = chaffResistance;
        }
    }

    /// <summary>
    /// 미사일 성능 데이터 — MissileController 하나에 이것만 바꿔 IR 단거리 / ARH 중거리 / 대형 SAM을 만든다.
    /// 에셋: Assets/DeltaAux/Missiles/*.asset (메뉴 DeltaAux → Combat → Build Missile Assets).
    /// 코드 기본값: CreateIr() / CreateArh() / CreateHeavySam().
    ///
    /// 단위: 거리 m · 속도 m/s · 가속 m/s² · 시간 s · G = 9.81 m/s².
    /// 비행 모델: a = 추력 + 항력(−k·ρ·|v|·v) + 유도 가속(≤ 가용 G) + 중력, 기수는 속도 방향.
    ///   가용 G = maxG × min(1, (v / gReferenceSpeed)²) × ρ  — 활공으로 속도가 떨어지면 선회력도 급감 (에너지 고갈 회피).
    ///   선회 중에는 유도 항력(inducedDrag × 횡가속²/v)이 붙어 급선회할수록 빨리 느려짐.
    /// </summary>
    [CreateAssetMenu(menuName = "DeltaAux/Missile Data", fileName = "MissileData")]
    public sealed class MissileData : ScriptableObject
    {
        [Header("Identity")]
        public string displayName = "MSL";
        public SeekerType seeker = SeekerType.InfraRed;
        public ThreatCategory threatCategory = ThreatCategory.IR_Missile;

        [Header("Motor — Boost → Sustain → Coast")]
        [Tooltip("발사 레일 이탈 속도 (발사 플랫폼 속도에 더해짐)")]
        public float launchSpeed = 30f;
        public float boostTime = 2.5f;
        [Tooltip("부스트 추력 가속 (m/s²)")]
        public float boostAccel = 250f;
        public float sustainTime = 3f;
        public float sustainAccel = 40f;

        [Header("Aerodynamics")]
        [Tooltip("항력 계수 k (1/m) — 해면 기준 a = k·v²")]
        public float dragK = 0.00012f;
        [Tooltip("유도(선회) 항력 계수 — a_ind = inducedDrag · a_lat² / v")]
        public float inducedDrag = 0.004f;
        [Tooltip("공기 밀도 높이 척도 (m) — ρ = exp(−고도/값)")]
        public float densityScaleHeight = 8500f;
        public bool gravity = true;

        [Header("Maneuver")]
        [Tooltip("최대 선회 G (gReferenceSpeed 이상, 해면)")]
        public float maxG = 35f;
        [Tooltip("이 속도 이상에서 maxG 전부 — 아래로는 (v/값)²로 감소")]
        public float gReferenceSpeed = 600f;
        [Tooltip("이 속도(m/s) 아래로 떨어지면 조종 불능 → 자폭")]
        public float minSpeed = 150f;

        [Header("Guidance — Proportional Navigation")]
        [Tooltip("항법 상수 N (3~5)")]
        public float navConstant = 4f;
        [Tooltip("표적 가속도 보정 (APN)")]
        public bool augmented = true;
        [Tooltip("발사 후 유도 시작까지 (s) — 그 전엔 직진 (발사 플랫폼 이탈)")]
        public float guidanceDelay = 0.4f;
        [Tooltip("탐색기 짐벌 한계 반각 (°) — 표적이 이 밖이면 추적 상실")]
        [Range(5f, 90f)] public float seekerGimbalDeg = 45f;
        [Tooltip("추적을 잃은 뒤 다시 잡기를 시도하는 간격 (s)")]
        public float reacquireInterval = 0.3f;
        [Tooltip("추적을 잃은 뒤 마지막 추정 위치로 계속 날아가는 시간 (s), 넘으면 직진")]
        public float memoryTime = 2.5f;

        [Header("IR seeker")]
        [Tooltip("전방위 (앞에서도 열 추적) — 끄면 뒤쪽 rearAspectHalfDeg 안에서만")]
        public bool allAspect = true;
        [Range(10f, 180f)] public float rearAspectHalfDeg = 60f;
        [Tooltip("열 1(전투기 최대 추력)을 잡을 수 있는 거리 (m)")]
        public float irLockRange = 8000f;
        [Tooltip("플레어 전이 기본 확률 (플레어 하나당)")]
        [Range(0f, 1f)] public float flareSeduceChance = 0.65f;
        [Range(0f, 1f)] public float flareResistance = 0.2f;
        [Tooltip("플레어가 추적점에서 이 각도(°) 안에 있어야 시야에 함께 들어옴")]
        public float flareGateDeg = 8f;
        [Tooltip("플레어 확률 × (1 + 이 값 × 측면도) — 표적이 옆으로 기동(빔) 중일수록 플레어와 기체가 시야에서 갈라져 잘 속음. 0 = 끔")]
        [Range(0f, 2f)] public float flareSideAspectBonus = 0f;
        [Tooltip("플레어 확률 × (1 − 이 값 × 후방도) — 꼬리 쪽(배기구 정면)에서 쏘면 엔진 열이 압도해 잘 안 속음. 0 = 끔")]
        [Range(0f, 1f)] public float flareRearAspectPenalty = 0f;
        [Tooltip("플레어 확률 × (1 + 이 값 × (1 − 2·스로틀)) — 저추력이면 잘 속고 최대 추력이면 잘 안 속음. 0 = 끔")]
        [Range(0f, 1f)] public float flareThrottleWeight = 0f;

        [Header("Active radar seeker")]
        [Tooltip("표적까지 이 거리(m)에서 자체 레이더 작동 (Pitbull)")]
        public float pitbullDistance = 15000f;
        public SeekerRadarSettings radar = new SeekerRadarSettings();

        [Header("Warhead · Fuze")]
        public float damage = 60f;
        [Tooltip("근접신관 반경 (m) — 이 안에 들어온 뒤 멀어지기 시작하는 순간(CPA) 기폭")]
        public float proximityRadius = 8f;
        [Tooltip("근접 기폭 시 반경 끝에서의 피해 비율")]
        [Range(0f, 1f)] public float edgeDamageFraction = 0.4f;
        [Tooltip("신관 작동까지 (s) — 발사 직후 자기 기체 근처에서 터지지 않게")]
        public float fuzeArmTime = 0.6f;
        [Tooltip("최대 비행 시간 (s) → 자폭")]
        public float maxFlightTime = 60f;
        [Tooltip("표적을 이 시간(s) 동안 못 찾으면 자폭 (탐색기 · 데이터링크 추적 없음, 기억 유도 포함). 0 = 끔")]
        public float lostTargetSelfDestruct = 5f;
        [Tooltip("맵(지형 · 수면) 밖으로 나가면 자폭 — 씬에 지형이 있을 때만")]
        public bool destructOutsideMap = false;

        [Header("Look")]
        public float length = 3f, radius = 0.13f;
        public Color bodyColor = new Color(0.9f, 0.9f, 0.88f);
        public Color explosionColor = new Color(1f, 0.6f, 0.2f, 0.9f);
        public float explosionScale = 9f;
        [Tooltip("미사일 프리팹 (비우면 코드로 모양 · 후연을 만듦)")]
        public GameObject prefab;
        public ExhaustSettings exhaust = new ExhaustSettings();

        /// <summary>대략적인 최대 사거리 추정 (m, 등속 근사 — HUD · AI 참고용).</summary>
        public float NominalRange => launchSpeed * maxFlightTime * 0.25f
            + 0.5f * boostAccel * boostTime * boostTime + boostAccel * boostTime * (sustainTime + maxFlightTime * 0.3f);

        // ─────────────────────────────────────────────
        //  기본 3종 (값은 공개 자료 수준의 대략치를 게임 거리감에 맞춤)
        // ─────────────────────────────────────────────

        /// <summary>단거리 적외선 (AIM-9X급 대략치): 짧은 부스트, 높은 G, 전방위, 플레어 취약.</summary>
        public static MissileData CreateIr()
        {
            var d = CreateInstance<MissileData>();
            d.name = d.displayName = "IR-SRM";
            d.seeker = SeekerType.InfraRed;
            d.threatCategory = ThreatCategory.IR_Missile;
            d.launchSpeed = 25f; d.boostTime = 2.2f; d.boostAccel = 300f; d.sustainTime = 1.5f; d.sustainAccel = 60f;
            d.dragK = 0.00016f; d.inducedDrag = 0.0035f;
            d.maxG = 40f; d.gReferenceSpeed = 650f; d.minSpeed = 180f;
            d.navConstant = 4f; d.guidanceDelay = 0.25f; d.seekerGimbalDeg = 60f; d.memoryTime = 1.2f;
            d.allAspect = true; d.irLockRange = 9000f; d.flareSeduceChance = 0.65f; d.flareResistance = 0.25f;
            d.damage = 45f; d.proximityRadius = 6f; d.fuzeArmTime = 0.5f; d.maxFlightTime = 30f;
            d.length = 2.9f; d.radius = 0.065f;
            d.exhaust = ExhaustSettings.Short();
            return d;
        }

        /// <summary>중거리 능동 레이더 (AIM-120급 대략치): 긴 부스트 + 순항, 데이터링크 → Pitbull, 빔 · 지형 · 채프 취약.</summary>
        public static MissileData CreateArh()
        {
            var d = CreateInstance<MissileData>();
            d.name = d.displayName = "ARH-MRM";
            d.seeker = SeekerType.ActiveRadar;
            d.threatCategory = ThreatCategory.ARH_Missile;
            d.launchSpeed = 30f; d.boostTime = 3.5f; d.boostAccel = 230f; d.sustainTime = 5f; d.sustainAccel = 35f;
            d.dragK = 0.00009f; d.inducedDrag = 0.004f;
            d.maxG = 30f; d.gReferenceSpeed = 700f; d.minSpeed = 200f;
            d.navConstant = 3.5f; d.guidanceDelay = 0.5f; d.seekerGimbalDeg = 50f; d.memoryTime = 3f;
            d.pitbullDistance = 15000f;
            d.radar = new SeekerRadarSettings { range = 16000f, halfAngleDeg = 30f, notchSpeed = 45f, chaffSeduceChance = 0.55f };
            d.damage = 60f; d.proximityRadius = 10f; d.fuzeArmTime = 1f; d.maxFlightTime = 80f;
            d.length = 3.7f; d.radius = 0.09f;
            d.exhaust = ExhaustSettings.Medium();
            return d;
        }

        /// <summary>대형 지대공 (S-300급 대략치): 큰 부스트 · 초장거리 · 낮은 G · 큰 근접신관, 포대 지령 유도.</summary>
        public static MissileData CreateHeavySam()
        {
            var d = CreateInstance<MissileData>();
            d.name = d.displayName = "SAM-H";
            d.seeker = SeekerType.CommandGuided;
            d.threatCategory = ThreatCategory.SAM_Heavy;
            // 속도는 원래 값의 2/3: 추력 ×2/3 · 항력 계수 ×3/2 → 같은 시간 축에서 모든 속도가 정확히 2/3 (사거리도 약 2/3)
            d.launchSpeed = 26.7f; d.boostTime = 6f; d.boostAccel = 146.7f; d.sustainTime = 8f; d.sustainAccel = 20f;
            d.dragK = 0.00009f; d.inducedDrag = 0.0006f;   // 유도 항력 1/10 (15 G 선회 감속 ≈ 22 m/s², 이전 216)
            d.maxG = 15f; d.gReferenceSpeed = 600f; d.minSpeed = 167f;
            d.navConstant = 3f; d.guidanceDelay = 1.2f; d.seekerGimbalDeg = 60f; d.memoryTime = 2f;
            d.damage = 100f; d.proximityRadius = 30f; d.edgeDamageFraction = 0.35f; d.fuzeArmTime = 2f; d.maxFlightTime = 120f;
            d.destructOutsideMap = true;
            d.length = 7f; d.radius = 0.25f;
            d.bodyColor = new Color(0.75f, 0.78f, 0.72f);
            d.explosionScale = 18f;
            d.exhaust = ExhaustSettings.Heavy();
            return d;
        }

        /// <summary>
        /// 휴대용 적외선 대공 미사일 (MANPADS — Igla · Stinger급, 속도는 게임용으로 약 2/3): 아주 짧은 부스트지만 초기 가속이 커서 순식간에 최고 속도,
        /// 높은 G, 짧은 사거리. 짙은 흰 연기. 플레어 확률은 각도 · 스로틀에 따라 (꼬리 · 최대 추력 → 낮음, 측면 · 저추력 → 높음).
        /// </summary>
        public static MissileData CreateManpads()
        {
            var d = CreateInstance<MissileData>();
            d.name = d.displayName = "MANPADS";
            d.seeker = SeekerType.InfraRed;
            d.threatCategory = ThreatCategory.MANPADS_IR;
            // 최고 속도 ≈ 380 m/s (실물 마하 2급의 약 2/3 — 대형 SAM처럼 게임 거리감에 맞춤). 초기 가속은 IR-SRM보다 큼
            d.launchSpeed = 25f; d.boostTime = 0.9f; d.boostAccel = 320f; d.sustainTime = 1.8f; d.sustainAccel = 45f;
            d.dragK = 0.00022f; d.inducedDrag = 0.0045f;
            d.maxG = 32f; d.gReferenceSpeed = 400f; d.minSpeed = 160f;   // 느려진 만큼 기준 속도도 낮춰 높은 G 유지
            d.navConstant = 4f; d.guidanceDelay = 0.2f; d.seekerGimbalDeg = 40f; d.memoryTime = 0.8f;
            d.allAspect = true; d.irLockRange = 6000f;
            d.flareSeduceChance = 0.6f; d.flareResistance = 0.15f; d.flareGateDeg = 9f;
            d.flareSideAspectBonus = 0.8f; d.flareRearAspectPenalty = 0.6f; d.flareThrottleWeight = 0.5f;
            d.damage = 35f; d.proximityRadius = 5f; d.edgeDamageFraction = 0.4f; d.fuzeArmTime = 0.4f; d.maxFlightTime = 14f;
            d.lostTargetSelfDestruct = 3f;
            d.length = 1.6f; d.radius = 0.04f;
            d.bodyColor = new Color(0.45f, 0.5f, 0.4f);
            d.explosionScale = 7f;
            d.exhaust = ExhaustSettings.Manpads();
            return d;
        }

        /// <summary>
        /// 플레어 하나에 속을 확률. ratio = 플레어 열 / (플레어 열 + 표적 열), throttle01 = 표적 스로틀,
        /// aspectDeg = 표적 꼬리 방향과 표적→미사일 방향 사이 각 (0 = 정후방, 90 = 측면, 180 = 정면).
        /// </summary>
        public float FlareChance(float ratio, float throttle01, float aspectDeg)
        {
            float a = Mathf.Clamp(aspectDeg, 0f, 180f) * Mathf.Deg2Rad;
            float side = Mathf.Sin(a), rear = Mathf.Max(Mathf.Cos(a), 0f);
            float mult = (1f + flareSideAspectBonus * side) * (1f - flareRearAspectPenalty * rear)
                       * (1f + flareThrottleWeight * (1f - 2f * Mathf.Clamp01(throttle01)));
            return Mathf.Clamp01(flareSeduceChance * (1f - flareResistance) * Mathf.Clamp01(ratio * 1.25f) * Mathf.Max(mult, 0f));
        }
    }

    /// <summary>후연 · 화염 연출 값.</summary>
    [Serializable]
    public sealed class ExhaustSettings
    {
        [Header("Smoke (월드 공간 파티클)")]
        [Tooltip("부스트: 1 m당 연기 입자 수")]
        public float boostSmokePerMeter = 0.12f;
        public float sustainSmokePerMeter = 0.04f;
        public float boostSmokeSize = 2.2f, sustainSmokeSize = 1.1f;
        [Tooltip("연기가 수명 동안 커지는 배율")]
        public float smokeGrowth = 5f;
        [Tooltip("연기 잔류 시간 (s)")]
        public float smokeLifetime = 14f;
        public Color boostSmokeColor = new Color(0.86f, 0.86f, 0.84f, 0.55f);
        public Color sustainSmokeColor = new Color(0.9f, 0.9f, 0.9f, 0.28f);
        [Tooltip("파티클 상한 (미사일 하나)")]
        public int maxParticles = 400;
        [Tooltip("화면에서 연기 입자의 최소 크기 (뷰포트 비율) — 원거리 시인성")]
        public float minScreenSize = 0.0025f;

        [Header("Trail (리본)")]
        public float trailWidth = 0.9f;
        public float trailTime = 12f;
        [Tooltip("거리 보정: 트레일 폭 ≥ 거리 × 이 값 (rad) — 20 km에서도 선으로 보이게")]
        public float trailMinAngularWidth = 0.0006f;
        public Color trailColor = new Color(0.95f, 0.95f, 0.95f, 0.35f);

        [Header("Plume (노즐 화염)")]
        public Color plumeColor = new Color(1f, 0.72f, 0.35f, 1f);
        public float boostPlumeSize = 2.4f, sustainPlumeSize = 1.2f;
        [Tooltip("화염의 최소 각크기 (rad) — 멀리서도 불빛 점으로")]
        public float plumeMinAngularSize = 0.0015f;
        public bool pointLight = true;
        public float lightRange = 60f, lightIntensity = 6f;

        [Header("Detach")]
        [Tooltip("기폭 후 연기 · 트레일이 남는 시간 (s)")]
        public float lingerTime = 16f;

        public static ExhaustSettings Short() => new ExhaustSettings
        {
            boostSmokePerMeter = 0.1f, sustainSmokePerMeter = 0.035f, boostSmokeSize = 1.6f, sustainSmokeSize = 0.8f,
            smokeLifetime = 10f, trailWidth = 0.6f, trailTime = 9f, boostPlumeSize = 1.8f, sustainPlumeSize = 0.9f,
            maxParticles = 300, lingerTime = 12f,
        };

        public static ExhaustSettings Medium() => new ExhaustSettings();

        /// <summary>MANPADS: 짧지만 짙은 흰 연기 (발사 지점이 눈에 잘 띔).</summary>
        public static ExhaustSettings Manpads() => new ExhaustSettings
        {
            boostSmokePerMeter = 0.3f, sustainSmokePerMeter = 0.14f, boostSmokeSize = 2.6f, sustainSmokeSize = 1.7f,
            smokeGrowth = 6f, smokeLifetime = 16f, trailWidth = 1.5f, trailTime = 14f,
            boostSmokeColor = new Color(0.97f, 0.97f, 0.96f, 0.85f), sustainSmokeColor = new Color(0.96f, 0.96f, 0.95f, 0.6f),
            trailColor = new Color(1f, 1f, 1f, 0.6f), boostPlumeSize = 1.6f, sustainPlumeSize = 0.8f,
            maxParticles = 500, lingerTime = 16f,
        };

        public static ExhaustSettings Heavy() => new ExhaustSettings
        {
            boostSmokePerMeter = 0.15f, sustainSmokePerMeter = 0.06f, boostSmokeSize = 4.5f, sustainSmokeSize = 2.2f,
            smokeGrowth = 6f, smokeLifetime = 20f, trailWidth = 2f, trailTime = 18f,
            boostSmokeColor = new Color(0.82f, 0.8f, 0.76f, 0.7f), boostPlumeSize = 5f, sustainPlumeSize = 2.4f,
            maxParticles = 600, lightRange = 120f, lightIntensity = 10f, lingerTime = 20f,
        };
    }
}
