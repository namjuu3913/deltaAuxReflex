using System.Collections.Generic;
using DeltaAux.Combat;
using DeltaAux.Flight;
using DeltaAux.Hud;
using UnityEngine;

namespace DeltaAux.Network
{
    /// Connects Edge TACTICAL_ACTIONs to the real game systems and reports ACTION_RESULT back,
    /// so the radio only says "Fox" when a missile actually left the rail.
    ///
    /// launch_missile target_type -> candidates (radar-visible, inside missile lock range, line of sight):
    ///   enemy_missile : enemy missiles (ones homing on us first)
    ///   aircraft      : enemy bots
    ///   sam / ground  : enemy launchers (SAM sites)
    /// toggle_ciws -> ShipWeapons.SetCiws: the ship's own vulcan auto-engages incoming enemy missiles only
    ///   (priority is still passed through for logs but no longer changes targeting).
    /// configure_fbw -> FbwModeController.SetFlightMode / SetAssistLayer (layer 1..3 = L1..L3).
    /// set_tactical_map_layer -> TacticalHud.SetLayer on the all-around display (threat / radar / terrain / all).
    /// Pick order: the candidate nearest the gaze/nose line (within gazePickDeg), else not-yet-engaged
    /// before engaged, then nearest. One missile per command.
    [DisallowMultipleComponent]
    public class TacticalActionRouter : MonoBehaviour
    {
        [SerializeField] TacticalEdgeClient edge;
        [Tooltip("Player ship weapons. Empty = found at runtime.")]
        [SerializeField] ShipWeapons weapons;
        [Tooltip("A candidate within this angle of the gaze (or nose) line is preferred over the nearest one.")]
        [SerializeField] float gazePickDeg = 12f;

        ShipTargeting _targeting;
        readonly List<HomingMissile> _inFlight = new List<HomingMissile>();
        readonly List<Targetable> _candidates = new List<Targetable>();

        void Reset() => edge = GetComponent<TacticalEdgeClient>();

        void OnEnable()
        {
            if (edge == null) edge = GetComponent<TacticalEdgeClient>();
            if (edge != null)
            {
                edge.LaunchMissile += HandleLaunchMissile;
                edge.ToggleCIWS += HandleToggleCiws;
                edge.ConfigureFBW += HandleConfigureFbw;
                edge.SetTacticalMapLayer += HandleMapLayer;
            }
            else Debug.LogWarning("[TacticalRouter] TacticalEdgeClient not assigned");
        }

        void OnDisable()
        {
            if (edge != null)
            {
                edge.LaunchMissile -= HandleLaunchMissile;
                edge.ToggleCIWS -= HandleToggleCiws;
                edge.ConfigureFBW -= HandleConfigureFbw;
                edge.SetTacticalMapLayer -= HandleMapLayer;
            }
            if (weapons != null) weapons.MissileFired -= TrackMissile;
        }

        bool ResolveShip()
        {
            if (weapons == null)
            {
                weapons = FindAnyObjectByType<ShipWeapons>();
                if (weapons == null) return false;
            }
            if (_targeting == null)
            {
                _targeting = weapons.GetComponent<ShipTargeting>();
                weapons.MissileFired -= TrackMissile;
                weapons.MissileFired += TrackMissile;
            }
            return weapons.isActiveAndEnabled;
        }

        void TrackMissile(HomingMissile m)
        {
            if (m != null) _inFlight.Add(m);
        }

        // ------------------------------------------------------------------ configure_fbw

        void HandleConfigureFbw(string mode, int? layer)
        {
            var fbw = ResolveShip() ? weapons.GetComponentInParent<FbwModeController>() : null;
            if (fbw == null) fbw = FindAnyObjectByType<FbwModeController>();
            if (fbw == null || !fbw.isActiveAndEnabled)
            {
                Debug.LogWarning("[TacticalRouter] configure_fbw: FbwModeController not found/active");
                edge.ReportActionResult(false, "unavailable");
                return;
            }

            FlightMode? m = null;
            if (!string.IsNullOrEmpty(mode))
            {
                if (System.Enum.TryParse(mode, true, out FlightMode parsed)) m = parsed;
                else { edge.ReportActionResult(false, "invalid", mode); return; }
            }
            AssistLayer? l = null;
            if (layer.HasValue)
            {
                if (layer.Value < 1 || layer.Value > 3) { edge.ReportActionResult(false, "invalid", "layer " + layer.Value); return; }
                l = (AssistLayer)(layer.Value - 1);
            }
            if (m == null && l == null) { edge.ReportActionResult(false, "invalid"); return; }

            if (m.HasValue) fbw.SetFlightMode(m.Value);
            if (l.HasValue) fbw.SetAssistLayer(l.Value);
            string detail = $"{fbw.Mode} L{(int)fbw.BaseLayer + 1}";
            CombatLog.Post($"<color=#77ddff>FBW</color>  {detail}  (voice)");
            edge.ReportActionResult(true, null, detail);
        }

        // ------------------------------------------------------------------ set_tactical_map_layer

