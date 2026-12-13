using System.Collections.Generic;
using DeltaAux.AI;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;
using UnityEngine.UI;

namespace DeltaAux.Hud
{
    /// <summary>
    /// Data hookup for the cockpit UI placed in the scene (created by Tools > Create VR HUD + Lap Console: monitor central HUD + 6-section lap console).
    ///   Central HUD: pitch tape (scrolling) · heading rail (scrolling) · roll ring (rotating) · speed · MAX · altitude · 6 missile slots ·
    ///             Vulcan heat · rifle ammo · AI status line · SYS · missile warning · tunnel vision · G
    ///   Scrolling elements move relative to where they were placed in the editor (pitch 0 · heading 0).
    /// Panels · gauges · text are scene objects, so position · size · color · font can be edited directly in the Scene view;
    /// this component only feeds values into the hooked-up elements (elements with empty references are skipped).
    ///
    /// Gauge convention: filled via the anchorMax of a "Fill" RectTransform (horizontal = x, vertical = y, 0..1) → works without sprites.
    /// Radar · RWR displays clone template objects (inactive) → editing the template's look changes the display.
    ///
    /// Lap console (layout is LapConsole — this component only fills elements hooked to its fields, so it doesn't matter which panel they're on):
    ///   OuterLeft  brainwave: EEG 4 channels · link · brainwave state (CALM/FOCUS/PANIC)
    ///   InnerLeft  AI · FBW: LAYA override (AI intervention authority · cap · state · L1~L4 · rationale) · FBW mode · assist layer L1~L3
    ///   Center     main console: thrust (THR · SPD · boost) · STATUS · (below) interactive pages — LapConsoleScreen
    ///   Bottom     500 m 3D spherical hologram map + terrain + RWR — updated directly by HoloTacticalMap (only display on/off here)
    ///   InnerRight full terrain map (north up — all scene Terrains baked at start with elevation colors · shading · contours, TerrainMap)
    ///              + threat zones (ThreatZones: SAM yellow · SPAA magenta circles, SAM missile seeker orange wedges, MANPADS white circles — always shown)
    ///              + own ship (position · nose) · IRST range circle · IRST contacts. Without terrain, the old radar (up = nose, plan view)
    ///   OuterRight WEAPON SYSTEM
    /// </summary>
    [DefaultExecutionOrder(110)]
    public sealed class CockpitPanels : MonoBehaviour
    {
        [Tooltip("Ship to read data from (empty = search parents)")]
        public ShipFlight ship;
        public Canvas[] canvases = new Canvas[0];

        [Header("Center HUD — flight (monitor front, 1 Godot px = 1 unit)")]
        [Tooltip("If this canvas exists, the runtime central HUD is not drawn")]
        public Canvas centerCanvas;
        public RectTransform[] pitchTapes = new RectTransform[0];
        [Tooltip("Canvas units per degree of pitch (must match the tape tick spacing) — Godot 0.0085h")]
        public float pitchUnitsPerDeg = 9.18f;
        public RectTransform[] headingStrips = new RectTransform[0];
        [Tooltip("Canvas units per degree of heading — Godot 0.0115h")]
        public float headingUnitsPerDeg = 12.42f;
        public RectTransform rollRing;
        [Tooltip("Ground arrow left of the altimeter — rotates toward the real gravity direction (Tools > Update Center HUD)")]
        public RectTransform downMarker;
        public CanvasGroup downGroup;
        public Text speedText, maxText, altText;
        [Header("Center HUD — weapons · status")]
        public Image[] missileSlots = new Image[0];
        public RectTransform gunHeatFill, rifleAmmoFill;
        public Graphic gunHeatGraphic, rifleAmmoGraphic;
        public Graphic aiLine;
        public Text sysText, missileWarningText;
        public Text gText;

        [Header("Left — thrust")]
        public RectTransform thrustFill, speedFill;
        public Text thrustValue, speedValue, boostText;
        [Header("Left — LAYA override (AI intervention authority)")]
        public RectTransform authorityFill, authorityCap;
        public Text authorityValue, aiStateText, overrideBasisText;
        public Image[] layerLamps = new Image[0];
        [Header("Left — EEG 4 channels (PANIC · RELAX · LOAD · READY)")]
        public RectTransform[] eegFills = new RectTransform[0];
        public Text[] eegValues = new Text[0];
        public Text eegLinkText, bioStateText;

        [Header("AI · FBW — flight mode · assist layer L1~L3")]
        public Text fbwModeText;
        public Text fbwDetailText;
        [Tooltip("In order L1 · L2 · L3")]
        public Image[] fbwLayerLamps = new Image[0];

        [Header("Console — status · weapon systems")]
        public Text consoleStatusText;
        public Text weaponSystemText;

        [Header("Radar · RWR")]
        public RectTransform radarArea;
        public RectTransform radarBlipTemplate;
        public Text radarLabel;
        public RectTransform rwrArea;
        public Text rwrSymbolTemplate;
        public Text rwrLabel;

