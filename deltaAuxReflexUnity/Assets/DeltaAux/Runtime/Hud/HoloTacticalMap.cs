using System;
using System.Collections.Generic;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;
using UnityEngine.Rendering;

namespace DeltaAux.Hud
{
    /// <summary>
    /// 랩 콘솔 중앙 아래 3D 구형 홀로그램: 500 m 근접 전술 맵 + 지형 + RWR.
    ///   · 구(반지름 HoloRadius m) = 자가 기체 기준 반경 MaxRange m. 기체 로컬 좌표(InverseTransformPoint)를 그대로 → 적도면 = 기체 수평면, +Z = 기수.
    ///   · 파란색/시안 반투명 발광(DeltaAux/HoloAdditive): 외곽 격자(낮은 알파) · 적도 링 · 반경 절반 링 · 방위각 눈금(10° · 30° · 기수) · 중심 자가 기체.
    ///   · 3D 점: MaxRange 안의 적기 · 지상 위협 · 적 미사일. 각 점에서 적도면까지 수직선(Drop-line) + 발 표시 → 상/하 고도 차.
    ///   · RWR: 위협 방향의 구 표면에 펄스 마커 — 탐색(방출 중 레이더 · engagedRwrRange 안 교전 중 적) = 주황, 락온 · 발사(나를 락온한 레이더 ·
    ///     ThreatManager 위협 · 나를 노리는 미사일) = 빨강. 거리와 상관없이 표시.
    ///   · GC 없음: 점 · RWR 마커는 오브젝트 풀(모자라면 늘어남), 수직선은 미리 잡은 버퍼 하나의 선 메시.
    ///   · 지형: 기체 주변 지형 기복 격자 (아래로 레이캐스트한 높이, terrainRefresh 초마다 갱신) — 항상 켜짐.
    ///   · LLM 명령 레이어(set_tactical_map_layer: threat · radar · terrain)는 이 구가 아니라 전방위 디스플레이(TacticalHud)에 뜬다.
    /// 지오메트리는 실행 · 에디터에서 켜질 때 만들고 씬에는 저장하지 않는다 (DontSave). 이 RectTransform 크기는 지름에 맞춰
    /// LapConsole 배치에 쓰인다 (HoloRadius를 바꾸면 콘솔이 다시 배치됨).
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [RequireComponent(typeof(RectTransform))]
    public sealed class HoloTacticalMap : MonoBehaviour
    {
        public const string ShaderName = "DeltaAux/HoloAdditive";
        public const string RootName = "HoloRoot";

        public enum RwrLevel { Search, Lock }
        [Header("지형 (항상 표시)")]
        [Range(5, 25)] public int terrainGrid = 17;
        [Min(0.05f)] public float terrainRefresh = 0.5f;
        [Range(0f, 1f)] public float terrainAlpha = 0.35f;

        [Tooltip("데이터를 읽을 기체 (비우면 부모에서 찾음)")]
        public ShipFlight ship;

        [Header("홀로그램")]
        [Tooltip("구 반지름 (m) — 이 반지름 = MaxRange")]
        [Min(0.02f)] public float HoloRadius = 0.07f;
        [Tooltip("구 반지름에 해당하는 실제 거리 (m)")]
        [Min(100f)] public float MaxRange = 500f;
        [Tooltip("격자 · 링 · 눈금 · 수직선 색 (#00A8FF)")]
        [ColorUsage(true, true)] public Color HoloBaseColor = new Color(0f, 0.659f, 1f, 1f);
        [Tooltip("자가 기체 · 3D 점 색 (#38D9FF)")]
        [ColorUsage(true, true)] public Color HoloAccentColor = new Color(0.22f, 0.851f, 1f, 1f);
        [Range(0f, 1f)] public float gridAlpha = 0.14f;
        [Range(0f, 1f)] public float equatorAlpha = 0.6f;
        [Range(0f, 1f)] public float tickAlpha = 0.45f;
        [Range(0f, 1f)] public float dropLineAlpha = 0.5f;
        [Tooltip("경선 (대원) 수")]
        [Range(2, 12)] public int meridians = 6;
        [Tooltip("반구당 위선 수")]
        [Range(1, 8)] public int parallels = 2;

