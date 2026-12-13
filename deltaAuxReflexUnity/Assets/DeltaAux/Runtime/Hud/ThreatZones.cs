using System.Collections.Generic;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;
using UnityEngine.Rendering;

namespace DeltaAux.Hud
{
    /// <summary>
    /// Threat zones — the list shared by the all-around display Radar layer (3D shells) and the lap console's right map.
    ///   SAM  (yellow)    known only once a SamSite radar detects me (me in Contacts · locked) → detection range hemisphere (radius = maxRange × (my RCS / 5 m²)^¼)
    ///   SPAA (magenta)   known only once a SpaagSite fire-control radar detects me → same hemisphere
    ///   Once known, SAMs · SPAAs stay until destroyed even if detection stops (radar off or optical mode) — active = currently detecting me (within detectHold)
    ///   SAM missile (orange) radar-seeker missile targeting me → seeker cone (half-angle · range) — moves with the missile
    ///   MANPADS (white)  passive, so no warning → position updated only while the IRST sees the gunner; engagement hemisphere at the last seen spot (height = altitude ceiling)
    /// Destroyed emitters are removed. Missile cones exist only while that missile targets me.
    /// With showShells = true, translucent shells (DeltaAux/ThreatShell) are drawn in the world (enabled by TacticalHud's Radar layer).
    /// Overlapping zones: the surface fill of all shells together is one layer (stencil); only the grid · ground band overlap → the view stays clear even inside several hemispheres.
    /// </summary>
    [DefaultExecutionOrder(-50)]
    [DisallowMultipleComponent]
    public sealed class ThreatZones : MonoBehaviour
    {
        public enum Kind { Sam, Spaa, SamMissile, Manpads }

        public struct Zone
        {
            public Kind kind;
            /// <summary>Hemisphere center · cone apex (world).</summary>
            public Vector3 center;
            /// <summary>Cone direction (+Z = seeker forward).</summary>
            public Quaternion rotation;
            public float radius, height, halfAngleDeg;
            /// <summary>Locked on me (blinking).</summary>
            public bool locking;
            /// <summary>Currently detecting · seeing me (otherwise only remembered — dimmed).</summary>
            public bool active;
            /// <summary>Time since the last detection · sighting (s).</summary>
            public float age;
            public Component source;
        }

        public const string ShellShaderName = "DeltaAux/ThreatShell";

        [Tooltip("Draw 3D shells in the world (TacticalHud Radar layer)")]
        public bool showShells;
        [Tooltip("Treated as 'currently detecting' until this long (s) after detection stops (avoids flicker between search cycles). The zone itself remains")]
        [Min(0f)] public float detectHold = 3f;
        public Color samColor = new Color(1f, 0.9f, 0.12f, 1f);
        public Color samMissileColor = new Color(1f, 0.5f, 0.08f, 1f);
        public Color spaaColor = new Color(1f, 0.15f, 0.9f, 1f);
        public Color manpadsColor = new Color(0.95f, 0.95f, 0.95f, 1f);
        [Tooltip("Shell facing opacity (painted as a single layer even when overlapping)")]
        [Range(0f, 1f)] public float shellAlpha = 0.06f;
        [Tooltip("Shell edge (grazing angle) opacity")]
        [Range(0f, 1f)] public float rimAlpha = 0.3f;
        [Tooltip("Lat/long grid line opacity (each zone's boundary stays visible where they overlap)")]
        [Range(0f, 1f)] public float gridAlpha = 0.12f;
        [Tooltip("Ground band (hemisphere) · rim (cone) opacity")]
        [Range(0f, 1f)] public float bandAlpha = 0.55f;
        [Tooltip("Empty = created at runtime from DeltaAux/ThreatShell")]
        public Material shellMaterial;

        public IReadOnlyList<Zone> Zones => zones;
        public int ShellCount { get; private set; }

