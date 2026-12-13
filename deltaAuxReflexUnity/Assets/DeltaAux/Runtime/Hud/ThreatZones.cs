using System.Collections.Generic;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;
using UnityEngine.Rendering;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 위협 영역 — 전방위 디스플레이 Radar 레이어(3D 껍질)와 랩 콘솔 오른쪽 지도가 같이 쓰는 목록.
    ///   SAM  (노랑)   SamSite 레이더가 나를 탐지(Contacts에 나 · 락온)해야 알게 됨 → 탐지 범위 반구 (반경 = maxRange × (내 RCS / 5 m²)^¼)
    ///   SPAA (마젠타) SpaagSite 사격 통제 레이더가 나를 탐지해야 알게 됨 → 같은 반구
    ///   한 번 알게 된 SAM · SPAA는 탐지가 끊겨도 (레이더를 끄거나 광학 모드여도) 파괴될 때까지 남음 — active = 지금 나를 탐지 중(detectHold 안)
    ///   SAM 미사일 (주황) 나를 노리는 레이더 탐색기 미사일 → 탐색기 콘(원뿔, 반각 · 사거리) — 미사일을 따라 움직임
    ///   MANPADS (흰색) 패시브라 경보 없음 → IRST로 그 사수를 본 동안만 위치 갱신, 마지막으로 본 자리에 교전 범위 반구 (높이 = 고도 한계)
    /// 파괴된 위협원은 지움. 미사일 원뿔은 그 미사일이 나를 노리는 동안만.
    /// showShells = true면 월드에 반투명 껍질(DeltaAux/ThreatShell)을 그린다 (TacticalHud의 Radar 레이어가 켬).
    /// 겹친 영역: 면 채움은 모든 껍질 합쳐 한 겹(스텐실), 격자 · 지면 띠만 겹쳐 보임 → 여러 반구 안에서도 시야가 막히지 않음.
    /// </summary>
    [DefaultExecutionOrder(-50)]
    [DisallowMultipleComponent]
    public sealed class ThreatZones : MonoBehaviour
    {
        public enum Kind { Sam, Spaa, SamMissile, Manpads }

        public struct Zone
        {
            public Kind kind;
            /// <summary>반구 중심 · 원뿔 꼭짓점 (월드).</summary>
            public Vector3 center;
            /// <summary>원뿔 방향 (+Z = 탐색기 정면).</summary>
            public Quaternion rotation;
            public float radius, height, halfAngleDeg;
            /// <summary>나를 락온 중 (깜빡임).</summary>
            public bool locking;
            /// <summary>지금 나를 탐지 · 목격 중 (아니면 기억만 — 흐리게).</summary>
            public bool active;
            /// <summary>마지막 탐지 · 목격 뒤 지난 시간 (s).</summary>
            public float age;
            public Component source;
        }

        public const string ShellShaderName = "DeltaAux/ThreatShell";

        [Tooltip("월드에 3D 껍질을 그림 (TacticalHud Radar 레이어)")]
        public bool showShells;
        [Tooltip("탐지가 끊긴 뒤 이 시간(s)까지는 '지금 탐지 중'으로 봄 (탐색 주기 사이 깜빡임 방지). 영역 자체는 계속 남음")]
        [Min(0f)] public float detectHold = 3f;
        public Color samColor = new Color(1f, 0.9f, 0.12f, 1f);
        public Color samMissileColor = new Color(1f, 0.5f, 0.08f, 1f);
        public Color spaaColor = new Color(1f, 0.15f, 0.9f, 1f);
        public Color manpadsColor = new Color(0.95f, 0.95f, 0.95f, 1f);
        [Tooltip("껍질 정면 불투명도 (겹쳐도 한 겹만 칠함)")]
        [Range(0f, 1f)] public float shellAlpha = 0.06f;
        [Tooltip("껍질 가장자리(비스듬히 보이는 곳) 불투명도")]
        [Range(0f, 1f)] public float rimAlpha = 0.3f;
        [Tooltip("위도 · 경도 격자 선 불투명도 (겹친 곳에서도 각 영역의 경계가 보임)")]
        [Range(0f, 1f)] public float gridAlpha = 0.12f;
        [Tooltip("지면 띠(반구) · 끝 테두리(원뿔) 불투명도")]
        [Range(0f, 1f)] public float bandAlpha = 0.55f;
        [Tooltip("비우면 실행 중 DeltaAux/ThreatShell로 만듦")]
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

        // ═════════════ 목록 ═════════════

        /// <summary>지금 상태로 목록을 다시 만듦 (테스트에서 직접 불러도 됨).</summary>
        public void Refresh()
        {
            if (self == null) self = Targetable.Of(this);
            if (targeting == null) targeting = GetComponent<ShipTargeting>();
            if (threats == null) threats = ThreatManager.Of(this);
            zones.Clear();
            float now = Time.time;

            // SAM · SPAA 레이더: 나를 탐지해야 알게 됨 (기억)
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

            // 나를 노리는 레이더 탐색기 미사일: 탐색기 콘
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

            // MANPADS: 본(IRST 추적) 동안만 위치 갱신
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
            owners[r] = c;   // 없으면 null로 기억 (적기 레이더 등 — 표시 안 함)
            return c;
        }

        /// <summary>이 레이더가 나(내 RCS)를 잡는 거리 (m, 클러터 없음).</summary>
        public float EffectiveRange(RadarSensor r)
        {
            float rcs = self != null ? SignatureProfile.RcsOf(self) : SignatureProfile.DefaultRcs;
            return r.maxRange * Mathf.Pow(Mathf.Max(rcs, 0.01f) / SignatureProfile.DefaultRcs, 0.25f);
        }

        // ═════════════ 3D 껍질 ═════════════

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
                    if (!z.active) c.a *= 0.5f;   // 기억만 남은 영역은 흐리게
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
                if (!warned) Debug.LogWarning($"[ThreatZones] {ShellShaderName} 셰이더 없음 — 3D 영역 표시 안 함");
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
                shellRoot = new GameObject("ThreatZoneShells") { hideFlags = HideFlags.DontSave }.transform;   // 월드 루트 (기체를 따라가지 않음)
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

        /// <summary>반구 (반지름 1, 적도 아래 10°까지 — 지형이 패인 곳도 틈 없이). uv = (경도, 위도 0 = 적도 · 1 = 꼭대기).</summary>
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

        /// <summary>탐색기 콘 (꼭짓점 원점, +Z, 길이 1): 옆면 + 끝의 구면 덮개. uv.y = 0 꼭짓점 → 1 끝.</summary>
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
            // 옆면: 꼭짓점 → 테두리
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
            // 덮개: 축(극각 0) → 테두리(극각 th), 반지름 1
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