        [Header("마커")]
        [Tooltip("3D 점 크기 (m)")]
        [Min(0.001f)] public float blipSize = 0.0045f;
        [Min(0.001f)] public float ownShipSize = 0.007f;
        [Min(0.001f)] public float rwrMarkerSize = 0.006f;
        [Tooltip("RWR 탐색")]
        public Color searchColor = new Color(1f, 0.62f, 0.12f, 1f);
        [Tooltip("RWR 락온 · 발사 · 나를 노리는 미사일")]
        public Color lockColor = new Color(1f, 0.16f, 0.14f, 1f);
        [Tooltip("교전 중 적(레이더 없음)을 RWR 탐색으로 표시하는 최대 거리 (m)")]
        [Min(0f)] public float engagedRwrRange = 8000f;
        [Tooltip("켜면 IRST로 추적 중이거나 교전 중인 적만 3D 점으로 (끄면 MaxRange 안 전부)")]
        public bool requireSensorTrack;
        [Tooltip("미리 만들어 두는 마커 수 (모자라면 늘어남)")]
        [Min(1)] public int poolCapacity = 24;
        [Tooltip("가산 홀로그램 재질 (DeltaAux/HoloAdditive). 비우면 실행 중 임시")]
        public Material material;

        static readonly int ColorId = Shader.PropertyToID("_Color");

        Transform root, frameFallback;
        MeshRenderer gridR, ownR, dropR;
        Mesh gridMesh, dropMesh, octaMesh, ownMesh, rwrMesh;
        Material tempMat;
        MaterialPropertyBlock mpb;
        readonly List<MeshRenderer> blips = new List<MeshRenderer>(), rwrMarks = new List<MeshRenderer>();
        readonly List<RwrLevel> rwrLevels = new List<RwrLevel>();
        readonly HashSet<Transform> marked = new HashSet<Transform>();
        Vector3[] dropV = new Vector3[0];
        Color32[] dropC = new Color32[0];
        int[] dropI = new int[0];
        int blipCount, rwrCount, dropCount, prevBlips, prevRwr, lineVerts;
        Vector3[] terrainPts = new Vector3[0];   // 월드 좌표 지형 표본 (terrainGrid²)
        int terrainN;
        float terrainNext;
        bool terrainReported;
        bool gridDirty, sizeDirty = true;
        float time;
        Targetable self;
        ShipTargeting targeting;
        ThreatManager threats;

        /// <summary>테스트 · 디버그: 지금 표시 중인 3D 점 · RWR 마커 · 수직선 수.</summary>
        public int ActiveBlips => blipCount;
        public int ActiveRwrMarkers => rwrCount;
        public int DropLineCount => dropCount;
        public Transform Root => root;
        /// <summary>i번째 3D 점 위치 (구 로컬, 반지름 1 = MaxRange).</summary>
        public Vector3 BlipLocal(int i) => blips[i].transform.localPosition;
        /// <summary>i번째 RWR 마커 위치 (구 로컬, 표면) · 단계.</summary>
        public Vector3 RwrLocal(int i) => rwrMarks[i].transform.localPosition;
        public RwrLevel RwrLevelAt(int i) => rwrLevels[i];

        public bool Visible
        {
            get => root != null && root.gameObject.activeSelf;
            set { if (root != null && root.gameObject.activeSelf != value) root.gameObject.SetActive(value); }
        }

        void OnEnable()
        {
            Build();
            SyncSlotSize();
            FloatingOrigin.Shifted += OnOriginShift;
        }

        void OnDisable() => FloatingOrigin.Shifted -= OnOriginShift;

        void OnOriginShift(Vector3 delta)
        {
            for (int i = 0; i < terrainPts.Length; i++) terrainPts[i] += delta;
        }

