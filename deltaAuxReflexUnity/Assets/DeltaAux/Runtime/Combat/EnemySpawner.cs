using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 시험용 적 배치 (맵과 무관 — 새 맵이 생기면 맵 쪽 배치로 교체).
    /// 플레이어 앞쪽 반구에 봇 · 런처를 흩어 놓는다. F5 = 배치 / 다시 배치, 다 잡으면 autoRespawnDelay 뒤 다시.
    /// spawnOnStart를 끄면(기본) 적 없이 시작 — 조이스틱 · 비행 시험용. F5를 누르면 그때부터 배치.
    /// 고정 시드라 매번 같은 배치 (세션 로그끼리 비교 가능).
    /// </summary>
    public sealed class EnemySpawner : MonoBehaviour
    {
        public EnemyBot botPrefab;
        public EnemyLauncher launcherPrefab;
        public int bots = 6;
        public int launchers = 2;
        public Vector2 botDistance = new Vector2(120f, 220f);
        public Vector2 launcherDistance = new Vector2(300f, 450f);
        [Tooltip("플레이어 기수 기준 배치 원뿔 반각 (°)")]
        public float spreadDeg = 60f;
        public int seed = 2026;
        [Tooltip("켜면 시작하자마자 배치. 끄면 적 없이 시작 (F5로 배치)")]
        public bool spawnOnStart = false;
        [Tooltip("0이면 자동 재배치 안 함")]
        public float autoRespawnDelay = 5f;

        readonly List<EnemyBot> alive = new List<EnemyBot>();

        /// <summary>배치 완료 (이번에 놓은 적들) — 세션 로그 spawn.</summary>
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
