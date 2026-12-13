using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// RWR symbol rules (shared by TacticalHud · CockpitPanels · HoloTacticalMap).
    ///   Radar emitters appear only when their radar has detected me (Detects: emitting and I am in its search contacts or it has me locked) — being in range alone is not known.
    ///   AAA — self-propelled AA gun fire-control radar detecting me (search = contact, lock = STT on me). Silent in optical mode → not shown.
    ///   IR  — MANPADS infrared missiles: no warning before launch; shown only while the IRST (RWR integrated) sees the motor plume during burn (ThreatManager.Detects).
    ///   M   — any other missile targeting me (unchanged).
    ///   MANPADS gunners themselves are passive and never appear on the RWR.
    /// </summary>
    public static class RwrSymbols
    {
        public const string Aaa = "AAA", Ir = "IR", Missile = "M";

        /// <summary>That radar is currently detecting me (emitting and I am in its search contacts, or it has me locked).</summary>
        public static bool Detects(RadarSensor r, Targetable self)
        {
            if (r == null || self == null || !r.Emitting) return false;
            if (r.IsLocking(self)) return true;
            var c = r.Contacts;
            for (int i = 0; i < c.Count; i++) if (c[i] == self) return true;
            return false;
        }

        /// <summary>Passive emitters that never appear on the RWR (MANPADS gunners).</summary>
        public static bool IsPassive(Targetable t) => t != null && t.GetComponent<ManpadsSite>() != null;

        /// <summary>
        /// True if t is an AA gun — show = its radar detects me (contact · lock), locked = it has me locked.
        /// False if it is not an AA gun (caller falls back to the old rules).
        /// </summary>
        public static bool TryAaa(Targetable t, Vector3 me, Targetable self, out bool show, out bool locked)
        {
            show = locked = false;
            var g = t != null ? t.GetComponent<SpaagSite>() : null;
            if (g == null) return false;
            var r = g.Radar;
            if (!g.IsAlive || r == null || !r.isActiveAndEnabled || !r.Emitting || g.Mode == SpaagMode.Optical) return true;
            locked = self != null && g.RadarLocking(self);
            show = locked || Detects(r, self);
            return true;
        }

        /// <summary>Symbol for a missile targeting me.</summary>
        public static string MissileLabel(MissileBase m) => m != null && m.Category == ThreatCategory.MANPADS_IR ? Ir : Missile;

        /// <summary>
        /// Whether to draw a missile targeting me on the RWR — MANPADS only while caught by sensors (IRST · MAWS).
        /// All other missiles always, as before (all of them if there is no ThreatManager or sensor simulation is off).
        /// </summary>
        public static bool MissileShown(MissileBase m, ThreatManager tm)
        {
            if (m == null) return false;
            if (m.Category != ThreatCategory.MANPADS_IR || tm == null || !tm.simulateSensors) return true;
            return tm.Detects(m);
        }
    }
}