        void OnValidate()
        {
            gridDirty = true;
            sizeDirty = true;
        }

        void OnDestroy()
        {
            DestroyMeshes();
            Kill(tempMat);
        }

        void LateUpdate()
        {
            if (root == null) Build();
            if (sizeDirty) SyncSlotSize();
            if (gridDirty)
            {
                gridDirty = false;
                FillGrid(gridMesh);
            }
            Align();
            if (!Application.isPlaying || ship == null) return;
            time += Time.deltaTime;
            UpdateContacts();
        }

        // ═════════════ 배치 ═════════════

        /// <summary>RectTransform 크기 = 지름 (LapConsole이 이 크기로 배치 · 여백 계산).</summary>
        void SyncSlotSize()
        {
            sizeDirty = false;
            var lap = GetComponentInParent<LapConsole>();
            float scale = lap != null ? lap.PanelScale : Mathf.Max(Mathf.Abs(transform.localScale.x), 1e-6f);
            var rt = (RectTransform)transform;
            var size = Vector2.one * (2f * HoloRadius / scale);
            if ((rt.sizeDelta - size).sqrMagnitude < 1e-4f) return;
            rt.sizeDelta = size;
            if (lap != null) lap.Apply();
        }

        /// <summary>구 = 기체 축 정렬 (적도면 = 기체 수평, +Z = 기수), 1 로컬 = HoloRadius m.</summary>
        void Align()
        {
            var frame = ship != null ? ship.transform : frameFallback;
            var rot = frame != null ? frame.rotation : Quaternion.identity;
            if (Quaternion.Angle(root.rotation, rot) > 0.01f) root.rotation = rot;
            if (root.localPosition != Vector3.zero) root.localPosition = Vector3.zero;
            float ls = Mathf.Max(Mathf.Abs(transform.lossyScale.x), 1e-6f);
            var s = Vector3.one * (HoloRadius / ls);
            if ((root.localScale - s).sqrMagnitude > 1e-10f * s.sqrMagnitude) root.localScale = s;
            ownR.transform.localScale = Vector3.one * (ownShipSize / HoloRadius);
            Tint(gridR, HoloBaseColor);
            Tint(dropR, HoloBaseColor);
            Tint(ownR, HoloAccentColor);
        }

        void Tint(Renderer r, Color c)
        {
            mpb.SetColor(ColorId, c);
            r.SetPropertyBlock(mpb);
        }

        // ═════════════ 실시간 표시 ═════════════