        [Header("Full terrain map (right of the lap console — the radar's spot, north up)")]
        [Tooltip("Bake all scene Terrain into a map shown instead of the radar (off or no terrain = old radar)")]
        public bool terrainMap = true;
        [Tooltip("Map texture long-side pixels")]
        [Range(128, 2048)] public int mapResolution = 512;
        [Tooltip("Contour interval (m, 0 = auto from the height range)")]
        [Min(0f)] public float mapContourInterval = 0f;
        [Tooltip("Map RawImage (empty = find the radar panel's MapTexture)")]
        public RawImage mapImage;

        [Header("3D hologram map + RWR (below the lap console)")]
        public HoloTacticalMap holoMap;

        static readonly Color Dim = new Color(1f, 1f, 1f, 0.14f), LampOn = new Color(1f, 0.82f, 0.25f, 0.85f),
            White = new Color(1f, 1f, 1f, 0.85f), Warning = new Color(1f, 0.82f, 0.25f, 0.9f), Threat = new Color(1f, 0.2f, 0.2f, 0.95f),
            Orange = new Color(1f, 0.55f, 0.2f, 0.95f), Contact = new Color(1f, 0.35f, 0.25f, 1f), LockedC = new Color(1f, 0.85f, 0.2f, 1f),
            Incoming = new Color(0.92f, 0.25f, 0.27f, 1f), EnemyOut = new Color(0.6f, 0.6f, 0.95f, 0.85f), Engaged = new Color(1f, 0.55f, 0.55f, 0.95f);

        ShipWeapons weapons;
        ShipTargeting targeting;
        TacticalAssistBridge bridge;
        OverrideLayers layers;
        BCIStateReceiver bci;
        FlyByWire fbw;
        CockpitDisplay display;
        TacticalHud hud;
        FbwModeController modes;
        readonly List<RectTransform> blips = new List<RectTransform>();
        TerrainMapLayout mapLayout;
        Texture2D mapTexture;
        RectTransform ownMarker, sensorRing;
        ThreatZones zones;
        HudPen zonePen;
        readonly List<Vector2> zonePoly = new List<Vector2>(80), zoneClip = new List<Vector2>(96), zoneTmp = new List<Vector2>(96);
        /// <summary>Test: number of threat zones drawn on the map.</summary>
        public int MapZoneCount { get; private set; }
        public HudPen MapZonePen => zonePen;
        /// <summary>The full terrain map is ready and used instead of the radar.</summary>
        public bool MapActive => mapLayout != null && mapTexture != null;
        public TerrainMapLayout MapLayout => mapLayout;
        public Texture2D MapTexture => mapTexture;
        public RectTransform OwnMarker => ownMarker;
        readonly List<Text> rwrSymbols = new List<Text>();
        Vector2[] tapeBase = new Vector2[0], stripBase = new Vector2[0];
        float time;

        void Start()
        {
            // removed tunnel vision gauge (old scenes) — hidden even before Tools > Update Center HUD
            if (centerCanvas != null)
                foreach (var n in CockpitPanelsFactory.RemovedCenterNames)
                {
                    var old = centerCanvas.transform.Find(n);
                    if (old != null) old.gameObject.SetActive(false);
                }
            if (ship == null) ship = GetComponentInParent<ShipFlight>();
            if (ship == null) return;
            weapons = ship.GetComponent<ShipWeapons>();
            targeting = ship.GetComponent<ShipTargeting>();
            bridge = ship.GetComponent<TacticalAssistBridge>();
            layers = ship.GetComponent<OverrideLayers>();
            bci = ship.GetComponent<BCIStateReceiver>();
            fbw = ship.GetComponent<FlyByWire>();
            display = ship.GetComponent<CockpitDisplay>();
            hud = ship.GetComponent<TacticalHud>();
            modes = ship.GetComponent<FbwModeController>();
            zones = ThreatZones.Of(ship);
            if (radarBlipTemplate != null) radarBlipTemplate.gameObject.SetActive(false);
            // scroll reference positions (as placed in the editor = pitch 0 · heading 0)
            tapeBase = new Vector2[pitchTapes.Length];
            for (int i = 0; i < pitchTapes.Length; i++) if (pitchTapes[i] != null) tapeBase[i] = pitchTapes[i].anchoredPosition;
            stripBase = new Vector2[headingStrips.Length];
            for (int i = 0; i < headingStrips.Length; i++) if (headingStrips[i] != null) stripBase[i] = headingStrips[i].anchoredPosition;
            if (rwrSymbolTemplate != null) rwrSymbolTemplate.gameObject.SetActive(false);
            if (terrainMap) StartCoroutine(SetupTerrainMap());
        }

        void OnDestroy()
        {
            if (mapTexture != null) Destroy(mapTexture);
        }

        // ═════════════ Full terrain map ═════════════
        System.Collections.IEnumerator SetupTerrainMap()
        {
            if (radarArea == null) yield break;
            if (mapImage == null)
            {
                var underlay = radarArea.parent;
                var t = underlay != null ? underlay.Find("MapTexture") : null;
                if (t != null) mapImage = t.GetComponent<RawImage>();
            }
            if (mapImage == null) yield break;
            var terrains = TerrainMapBaker.FindTerrains(ship != null ? ship.gameObject.scene : default);
            var layout = TerrainMapLayout.From(terrains);
            if (layout == null) yield break;   // no terrain → old radar
            Texture2D tex = null;
            yield return TerrainMapBaker.Bake(layout, terrains, mapResolution, mapContourInterval, t => tex = t);
            if (tex == null || this == null) yield break;
            mapTexture = tex;
            UseTerrainMap(layout);
        }

