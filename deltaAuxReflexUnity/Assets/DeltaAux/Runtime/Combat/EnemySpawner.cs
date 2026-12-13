using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.Combat
{
    /// <summary>
    /// Test enemy placement (map-independent — replace with map-side placement once a new map exists).
    /// Scatters bots · launchers in the hemisphere ahead of the player. F5 = place / re-place; once all are killed, respawns after autoRespawnDelay.
    /// With spawnOnStart off (default), play starts without enemies — for joystick · flight testing. Placement starts when F5 is pressed.
    /// Fixed seed, so the layout is the same every time (session logs are comparable).
    /// </summary>
    public sealed class EnemySpawner : MonoBehaviour
    {
        public EnemyBot botPrefab;
        public EnemyLauncher launcherPrefab;
        public int bots = 6;
        public int launchers = 2;
        public Vector2 botDistance = new Vector2(120f, 220f);
        public Vector2 launcherDistance = new Vector2(300f, 450f);
        [Tooltip("Placement cone half-angle relative to the player's nose (°)")]
        public float spreadDeg = 60f;
        public int seed = 2026;
        [Tooltip("On = place immediately at start. Off = start without enemies (place with F5)")]
        public bool spawnOnStart = false;
        [Tooltip("0 = no automatic respawn")]
        public float autoRespawnDelay = 5f;

        readonly List<EnemyBot> alive = new List<EnemyBot>();

        /// <summary>Placement done (the enemies placed this time) — session log spawn.</summary>
        public event System.Action<IReadOnlyList<EnemyBot>> Spawned;
        float emptyFor;
        bool spawnedOnce;

        void Start()
        {
            if (spawnOnStart) Spawn();
            else CombatLog.Post("<color=#8a929c>NO ENEMIES</color>  (F5 = spawn)");
        }

        void Update()
        {
            if (DeltaAux.Input.KeyBindings.Pressed(DeltaAux.Input.KeyBindings.SpawnEnemies))
            {
                Spawn();
                return;
            }
            alive.RemoveAll(e => e == null);
            if (!spawnedOnce || autoRespawnDelay <= 0f || alive.Count > 0) { emptyFor = 0f; return; }
            emptyFor += Time.deltaTime;
            if (emptyFor >= autoRespawnDelay) Spawn();
        }

        public void Spawn()
        {
            foreach (var e in alive) if (e != null) Destroy(e.gameObject);
            alive.Clear();
            emptyFor = 0f;
            spawnedOnce = true;

            Transform player = null;
            foreach (var t in Targetable.All)
                if (t.kind == ContactKind.Player) { player = t.transform; break; }
            Vector3 origin = player != null ? player.position : transform.position;
            Quaternion facing = player != null ? player.rotation : transform.rotation;

            var rng = new System.Random(seed);
            for (int i = 0; i < bots; i++) Place(botPrefab, botDistance, origin, facing, rng, $"Bot{i + 1:00}");
            for (int i = 0; i < launchers; i++) Place(launcherPrefab, launcherDistance, origin, facing, rng, $"Launcher{i + 1:00}");
            Spawned?.Invoke(alive);
            CombatLog.Post($"<color=#ffcc44>WAVE</color>  bots {bots} · launchers {launchers}  (F5 = respawn)");
        }

        void Place(EnemyBot prefab, Vector2 dist, Vector3 origin, Quaternion facing, System.Random rng, string label)
        {
            if (prefab == null) return;
            float yaw = Lerp(rng, -spreadDeg, spreadDeg), pitch = Lerp(rng, -spreadDeg * 0.5f, spreadDeg * 0.5f);
            Vector3 dir = facing * (Quaternion.Euler(pitch, yaw, 0f) * Vector3.forward);
            Vector3 pos = origin + dir * Lerp(rng, dist.x, dist.y);
            var e = Instantiate(prefab, pos, Quaternion.LookRotation(-dir), transform);
            e.name = label;
            alive.Add(e);
        }

        static float Lerp(System.Random r, float a, float b) => a + (float)r.NextDouble() * (b - a);
    }
}