        public Color ColorOf(Kind k) => k switch
        {
            Kind.Sam => samColor,
            Kind.Spaa => spaaColor,
            Kind.SamMissile => samMissileColor,
            _ => manpadsColor,
        };

        public static string LabelOf(Kind k) => k switch
        {
            Kind.Sam => "SAM",
            Kind.Spaa => "SPAA",
            Kind.SamMissile => "MSL",
            _ => "MANPADS",
        };

        public static ThreatZones Of(Component c)
        {
            if (c == null) return null;
            var z = c.GetComponentInParent<ThreatZones>();
            return z != null ? z : c.gameObject.AddComponent<ThreatZones>();
        }

        readonly List<Zone> zones = new List<Zone>();
        readonly Dictionary<RadarSensor, float> lastDetect = new Dictionary<RadarSensor, float>();
        readonly Dictionary<RadarSensor, Component> owners = new Dictionary<RadarSensor, Component>();
        readonly Dictionary<ManpadsSite, Vector3> manpadsPos = new Dictionary<ManpadsSite, Vector3>();
        readonly Dictionary<ManpadsSite, float> manpadsSeen = new Dictionary<ManpadsSite, float>();
        readonly List<ManpadsSite> drop = new List<ManpadsSite>();
        readonly List<RadarSensor> dropRadar = new List<RadarSensor>();
        Targetable self;
        ShipTargeting targeting;
        ThreatManager threats;

        void OnEnable() => FloatingOrigin.Shifted += OnShift;
        void OnDisable()
        {
            FloatingOrigin.Shifted -= OnShift;
            for (int i = 0; i < shells.Count; i++) if (shells[i] != null) shells[i].gameObject.SetActive(false);
        }

        void OnShift(Vector3 delta)
        {
            drop.Clear();
            drop.AddRange(manpadsPos.Keys);
            foreach (var m in drop) manpadsPos[m] += delta;
        }

        void OnDestroy()
        {
            if (shellRoot != null) Destroy(shellRoot.gameObject);
            if (domeMesh != null) Destroy(domeMesh);
            foreach (var m in coneMeshes.Values) if (m != null) Destroy(m);
            if (tempMat != null) Destroy(tempMat);
        }

        void LateUpdate()
        {
            Refresh();
            UpdateShells();
        }

        // ═════════════ List ═════════════