        /// <summary>Attaches the baked map and turns the radar scope (nose up) into the map (north up).</summary>
        void UseTerrainMap(TerrainMapLayout layout)
        {
            var img = mapImage.rectTransform;
            // fit inside the backdrop keeping the map aspect ratio
            var box = img.parent as RectTransform;
            Vector2 avail = (box != null ? box.rect.size : img.rect.size) - new Vector2(24f, 24f);
            float aspect = layout.Size.x / layout.Size.y;
            Vector2 sz = avail.x / avail.y > aspect ? new Vector2(avail.y * aspect, avail.y) : new Vector2(avail.x, avail.x / aspect);
            img.anchorMin = img.anchorMax = img.pivot = new Vector2(0.5f, 0.5f);
            img.anchoredPosition = Vector2.zero;
            img.sizeDelta = sz;
            mapImage.texture = mapTexture;
            mapImage.color = Color.white;
            mapImage.uvRect = new Rect(0f, 0f, 1f, 1f);
            mapImage.enabled = true;

            // contact markers over the map (the old scope's rings · axes · own ship are hidden)
            foreach (var b in blips) if (b != null) Destroy(b.gameObject);
            blips.Clear();
            if (radarBlipTemplate != null) radarBlipTemplate.SetParent(img, false);
            if (radarArea != img) radarArea.gameObject.SetActive(false);
            radarArea = img;

            // IRST range circle (centered on own ship)
            var ring = new GameObject("SensorRange", typeof(RectTransform), typeof(Image), typeof(RoundedPanel));
            ring.transform.SetParent(img, false);
            ring.GetComponent<RoundedPanel>().shape = RoundedPanel.Shape.Circle;
            ring.GetComponent<RoundedPanel>().border = true;
            var ri = ring.GetComponent<Image>();
            ri.color = new Color(0.45f, 1f, 0.6f, 0.35f);
            ri.raycastTarget = false;
            ring.GetComponent<RoundedPanel>().Refresh();
            sensorRing = (RectTransform)ring.transform;

            // threat zones (SAM yellow · SPAA magenta · SAM missile seeker orange wedges · MANPADS white) — vector pen sized to the map
            var zp = new GameObject("ThreatZones", typeof(RectTransform), typeof(CanvasRenderer), typeof(HudPen));
            zp.transform.SetParent(img, false);
            var zr = (RectTransform)zp.transform;
            zr.anchorMin = Vector2.zero;
            zr.anchorMax = Vector2.one;
            zr.pivot = new Vector2(0.5f, 0.5f);
            zr.offsetMin = zr.offsetMax = Vector2.zero;
            zonePen = zp.GetComponent<HudPen>();
            zonePen.raycastTarget = false;
            zonePen.OutlineExtra = 1.5f;
            zonePen.outlineColor = new Color(0f, 0f, 0f, 0.35f);

            // own ship: diamond + nose direction line (rotated by heading on the north-up map)
            var own = new GameObject("OwnMarker", typeof(RectTransform));
            own.transform.SetParent(img, false);
            ownMarker = (RectTransform)own.transform;
            ownMarker.sizeDelta = Vector2.zero;
            Color green = new Color(0.45f, 1f, 0.6f, 1f);
            var dia = MapBox("Body", ownMarker, new Vector2(14f, 14f), green);
            dia.localRotation = Quaternion.Euler(0f, 0f, 45f);
            var nose = MapBox("Nose", ownMarker, new Vector2(3f, 26f), green);
            nose.pivot = new Vector2(0.5f, 0f);
            nose.anchoredPosition = Vector2.zero;
            mapLayout = layout;
        }

        static RectTransform MapBox(string name, RectTransform parent, Vector2 size, Color c)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            var img = go.GetComponent<Image>();
            img.color = c;
            img.raycastTarget = false;
            var rt = (RectTransform)go.transform;
            rt.sizeDelta = size;
            return rt;
        }

        /// <summary>World position → coordinates inside the map RawImage (origin at center). false if off the map.</summary>
        bool MapPoint(Vector3 world, out Vector2 p)
        {
            Vector2 uv = mapLayout.ToUv(world);
            p = Vector2.Scale(uv - new Vector2(0.5f, 0.5f), radarArea.rect.size);
            return uv.x >= 0f && uv.y >= 0f && uv.x <= 1f && uv.y <= 1f;
        }

        public void SetVisible(bool v)
        {
            foreach (var c in canvases) if (c != null && c.enabled != v) c.enabled = v;
            if (holoMap != null) holoMap.Visible = v;
        }

        // ── Gauges ──
        public static void FillH(RectTransform fill, float v)
        {
            if (fill == null) return;
            var a = fill.anchorMax;
            a.x = Mathf.Clamp01(v);
            fill.anchorMax = a;
        }

        public static void FillV(RectTransform fill, float v)
        {
            if (fill == null) return;
            var a = fill.anchorMax;
            a.y = Mathf.Clamp01(v);
            fill.anchorMax = a;
        }