        void UpdateContacts()
        {
            var tr = ship.transform;
            blipCount = rwrCount = dropCount = lineVerts = 0;
            rwrLevels.Clear();
            marked.Clear();
            var lockT = targeting != null ? targeting.LockTarget : null;
            float pulseFast = 0.5f + 0.5f * Mathf.Sin(time * 4f * Mathf.PI);   // 2 Hz

            // RWR 1) 레이더: 나를 락온 = 빨강, 나를 탐지(탐색 접촉) = 탐색(주황) — 탐지 안 됐으면 모름
            var radars = RadarSensor.Active;
            for (int i = 0; i < radars.Count; i++)
            {
                var r = radars[i];
                if (r == null || !r.isActiveAndEnabled || !r.Emitting || r.HostMissile != null) continue;
                if (self != null ? r.faction == self.faction : r.faction != Faction.Enemy) continue;
                Vector3 d = r.Origin - tr.position;
                bool locked = self != null && r.IsLocking(self);
                if (!locked && !RwrSymbols.Detects(r, self)) continue;
                Mark(Owner(r.transform), tr.InverseTransformDirection(d), locked ? RwrLevel.Lock : RwrLevel.Search);
            }
            // RWR 2) ThreatManager 위협 (미사일 · CIWS · 레이더 락) = 빨강
            if (threats != null)
            {
                var list = threats.Threats;
                for (int i = 0; i < list.Count; i++)
                {
                    var th = list[i];
                    if (th.Category == ThreatCategory.AAA_Optical) continue;   // 광학 대공포: RWR 신호 없음 (눈으로 본 근접 탄)
                    var src = th.Radar != null ? Owner(th.Radar.transform) : th.ThreatSource;
                    Mark(src, th.Direction, RwrLevel.Lock);
                }
            }

            // 3D 점 · 수직선 + RWR 3) 나를 노리는 미사일 = 빨강 · 4) 교전 중인 적 = 탐색
            var all = Targetable.All;
            for (int i = 0; i < all.Count; i++)
            {
                var t = all[i];
                if (t == null || !t.IsAlive || t.faction != Faction.Enemy) continue;
                Vector3 world = t.Position - tr.position;
                bool mine = t.IsMissile && t.Missile != null && t.Missile.target != null && t.Missile.target.transform == tr
                            && RwrSymbols.MissileShown(t.Missile, threats);   // MANPADS: IRST가 화염을 잡기 전엔 무경보
                bool engaged = !t.IsMissile && !RwrSymbols.IsPassive(t) && Engaged(t);
                if (mine) Mark(t.transform, tr.InverseTransformDirection(world), RwrLevel.Lock);
                else if (engaged && world.sqrMagnitude <= engagedRwrRange * engagedRwrRange) Mark(t.transform, tr.InverseTransformDirection(world), RwrLevel.Search);

                Vector3 l = tr.InverseTransformPoint(t.Position) / MaxRange;
                if (l.sqrMagnitude > 1f) continue;
                if (requireSensorTrack && !t.IsMissile && !engaged && (targeting == null || !targeting.IsIrstTracked(t))) continue;
                var b = Take(blips, blipCount++, false);
                b.transform.localPosition = l;
                float k = t.IsMissile ? 0.7f : t == lockT ? 1.4f : 1f;
                b.transform.localScale = Vector3.one * (blipSize / HoloRadius * k);
                Color c = mine ? Fade(lockColor, 0.45f + 0.55f * pulseFast) : t == lockT ? Color.Lerp(HoloAccentColor, Color.white, 0.6f) : HoloAccentColor;
                Tint(b, c);
                AddDrop(l);
            }

            DrawTerrain(tr);

            Hide(blips, blipCount, ref prevBlips);
            Hide(rwrMarks, rwrCount, ref prevRwr);
            UploadDrops();
        }

        /// <summary>지형 격자: 기수 방위 기준 정사각 격자 점마다 아래로 레이캐스트한 지면 높이 → 구 안에 든 선분만.</summary>
        void DrawTerrain(Transform tr)
        {
            int n = terrainGrid;
            if (time >= terrainNext || terrainN != n)
            {
                terrainNext = time + terrainRefresh;
                SampleTerrain(tr, n);
            }
            byte a = (byte)(terrainAlpha * 255f);
            int before = lineVerts;
            for (int z = 0; z < n; z++)
                for (int x = 0; x < n; x++)
                {
                    Vector3 p = tr.InverseTransformPoint(terrainPts[z * n + x]) / MaxRange;
                    if (p.sqrMagnitude > 1f) continue;
                    if (x + 1 < n) Line(p, tr.InverseTransformPoint(terrainPts[z * n + x + 1]) / MaxRange, a);
                    if (z + 1 < n) Line(p, tr.InverseTransformPoint(terrainPts[(z + 1) * n + x]) / MaxRange, a);
                }
            if (!terrainReported)   // 진단: 켠 뒤 첫 그림 한 번
            {
                terrainReported = true;
                float below = tr.position.y - terrainPts[(n / 2) * n + n / 2].y;
                Debug.Log($"[HoloMap] terrain layer: {(lineVerts - before) / 2} segments, ground {below:0} m below ship " +
                          $"(sphere radius {MaxRange:0} m, root {(root != null && root.gameObject.activeInHierarchy ? "visible" : "HIDDEN")})");
            }
        }

