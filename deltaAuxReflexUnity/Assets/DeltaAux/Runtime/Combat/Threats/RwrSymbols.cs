using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// RWR 기호 규칙 (TacticalHud · CockpitPanels · HoloTacticalMap 공용).
    ///   레이더 위협원은 그 레이더가 나를 탐지했을 때만 (Detects: 송신 중이고 탐색 접촉에 내가 있거나 나를 락온) — 거리 안이라는 것만으로는 모름.
    ///   AAA — 자주 대공포 사격 통제 레이더가 나를 탐지 (탐색 = 접촉, 락온 = 나를 STT). 광학 모드면 침묵 → 표시 없음.
    ///   IR  — MANPADS 적외선 미사일: 발사 전 무경보, 모터 연소 중 IRST(RWR 통합)가 화염을 잡은 동안만 (ThreatManager.Detects).
    ///   M   — 그 밖의 나를 노리는 미사일 (기존과 같음).
    ///   MANPADS 사수 자체는 패시브라 RWR에 나오지 않음.
    /// </summary>
    public static class RwrSymbols
    {
        public const string Aaa = "AAA", Ir = "IR", Missile = "M";

        /// <summary>그 레이더가 지금 나를 탐지 중 (송신 중이고 탐색 접촉 목록에 있거나 나를 락온).</summary>
        public static bool Detects(RadarSensor r, Targetable self)
        {
            if (r == null || self == null || !r.Emitting) return false;
            if (r.IsLocking(self)) return true;
            var c = r.Contacts;
            for (int i = 0; i < c.Count; i++) if (c[i] == self) return true;
            return false;
        }

        /// <summary>RWR에 절대 안 나오는 패시브 위협원 (MANPADS 사수).</summary>
        public static bool IsPassive(Targetable t) => t != null && t.GetComponent<ManpadsSite>() != null;

        /// <summary>
        /// t가 대공포면 true — show = 그 레이더가 나를 탐지(접촉 · 락온), locked = 나를 락온.
        /// 대공포가 아니면 false (호출자는 기존 규칙으로).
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

        /// <summary>나를 노리는 미사일의 기호.</summary>
        public static string MissileLabel(MissileBase m) => m != null && m.Category == ThreatCategory.MANPADS_IR ? Ir : Missile;

        /// <summary>
        /// 나를 노리는 미사일을 RWR에 그릴지 — MANPADS는 센서(IRST · MAWS)에 잡힌 동안만.
        /// 그 밖의 미사일은 예전처럼 항상 (ThreatManager가 없거나 센서 모사를 끄면 전부).
        /// </summary>
        public static bool MissileShown(MissileBase m, ThreatManager tm)
        {
            if (m == null) return false;
            if (m.Category != ThreatCategory.MANPADS_IR || tm == null || !tm.simulateSensors) return true;
            return tm.Detects(m);
        }
    }
}
