using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    public enum Faction { Player, Enemy }

    public enum ContactKind { Player, Bot, Launcher, Missile }

    /// <summary>피해를 받을 수 있는 것 (기체 · 적).</summary>
    public interface IDamageable
    {
        Faction Faction { get; }
        bool IsAlive { get; }
        /// <param name="source">"bullet" · "rifle" · "missile" · "sword" · "impact"</param>
        void TakeDamage(float amount, string source);
    }

    /// <summary>요격당할 수 있는 것 (미사일).</summary>
    public interface IShootDown
    {
        void ShootDown();
    }

    /// <summary>
    /// 물리 레이어 (Godot 충돌 레이어 규약과 같은 역할). 이름으로 찾으므로 Project Settings → Tags and Layers에
    /// 같은 이름이 있어야 한다 — 메뉴 DeltaAux → Build Flight Test Scene이 만들어 준다.
    ///   World 잔해·지형 / Player 기체 / Enemy 적 기체 / PlayerProjectile (예약) / EnemyProjectile 적 미사일(트리거)
    /// 탄과 미사일은 물리 충돌 대신 이동 구간 레이캐스트로 맞힌다 (고속 터널링 없음).
    /// </summary>
    public static class CombatLayers
    {
        public const string World = "World", Player = "Player", Enemy = "Enemy",
            PlayerProjectile = "PlayerProjectile", EnemyProjectile = "EnemyProjectile";

        public static int Layer(string name)
        {
            int l = LayerMask.NameToLayer(name);
            return l < 0 ? 0 : l;   // 레이어가 없으면 Default (경고는 CheckLayers에서)
        }

        public static int Mask(params string[] names)
        {
            int m = 0;
            foreach (var n in names)
            {
                int l = LayerMask.NameToLayer(n);
                if (l >= 0) m |= 1 << l;
            }
            return m == 0 ? ~0 : m;
        }

        /// <summary>플레이어 탄 · 미사일이 맞히는 것: 잔해 + 적 기체.</summary>
        public static int PlayerShotMask => Mask(World, Enemy);
        /// <summary>적 미사일이 맞히는 것: 잔해 + 플레이어.</summary>
        public static int EnemyShotMask => Mask(World, Player);
        /// <summary>시야(차폐) 확인 · 락온 레이: 잔해 + 적 + 적 미사일(트리거 포함).</summary>
        public static int SightMask => Mask(World, Enemy, EnemyProjectile);

        static bool warned;

        public static void CheckLayers()
        {
            if (warned) return;
            foreach (var n in new[] { World, Player, Enemy, PlayerProjectile, EnemyProjectile })
                if (LayerMask.NameToLayer(n) < 0)
                {
                    warned = true;
                    Debug.LogWarning($"[Combat] 레이어 '{n}' 없음 — 메뉴 DeltaAux → Build Flight Test Scene을 실행하면 만들어집니다.");
                    return;
                }
        }
    }

    /// <summary>전술 로그 한 줄 (Godot HUD 콘솔 _hud_log 자리). HUD · 세션 로그가 구독.</summary>
    public static class CombatLog
    {
        public static event Action<string> Message;

        public static void Post(string text)
        {
            Message?.Invoke(text);
        }
    }

    /// <summary>탄도 계산.</summary>
    public static class Ballistics
    {
        /// <summary>
        /// |r + v·t| = s·t 의 가장 작은 양의 해 (r: 총구→적, v: 적-발사체 상대속도, s: 탄속). 없으면 -1.
        /// Godot player.gd _solve_intercept_time과 같은 식.
        /// </summary>
        public static float InterceptTime(Vector3 r, Vector3 v, float s)
        {
            float a = Vector3.Dot(v, v) - s * s;
            float b = 2f * Vector3.Dot(r, v);
            float c = Vector3.Dot(r, r);
            if (Mathf.Abs(a) < 0.0001f) return b < 0f ? -c / b : -1f;
            float disc = b * b - 4f * a * c;
            if (disc < 0f) return -1f;
            float sq = Mathf.Sqrt(disc);
            float t1 = (-b - sq) / (2f * a), t2 = (-b + sq) / (2f * a);
            float tMin = Mathf.Min(t1, t2), tMax = Mathf.Max(t1, t2);
            if (tMin > 0f) return tMin;
            return tMax > 0f ? tMax : -1f;
        }

        /// <summary>상대 운동으로 본 이번 스텝 최근접 거리 (a: 시작 상대위치, ab: 이번 스텝 상대 이동). t = 0..1.</summary>
        public static float ClosestApproach(Vector3 a, Vector3 ab, out float t)
        {
            float lenSq = ab.sqrMagnitude;
            t = lenSq < 1e-6f ? 0f : Mathf.Clamp01(-Vector3.Dot(a, ab) / lenSq);
            return (a + ab * t).magnitude;
        }
    }
}
