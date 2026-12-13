using System;
using System.Collections.Generic;
using DeltaAux.Combat;
using UnityEngine;

namespace DeltaAux.Hud
{
    /// <summary>
    /// Tactical layers (LLM command set_tactical_map_layer: threat · radar · terrain · all) — on the all-around display in true directions.
    /// (The spherical lap map is always the 500 m close-range map + terrain regardless of layers. Threat zones always show on the lap console's right map too — CockpitPanels.)
    ///   Threat  = RWR warning markers: enemy radars detecting me · radars locked on me · ThreatManager threats ·
    ///             missiles targeting me · engaged enemies — ring + diamond + symbol · distance on the monitor sphere in the threat direction (search orange / lock red)
    ///   Radar   = threat zones (ThreatZones): radar range hemispheres of SAMs (yellow) · SPAAs (magenta) that detected me (= known from then on, remembered until destroyed), seeker cones (orange)
    ///             of SAM missiles targeting me, engagement hemispheres of the last-seen MANPADS (white, updated only while seen) — 3D shells in the world
    ///             (hollow, only the shell is colored) + emitter position markers · distance · LOCK
    ///   Terrain = Godot terrain look: dark gray + 20 m grid + 10 m glowing contours instead of real terrain textures · trees
    ///             (swaps Terrain.materialTemplate to DeltaAux/TacticalTerrain; restored when off)
    /// </summary>
    public sealed partial class TacticalHud
    {
        public enum MapLayer { Threat, Radar, Terrain }

        public const string TacticalTerrainShaderName = "DeltaAux/TacticalTerrain";

        [Header("Tactical layers (all-around display, LLM set_tactical_map_layer)")]
        public bool showThreatLayer = true;
        public bool showRadarLayer = false;
        public bool showTerrainLayer = false;
        [Tooltip("Threat: max distance at which engaged enemies (no radar) are shown as warnings (m)")]
        [Min(0f)] public float threatLayerEngagedRange = 8000f;
        [Tooltip("Terrain: Godot-style terrain material (empty = created at runtime from DeltaAux/TacticalTerrain)")]
        public Material tacticalTerrainMaterial;

        static readonly Color LayerSearch = new Color(1f, 0.62f, 0.12f, 1f), LayerLock = new Color(1f, 0.16f, 0.14f, 1f);

        /// <summary>Layer, on.</summary>
        public event Action<MapLayer, bool> LayerChanged;

        public bool IsLayerOn(MapLayer layer) => layer switch
        {
            MapLayer.Threat => showThreatLayer,
            MapLayer.Radar => showRadarLayer,
            _ => showTerrainLayer,
        };

        public void SetLayer(MapLayer layer, bool on)
        {
            switch (layer)
            {
                case MapLayer.Threat: showThreatLayer = on; break;
                case MapLayer.Radar: showRadarLayer = on; break;
                default: showTerrainLayer = on; break;
            }
            SyncLayers();
            LayerChanged?.Invoke(layer, on);
        }

        /// <summary>"threat" / "radar" / "terrain" (case-insensitive).</summary>
        public static bool TryParseLayer(string s, out MapLayer layer)
        {
            switch (s?.ToLowerInvariant())
            {
                case "threat": layer = MapLayer.Threat; return true;
                case "radar": layer = MapLayer.Radar; return true;
                case "terrain": layer = MapLayer.Terrain; return true;
                default: layer = MapLayer.Threat; return false;
            }
        }

        /// <summary>Tests · debug: number of threat warnings · threat zone markers drawn in the last frame, and Terrains using the tactical terrain material.</summary>
        public int LayerThreatMarks { get; private set; }
        public int LayerZoneMarks { get; private set; }
        public int TacticalTerrainCount => terrainSaved.Count;
        public ThreatZones Zones => zones;

        readonly HashSet<Transform> layerMarked = new HashSet<Transform>();
        ThreatZones zones;

        /// <summary>Applies the layer state to the actual display (enables 3D shells · swaps terrain materials). Cheap enough to call every frame.</summary>
        void SyncLayers()
        {
            if (zones == null) zones = ThreatZones.Of(this);
            if (zones != null) zones.showShells = showRadarLayer && visible;
            ApplyTerrainLayer(showTerrainLayer);
        }

        void OnDisable()
        {
            if (zones != null) zones.showShells = false;
            ApplyTerrainLayer(false);
        }

        /// <summary>Marker layers (Threat warnings · Radar emitters) — called inside the spherical marker surfaces (arSlotMode) in the cockpit.</summary>
        void DrawLayerMarkers()
        {
            LayerThreatMarks = LayerZoneMarks = 0;
            if (showThreatLayer) DrawThreatLayer();
            if (showRadarLayer && zones != null)
            {
                var list = zones.Zones;
                for (int i = 0; i < list.Count; i++) ZoneMark(list[i]);
            }
        }

