using DeltaAux.Combat;
using UnityEngine;

namespace DeltaAux.Hud
{
    /// <summary>
    /// HMD(시선 조준선) 옆 소형 계기 — GazeReticleView(콕핏 구면)와 TacticalHud(평면 대체)가 같은 규칙 · 치수로 그림.
    ///   · 좌우 수평 잔량 바: 왼쪽 = 발칸 사격 여유(1 - 열), 오른쪽 = 레일건 잔탄. 조준선 쪽(안쪽) 끝 고정 → 쓸수록 안쪽으로 줄어듦,
    ///     색은 잔량에 따라 흰 → 노랑 → 주황 → 빨강 (과열 = 빨강 깜빡임, 장전 = 호박색으로 차오름)
    ///   · 지면 표시: 조준선 바깥 작은 땅 호 + 셰브론, 실제 중력 방향으로 돎 (뒤집히면 위로) — 방향이 애매하면 흐려짐
    /// 치수는 조준선 반경 R 배수.
    /// </summary>
    public static class HmdGauges
    {
        public const float BarInner = 1.45f, BarOuter = 2.3f, BarThick = 0.1f;
        public const float DownRadius = 1.12f, ChevronInner = 1.2f, ChevronHalf = 0.08f;

        // 지면 표시 모양 (반경 r 배수 · HMD와 중앙 HUD 롤 링이 같이 씀): 땅 호 + 빗금 + 이중 셰브론
        public const float GroundSpan = 34f, HatchLen = 0.07f, HatchSlant = 0.05f, ChevronGap = 0.09f;
        public static readonly Color GroundHatch = new Color(1f, 0.55f, 0.15f, 0.6f);

        public static readonly Color Track = new Color(1f, 1f, 1f, 0.14f), Ground = new Color(1f, 0.55f, 0.12f, 1f),
            Reload = new Color(1f, 0.82f, 0.25f, 0.85f), Overheat = new Color(1f, 0.2f, 0.2f, 0.95f);
        static readonly Color Full = new Color(0.9f, 0.97f, 1f, 0.85f), Half = new Color(1f, 0.85f, 0.25f, 0.9f),
            Low = new Color(1f, 0.55f, 0.2f, 0.95f), Empty = new Color(1f, 0.18f, 0.18f, 0.95f);

        /// <summary>남은 양 0..1 → 색: 가득 흰색 → 50% 노랑 → 25% 주황 → 0 빨강 (사이는 부드럽게).</summary>
        public static Color AmmoColor(float v)
        {
            v = Mathf.Clamp01(v);
            if (v >= 0.5f) return Color.Lerp(Half, Full, (v - 0.5f) / 0.5f);
            if (v >= 0.25f) return Color.Lerp(Low, Half, (v - 0.25f) / 0.25f);
            return Color.Lerp(Empty, Low, v / 0.25f);
        }

        /// <summary>발칸 바 채움 (과열 중 = 식는 진행) · 색.</summary>
        public static float Gun(ShipWeapons w, float time, out Color col)
        {
            if (w.GunOverheatLeft > 0f)
            {
                col = new Color(Overheat.r, Overheat.g, Overheat.b, Overheat.a * (0.35f + 0.65f * Mathf.Abs(Mathf.Sin(time * 6f))));
                return 1f - w.GunOverheatLeft / Mathf.Max(w.gunOverheatCooldown, 0.01f);
            }
            float v = 1f - w.GunHeat;
            col = AmmoColor(v);
            return v;
        }

        /// <summary>오른쪽 바 채움 (레일건 탄창, 포를 고르면 포 장전) · 색. 장전 중 = 장전 진행.</summary>
        public static float Rifle(ShipWeapons w, out Color col)
        {
            float v = RightBar(w, out bool loading);
            col = loading ? Reload : AmmoColor(v);
            return v;
        }

        /// <summary>오른쪽 바 값 0..1: 포(Cannon)를 골랐으면 포 장전 진행(장전 완료 = 1), 아니면 레일건 탄창.</summary>
        public static float RightBar(ShipWeapons w, out bool loading)
        {
            if (w.Current == Weapon.Cannon)
            {
                loading = w.CannonReloadLeft > 0f;
                return loading ? 1f - w.CannonReloadLeft / Mathf.Max(w.cannonReloadTime, 0.01f) : 1f;
            }
            loading = w.RifleReloadLeft > 0f;
            if (loading) return 1f - w.RifleReloadLeft / Mathf.Max(w.rifleReloadTime, 0.01f);
            return (float)w.RifleAmmo / Mathf.Max(w.rifleMagazineSize, 1);
        }

        /// <summary>
        /// 지면 방향 (화면 각도 °, frame 기준): 월드 아래를 frame 좌우 · 위 평면에 투영 — 0 = 아래, + = 반시계
        /// (오른 날개가 내려가면 오른쪽으로). strength = 표시 세기 (기수가 수직이라 방향이 애매하면 0).
        /// </summary>
        public static float DownAngle(Transform frame, out float strength)
        {
            Vector3 d = frame.InverseTransformDirection(Vector3.down);
            float m = new Vector2(d.x, d.y).magnitude;
            strength = Mathf.Clamp01((m - 0.1f) / 0.25f);
            return m < 1e-4f ? 0f : Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg + 90f;
        }
    }
}
