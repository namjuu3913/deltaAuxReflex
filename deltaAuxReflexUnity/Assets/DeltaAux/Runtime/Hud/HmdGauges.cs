using DeltaAux.Combat;
using UnityEngine;

namespace DeltaAux.Hud
{
    /// <summary>
    /// Small gauges beside the HMD (gaze reticle) — GazeReticleView (cockpit sphere) and TacticalHud (flat fallback) draw them with the same rules · sizes.
    ///   · left/right horizontal remaining bars: left = Vulcan firing margin (1 - heat), right = railgun ammo. Anchored at the reticle (inner) end → shrink inward as used,
    ///     color by remaining amount white → yellow → orange → red (overheat = blinking red, reloading = filling in amber)
    ///   · ground indicator: small ground arc + chevrons outside the reticle, rotating with true gravity (upward when inverted) — fades when the direction is ambiguous
    /// Sizes are multiples of the reticle radius R.
    /// </summary>
    public static class HmdGauges
    {
        public const float BarInner = 1.45f, BarOuter = 2.3f, BarThick = 0.1f;
        public const float DownRadius = 1.12f, ChevronInner = 1.2f, ChevronHalf = 0.08f;

        // ground indicator shape (multiples of radius r · shared by the HMD and the central HUD roll ring): ground arc + hatching + double chevron
        public const float GroundSpan = 34f, HatchLen = 0.07f, HatchSlant = 0.05f, ChevronGap = 0.09f;
        public static readonly Color GroundHatch = new Color(1f, 0.55f, 0.15f, 0.6f);

        public static readonly Color Track = new Color(1f, 1f, 1f, 0.14f), Ground = new Color(1f, 0.55f, 0.12f, 1f),
            Reload = new Color(1f, 0.82f, 0.25f, 0.85f), Overheat = new Color(1f, 0.2f, 0.2f, 0.95f);
        static readonly Color Full = new Color(0.9f, 0.97f, 1f, 0.85f), Half = new Color(1f, 0.85f, 0.25f, 0.9f),
            Low = new Color(1f, 0.55f, 0.2f, 0.95f), Empty = new Color(1f, 0.18f, 0.18f, 0.95f);

        /// <summary>Remaining 0..1 → color: full white → 50% yellow → 25% orange → 0 red (smooth in between).</summary>
        public static Color AmmoColor(float v)
        {
            v = Mathf.Clamp01(v);
            if (v >= 0.5f) return Color.Lerp(Half, Full, (v - 0.5f) / 0.5f);
            if (v >= 0.25f) return Color.Lerp(Low, Half, (v - 0.25f) / 0.25f);
            return Color.Lerp(Empty, Low, v / 0.25f);
        }

        /// <summary>Vulcan bar fill (during overheat = cooling progress) · color.</summary>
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

        /// <summary>Right bar fill (railgun magazine, or cannon loading if the cannon is selected) · color. While reloading = reload progress.</summary>
        public static float Rifle(ShipWeapons w, out Color col)
        {
            float v = RightBar(w, out bool loading);
            col = loading ? Reload : AmmoColor(v);
            return v;
        }

        /// <summary>Right bar value 0..1: cannon loading progress if the Cannon is selected (loaded = 1), otherwise the railgun magazine.</summary>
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
        /// Ground direction (screen angle °, relative to frame): world down projected onto the frame's right · up plane — 0 = down, + = counterclockwise
        /// (toward the right when the right wing drops). strength = display intensity (0 when the nose is vertical and the direction is ambiguous).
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