        void HandleMapLayer(string layer, bool enabled)
        {
            // layers appear on the all-around display (TacticalHud AR layer) — the spherical lap map always shows the close-range map + terrain
            ResolveShip();
            var hud = weapons != null ? weapons.GetComponent<TacticalHud>() : null;
            if (hud == null) hud = FindAnyObjectByType<TacticalHud>(FindObjectsInactive.Include);
            if (hud == null)
            {
                Debug.LogWarning("[TacticalRouter] set_tactical_map_layer: TacticalHud not found");
                edge.ReportActionResult(false, "unavailable");
                return;
            }
            if (layer == "all")
            {
                hud.SetLayer(TacticalHud.MapLayer.Threat, enabled);
                hud.SetLayer(TacticalHud.MapLayer.Radar, enabled);
                hud.SetLayer(TacticalHud.MapLayer.Terrain, enabled);
            }
            else if (TacticalHud.TryParseLayer(layer, out var l)) hud.SetLayer(l, enabled);
            else { edge.ReportActionResult(false, "invalid", layer); return; }

            CombatLog.Post($"<color=#77ddff>MAP</color>  {layer.ToUpperInvariant()} {(enabled ? "ON" : "OFF")}");
            Debug.Log($"[TacticalRouter] HUD layer {layer} -> {(enabled ? "on" : "off")}  " +
                      $"(threat {hud.showThreatLayer}, radar {hud.showRadarLayer}, terrain {hud.showTerrainLayer}, active {hud.isActiveAndEnabled})");
            edge.ReportActionResult(true, null, layer + (enabled ? " on" : " off"));
        }

        // ------------------------------------------------------------------ toggle_ciws

        void HandleToggleCiws(bool active, string priority)
        {
            if (!ResolveShip())
            {
                Debug.LogWarning("[TacticalRouter] toggle_ciws: player ship not found/active");
                edge.ReportActionResult(false, "unavailable");
                return;
            }
            var mode = priority == "missile" ? ShipWeapons.CiwsPriority.Missile
                : priority == "aircraft" ? ShipWeapons.CiwsPriority.Aircraft
                : ShipWeapons.CiwsPriority.Auto;
            weapons.SetCiws(active, mode);
            edge.ReportActionResult(true, null, active ? priority : "off");
        }

        // ------------------------------------------------------------------ launch_missile

        void HandleLaunchMissile(string targetType)
        {
            if (!ResolveShip())
            {
                Debug.LogWarning("[TacticalRouter] launch_missile: player ShipWeapons not found/active");
                edge.ReportActionResult(false, "unavailable");
                return;
            }

            var target = PickTarget(targetType);
            if (target == null)
            {
                CombatLog.Post($"<color=#ffcc44>VOICE MSL: NO TARGET</color>  ({targetType})");
                edge.ReportActionResult(false, "no_target", targetType);
                return;
            }

            var shot = weapons.FireMissileAt(target, out _);
            switch (shot)
            {
                case ShipWeapons.MissileShot.Fired:
                    edge.ReportActionResult(true, null, target.Designation);
                    break;
                case ShipWeapons.MissileShot.Empty:
                    edge.ReportActionResult(false, "empty");
                    break;
                case ShipWeapons.MissileShot.Reloading:
                    edge.ReportActionResult(false, "reloading");
                    break;
                default:
                    edge.ReportActionResult(false, "no_target", targetType);
                    break;
            }
        }

        Targetable PickTarget(string targetType)
        {
            _candidates.Clear();
            Vector3 self = weapons.transform.position;
            float range = _targeting != null ? _targeting.MissileRange : weapons.missileRange;

            IEnumerable<Targetable> pool = _targeting != null ? _targeting.MissileLockables() : Targetable.All;
            foreach (var t in pool)
            {
                if (!Targetable.Valid(t) || t.faction != Faction.Enemy) continue;
                if (!Matches(t, targetType)) continue;
                if (Vector3.Distance(self, t.Position) > range) continue;
                if (_candidates.Contains(t)) continue;
                _candidates.Add(t);
            }
            if (_candidates.Count == 0) return null;

            // 1) what the pilot is looking at (or pointing the nose at)
            if (_targeting != null)
            {
                Vector3 o = _targeting.PickOrigin, dir = _targeting.PickDir;
                Targetable best = null;
                float bestA = gazePickDeg;
                foreach (var t in _candidates)
                {
                    float a = Vector3.Angle(dir, t.Position - o);
                    if (a <= bestA) { bestA = a; best = t; }
                }
                if (best != null) return best;
            }

            // 2) not yet engaged, threats on us first, then nearest
            _inFlight.RemoveAll(m => m == null);
            Targetable pick = null;
            float pickScore = float.MaxValue;
            Transform me = weapons.transform;
            foreach (var t in _candidates)
            {
                float score = Vector3.Distance(self, t.Position);
                if (IsEngaged(t)) score += 1e6f;
                if (t.IsMissile && t.Missile != null && t.Missile.target != null && t.Missile.target.transform == me)
                    score -= 1e5f;   // homing on us
                if (score < pickScore) { pickScore = score; pick = t; }
            }
            return pick;
        }

        static bool Matches(Targetable t, string targetType)
        {
            switch (targetType)
            {
                case "enemy_missile": return t.IsMissile;
                case "aircraft": return t.kind == ContactKind.Bot;
                case "sam":
                case "ground": return t.kind == ContactKind.Launcher;
                default: return !t.IsMissile;
            }
        }

        bool IsEngaged(Targetable t)
        {
            foreach (var m in _inFlight)
                if (m != null && m.target == t) return true;
            return false;
        }
    }
}