        /// <summary>Rebuilds the list from the current state (can be called directly from tests).</summary>
        public void Refresh()
        {
            if (self == null) self = Targetable.Of(this);
            if (targeting == null) targeting = GetComponent<ShipTargeting>();
            if (threats == null) threats = ThreatManager.Of(this);
            zones.Clear();
            float now = Time.time;

            // SAM · SPAA radars: known only once they detect me (remembered)
            var radars = RadarSensor.Active;
            for (int i = 0; i < radars.Count; i++)
            {
                var r = radars[i];
                if (r == null || !r.isActiveAndEnabled || r.HostMissile != null) continue;
                if (self != null ? r.faction == self.faction : r.faction != Faction.Enemy) continue;
                if (OwnerOf(r) == null) continue;
                if (RwrSymbols.Detects(r, self)) lastDetect[r] = now;
            }
            dropRadar.Clear();
            foreach (var kv in lastDetect)
            {
                var r = kv.Key;
                var owner = r != null ? OwnerOf(r) : null;
                bool sam = owner is SamSite;
                bool alive = owner != null && (sam ? ((SamSite)owner).IsAlive : ((SpaagSite)owner).IsAlive);
                if (!alive) { dropRadar.Add(r); continue; }
                float age = now - kv.Value;
                float R = EffectiveRange(r);
                zones.Add(new Zone
                {
                    kind = sam ? Kind.Sam : Kind.Spaa, center = r.Origin, rotation = Quaternion.identity,
                    radius = R, height = R, locking = self != null && r.IsLocking(self),
                    active = age <= detectHold, age = age, source = owner,
                });
            }
            foreach (var r in dropRadar) lastDetect.Remove(r);

            // radar-seeker missiles targeting me: seeker cones
            var all = Targetable.All;
            for (int i = 0; i < all.Count; i++)
            {
                var tg = all[i];
                if (tg == null || !tg.IsAlive || !tg.IsMissile) continue;
                if (self != null ? tg.faction == self.faction : tg.faction != Faction.Enemy) continue;
                if (!(tg.Missile is MissileController mc) || mc.SeekerRadar == null) continue;
                if (mc.target == null || mc.target.transform != transform || !RwrSymbols.MissileShown(mc, threats)) continue;
                var sr = mc.SeekerRadar;
                var fr = sr.antenna != null ? sr.antenna : sr.transform;
                zones.Add(new Zone
                {
                    kind = Kind.SamMissile, center = sr.Origin, rotation = fr.rotation,
                    radius = EffectiveRange(sr), halfAngleDeg = Mathf.Clamp(Mathf.Max(sr.azimuthHalfDeg, sr.elevationHalfDeg), 1f, 89f),
                    locking = self != null && sr.IsLocking(self), active = true, source = mc,
                });
            }

            // MANPADS: position updated only while seen (IRST tracking)
            var mp = ManpadsSite.Active;
            for (int i = 0; i < mp.Count; i++)
            {
                var m = mp[i];
                if (m == null || !m.IsAlive) continue;
                var mt = m.GetComponent<Targetable>();
                if (mt != null && targeting != null && targeting.IsIrstTracked(mt))
                {
                    manpadsPos[m] = m.transform.position;
                    manpadsSeen[m] = now;
                }
            }
            drop.Clear();
            foreach (var kv in manpadsPos)
            {
                var m = kv.Key;
                if (m == null || !m.IsAlive) { drop.Add(m); continue; }
                float age = now - manpadsSeen[m];
                zones.Add(new Zone
                {
                    kind = Kind.Manpads, center = kv.Value, rotation = Quaternion.identity,
                    radius = m.engagementRange, height = Mathf.Min(m.altitudeCeiling, m.engagementRange),
                    locking = age < 0.1f && self != null && m.Target == self && m.IsLocking, active = age < 0.1f, age = age, source = m,
                });
            }
            foreach (var m in drop)
            {
                manpadsPos.Remove(m);
                manpadsSeen.Remove(m);
            }
        }

        Component OwnerOf(RadarSensor r)
        {
            if (owners.TryGetValue(r, out var o)) return o;
            Component c = r.GetComponentInParent<SamSite>();
            if (c == null) c = r.GetComponentInParent<SpaagSite>();
            owners[r] = c;   // remembered as null if absent (enemy aircraft radars etc. — not shown)
            return c;
        }

        /// <summary>Distance at which this radar picks me up (my RCS) (m, no clutter).</summary>
        public float EffectiveRange(RadarSensor r)
        {
            float rcs = self != null ? SignatureProfile.RcsOf(self) : SignatureProfile.DefaultRcs;
            return r.maxRange * Mathf.Pow(Mathf.Max(rcs, 0.01f) / SignatureProfile.DefaultRcs, 0.25f);
        }

        // ═════════════ 3D shells ═════════════

        static readonly int ColorId = Shader.PropertyToID("_Color"), AlphaId = Shader.PropertyToID("_Alpha"),
            RimId = Shader.PropertyToID("_RimAlpha"), GridAlphaId = Shader.PropertyToID("_GridAlpha"), BandAlphaId = Shader.PropertyToID("_BandAlpha"), BandAtId = Shader.PropertyToID("_BandAt"), GridId = Shader.PropertyToID("_Grid");

        Transform shellRoot;
        readonly List<MeshRenderer> shells = new List<MeshRenderer>();
        Mesh domeMesh;
        readonly Dictionary<int, Mesh> coneMeshes = new Dictionary<int, Mesh>();
        Material tempMat;
        MaterialPropertyBlock mpb;
        bool warned;