        void SampleTerrain(Transform tr, int n)
        {
            if (terrainPts.Length != n * n) terrainPts = new Vector3[n * n];
            terrainN = n;
            Vector3 fwd = Vector3.ProjectOnPlane(tr.forward, Vector3.up);
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.ProjectOnPlane(tr.up, Vector3.up);
            fwd.Normalize();
            Vector3 right = Vector3.Cross(Vector3.up, fwd);
            Vector3 o = tr.position;
            float step = 2f * MaxRange / (n - 1);
            float fallback = threats != null ? threats.fallbackGroundY : 0f;
            int mask = MissileController.TerrainMask;
            for (int z = 0; z < n; z++)
                for (int x = 0; x < n; x++)
                {
                    Vector3 p = o + right * (-MaxRange + x * step) + fwd * (-MaxRange + z * step);
                    p.y = o.y + MaxRange;
                    float y = Physics.Raycast(p, Vector3.down, out var hit, MaxRange * 3f, mask, QueryTriggerInteraction.Ignore)
                        ? hit.point.y : fallback;
                    p.y = y;
                    terrainPts[z * n + x] = p;
                }
        }

        void Line(Vector3 a, Vector3 b, byte alpha)
        {
            if (b.sqrMagnitude > 1f) return;   // 구 밖으로 나가는 선분은 생략
            if (dropV.Length < lineVerts + 2) GrowDrops(lineVerts + 2);
            Seg(lineVerts, a, b, alpha, alpha);
            lineVerts += 2;
        }

        static Color Fade(Color c, float a)
        {
            c.a *= a;
            return c;
        }

        /// <summary>위협 방향 구 표면에 RWR 마커 (같은 위협원은 한 번만).</summary>
        void Mark(Transform src, Vector3 localDir, RwrLevel level)
        {
            if (src != null && !marked.Add(src)) return;
            var m = Take(rwrMarks, rwrCount++, true);
            Vector3 dir = localDir.sqrMagnitude > 1e-10f ? localDir.normalized : Vector3.forward;
            var t = m.transform;
            t.localPosition = dir;
            t.localRotation = Quaternion.LookRotation(dir, Mathf.Abs(dir.y) > 0.99f ? Vector3.forward : Vector3.up);
            float hz = level == RwrLevel.Lock ? 3f : 1f;
            float p = 0.5f + 0.5f * Mathf.Sin(time * hz * Mathf.PI * 2f);
            t.localScale = Vector3.one * (rwrMarkerSize / HoloRadius * (1f + 0.35f * p));
            Tint(m, Fade(level == RwrLevel.Lock ? lockColor : searchColor, 0.55f + 0.45f * p));
            rwrLevels.Add(level);
        }

        static Transform Owner(Transform x)
        {
            var tg = x.GetComponentInParent<Targetable>();
            return tg != null ? tg.transform : x;
        }

        static bool Engaged(Targetable t)
        {
            if (t.TryGetComponent<EnemyLauncher>(out var lc)) return lc.Engaged;
            return t.TryGetComponent<EnemyBot>(out var b) && b.Engaged;
        }

        MeshRenderer Take(List<MeshRenderer> pool, int i, bool rwr)
        {
            while (pool.Count <= i) pool.Add(NewMarker(rwr));   // 모자랄 때만 늘어남
            var r = pool[i];
            if (!r.gameObject.activeSelf) r.gameObject.SetActive(true);
            return r;
        }

        static void Hide(List<MeshRenderer> pool, int count, ref int prev)
        {
            for (int i = count; i < prev && i < pool.Count; i++) pool[i].gameObject.SetActive(false);
            prev = count;
        }