        static void Set(Text t, string s)
        {
            if (t != null && t.text != s) t.text = s;
        }

        static void Set(Text t, string s, Color c)
        {
            if (t == null) return;
            if (t.text != s) t.text = s;
            t.color = c;
        }

        static void Tint(Graphic g, Color c)
        {
            if (g != null) g.color = c;
        }

        void LateUpdate()
        {
            if (ship == null || ship.Body == null) return;
            time += Time.deltaTime;
            if (HasCenter) UpdateCenter();
            UpdateLeft();
            UpdateFbw();
            UpdateRight();
        }

        /// <summary>A scene central HUD exists → used instead of the runtime central HUD.</summary>
        public bool HasCenter => centerCanvas != null;

        // ═════════════ Central HUD ═════════════
        void UpdateCenter()
        {
            var tr = ship.transform;
            Vector3 f = tr.forward;
            float pitch = Mathf.Asin(Mathf.Clamp(f.y, -1f, 1f)) * Mathf.Rad2Deg;
            float roll = Mathf.Atan2(tr.right.y, tr.up.y) * Mathf.Rad2Deg;   // + = left roll
            float heading = Mathf.Repeat(Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg, 360f);
            for (int i = 0; i < pitchTapes.Length && i < tapeBase.Length; i++)
                if (pitchTapes[i] != null) pitchTapes[i].anchoredPosition = tapeBase[i] + new Vector2(0f, -pitch * pitchUnitsPerDeg);
            for (int i = 0; i < headingStrips.Length && i < stripBase.Length; i++)
                if (headingStrips[i] != null) headingStrips[i].anchoredPosition = stripBase[i] + new Vector2(-heading * headingUnitsPerDeg, 0f);
            if (rollRing != null) rollRing.localRotation = Quaternion.Euler(0f, 0f, -roll);   // left roll → clockwise (Godot roll ring)
            if (downMarker != null)
            {
                downMarker.localRotation = Quaternion.Euler(0f, 0f, HmdGauges.DownAngle(tr, out float k));
                if (downGroup != null) downGroup.alpha = k;
            }
            Set(speedText, $"{ship.Speed:0}");
            Set(maxText, $"MAX {ship.EffectiveSpeedLimit:0}");
            float? agl = GroundProbe.AltitudeAgl(ship.transform.position);   // altitude above terrain (---- without terrain)
            Set(altText, agl.HasValue ? $"{agl.Value:0}" : "----");

            if (weapons != null)
            {
                var w = weapons;
                int cur = (int)w.Current;
                float gun = w.GunOverheatLeft > 0f ? 1f - w.GunOverheatLeft / Mathf.Max(w.gunOverheatCooldown, 0.01f) : 1f - w.GunHeat;
                FillV(gunHeatFill, gun);
                Color gc = w.GunOverheatLeft > 0f ? (Mathf.Sin(time * 12f) > 0f ? Threat : Dim) : w.GunHeat > 0.85f ? Orange : w.GunHeat > 0.6f ? Warning : White;
                Tint(gunHeatGraphic, Active(gc, cur == 0));
                float rifle = HmdGauges.RightBar(w, out bool rightLoading);   // with the cannon selected, cannon loading
                FillV(rifleAmmoFill, rifle);
                Tint(rifleAmmoGraphic, Active(rightLoading ? Warning : rifle <= 0.25f ? Orange : White, cur == 1 || cur == (int)Weapon.Cannon));

                var states = w.MissileSlotStates();
                for (int i = 0; i < missileSlots.Length; i++)
                {
                    if (missileSlots[i] == null) continue;
                    float v = i < states.Length ? states[i] : -1f;
                    Color mc = v >= 1f ? White : v >= 0f ? new Color(Warning.r, Warning.g, Warning.b, 0.25f + 0.5f * v) : new Color(0f, 0f, 0f, 0f);
                    missileSlots[i].color = Active(mc, cur == (int)Weapon.Missile);
                }
            }
            if (hud != null)
            {
                Tint(aiLine, hud.AiStateColor);
                hud.GetSysStatus(out string sys, out Color sc);
                Set(sysText, sys, sc);
            }
            int n = targeting != null ? targeting.IncomingCount() : 0;
            if (missileWarningText != null)
            {
                bool show = n > 0 && time % 0.5f < 0.32f;
                missileWarningText.enabled = show;
                if (show) Set(missileWarningText, n == 1 ? "!! MISSILE WARNING !!" : $"!! MISSILE WARNING x{n} !!");
            }
            if (display != null)
            {
                Set(gText, $"G {display.GLoad:0.0}", display.GLoad >= display.gOnset ? Warning : new Color(0.92f, 0.95f, 1f, 0.4f));
            }
        }

        /// <summary>Unselected weapons are dimmed (Godot _dim).</summary>
        static Color Active(Color c, bool active) => active ? c : new Color(c.r, c.g, c.b, c.a * 0.4f);

