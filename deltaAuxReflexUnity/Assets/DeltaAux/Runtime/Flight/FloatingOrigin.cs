using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DeltaAux.Flight
{
    /// <summary>
    /// Floating Origin — when the ship gets more than threshold (m) horizontally from the origin, shifts the whole world to bring it back near the origin.
    /// The canyon map spans 20–40 km from the origin; left as-is, float precision (2–4 mm) makes the cockpit UI · instruments 0.4–3 m away
    /// round separately from the camera and jitter badly in VR. After shifting it always stays within ±threshold of the origin, so the error ≈ 0.1 mm.
    ///
    /// Shifts horizontally (x · z) only — the height range is about 2 km, so precision is fine, and absolute y such as altitude · water level stays as-is.
    /// What moves: all root objects (including DontDestroyOnLoad) · world-space particles · trails · world-space LineRenderers.
    /// Interpolated Rigidbodies have interpolation briefly turned off during the shift (so the old position does not smear for a frame) → restored after two physics steps.
    /// Systems that store positions separately (rounds · radar tracks · velocity estimates · home points) shift by the same amount via the Shifted event.
    /// Shaders: global _FloatingOriginOffset (xyz = accumulated shift, true coords = current coords + this) — added by shaders that stamp patterns in world coordinates
    /// (ripples · canyon terrain far color map · Unreal-converted materials) so patterns do not jump across a shift.
    /// Statically batched meshes cannot be moved, so static batching is disabled in the project settings (the URP SRP Batcher takes over).
    /// </summary>
    [DefaultExecutionOrder(10000)]   // after every LateUpdate (including the HUD), right before rendering
    [DisallowMultipleComponent]
    public sealed class FloatingOrigin : MonoBehaviour
    {
        [Tooltip("Target to follow (empty = this object = the player ship)")]
        public Transform focus;
        [Tooltip("Shifts the world when this far (m) horizontally from the origin")]
        [Min(100f)] public float threshold = 2000f;

        public static readonly int OffsetId = Shader.PropertyToID("_FloatingOriginOffset");

        /// <summary>Whether PlayerHull attaches it to the player ship automatically (off in tests — some tests use absolute coordinates).</summary>
        public static bool AutoAttach = true;

        /// <summary>For systems that store world positions: the shift amount (add to every world coordinate, y = 0).</summary>
        public static event Action<Vector3> Shifted;

        /// <summary>Accumulated shift (true coords = current coords + Offset). Accumulated in double — no error even very far away.</summary>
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
        /// Roots that are not shifted (remote stages unrelated to the world — the stage at y −20 km where instrument windows · AR faces are captured into render textures).
        /// Shifting them along would move that stage further from the origin with every shift, making precision worse.
        /// </summary>
        public static void Exempt(Transform root)
        {
            if (root != null) exempt.Add(root);
        }

        /// <summary>Current coordinates → true (pre-shift) coordinates.</summary>
        public static Vector3 ToTrue(Vector3 p) => p + Offset;
        /// <summary>True coordinates → current coordinates.</summary>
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
                Debug.LogWarning($"[FloatingOrigin] Already on {Instance.name} — disabling the one on {name}");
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

        /// <summary>Shifts the whole world by delta (y ignored).</summary>
        public void Shift(Vector3 delta)
        {
            delta.y = 0f;
            if (delta.sqrMagnitude < 1e-6f) return;

            // 1) interpolated Rigidbodies: briefly turn off interpolation (the previous physics pose is at the old position, so do not blend)
            if (restore != null) { StopCoroutine(restore); RestoreInterpolation(); }
            foreach (var rb in FindObjectsByType<Rigidbody>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (rb.interpolation == RigidbodyInterpolation.None) continue;
                paused.Add(rb);
                pausedMode.Add(rb.interpolation);
                rb.interpolation = RigidbodyInterpolation.None;
            }

            // 2) root objects
            CollectRoots();
            exempt.RemoveWhere(t => t == null);
            foreach (var go in roots)
                if (go != null && !exempt.Contains(go.transform)) go.transform.position += delta;

            // 3) things left in world space: particles · trails · lines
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

            // 4) accumulation · shader · systems that stored positions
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
            yield return new WaitForFixedUpdate();   // after both the previous and current physics poses are in the new coordinates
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
            // DontDestroyOnLoad scene (BulletSystem etc. — not included in sceneCount)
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