        /// <summary>점 → 적도면 수직선 + 발 십자 (선 3개).</summary>
        void AddDrop(Vector3 l)
        {
            int need = lineVerts + 6;
            if (dropV.Length < need) GrowDrops(need);
            int v = lineVerts;
            lineVerts += 6;
            var foot = new Vector3(l.x, 0f, l.z);
            const float f = 0.025f;
            byte a = (byte)(dropLineAlpha * 255f), af = (byte)(dropLineAlpha * 200f);
            Seg(v, l, foot, a, a);
            Seg(v + 2, foot + new Vector3(-f, 0f, 0f), foot + new Vector3(f, 0f, 0f), af, af);
            Seg(v + 4, foot + new Vector3(0f, 0f, -f), foot + new Vector3(0f, 0f, f), af, af);
            dropCount++;
        }

        void Seg(int v, Vector3 a, Vector3 b, byte aa, byte ab)
        {
            dropV[v] = a;
            dropV[v + 1] = b;
            dropC[v] = new Color32(255, 255, 255, aa);
            dropC[v + 1] = new Color32(255, 255, 255, ab);
        }

        void GrowDrops(int need)
        {
            int n = Mathf.NextPowerOfTwo(Mathf.Max(need, 6));
            Array.Resize(ref dropV, n);
            Array.Resize(ref dropC, n);
            dropI = new int[n];
            for (int i = 0; i < n; i++) dropI[i] = i;
            dropMesh.Clear();
            dropMesh.SetVertices(dropV);   // 정점 수는 버퍼 크기로 고정 → 인덱스 수만 바뀜
        }

        void UploadDrops()
        {
            int n = lineVerts;
            dropMesh.SetVertices(dropV);
            dropMesh.SetColors(dropC);
            dropMesh.SetIndices(dropI, 0, n, MeshTopology.Lines, 0, false);
            dropMesh.bounds = UnitBounds;
        }

        static readonly Bounds UnitBounds = new Bounds(Vector3.zero, Vector3.one * 2.6f);

        // ═════════════ 지오메트리 ═════════════

        void Build()
        {
            var old = transform.Find(RootName);   // 도메인 리로드 뒤 남은 것
            if (old != null) Kill(old.gameObject);
            DestroyMeshes();
            blips.Clear();
            rwrMarks.Clear();
            rwrLevels.Clear();
            blipCount = rwrCount = dropCount = prevBlips = prevRwr = lineVerts = 0;
            mpb ??= new MaterialPropertyBlock();
            if (ship == null) ship = GetComponentInParent<ShipFlight>();
            var panels = GetComponentInParent<CockpitPanels>();
            frameFallback = panels != null ? panels.transform : transform.parent;
            if (ship != null)
            {
                self = ship.GetComponent<Targetable>();
                targeting = ship.GetComponent<ShipTargeting>();
                threats = ship.GetComponent<ThreatManager>();
            }

            root = NewChild(RootName, transform).transform;
            gridMesh = NewMesh("HoloGrid");
            FillGrid(gridMesh);
            gridR = NewRenderer("Grid", root, gridMesh, false);
            ownMesh = Octa("HoloOwnShip", new Vector3(0.6f, 0.4f, 1.5f), true);
            ownR = NewRenderer("OwnShip", root, ownMesh, false);
            dropMesh = NewMesh("HoloDropLines");
            dropMesh.MarkDynamic();
            GrowDrops(poolCapacity * 6);
            UploadDrops();
            dropR = NewRenderer("DropLines", root, dropMesh, false);
            octaMesh = Octa("HoloBlip", Vector3.one, false);
            rwrMesh = RwrMesh();
            for (int i = 0; i < poolCapacity; i++)
            {
                blips.Add(NewMarker(false));
                rwrMarks.Add(NewMarker(true));
            }
            Align();
        }

        GameObject NewChild(string name, Transform parent)
        {
            var go = new GameObject(name) { hideFlags = HideFlags.DontSave, layer = gameObject.layer };
            go.transform.SetParent(parent, false);
            return go;
        }