        // ═════════════ Left ═════════════
        void UpdateLeft()
        {
            // thrust
            bool fbwOn = fbw != null && fbw.IsActive;
            float thr = 0f;
            if (fbwOn)
            {
                var fo = fbw.LastOutput.force_body;
                thr = Mathf.Sqrt(fo.x * fo.x + fo.y * fo.y + fo.z * fo.z) / Mathf.Max(fbw.thrustForce * fbw.mainThrustRatio, 0.01f);
            }
            float lim = Mathf.Max(ship.EffectiveSpeedLimit, 1f);
            FillH(thrustFill, thr);
            FillH(speedFill, ship.Speed / lim);
            Set(thrustValue, fbwOn ? $"{Mathf.Clamp01(thr) * 100f:0}%" : "MAN");
            Set(speedValue, $"{ship.Speed:0}/{lim:0}");
            Set(boostText, ship.IsAiBoosting ? "<color=#ffaa33>AI EVADE BOOST</color>"
                : ship.IsBoosting ? $"<color=#ffaa33>OVERDRIVE {ship.BoostTimeLeft:0.0}s</color>" : $"BOOST {ship.BoostTimeLeft:0.0}s   x{ship.Bio.ThrustMultiplier():0.0}");

            // LAYA override (AI intervention authority)
            bool aiOn = bridge != null && bridge.aiEnabled;
            float auth = bridge != null ? bridge.EffectiveAuthority : 0f;
            FillH(authorityFill, auth);
            if (authorityCap != null && bridge != null)
            {
                float cap = bridge.maxAuthority;
                authorityCap.anchorMin = new Vector2(cap, authorityCap.anchorMin.y);
                authorityCap.anchorMax = new Vector2(cap, authorityCap.anchorMax.y);
            }
            Set(authorityValue, aiOn ? $"{auth * 100f:0}%" : "OFF");
            if (hud != null) Set(aiStateText, hud.AiStateName, hud.AiStateColor);
            bool[] active =
            {
                layers != null && layers.HardBasis() != "",
                layers != null && layers.eegLatch && bci != null && bci.OverrideLatched,
                layers != null && layers.EegReadiness() > 0.05f,
                layers != null && layers.PilotUnresponsive(),
            };
            bool[] enabledL = { layers != null && layers.eegHard, layers != null && layers.eegLatch, layers != null && layers.eegSoft, layers != null && layers.pilotFreeze };
            for (int i = 0; i < layerLamps.Length && i < 4; i++)
                if (layerLamps[i] != null) layerLamps[i].color = !aiOn || !enabledL[i] ? Dim : active[i] ? LampOn : new Color(1f, 1f, 1f, 0.35f);
            string ov = AiOverrideStatus.Text(ship, bridge);
            Set(overrideBasisText, ov != "" ? $"<color=#ffbf33>OVERRIDE  {ov}</color>"
                : bridge != null && !string.IsNullOrEmpty(bridge.TaskLabel) ? $"TASK  {bridge.TaskLabel}" : "<color=#8a929c>PILOT PRIORITY</color>");

            // EEG 4 channels
            bool on = bci != null && bci.IsActive;
            float ready = layers != null ? layers.EegReadiness() : bci != null ? bci.SoftReadiness : 0f;
            float[] vals = { bci != null ? bci.Panic : 0f, bci != null ? bci.Relax : 0f, bci != null ? bci.Load : 0f, ready };
            for (int i = 0; i < 4; i++)
            {
                if (i < eegFills.Length) FillH(eegFills[i], on ? vals[i] : 0f);
                if (i < eegValues.Length) Set(eegValues[i], on ? $"{vals[i]:0.00}" : "--");
            }
            Set(eegLinkText, bci == null ? "<color=#8a929c>NO RECEIVER</color>"
                : !bci.Online ? "<color=#ffcc44>LINK OFF</color>"
                : ship.manualBioOverride ? "<color=#ffcc44>LINK</color> SIM"
                : bci.Calibrated ? "<color=#77ff99>LINK</color> CAL" : "<color=#ffcc44>LINK</color> UNCAL");
            Color bioCol = ship.Bio == BioState.Panic ? Threat : ship.Bio == BioState.Focus ? new Color(0.65f, 0.85f, 1f, 0.9f) : new Color(0.6f, 1f, 0.72f, 0.9f);
            Set(bioStateText, ship.Bio.ToString().ToUpperInvariant(), bioCol);
        }

        // ═════════════ FBW mode · assist layer ═════════════
        static readonly Color LayerBase = new Color(0.55f, 0.95f, 1f, 0.6f);