        void UpdateShells()
        {
            int n = 0;
            if (showShells && Mat() != null)
            {
                float time = Time.time;
                for (int i = 0; i < zones.Count; i++)
                {
                    var z = zones[i];
                    var r = Shell(n++);
                    var t = r.transform;
                    bool cone = z.kind == Kind.SamMissile;
                    var mf = r.GetComponent<MeshFilter>();
                    var mesh = cone ? Cone(z.halfAngleDeg) : Dome();
                    if (mf.sharedMesh != mesh) mf.sharedMesh = mesh;
                    t.SetPositionAndRotation(z.center, z.rotation);
                    t.localScale = cone ? Vector3.one * z.radius : new Vector3(z.radius, z.height, z.radius);
                    var c = ColorOf(z.kind);
                    if (z.locking) c.a *= 0.55f + 0.45f * Mathf.Abs(Mathf.Sin(time * Mathf.PI * 2.5f));
                    if (!z.active) c.a *= 0.5f;   // dim zones that are only remembered
                    mpb.SetColor(ColorId, c);
                    mpb.SetFloat(AlphaId, shellAlpha);
                    mpb.SetFloat(RimId, rimAlpha);
                    mpb.SetFloat(GridAlphaId, gridAlpha);
                    mpb.SetFloat(BandAlphaId, bandAlpha);
                    mpb.SetFloat(BandAtId, cone ? 1f : 0f);
                    mpb.SetVector(GridId, cone ? new Vector4(12f, 4f, 0f, 0f) : new Vector4(16f, 6f, 0f, 0f));
                    r.SetPropertyBlock(mpb);
                }
            }
            for (int i = n; i < shells.Count; i++)
                if (shells[i] != null && shells[i].gameObject.activeSelf) shells[i].gameObject.SetActive(false);
            ShellCount = n;
        }

        Material Mat()
        {
            if (shellMaterial != null) return shellMaterial;
            if (tempMat != null) return tempMat;
            var sh = Shader.Find(ShellShaderName);
            if (sh == null)
            {
                if (!warned) Debug.LogWarning($"[ThreatZones] {ShellShaderName} shader not found — 3D zones not shown");
                warned = true;
                return null;
            }
            tempMat = new Material(sh) { name = "ThreatShell (temp)", hideFlags = HideFlags.HideAndDontSave };
            return tempMat;
        }

        MeshRenderer Shell(int i)
        {
            mpb ??= new MaterialPropertyBlock();
            if (shellRoot == null)
                shellRoot = new GameObject("ThreatZoneShells") { hideFlags = HideFlags.DontSave }.transform;   // world root (does not follow the ship)
            while (shells.Count <= i)
            {
                var go = new GameObject($"Shell {shells.Count}", typeof(MeshFilter), typeof(MeshRenderer)) { hideFlags = HideFlags.DontSave };
                go.transform.SetParent(shellRoot, false);
                var mr = go.GetComponent<MeshRenderer>();
                mr.sharedMaterial = Mat();
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
                mr.lightProbeUsage = LightProbeUsage.Off;
                mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
                mr.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
                shells.Add(mr);
            }
            var r = shells[i];
            if (!r.gameObject.activeSelf) r.gameObject.SetActive(true);
            return r;
        }