        MeshRenderer NewRenderer(string name, Transform parent, Mesh mesh, bool twoSub)
        {
            var go = NewChild(name, parent);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r = go.AddComponent<MeshRenderer>();
            var m = Mat();
            r.sharedMaterials = twoSub ? new[] { m, m } : new[] { m };
            r.shadowCastingMode = ShadowCastingMode.Off;
            r.receiveShadows = false;
            r.lightProbeUsage = LightProbeUsage.Off;
            r.reflectionProbeUsage = ReflectionProbeUsage.Off;
            r.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            return r;
        }

        MeshRenderer NewMarker(bool rwr)
        {
            var r = NewRenderer(rwr ? "RwrMarker" : "Blip", root, rwr ? rwrMesh : octaMesh, rwr);
            r.gameObject.SetActive(false);
            return r;
        }

        Material Mat()
        {
            if (material != null) return material;
            if (tempMat != null) return tempMat;
            var sh = Shader.Find(ShaderName);
            if (sh == null)
            {
                Debug.LogWarning($"[HoloTacticalMap] {ShaderName} 셰이더 없음 — Sprites/Default로 (가산 발광 아님)");
                sh = Shader.Find("Sprites/Default");
            }
            tempMat = new Material(sh) { name = "HoloAdditive (temp)", hideFlags = HideFlags.HideAndDontSave };
            return tempMat;
        }

        static Mesh NewMesh(string name) => new Mesh { name = name, hideFlags = HideFlags.DontSave };

        /// <summary>외곽 격자(위선 · 경선) · 적도 링 · 반경 절반 링 · 적도 십자 · 방위각 눈금 — 반지름 1, 선.</summary>
        void FillGrid(Mesh mesh)
        {
            if (mesh == null) return;
            var v = new List<Vector3>();
            var c = new List<Color32>();
            var idx = new List<int>();
            byte A(float x) => (byte)Mathf.Clamp(Mathf.RoundToInt(x * 255f), 0, 255);
            void Seg(Vector3 a, Vector3 b, byte al)
            {
                idx.Add(v.Count);
                v.Add(a);
                c.Add(new Color32(255, 255, 255, al));
                idx.Add(v.Count);
                v.Add(b);
                c.Add(new Color32(255, 255, 255, al));
            }
            void Ring(Func<float, Vector3> at, byte al, int seg = 72)
            {
                for (int i = 0; i < seg; i++) Seg(at(i * Mathf.PI * 2f / seg), at((i + 1) * Mathf.PI * 2f / seg), al);
            }

            byte g = A(gridAlpha);
            for (int k = 1; k <= parallels; k++)
                foreach (float sgn in new[] { -1f, 1f })
                {
                    float lat = sgn * k * Mathf.PI * 0.5f / (parallels + 1), y = Mathf.Sin(lat), rr = Mathf.Cos(lat);
                    Ring(t => new Vector3(Mathf.Sin(t) * rr, y, Mathf.Cos(t) * rr), g);
                }
            for (int m = 0; m < meridians; m++)
            {
                float a = m * Mathf.PI / meridians, sa = Mathf.Sin(a), ca = Mathf.Cos(a);
                Ring(t => new Vector3(Mathf.Cos(t) * sa, Mathf.Sin(t), Mathf.Cos(t) * ca), g);
            }
            // 적도면: 링 · 반경 절반 링 · 십자
            Ring(t => new Vector3(Mathf.Sin(t), 0f, Mathf.Cos(t)), A(equatorAlpha), 96);
            Ring(t => new Vector3(Mathf.Sin(t) * 0.5f, 0f, Mathf.Cos(t) * 0.5f), A(tickAlpha * 0.6f), 64);
            Seg(new Vector3(-1f, 0f, 0f), new Vector3(1f, 0f, 0f), g);
            Seg(new Vector3(0f, 0f, -1f), new Vector3(0f, 0f, 1f), g);
            // 방위각 눈금 (10° · 30° 길게 · 기수 가장 길고 밝게)
            for (int deg = 0; deg < 360; deg += 10)
            {
                float a = deg * Mathf.Deg2Rad;
                var d = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                bool nose = deg == 0, major = deg % 30 == 0;
                Seg(d, d * (nose ? 1.2f : major ? 1.11f : 1.05f), nose ? (byte)255 : A(major ? tickAlpha : tickAlpha * 0.6f));
            }
            mesh.Clear();
            mesh.SetVertices(v);
            mesh.SetColors(c);
            mesh.SetIndices(idx, MeshTopology.Lines, 0);
            mesh.bounds = UnitBounds;
        }

