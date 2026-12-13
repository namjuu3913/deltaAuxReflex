using System;
using System.Collections.Generic;
using DeltaAux.Combat;
using UnityEngine;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 전술 레이어 (LLM 명령 set_tactical_map_layer: threat · radar · terrain · all) — 전방위 디스플레이에 실제 방향으로.
    /// (무릎 위 구형 맵은 레이어와 무관하게 늘 500 m 근접 맵 + 지형. 위협 영역은 랩 콘솔 오른쪽 지도에도 늘 표시 — CockpitPanels.)
    ///   Threat  = RWR 경보 마커: 나를 탐지한 적 레이더 · 나를 락온한 레이더 · ThreatManager 위협 ·
    ///             나를 노리는 미사일 · 교전 중인 적 — 위협 방향 모니터 구면에 링 + 마름모 + 기호 · 거리 (탐색 주황 / 락온 빨강)
    ///   Radar   = 위협 영역 (ThreatZones): 나를 탐지한(= 그때부터 알게 된, 파괴 전까지 기억) SAM(노랑) · SPAA(마젠타) 레이더 범위 반구, 나를 노리는 SAM 미사일
    ///             탐색기 원뿔(주황), 마지막으로 본 MANPADS(흰색, 본 동안만 갱신) 교전 범위 반구 — 월드 3D 껍질
    ///             (안은 비고 껍질만 색) + 위협원 위치 표식 · 거리 · LOCK
    ///   Terrain = Godot 지형 모습: 실제 지형 텍스처 · 나무 대신 어두운 회색 + 20 m 격자 + 10 m 등고선 발광
    ///             (Terrain.materialTemplate을 DeltaAux/TacticalTerrain으로 바꿈, 끄면 원래대로)
    /// </summary>
    public sealed partial class TacticalHud
    {
        public enum MapLayer { Threat, Radar, Terrain }

        public const string TacticalTerrainShaderName = "DeltaAux/TacticalTerrain";

        [Header("전술 레이어 (전방위 디스플레이, LLM set_tactical_map_layer)")]
        public bool showThreatLayer = true;
        public bool showRadarLayer = false;
        public bool showTerrainLayer = false;
        [Tooltip("Threat: 교전 중인 적(레이더 없음)을 경보로 표시하는 최대 거리 (m)")]
        [Min(0f)] public float threatLayerEngagedRange = 8000f;
        [Tooltip("Terrain: Godot식 지형 재질 (비우면 실행 중 DeltaAux/TacticalTerrain으로 만듦)")]
        public Material tacticalTerrainMaterial;

        static readonly Color LayerSearch = new Color(1f, 0.62f, 0.12f, 1f), LayerLock = new Color(1f, 0.16f, 0.14f, 1f);

        /// <summary>레이어, 켜짐.</summary>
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

        /// <summary>"threat" / "radar" / "terrain" (대소문자 무시).</summary>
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

        /// <summary>테스트 · 디버그: 마지막 프레임에 그린 위협 경보 · 위협 영역 표식 수, 전술 지형 재질을 쓰는 Terrain 수.</summary>
        public int LayerThreatMarks { get; private set; }
        public int LayerZoneMarks { get; private set; }
        public int TacticalTerrainCount => terrainSaved.Count;
        public ThreatZones Zones => zones;

        readonly HashSet<Transform> layerMarked = new HashSet<Transform>();
        ThreatZones zones;

        /// <summary>레이어 상태를 실제 표시에 반영 (3D 껍질 켜기 · 지형 재질 바꾸기). 매 프레임 불러도 가벼움.</summary>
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

        /// <summary>표식 레이어 (Threat 경보 · Radar 위협원) — 콕핏에서는 구면 마커 면(arSlotMode) 안에서 부름.</summary>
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

            // 1) 레이더: 나를 락온 = 빨강, 나를 탐지(탐색 접촉) = 탐색 — 탐지 안 됐으면 모름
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
            // 2) ThreatManager 위협 (미사일 · CIWS · 레이더 락) = 빨강
            if (rwrThreats != null)
            {
                var list = rwrThreats.Threats;
                for (int i = 0; i < list.Count; i++)
                {
                    var th = list[i];
                    if (th.Category == ThreatCategory.AAA_Optical) continue;   // 광학 대공포: RWR 신호 없음
                    Transform src = th.Radar != null ? (Targetable.Of(th.Radar) is Targetable o ? o.transform : th.Radar.transform) : th.ThreatSource;
                    Vector3 pos = src != null ? src.position : me + th.WorldDirection * Mathf.Max(th.Distance, 50f);
                    ThreatMark(src, pos, true, th.IsMissile ? RwrSymbols.MissileLabel(th.Missile) : th.IsGunfire ? RwrSymbols.Aaa : "LCK");
                }
            }
            // 3) 나를 노리는 미사일 = 빨강, 4) 교전 중인 적 = 탐색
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

        /// <summary>위협 방향에 RWR 링 마커 (같은 위협원은 한 번만).</summary>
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

        // ═════════════ Radar (위협 영역 표식) ═════════════

        /// <summary>위협원 위치: 영역 색 사각형 + 안테나, 종류 · 거리 · 반경, 락온 · 범위 안 · (MANPADS) 마지막 목격 뒤 시간.</summary>
        void ZoneMark(ThreatZones.Zone z)
        {
            if (z.kind == ThreatZones.Kind.SamMissile) return;   // 미사일 자체는 Threat 레이어 · 적 미사일 마커가 표시 (여기선 원뿔만)
            if (!OnScreen(z.center, out var p)) return;
            float k = uiScale * px;
            bool blink = time % 0.4f < 0.26f;
            Color col = zones.ColorOf(z.kind);
            col.a = z.locking && !blink ? 0.4f : 0.95f;
            if (!z.active) col.a *= 0.55f;   // 탐지가 끊겨 기억만 남음
            float s = 9f * k;
            var sq = new[] { p + new Vector2(-s, -s), p + new Vector2(s, -s), p + new Vector2(s, s), p + new Vector2(-s, s) };
            Poly(sq, col, 1.5f * k, true);
            L(p + new Vector2(0, -s), p + new Vector2(0, -s * 2f), col, 1.5f * k);   // 안테나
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

        // ═════════════ Terrain (Godot 지형 모습) ═════════════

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
                if (!terrainShaderWarned) Debug.LogWarning($"[TacticalHud] {TacticalTerrainShaderName} 셰이더 없음 — Terrain 레이어 표시 안 함");
                terrainShaderWarned = true;
                return null;
            }
            tacticalTerrainTemp = new Material(sh) { name = "TacticalTerrain (temp)", hideFlags = HideFlags.HideAndDontSave };
            return tacticalTerrainTemp;
        }

        /// <summary>on: 모든 지형을 Godot식 재질로 (실제 텍스처 · 나무 · 풀 숨김), off: 원래 재질 · 설정으로.</summary>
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
                t.drawInstanced = false;           // 인스턴싱 지형은 전용 셰이더가 필요 → 패치 메시로
                t.drawTreesAndFoliage = false;     // 실제 맵(나무 · 풀) 숨김
            }
            if (!float.IsInfinity(lo))
            {
                mat.SetFloat("_HeightLo", lo);
                mat.SetFloat("_HeightHi", Mathf.Max(hi, lo + 1f));
            }
        }
    }
}