        /// <summary>Hemisphere (radius 1, down to 10° below the equator — no gaps over dips in the terrain). uv = (longitude, latitude 0 = equator · 1 = top).</summary>
        Mesh Dome()
        {
            if (domeMesh != null) return domeMesh;
            const int lon = 64, lat = 20;
            const float latMin = -10f;
            var v = new List<Vector3>();
            var nrm = new List<Vector3>();
            var uv = new List<Vector2>();
            var idx = new List<int>();
            for (int j = 0; j <= lat; j++)
            {
                float la = Mathf.Lerp(latMin, 90f, (float)j / lat) * Mathf.Deg2Rad;
                for (int i = 0; i <= lon; i++)
                {
                    float lo = i * Mathf.PI * 2f / lon;
                    var p = new Vector3(Mathf.Cos(la) * Mathf.Sin(lo), Mathf.Sin(la), Mathf.Cos(la) * Mathf.Cos(lo));
                    v.Add(p);
                    nrm.Add(p);
                    uv.Add(new Vector2((float)i / lon, la * Mathf.Rad2Deg / 90f));
                }
            }
            for (int j = 0; j < lat; j++)
                for (int i = 0; i < lon; i++)
                {
                    int a = j * (lon + 1) + i, b = a + lon + 1;
                    idx.Add(a); idx.Add(b); idx.Add(a + 1);
                    idx.Add(a + 1); idx.Add(b); idx.Add(b + 1);
                }
            domeMesh = Build("ThreatDome", v, nrm, uv, idx);
            return domeMesh;
        }

        /// <summary>Seeker cone (apex at the origin, +Z, length 1): sides + spherical cap at the end. uv.y = 0 apex → 1 end.</summary>
        Mesh Cone(float halfDeg)
        {
            int key = Mathf.RoundToInt(halfDeg * 2f);
            if (coneMeshes.TryGetValue(key, out var m) && m != null) return m;
            const int seg = 48, rings = 8, capRings = 6;
            float th = key * 0.5f * Mathf.Deg2Rad;
            var v = new List<Vector3>();
            var nrm = new List<Vector3>();
            var uv = new List<Vector2>();
            var idx = new List<int>();
            Vector3 Dir(float polar, float az) => new Vector3(Mathf.Sin(polar) * Mathf.Cos(az), Mathf.Sin(polar) * Mathf.Sin(az), Mathf.Cos(polar));
            // sides: apex → rim
            for (int j = 0; j <= rings; j++)
            {
                float t = (float)j / rings;
                for (int i = 0; i <= seg; i++)
                {
                    float az = i * Mathf.PI * 2f / seg;
                    Vector3 d = Dir(th, az);
                    v.Add(d * t);
                    nrm.Add(Vector3.Cross(Vector3.Cross(Vector3.forward, d), d).normalized * -1f);
                    uv.Add(new Vector2((float)i / seg, t));
                }
            }
            for (int j = 0; j < rings; j++)
                for (int i = 0; i < seg; i++)
                {
                    int a = j * (seg + 1) + i, b = a + seg + 1;
                    idx.Add(a); idx.Add(b); idx.Add(a + 1);
                    idx.Add(a + 1); idx.Add(b); idx.Add(b + 1);
                }
            // cap: axis (polar angle 0) → rim (polar angle th), radius 1
            int start = v.Count;
            for (int j = 0; j <= capRings; j++)
            {
                float polar = th * j / capRings;
                for (int i = 0; i <= seg; i++)
                {
                    Vector3 d = Dir(polar, i * Mathf.PI * 2f / seg);
                    v.Add(d);
                    nrm.Add(d);
                    uv.Add(new Vector2((float)i / seg, Mathf.Lerp(1.08f, 1f, (float)j / capRings)));
                }
            }
            for (int j = 0; j < capRings; j++)
                for (int i = 0; i < seg; i++)
                {
                    int a = start + j * (seg + 1) + i, b = a + seg + 1;
                    idx.Add(a); idx.Add(b); idx.Add(a + 1);
                    idx.Add(a + 1); idx.Add(b); idx.Add(b + 1);
                }
            m = Build($"ThreatCone {key * 0.5f:0.#}", v, nrm, uv, idx);
            coneMeshes[key] = m;
            return m;
        }

        static Mesh Build(string name, List<Vector3> v, List<Vector3> n, List<Vector2> uv, List<int> idx)
        {
            var m = new Mesh { name = name, hideFlags = HideFlags.DontSave };
            m.SetVertices(v);
            m.SetNormals(n);
            m.SetUVs(0, uv);
            m.SetTriangles(idx, 0);
            m.RecalculateBounds();
            return m;
        }
    }
}