        /// <summary>팔면체 (scale = 축 반지름). withNose면 앞(+Z) 꼭짓점을 더 밝게.</summary>
        static Mesh Octa(string name, Vector3 s, bool withNose)
        {
            var m = NewMesh(name);
            m.SetVertices(new List<Vector3>
            {
                new Vector3(s.x, 0f, 0f), new Vector3(-s.x, 0f, 0f), new Vector3(0f, s.y, 0f),
                new Vector3(0f, -s.y, 0f), new Vector3(0f, 0f, s.z), new Vector3(0f, 0f, -s.z),
            });
            var w = new Color32(255, 255, 255, 255);
            var dim = new Color32(255, 255, 255, (byte)(withNose ? 140 : 255));
            m.SetColors(new List<Color32> { dim, dim, dim, dim, w, dim });
            m.SetTriangles(new[] { 4, 0, 2, 4, 2, 1, 4, 1, 3, 4, 3, 0, 5, 2, 0, 5, 1, 2, 5, 3, 1, 5, 0, 3 }, 0);
            m.bounds = new Bounds(Vector3.zero, s * 2f);
            return m;
        }

        /// <summary>RWR 마커: 팔면체(0) + 표면에 붙는 고리 · 바깥 스파이크 선(1). 앞(+Z) = 구 바깥 방향.</summary>
        static Mesh RwrMesh()
        {
            var m = NewMesh("HoloRwrMarker");
            var v = new List<Vector3>
            {
                new Vector3(0.7f, 0f, 0f), new Vector3(-0.7f, 0f, 0f), new Vector3(0f, 0.7f, 0f),
                new Vector3(0f, -0.7f, 0f), new Vector3(0f, 0f, 0.7f), new Vector3(0f, 0f, -0.7f),
            };
            var lines = new List<int>();
            const int seg = 24;
            int ring0 = v.Count;
            for (int i = 0; i < seg; i++)
            {
                float a = i * Mathf.PI * 2f / seg;
                v.Add(new Vector3(Mathf.Cos(a), Mathf.Sin(a), 0f) * 1.7f);
                lines.Add(ring0 + i);
                lines.Add(ring0 + (i + 1) % seg);
            }
            lines.Add(v.Count);
            v.Add(Vector3.zero);
            lines.Add(v.Count);
            v.Add(new Vector3(0f, 0f, 2.4f));
            var cols = new List<Color32>();
            for (int i = 0; i < v.Count; i++) cols.Add(new Color32(255, 255, 255, 255));
            m.SetVertices(v);
            m.SetColors(cols);
            m.subMeshCount = 2;
            m.SetTriangles(new[] { 4, 0, 2, 4, 2, 1, 4, 1, 3, 4, 3, 0, 5, 2, 0, 5, 1, 2, 5, 3, 1, 5, 0, 3 }, 0);
            m.SetIndices(lines.ToArray(), MeshTopology.Lines, 1);
            m.bounds = new Bounds(Vector3.zero, Vector3.one * 5f);
            return m;
        }

        void DestroyMeshes()
        {
            Kill(gridMesh);
            Kill(dropMesh);
            Kill(octaMesh);
            Kill(ownMesh);
            Kill(rwrMesh);
            gridMesh = dropMesh = octaMesh = ownMesh = rwrMesh = null;
        }

        static void Kill(UnityEngine.Object o)
        {
            if (o == null) return;
            if (Application.isPlaying) Destroy(o);
            else DestroyImmediate(o);
        }
    }
}
