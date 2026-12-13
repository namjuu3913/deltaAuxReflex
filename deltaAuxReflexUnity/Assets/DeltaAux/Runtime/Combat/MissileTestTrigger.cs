using System.Collections.Generic;
using System.Text;
using UnityEngine;
using DeltaAux.Input;

namespace DeltaAux.Combat
{
    /// <summary>
    /// Missile · threat test launches (one per scene). Toward the player:
    ///   7 = IR short range (irDistance, no datalink — heat-seeking immediately)
    ///   8 = ARH medium range (temporary launch platform at arhDistance + radar lock → datalink → Pitbull)
    ///   9 = large SAM (the nearest SamSite fires immediately; otherwise a temporary site on the ground at samDistance)
    ///   0 = remove all incoming test missiles
    ///   F4 = toggle on-screen threat list (ThreatManager)
    /// Player C = chaff, X = flares (CountermeasureDispenser).
    /// </summary>
    public sealed class MissileTestTrigger : MonoBehaviour
    {
        [Tooltip("Leave empty for code defaults")]
        public MissileData irMissile, arhMissile, samMissile;
        public float irDistance = 3500f;
        public float arhDistance = 25000f;
        public float samDistance = 20000f;
        [Tooltip("Launch bearing: random within this range (°) relative to the player's nose (0 = head-on)")]
        public float bearingSpreadDeg = 60f;
        [Tooltip("Temporary launch platform altitude (m relative to the player)")]
        public float platformAltitudeOffset = 500f;
        public bool showOverlay = true;

        readonly List<GameObject> temps = new List<GameObject>();
        string last = "";
        Targetable player;
        ThreatManager threats;

        MissileData Ir => irMissile != null ? irMissile : irMissile = MissileData.CreateIr();
        MissileData Arh => arhMissile != null ? arhMissile : arhMissile = MissileData.CreateArh();
        MissileData Sam => samMissile != null ? samMissile : samMissile = MissileData.CreateHeavySam();

        void Update()
        {
            if (KeyBindings.Pressed(KeyBindings.ThreatOverlay)) showOverlay = !showOverlay;
            if (KeyBindings.Pressed(KeyBindings.TestLaunchIr)) LaunchIr();
            if (KeyBindings.Pressed(KeyBindings.TestLaunchArh)) LaunchArh();
            if (KeyBindings.Pressed(KeyBindings.TestLaunchSam)) LaunchSam();
            if (KeyBindings.Pressed(KeyBindings.TestClear)) ClearAll();
        }

        Targetable Player
        {
            get
            {
                if (player != null && player.IsAlive) return player;
                foreach (var t in Targetable.All) if (t.kind == ContactKind.Player && t.IsAlive) { player = t; break; }
                if (player != null) threats = ThreatManager.Of(player);
                return player;
            }
        }

        Vector3 PointAround(float dist, float altOffset)
        {
            var p = Player;
            Vector3 fwd = p.transform.forward;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 1e-3f) fwd = Vector3.forward;
            float b = Random.Range(-bearingSpreadDeg, bearingSpreadDeg);
            Vector3 dir = Quaternion.Euler(0f, b, 0f) * fwd.normalized;
            return p.Position + dir * dist + Vector3.up * altOffset;
        }

        public MissileController LaunchIr()
        {
            var p = Player;
            if (p == null) return null;
            Vector3 pos = PointAround(irDistance, 0f);
            var m = MissileController.Launch(Ir, Faction.Enemy, pos, Quaternion.LookRotation(p.Position - pos), Vector3.zero, p);
            last = $"IR launched {irDistance / 1000f:0.0} km";
            CombatLog.Post($"<color=#ff4433>TEST LAUNCH</color>  {Ir.displayName}");
            return m;
        }

        public MissileController LaunchArh()
        {
            var p = Player;
            if (p == null) return null;
            Vector3 pos = PointAround(arhDistance, platformAltitudeOffset);
            var plat = new GameObject("Test ARH Platform");
            plat.transform.SetPositionAndRotation(pos, Quaternion.LookRotation(p.Position - pos));
            var radar = plat.AddComponent<RadarSensor>();
            radar.faction = Faction.Enemy;
            radar.maxRange = 60000f;
            radar.azimuthHalfDeg = 70f;
            radar.elevationHalfDeg = 60f;
            radar.search = false;
            bool locked = radar.Lock(p);
            temps.Add(plat);
            Destroy(plat, 180f);
            var m = MissileController.Launch(Arh, Faction.Enemy, pos, Quaternion.LookRotation(p.Position - pos), Vector3.zero, p, radar);
            last = $"ARH launched {arhDistance / 1000f:0.0} km (datalink {(locked ? "LOCK" : "NO LOCK: " + radar.LastLoss)})";
            CombatLog.Post($"<color=#ff4433>TEST LAUNCH</color>  {Arh.displayName}");
            return m;
        }

