using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DeltaAux.Flight
{
    /// <summary>
    /// Floating Origin — 기체가 원점에서 수평으로 threshold(m) 넘게 멀어지면 월드 전체를 옮겨 기체를 다시 원점 근처로.
    /// 캐니언 맵은 원점에서 20~40 km까지 펼쳐져 있어, 그대로 두면 float 정밀도(2~4 mm)로 눈앞 0.4~3 m의 콕핏 UI · 계기가
    /// 카메라와 따로 반올림돼 VR에서 심하게 떨린다. 옮긴 뒤에는 늘 원점 ±threshold 안이라 오차 ≈ 0.1 mm.
    ///
    /// 수평(x · z)만 옮김 — 높이 범위는 2 km 정도라 정밀도 문제 없고, 고도 · 수면 높이 같은 절대 y를 그대로 둠.
    /// 옮기는 것: 모든 루트 오브젝트(DontDestroyOnLoad 포함) · 월드 공간 파티클 · 트레일 · 월드 좌표 LineRenderer.
    /// 보간 Rigidbody는 옮기는 동안 보간을 잠깐 끔 (옛 위치와 섞여 한 프레임 번지지 않게) → 물리 스텝 두 번 뒤 복구.
    /// 위치를 따로 저장하는 시스템(탄 · 레이더 추적 · 속도 추정 · 귀환 지점)은 Shifted 이벤트로 같은 만큼 옮긴다.
    /// 셰이더: 전역 _FloatingOriginOffset (xyz = 누적 이동량, 실제 좌표 = 지금 좌표 + 이것) — 월드 좌표로 무늬를 찍는
    /// 셰이더(물결 · 캐니언 지형 원거리 색 지도 · Unreal 변환 재질)가 옮김 전후로 무늬가 튀지 않게 더해 씀.
    /// 정적 배칭된 메시는 옮길 수 없으므로 프로젝트 설정에서 정적 배칭을 끈다 (URP SRP Batcher가 대신).
    /// </summary>
    [DefaultExecutionOrder(10000)]   // 모든 LateUpdate(HUD 포함) 뒤, 렌더 직전
    [DisallowMultipleComponent]
    public sealed class FloatingOrigin : MonoBehaviour
    {
        [Tooltip("따라갈 대상 (비우면 이 오브젝트 = 플레이어 기체)")]
        public Transform focus;
        [Tooltip("원점에서 수평으로 이만큼(m) 멀어지면 월드를 옮김")]
        [Min(100f)] public float threshold = 2000f;

        public static readonly int OffsetId = Shader.PropertyToID("_FloatingOriginOffset");

        /// <summary>PlayerHull이 플레이어 기체에 자동으로 붙일지 (테스트는 끔 — 절대 좌표를 쓰는 테스트가 있음).</summary>
        public static bool AutoAttach = true;

        /// <summary>월드 위치를 저장해 두는 시스템용: 옮긴 양 (모든 월드 좌표에 더할 값, y = 0).</summary>
        public static event Action<Vector3> Shifted;

        /// <summary>누적 이동량 (실제 좌표 = 지금 좌표 + Offset). double로 누적 — 아주 멀리 가도 오차 없음.</summary>
        public static Vector3 Offset => new Vector3((float)offsetX, 0f, (float)offsetZ);
        public static int ShiftCount { get; private set; }
        public static FloatingOrigin Instance { get; private set; }

        static double offsetX, offsetZ;
        static ParticleSystem.Particle[] particleBuf = new ParticleSystem.Particle[256];
        static Vector3[] pointBuf = new Vector3[256];
        static readonly List<GameObject> roots = new List<GameObject>(256);
        static readonly HashSet<Transform> exempt = new HashSet<Transform>();
        readonly List<Rigidbody> paused = new List<Rigidbody>();
        readonly List<RigidbodyInterpolation> pausedMode = new List<RigidbodyInterpolation>();
        Coroutine restore;

        /// <summary>
        /// 옮기지 않을 루트 (월드와 상관없는 원격 무대 — 계기 창 · AR 면을 렌더 텍스처로 찍는 y −20 km 무대).
        /// 같이 옮기면 이동할 때마다 그 무대가 원점에서 점점 멀어져 오히려 정밀도가 나빠짐.
        /// </summary>
        public static void Exempt(Transform root)
        {
            if (root != null) exempt.Add(root);
        }

        /// <summary>지금 좌표 → 실제(옮기기 전 기준) 좌표.</summary>
        public static Vector3 ToTrue(Vector3 p) => p + Offset;
        /// <summary>실제 좌표 → 지금 좌표.</summary>
        public static Vector3 FromTrue(Vector3 p) => p - Offset;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            offsetX = offsetZ = 0.0;
            ShiftCount = 0;
            exempt.Clear();
            Shifted = null;
            Instance = null;
            Shader.SetGlobalVector(OffsetId, Vector4.zero);
        }

        void OnEnable()
        {
            if (Instance != null && Instance != this)
            {
                Debug.LogWarning($"[FloatingOrigin] 이미 {Instance.name}에 있음 — {name}의 것은 끔");
                enabled = false;
                return;
            }
            Instance = this;
            Shader.SetGlobalVector(OffsetId, Offset);
        }

        void OnDisable()
        {
            if (Instance == this) Instance = null;
            RestoreInterpolation();
        }

        void LateUpdate()
        {
            var f = focus != null ? focus : transform;
            Vector3 p = f.position;
            if (p.x * p.x + p.z * p.z > threshold * threshold) Shift(new Vector3(-p.x, 0f, -p.z));
        }

        /// <summary>월드 전체를 delta만큼 옮김 (y는 무시).</summary>
        public void Shift(Vector3 delta)
        {
            delta.y = 0f;
            if (delta.sqrMagnitude < 1e-6f) return;

            // 1) 보간 Rigidbody: 잠깐 보간 끔 (이전 물리 자세가 옛 위치라 섞이지 않게)
            if (restore != null) { StopCoroutine(restore); RestoreInterpolation(); }
            foreach (var rb in FindObjectsByType<Rigidbody>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (rb.interpolation == RigidbodyInterpolation.None) continue;
                paused.Add(rb);
                pausedMode.Add(rb.interpolation);
                rb.interpolation = RigidbodyInterpolation.None;
            }

            // 2) 루트 오브젝트
            CollectRoots();
            exempt.RemoveWhere(t => t == null);
            foreach (var go in roots)
                if (go != null && !exempt.Contains(go.transform)) go.transform.position += delta;

            // 3) 월드 공간에 남는 것: 파티클 · 트레일 · 선
            foreach (var ps in FindObjectsByType<ParticleSystem>(FindObjectsSortMode.None))
            {
                if (ps.main.simulationSpace != ParticleSystemSimulationSpace.World) continue;
                int n = ps.particleCount;
                if (n == 0) continue;
                if (particleBuf.Length < n) particleBuf = new ParticleSystem.Particle[Mathf.NextPowerOfTwo(n)];
                n = ps.GetParticles(particleBuf, n);
                for (int i = 0; i < n; i++) particleBuf[i].position += delta;
                ps.SetParticles(particleBuf, n);
            }
            foreach (var tr in FindObjectsByType<TrailRenderer>(FindObjectsSortMode.None))
            {
                int n = tr.positionCount;
                if (n == 0) continue;
                if (pointBuf.Length < n) pointBuf = new Vector3[Mathf.NextPowerOfTwo(n)];
                n = tr.GetPositions(pointBuf);
                for (int i = 0; i < n; i++) pointBuf[i] += delta;
                tr.SetPositions(pointBuf);
            }
            foreach (var lr in FindObjectsByType<LineRenderer>(FindObjectsSortMode.None))
            {
                if (!lr.useWorldSpace || lr.positionCount == 0) continue;
                int n = lr.positionCount;
                if (pointBuf.Length < n) pointBuf = new Vector3[Mathf.NextPowerOfTwo(n)];
                n = lr.GetPositions(pointBuf);
                for (int i = 0; i < n; i++) pointBuf[i] += delta;
                lr.SetPositions(pointBuf);
            }
            Physics.SyncTransforms();

            // 4) 누적 · 셰이더 · 위치를 저장해 둔 시스템
            offsetX -= delta.x;
            offsetZ -= delta.z;
            ShiftCount++;
            Shader.SetGlobalVector(OffsetId, Offset);
            Shifted?.Invoke(delta);

            if (paused.Count > 0 && isActiveAndEnabled) restore = StartCoroutine(RestoreAfterPhysics());
            else RestoreInterpolation();
        }

        IEnumerator RestoreAfterPhysics()
        {
            yield return new WaitForFixedUpdate();
            yield return new WaitForFixedUpdate();   // 이전 · 현재 물리 자세가 모두 새 좌표가 된 뒤
            RestoreInterpolation();
            restore = null;
        }

        void RestoreInterpolation()
        {
            for (int i = 0; i < paused.Count; i++)
                if (paused[i] != null) paused[i].interpolation = pausedMode[i];
            paused.Clear();
            pausedMode.Clear();
        }

        void CollectRoots()
        {
            roots.Clear();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (s.isLoaded) roots.AddRange(s.GetRootGameObjects());
            }
            // DontDestroyOnLoad 씬 (BulletSystem 등 — sceneCount에 안 들어감)
            Scene ddol;
            if (gameObject.scene.name == "DontDestroyOnLoad") ddol = gameObject.scene;
            else
            {
                var probe = new GameObject("FloatingOrigin Probe");
                DontDestroyOnLoad(probe);
                ddol = probe.scene;
                DestroyImmediate(probe);
            }
            if (ddol.IsValid())
                foreach (var go in ddol.GetRootGameObjects())
                    if (!roots.Contains(go)) roots.Add(go);
        }
    }
}
