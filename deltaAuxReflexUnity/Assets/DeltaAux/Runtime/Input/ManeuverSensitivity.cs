using System;
using UnityEngine;

namespace DeltaAux.Input
{
    /// <summary>
    /// Maneuver (rotation) sensitivity — multiplier applied to pilot rotation input (pitch · yaw · roll). Shared by all devices (mouse · HOTAS · VR).
    ///   final axis = clamp(input × overall × per-axis, -1, 1) → the FBW turns it into a max rotation rate.
    ///   · below 1: the same input turns slower (full deflection gives max rate × multiplier) — precise aiming
    ///   · above 1: a small push turns fast (reaches max rate sooner; the cap stays the ship's)
    /// Not applied to AI input (pilot input only).
    /// </summary>
    [Serializable]
    public struct ManeuverSensitivity : IEquatable<ManeuverSensitivity>
    {
        public const float Min = 0.25f, Max = 2f;
        public const string PrefKey = "DeltaAux.ManeuverSensitivity";

        [Tooltip("Overall multiplier (multiplied with the per-axis multipliers)")]
        [Range(Min, Max)] public float overall;
        [Range(Min, Max)] public float pitch;
        [Range(Min, Max)] public float yaw;
        [Range(Min, Max)] public float roll;

        public static ManeuverSensitivity Default => new ManeuverSensitivity { overall = 1f, pitch = 1f, yaw = 1f, roll = 1f };

        static float C(float v) => float.IsNaN(v) || v <= 0f ? 1f : Mathf.Clamp(v, Min, Max);

        /// <summary>Value with out-of-range · 0 (pre-serialization default) · NaN fixed.</summary>
        public ManeuverSensitivity Clamped() => new ManeuverSensitivity { overall = C(overall), pitch = C(pitch), yaw = C(yaw), roll = C(roll) };

        /// <summary>Final (pitch, yaw, roll) multipliers.</summary>
        public Vector3 Gain
        {
            get
            {
                var s = Clamped();
                return new Vector3(s.pitch, s.yaw, s.roll) * s.overall;
            }
        }

        /// <summary>Applies sensitivity to the rotation axes of a pilot command (clamped to -1..1). Translation · buttons unchanged.</summary>
        public void Apply(ref PilotCommand c)
        {
            Vector3 g = Gain;
            c.pitch = Mathf.Clamp(c.pitch * g.x, -1f, 1f);
            c.yaw = Mathf.Clamp(c.yaw * g.y, -1f, 1f);
            c.roll = Mathf.Clamp(c.roll * g.z, -1f, 1f);
        }

        // ── Storage (PlayerPrefs, JSON) ──
        public static bool TryLoad(out ManeuverSensitivity s)
        {
            s = Default;
            string json = PlayerPrefsSafe.GetString(PrefKey);
            if (string.IsNullOrEmpty(json)) return false;
            try
            {
                s = JsonUtility.FromJson<ManeuverSensitivity>(json).Clamped();
                return true;
            }
            catch
            {
                s = Default;
                return false;
            }
        }

        public void Save() => PlayerPrefsSafe.SetString(PrefKey, JsonUtility.ToJson(Clamped()));

        public static void DeleteSaved() => PlayerPrefsSafe.Delete(PrefKey);

        public bool Equals(ManeuverSensitivity o) =>
            Mathf.Approximately(overall, o.overall) && Mathf.Approximately(pitch, o.pitch) &&
            Mathf.Approximately(yaw, o.yaw) && Mathf.Approximately(roll, o.roll);

        public override bool Equals(object obj) => obj is ManeuverSensitivity o && Equals(o);
        public override int GetHashCode() => (overall, pitch, yaw, roll).GetHashCode();
        public override string ToString() => $"x{overall:0.00} (P {pitch:0.00} · Y {yaw:0.00} · R {roll:0.00})";
    }
}