        void UpdateFbw()
        {
            if (modes == null)
            {
                Set(fbwModeText, fbw != null ? fbw.Status : "MANUAL", new Color(0.92f, 0.95f, 1f, 0.4f));
                Set(fbwDetailText, "<color=#8a929c>NO MODE CONTROLLER</color>");
                for (int i = 0; i < fbwLayerLamps.Length; i++) Tint(fbwLayerLamps[i], Dim);
                return;
            }
            string mode = modes.Mode.ToString().ToUpperInvariant();
            if (modes.GroundSkimActive) mode += " SKIM";
            Set(fbwModeText, modes.IsBlending ? $"{mode} {modes.BlendProgress * 100f:0}%" : mode,
                modes.IsBlending || modes.GroundSkimActive ? Warning : White);
            // layer lamps: all off in Barebone (AI OFF), highlighted during temporary promotion · PANIC auto-evasion
            int eff = modes.AiSystemsEnabled ? (int)modes.EffectiveLayer : -1;
            for (int i = 0; i < fbwLayerLamps.Length; i++)
                Tint(fbwLayerLamps[i], i != eff ? Dim : modes.IsLayerOverridden || modes.PanicEvasionActive ? LampOn : LayerBase);
            string detail = (!modes.AiSystemsEnabled
                                ? "<color=#ff5544>AI OFF (BAREBONE: BCI · LLM · NIL)</color>"
                                : $"LLM {(modes.AllowsLlm ? "ON" : "--")}   NIL {(modes.AllowsNil ? "ON" : "--")}   ASSIST {modes.AiAssistWeight * 100f:0}%") +
                            $"\nFBW {(fbw != null ? fbw.Status : "MANUAL")}   TOP {ship.TopSpeed:0}   INTERVENE {modes.AiIntervention * 100f:0}%";
            if (!modes.SkimAllowedInMode) detail += "\n<color=#8a929c>GROUND SKIM N/A</color>";
            else if (modes.GroundSkimActive) detail += $"\n<color=#ffb840>GROUND SKIM  AGL {modes.GroundAltitude:0} m  (ASC/DESC ONLY)</color>";
            else detail += $"\n<color=#8a929c>GROUND SKIM OFF  AGL {(float.IsInfinity(modes.GroundAltitude) ? "--" : modes.GroundAltitude.ToString("0"))} m</color>";
            if (modes.PitchLocked) detail += "\n<color=#ffb840>PITCH LOCK 0°  (ASC/DESC ONLY)</color>";
            else if (modes.PitchAtLimit) detail += $"\n<color=#ffb840>PITCH LIMIT {(modes.LevelPitch >= 0f ? "+" : "-")}{modes.normalPitchLimit:0}°</color>";
            if (modes.PanicEvasionActive) detail += $"\n<color=#ff4433>PANIC → OPENDECIDER EVADE {modes.PanicEvasionTimeLeft:0.0}s</color>";
            if (modes.IsLayerOverridden) detail += $"\n<color=#ffbf33>LAYER OVERRIDE {modes.LayerOverrideTimeLeft:0.0}s</color>";
            if (modes.GcasActive) detail += "\n<color=#ff4433>AUTO-GCAS</color>";
            if (modes.CriticalThreat) detail += $"\n<color=#ff4433>CRITICAL {modes.CriticalReason}</color>";
            if (!string.IsNullOrEmpty(modes.Source)) detail += $"\n<color=#8a929c>SRC {modes.Source}</color>";
            Set(fbwDetailText, detail);
        }

