using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    public enum Faction { Player, Enemy }

    public enum ContactKind { Player, Bot, Launcher, Missile }

    /// <summary>Something that can take damage (ships · enemies).</summary>
    public interface IDamageable
    {
        Faction Faction { get; }
        bool IsAlive { get; }
        /// <param name="source">"bullet" · "rifle" · "missile" · "sword" · "impact"</param>
        void TakeDamage(float amount, string source);
    }

    /// <summary>Something that can be intercepted (missiles).</summary>
    public interface IShootDown
    {
        void ShootDown();
    }

    /// <summary>
    /// Physics layers (same role as the Godot collision layer convention). Looked up by name, so Project Settings → Tags and Layers
    /// must contain the same names — the menu DeltaAux → Build Flight Test Scene creates them.
    ///   World debris · terrain / Player ship / Enemy enemy craft / PlayerProjectile (reserved) / EnemyProjectile enemy missiles (trigger)
    /// Rounds and missiles hit via raycasts over each step's travel instead of physics collisions (no high-speed tunneling).
    /// </summary>
    public static class CombatLayers
    {
        public const string World = "World", Player = "Player", Enemy = "Enemy",
            PlayerProjectile = "PlayerProjectile", EnemyProjectile = "EnemyProjectile";

        public static int Layer(string name)
        {
            int l = LayerMask.NameToLayer(name);
            return l < 0 ? 0 : l;   // Default if the layer is missing (warned in CheckLayers)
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

        /// <summary>What player rounds · missiles hit: debris + enemy craft.</summary>
        public static int PlayerShotMask => Mask(World, Enemy);
        /// <summary>What enemy missiles hit: debris + player.</summary>
        public static int EnemyShotMask => Mask(World, Player);
        /// <summary>Line-of-sight (occlusion) checks · lock rays: debris + enemies + enemy missiles (including triggers).</summary>
        public static int SightMask => Mask(World, Enemy, EnemyProjectile);

        static bool warned;

        public static void CheckLayers()
        {
            if (warned) return;
            foreach (var n in new[] { World, Player, Enemy, PlayerProjectile, EnemyProjectile })
                if (LayerMask.NameToLayer(n) < 0)
                {
                    warned = true;
                    Debug.LogWarning($"[Combat] Layer '{n}' missing — run the menu DeltaAux → Build Flight Test Scene to create it.");
                    return;
                }
        }
    }

    /// <summary>One tactical log line (the Godot HUD console _hud_log slot). Subscribed by the HUD · session log.</summary>
    public static class CombatLog
    {
        public static event Action<string> Message;

        public static void Post(string text)
        {
            Message?.Invoke(text);
        }
    }

    /// <summary>Ballistics.</summary>
    public static class Ballistics
    {
        /// <summary>
        /// Smallest positive solution of |r + v·t| = s·t (r: muzzle→enemy, v: enemy-projectile relative velocity, s: projectile speed). -1 if none.
        /// Same formula as Godot player.gd _solve_intercept_time.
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

        /// <summary>Closest distance during this step in relative motion (a: starting relative position, ab: relative movement this step). t = 0..1.</summary>
        public static float ClosestApproach(Vector3 a, Vector3 ab, out float t)
        {
            float lenSq = ab.sqrMagnitude;
            t = lenSq < 1e-6f ? 0f : Mathf.Clamp01(-Vector3.Dot(a, ab) / lenSq);
            return (a + ab * t).magnitude;
        }
    }
}