        // ═════════════ Threat ═════════════

        void DrawThreatLayer()
        {
            if (rwrThreats == null) rwrThreats = ThreatManager.Of(this);
            if (rwrSelf == null) rwrSelf = Targetable.Of(this);
            layerMarked.Clear();
            Vector3 me = transform.position;

            // 1) radar: locked on me = red, detecting me (search contact) = search — unknown if not detected
            var radars = RadarSensor.Active;
            for (int i = 0; i < radars.Count; i++)
            {
                var r = radars[i];
                if (!HostileEmitter(r)) continue;
                bool locked = rwrSelf != null && r.IsLocking(rwrSelf);
                if (!locked && !RwrSymbols.Detects(r, rwrSelf)) continue;
                var owner = Targetable.Of(r);
                ThreatMark(owner != null ? owner.transform : r.transform, r.Origin, locked, EmitterLabel(r));
            }
            // 2) ThreatManager threats (missiles · CIWS · radar lock) = red
            if (rwrThreats != null)
            {
                var list = rwrThreats.Threats;
                for (int i = 0; i < list.Count; i++)
                {
                    var th = list[i];
                    if (th.Category == ThreatCategory.AAA_Optical) continue;   // optical AA gun: no RWR signal
                    Transform src = th.Radar != null ? (Targetable.Of(th.Radar) is Targetable o ? o.transform : th.Radar.transform) : th.ThreatSource;
                    Vector3 pos = src != null ? src.position : me + th.WorldDirection * Mathf.Max(th.Distance, 50f);
                    ThreatMark(src, pos, true, th.IsMissile ? RwrSymbols.MissileLabel(th.Missile) : th.IsGunfire ? RwrSymbols.Aaa : "LCK");
                }
            }
            // 3) missiles targeting me = red, 4) engaged enemies = search
            foreach (var t in Targetable.All)
            {
                if (t == null || !t.IsAlive || t.faction != Faction.Enemy) continue;
                if (t.IsMissile)
                {
                    bool mine = t.Missile != null && t.Missile.target != null && t.Missile.target.transform == transform
                                && RwrSymbols.MissileShown(t.Missile, rwrThreats);
                    if (mine) ThreatMark(t.transform, t.Position, true, RwrSymbols.MissileLabel(t.Missile));
                    continue;
                }
                if (RwrSymbols.IsPassive(t) || !LayerEngaged(t)) continue;
                if ((t.Position - me).sqrMagnitude > threatLayerEngagedRange * threatLayerEngagedRange) continue;
                ThreatMark(t.transform, t.Position, false, t.kind == ContactKind.Launcher ? "SAM" : "B");
            }
        }

        static string EmitterLabel(RadarSensor r)
        {
            if (r.GetComponentInParent<SpaagSite>() != null) return RwrSymbols.Aaa;
            if (r.GetComponentInParent<SamSite>() != null) return "SAM";
            return "RDR";
        }

        /// <summary>RWR ring marker in the threat direction (once per emitter).</summary>
        void ThreatMark(Transform src, Vector3 world, bool lockLvl, string label)
        {
            if (src != null && !layerMarked.Add(src)) return;
            if (!OnScreen(world, out var p)) return;
            float k = uiScale * px;
            float pulse = 0.5f + 0.5f * Mathf.Sin(time * (lockLvl ? 3f : 1f) * Mathf.PI * 2f);
            Color col = Mul(lockLvl ? LayerLock : LayerSearch, 0.55f + 0.45f * pulse);
            float r = 15f * k * (1f + 0.2f * pulse);
            Poly(Circle(p, r, 28), col, 1.6f * k, true);
            float s = 5f * k;
            FillG(new[] { p + new Vector2(0, -s), p + new Vector2(s, 0), p + new Vector2(0, s), p + new Vector2(-s, 0) }, col);
            TxtC(p + new Vector2(0, r + 13f * k), $"{label} {DistText(Vector3.Distance(transform.position, world))}", Fs(11f), col);
            LayerThreatMarks++;
        }

        static string DistText(float d) => d >= 1000f ? $"{d / 1000f:0.0}km" : $"{d:0}m";

        bool HostileEmitter(RadarSensor r)
        {
            if (r == null || !r.isActiveAndEnabled || !r.Emitting || r.HostMissile != null) return false;
            return rwrSelf != null ? r.faction != rwrSelf.faction : r.faction == Faction.Enemy;
        }

        static bool LayerEngaged(Targetable t)
        {
            if (t == null) return false;
            if (t.TryGetComponent<EnemyLauncher>(out var lc)) return lc.Engaged;
            return t.TryGetComponent<EnemyBot>(out var b) && b.Engaged;
        }

        // ═════════════ Radar (threat zone markers) ═════════════