        public MissileController LaunchSam()
        {
            var p = Player;
            if (p == null) return null;
            SamSite best = null;
            float bd = float.MaxValue;
            foreach (var s in FindObjectsByType<SamSite>(FindObjectsSortMode.None))
            {
                if (!s.IsAlive) continue;
                float d = Vector3.Distance(s.transform.position, p.Position);
                if (d < bd) { bd = d; best = s; }
            }
            if (best == null)
            {
                Vector3 pos = PointAround(samDistance, 0f);
                var ground = Flight.GroundProbe.AltitudeAgl(pos);
                pos.y -= ground ?? (pos.y - 0f);
                var go = new GameObject("Test SAM Site");
                go.transform.position = pos;
                go.transform.rotation = Quaternion.LookRotation(new Vector3(p.Position.x - pos.x, 0f, p.Position.z - pos.z));
                best = go.AddComponent<SamSite>();
                if (samMissile != null) best.missile = samMissile;
                temps.Add(go);
            }
            var m = best.ForceLaunch();
            last = m != null ? $"SAM launched from {best.name} {Vector3.Distance(best.transform.position, p.Position) / 1000f:0.0} km" : "SAM: no launch";
            return m;
        }

        public void ClearAll()
        {
            var all = Targetable.All;
            for (int i = all.Count - 1; i >= 0; i--)
                if (all[i].IsMissile && all[i].faction == Faction.Enemy && all[i].Missile is MissileController mc) mc.ShootDown();
            foreach (var t in temps) if (t != null) Destroy(t);
            temps.Clear();
            last = "cleared";
        }

        static string K(string action) => KeyBindings.Describe(action);

        void OnGUI()
        {
            if (!showOverlay) return;
            var p = Player;
            var sb = new StringBuilder();
            sb.AppendLine($"<b>THREATS</b>  [{K(KeyBindings.TestLaunchIr)} IR | {K(KeyBindings.TestLaunchArh)} ARH | {K(KeyBindings.TestLaunchSam)} SAM | {K(KeyBindings.TestClear)} clear | " +
                          $"{K(KeyBindings.Chaff)} chaff {K(KeyBindings.Flare)} flare | {K(KeyBindings.ThreatOverlay)} hide]");
            if (last != "") sb.AppendLine(last);
            if (threats == null && p != null) threats = ThreatManager.Of(p);
            if (threats == null) sb.AppendLine("(no ThreatManager on the player — DeltaAux > Combat > Add Threat Systems To Player)");
            else
            {
                var disp = p.GetComponent<CountermeasureDispenser>();
                if (disp != null) sb.AppendLine($"CHAFF {disp.chaff}  FLARE {disp.flares}");
                foreach (var t in threats.Threats) sb.AppendLine(t.ToString());
            }
            foreach (var s in FindObjectsByType<SamSite>(FindObjectsSortMode.None))
                sb.AppendLine($"  <color=#ffaa66>{s.name}</color>  {s.Status}");
            foreach (var g in SpaagSite.Active)
                sb.AppendLine($"  <color=#ffcc66>{g.name}</color>  {g.Status}");
            foreach (var m in ManpadsSite.Active)
                sb.AppendLine($"  <color=#ccff66>{m.name}</color>  {m.Status}");
            foreach (var t in Targetable.All)
            {
                if (!(t.Missile is MissileController mc) || mc.faction != Faction.Enemy) continue;
                sb.AppendLine($"  {mc.data.displayName} {mc.Phase} v={mc.Speed:0} G={mc.CommandG:0.0}/{mc.AvailableG:0.0} src={mc.Source}" +
                              $"{(mc.IsPitbull ? " PITBULL" : "")}{(mc.Decoy != null ? " DECOYED" : "")}{(mc.target == null ? " LOST" : "")}");
            }
            GUI.Label(new Rect(10, Screen.height * 0.45f, 900, 400), sb.ToString(), new GUIStyle(GUI.skin.label) { richText = true, fontSize = 13 });
        }
    }
}