        // ═════════════ Radar · RWR · console text ═════════════
        void UpdateRight()
        {
            if (hud != null)
            {
                Set(weaponSystemText, hud.WeaponSystemText);
                Set(consoleStatusText, hud.ConsoleStatusText);
            }
            float range = targeting != null ? targeting.irstRange : 2000f;
            var lockT = targeting != null ? targeting.LockTarget : null;
            bool blink = time % 0.4f < 0.26f;
            Transform tr = ship.transform;

            // full terrain map (north up): own ship · IRST range · IRST contacts
            int nb = 0;
            if (MapActive && radarArea != null)
            {
                Vector2 size = radarArea.rect.size;
                MapPoint(tr.position, out var me);
                me = Vector2.Max(Vector2.Min(me, size * 0.5f), -size * 0.5f);   // clamp to the edge if off the map
                Vector3 f = tr.forward;
                float heading = Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
                ownMarker.anchoredPosition = me;
                ownMarker.localRotation = Quaternion.Euler(0f, 0f, -heading);   // north up → heading clockwise
                float ringD = 2f * range / mapLayout.Size.x * size.x;
                sensorRing.anchoredPosition = me;
                sensorRing.sizeDelta = new Vector2(ringD, ringD);
                if (radarBlipTemplate != null && targeting != null)
                    foreach (var t in Targetable.All)
                    {
                        if (!t.IsEnemyShip || !t.IsAlive || !targeting.IsIrstTracked(t)) continue;
                        if (!MapPoint(t.Position, out var p)) continue;
                        var b = Pool(blips, radarBlipTemplate, radarArea, nb++);
                        b.anchoredPosition = p;
                        var g = b.GetComponent<Graphic>();
                        if (g != null) g.color = t == lockT ? LockedC : Contact;
                        b.localScale = Vector3.one * (t.Position.y >= tr.position.y ? 0.8f : 0.55f);   // smaller if below me
                    }
                DrawMapZones(size, blink);
                ownMarker.SetAsLastSibling();
                for (int i = nb; i < blips.Count; i++) blips[i].gameObject.SetActive(false);
                Set(radarLabel, MapZoneCount > 0
                    ? $"MAP  {mapLayout.Size.x / 1000f:0.#} × {mapLayout.Size.y / 1000f:0.#} KM   CONTACTS {nb}   THREAT ZONES {MapZoneCount}"
                    : $"MAP  {mapLayout.Size.x / 1000f:0.#} × {mapLayout.Size.y / 1000f:0.#} KM   CONTACTS {nb}");
            }
            // radar (plan view, up = nose): IRST contacts — when there's no terrain map
            else if (radarArea != null && radarBlipTemplate != null && targeting != null)
            {
                float R = Mathf.Min(radarArea.rect.width, radarArea.rect.height) * 0.5f;
                foreach (var t in Targetable.All)
                {
                    if (!t.IsEnemyShip || !t.IsAlive || !targeting.IsIrstTracked(t)) continue;
                    Vector3 l = tr.InverseTransformPoint(t.Position) / range;
                    if (new Vector2(l.x, l.z).magnitude > 1f) continue;
                    var b = Pool(blips, radarBlipTemplate, radarArea, nb++);
                    b.anchoredPosition = new Vector2(l.x, l.z) * R;
                    var g = b.GetComponent<Graphic>();
                    if (g != null) g.color = t == lockT ? LockedC : Contact;
                    b.localScale = Vector3.one * (l.y >= 0f ? 1f : 0.7f);   // contacts below are smaller
                }
            }
            if (!MapActive)
            {
                for (int i = nb; i < blips.Count; i++) blips[i].gameObject.SetActive(false);
                Set(radarLabel, $"RADAR  {range / 1000f:0.0} KM   CONTACTS {nb}");
            }

            // RWR: missiles aimed at me · enemies that detected me · IRST contacts (closer toward the center)
            int ns = 0, nMsl = 0;
            if (rwrArea != null && rwrSymbolTemplate != null)
            {
                float R = Mathf.Min(rwrArea.rect.width, rwrArea.rect.height) * 0.5f;
                if (rwrThreats == null) rwrThreats = ThreatManager.Of(tr);
                if (rwrSelf == null) rwrSelf = Targetable.Of(tr);
                foreach (var t in Targetable.All)
                {
                    if (t.faction != Faction.Enemy || !t.IsAlive) continue;
                    bool mine = t.IsMissile && t.Missile.target != null && t.Missile.target.transform == tr;
                    if (t.IsMissile && !mine) continue;
                    if (mine && !RwrSymbols.MissileShown(t.Missile, rwrThreats)) continue;   // MANPADS: no warning until IRST picks up the plume
                    bool engaged = false, aaa = false, aaaLock = false;
                    if (!t.IsMissile)
                    {
                        if (RwrSymbols.IsPassive(t)) continue;                              // MANPADS gunner: passive
                        if (RwrSymbols.TryAaa(t, tr.position, rwrSelf, out bool aaaShow, out aaaLock))
                        {
                            if (!aaaShow) continue;                                         // optical mode · out of range: silent
                            aaa = true;
                            engaged = aaaLock;
                        }
                        else
                        {
                            var lc = t.GetComponent<EnemyLauncher>();
                            engaged = lc != null ? lc.Engaged : t.GetComponent<EnemyBot>()?.Engaged ?? false;
                            if (!engaged && (targeting == null || !targeting.IsIrstTracked(t))) continue;
                        }
                    }
                    Vector3 l = tr.InverseTransformPoint(t.Position);
                    float dist = l.magnitude;
                    if (!t.IsMissile && !aaa && dist > range) continue;
                    float az = Mathf.Atan2(l.x, l.z);
                    float rr = R * Mathf.Lerp(0.22f, 1f, Mathf.Clamp01(dist / range));
                    var s = Pool(rwrSymbols, rwrSymbolTemplate, rwrArea, ns++);
                    s.rectTransform.anchoredPosition = new Vector2(Mathf.Sin(az), Mathf.Cos(az)) * rr;
                    if (mine)
                    {
                        nMsl++;
                        s.text = RwrSymbols.MissileLabel(t.Missile);
                        s.color = blink ? Incoming : new Color(Incoming.r, Incoming.g, Incoming.b, 0.35f);
                    }
                    else if (aaa)
                    {
                        s.text = aaaLock ? "<" + RwrSymbols.Aaa + ">" : RwrSymbols.Aaa;
                        s.color = aaaLock ? (blink ? Incoming : new Color(Incoming.r, Incoming.g, Incoming.b, 0.35f)) : Engaged;
                    }
                    else
                    {
                        s.text = engaged ? (t.kind == ContactKind.Launcher ? "<L>" : "<B>") : t.kind == ContactKind.Launcher ? "L" : "B";
                        s.color = t == lockT ? LockedC : engaged ? Engaged : EnemyOut;
                    }
                }
            }
            for (int i = ns; i < rwrSymbols.Count; i++) rwrSymbols[i].gameObject.SetActive(false);
            if (rwrLabel != null)
                Set(rwrLabel, nMsl > 0 ? $"RWR   MSL x{nMsl}" : $"RWR   THREATS {ns}", nMsl > 0 && blink ? Threat : White);
        }

        ThreatManager rwrThreats;
        Targetable rwrSelf;