        /// <summary>Emitter position: zone-colored square + antenna, type · distance · radius, lock · in range · (MANPADS) time since last sighting.</summary>
        void ZoneMark(ThreatZones.Zone z)
        {
            if (z.kind == ThreatZones.Kind.SamMissile) return;   // missiles themselves are shown by the Threat layer · enemy missile markers (only cones here)
            if (!OnScreen(z.center, out var p)) return;
            float k = uiScale * px;
            bool blink = time % 0.4f < 0.26f;
            Color col = zones.ColorOf(z.kind);
            col.a = z.locking && !blink ? 0.4f : 0.95f;
            if (!z.active) col.a *= 0.55f;   // detection lost, only remembered
            float s = 9f * k;
            var sq = new[] { p + new Vector2(-s, -s), p + new Vector2(s, -s), p + new Vector2(s, s), p + new Vector2(-s, s) };
            Poly(sq, col, 1.5f * k, true);
            L(p + new Vector2(0, -s), p + new Vector2(0, -s * 2f), col, 1.5f * k);   // antenna
            ArcG(p + new Vector2(0, -s * 2f), s * 0.6f, col, 1.2f * k);
            float dist = Vector3.Distance(transform.position, z.center);
            TxtC(p + new Vector2(0, s + 14f * k), $"{ThreatZones.LabelOf(z.kind)} {DistText(dist)}  R{DistText(z.radius)}", Fs(11f), col);
            string sub = z.locking ? "LOCK"
                : z.kind == ThreatZones.Kind.Manpads ? (z.active ? "VISUAL" : $"SEEN {z.age:0}s")
                : !z.active ? $"LAST {z.age:0}s"
                : dist <= z.radius ? "IN RANGE" : null;
            if (sub != null) TxtC(p + new Vector2(0, s + 28f * k), sub, Fs(10f), col);
            LayerZoneMarks++;
        }

        // ═════════════ Terrain (Godot terrain look) ═════════════

        struct TerrainState { public Material mat; public bool instanced, trees; }
        readonly Dictionary<Terrain, TerrainState> terrainSaved = new Dictionary<Terrain, TerrainState>();
        Material tacticalTerrainTemp;
        bool terrainShaderWarned;

        Material TacticalTerrainMat()
        {
            if (tacticalTerrainMaterial != null) return tacticalTerrainMaterial;
            if (tacticalTerrainTemp != null) return tacticalTerrainTemp;
            var sh = Shader.Find(TacticalTerrainShaderName);
            if (sh == null)
            {
                if (!terrainShaderWarned) Debug.LogWarning($"[TacticalHud] {TacticalTerrainShaderName} shader not found — Terrain layer not shown");
                terrainShaderWarned = true;
                return null;
            }
            tacticalTerrainTemp = new Material(sh) { name = "TacticalTerrain (temp)", hideFlags = HideFlags.HideAndDontSave };
            return tacticalTerrainTemp;
        }

        /// <summary>on: all terrain with the Godot-style material (real textures · trees · grass hidden), off: original materials · settings.</summary>
        void ApplyTerrainLayer(bool on)
        {
            if (!on)
            {
                if (terrainSaved.Count == 0) return;
                foreach (var kv in terrainSaved)
                {
                    var t = kv.Key;
                    if (t == null) continue;
                    t.materialTemplate = kv.Value.mat;
                    t.drawInstanced = kv.Value.instanced;
                    t.drawTreesAndFoliage = kv.Value.trees;
                }
                terrainSaved.Clear();
                return;
            }
            var terrains = Terrain.activeTerrains;
            if (terrains.Length == 0) return;
            bool dirty = false;
            for (int i = 0; i < terrains.Length && !dirty; i++)
                dirty = terrains[i] != null && (!terrainSaved.ContainsKey(terrains[i]) || terrains[i].materialTemplate != TacticalTerrainMat()
                                                || terrains[i].drawInstanced || terrains[i].drawTreesAndFoliage);
            if (!dirty) return;
            var mat = TacticalTerrainMat();
            if (mat == null) return;
            float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
            foreach (var t in terrains)
            {
                if (t == null || t.terrainData == null) continue;
                float y = t.GetPosition().y;
                var b = t.terrainData.bounds;
                lo = Mathf.Min(lo, y + b.min.y);
                hi = Mathf.Max(hi, y + b.max.y);
                if (!terrainSaved.ContainsKey(t))
                    terrainSaved[t] = new TerrainState { mat = t.materialTemplate, instanced = t.drawInstanced, trees = t.drawTreesAndFoliage };
                t.materialTemplate = mat;
                t.drawInstanced = false;           // instanced terrain needs a dedicated shader → draw as patch meshes
                t.drawTreesAndFoliage = false;     // hide the real map (trees · grass)
            }
            if (!float.IsInfinity(lo))
            {
                mat.SetFloat("_HeightLo", lo);
                mat.SetFloat("_HeightHi", Mathf.Max(hi, lo + 1f));
            }
        }
    }
}