        // ═════════════ Threat zones on the map ═════════════
        /// <summary>
        /// Draws ThreatZones on the map (north up) as outlines only (unfilled — so the map isn't covered): dome = ground circle, SAM missile = seeker wedge
        /// (horizontal projection), threat source = dot. Lines leaving the map are skipped. Blinks while locking; zones only remembered after detection drops are dimmed.
        /// </summary>
        void DrawMapZones(Vector2 size, bool blink)
        {
            MapZoneCount = 0;
            if (zonePen == null) return;
            zonePen.Begin();
            if (zones != null)
            {
                float mpp = size.x / mapLayout.Size.x;   // map units / m
                var rect = new Rect(-size * 0.5f, size);
                var list = zones.Zones;
                for (int i = 0; i < list.Count; i++)
                {
                    var z = list[i];
                    MapPoint(z.center, out var c);
                    Color col = zones.ColorOf(z.kind);
                    float fade = z.active ? 1f : 0.45f;
                    float r = z.radius * mpp;
                    zonePoly.Clear();
                    if (z.kind == ThreatZones.Kind.SamMissile)
                    {
                        Vector3 f = z.rotation * Vector3.forward;
                        float hz = new Vector2(f.x, f.z).magnitude;
                        float az = Mathf.Atan2(f.z, f.x);   // map angle (x = east, y = north)
                        float half = Mathf.Min(z.halfAngleDeg * Mathf.Deg2Rad / Mathf.Max(hz, 0.25f), Mathf.PI * 0.95f);   // wider when looking down
                        zonePoly.Add(c);
                        for (int k = 0; k <= 24; k++) zonePoly.Add(c + Dir2(Mathf.Lerp(az - half, az + half, k / 24f)) * r * Mathf.Max(hz, 0.25f));
                    }
                    else
                        for (int k = 0; k < 64; k++) zonePoly.Add(c + Dir2(k * Mathf.PI * 2f / 64f) * r);
                    if (!ClipToRect(zonePoly, rect, zoneClip)) continue;   // skipped if it doesn't touch the map at all
                    Color edge = new Color(col.r, col.g, col.b, (z.locking && !blink ? 0.3f : 0.95f) * fade);
                    for (int k = 0; k < zonePoly.Count; k++)
                    {
                        Vector2 a = zonePoly[k], b = zonePoly[(k + 1) % zonePoly.Count];
                        if (rect.Contains(a) && rect.Contains(b)) zonePen.Line(a, b, edge, z.active ? 2f : 1.5f);
                    }
                    if (rect.Contains(c)) zonePen.Dot(c, 3.5f, edge);
                    MapZoneCount++;
                }
            }
            zonePen.End();
        }

        static Vector2 Dir2(float a) => new Vector2(Mathf.Cos(a), Mathf.Sin(a));

        /// <summary>Clips a convex polygon to a rectangle (Sutherland–Hodgman). false if nothing remains.</summary>
        bool ClipToRect(List<Vector2> poly, Rect r, List<Vector2> outPoly)
        {
            outPoly.Clear();
            outPoly.AddRange(poly);
            for (int e = 0; e < 4 && outPoly.Count > 0; e++)
            {
                zoneTmp.Clear();
                zoneTmp.AddRange(outPoly);
                outPoly.Clear();
                for (int i = 0; i < zoneTmp.Count; i++)
                {
                    Vector2 a = zoneTmp[i], b = zoneTmp[(i + 1) % zoneTmp.Count];
                    bool ia = Inside(a, r, e), ib = Inside(b, r, e);
                    if (ia) outPoly.Add(a);
                    if (ia != ib) outPoly.Add(Cross(a, b, r, e));
                }
            }
            return outPoly.Count >= 3;
        }

        static bool Inside(Vector2 p, Rect r, int e) => e switch
        {
            0 => p.x >= r.xMin,
            1 => p.x <= r.xMax,
            2 => p.y >= r.yMin,
            _ => p.y <= r.yMax,
        };

        static Vector2 Cross(Vector2 a, Vector2 b, Rect r, int e)
        {
            float t = e switch
            {
                0 => (r.xMin - a.x) / (b.x - a.x),
                1 => (r.xMax - a.x) / (b.x - a.x),
                2 => (r.yMin - a.y) / (b.y - a.y),
                _ => (r.yMax - a.y) / (b.y - a.y),
            };
            return Vector2.Lerp(a, b, t);
        }

        static RectTransform Pool(List<RectTransform> list, RectTransform template, RectTransform parent, int i)
        {
            while (list.Count <= i)
            {
                var c = Instantiate(template, parent, false);
                c.name = template.name.Replace("Template", "") + list.Count;
                list.Add(c);
            }
            var r = list[i];
            if (!r.gameObject.activeSelf) r.gameObject.SetActive(true);
            return r;
        }

        static Text Pool(List<Text> list, Text template, RectTransform parent, int i)
        {
            while (list.Count <= i)
            {
                var c = Instantiate(template, parent, false);
                c.name = template.name.Replace("Template", "") + list.Count;
                list.Add(c);
            }
            var r = list[i];
            if (!r.gameObject.activeSelf) r.gameObject.SetActive(true);
            return r;
        }

        /// <summary>Test: number of radar · RWR markers currently shown.</summary>
        public int ActiveRadarBlips { get { int n = 0; foreach (var b in blips) if (b.gameObject.activeSelf) n++; return n; } }
        public int ActiveRwrSymbols { get { int n = 0; foreach (var s in rwrSymbols) if (s.gameObject.activeSelf) n++; return n; } }
    }
}
