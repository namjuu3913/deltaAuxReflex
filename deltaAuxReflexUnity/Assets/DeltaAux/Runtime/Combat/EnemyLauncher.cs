using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 미사일 런처 적 (Godot enemy_launcher.gd) — EnemyBot의 이동 · 조준을 그대로 쓰고
    /// 일정 간격으로 플레이어에게 유도 미사일(순수 추적, 느림 → 부스트로 회피 가능)을 쏜다.
    /// 거리 · 체력 · 추력 기본값은 Godot enemy_launcher.tscn 값 (멀리서 느리게 맴도는 포대).
    /// </summary>
    public sealed class EnemyLauncher : EnemyBot
    {
        [Header("Launcher")]
        public MissileSpec missile = MissileSpec.Enemy();
        [Tooltip("발사 위치 (로컬)")]
        public Vector3 launchPoint = new Vector3(0f, 3.2f, 1.5f);
        [Tooltip("이 거리 안에 플레이어가 있어야 발사 (m) — 미사일 수명(MissileSpec.lifetime)이 이 거리를 날아갈 만큼이어야 함")]
        public float launchRange = 1800f;
        public float launchInterval = 7f;
        [Tooltip("첫 발사까지 대기 (s, 여기에 0~2초 무작위 추가)")]
        public float firstLaunchDelay = 4f;
        public int maxActiveMissiles = 2;

        public event Action<HomingMissile> MissileLaunched;

        float timer;
        readonly List<HomingMissile> active = new List<HomingMissile>();

        void Reset() => UseLauncherDefaults();

        /// <summary>Godot enemy_launcher.tscn 값.</summary>
        public void UseLauncherDefaults()
        {
            preferredDistance = 150f; nearDistance = 120f; farDistance = 180f;
            approachForce = 120f; orbitForce = 50f; distanceSpring = 4f;
            evadeForce = 60f; evadeFrequency = 0.25f; maxHealth = 6f;
            ResetHealth();
        }

        protected override void Start()
        {
            base.Start();
            timer = firstLaunchDelay + UnityEngine.Random.value * 2f;
        }

        protected override void FixedUpdate()
        {
            base.FixedUpdate();
            if (player == null) return;
            timer -= Time.fixedDeltaTime;
            if (timer > 0f) return;
            if (Vector3.Distance(transform.position, player.position) > launchRange) return;
            active.RemoveAll(m => m == null || m.Done);
            if (active.Count >= maxActiveMissiles) return;
            Launch();
            timer = launchInterval;
        }

        /// <summary>이 런처가 쏜 미사일 중 지금 target을 쫓고 있는 수.</summary>
        public int ActiveMissilesAt(Transform target)
        {
            int n = 0;
            foreach (var m in active)
                if (m != null && !m.Done && m.target != null && m.target.transform == target) n++;
            return n;
        }

        public HomingMissile Launch()
        {
            var target = PlayerTarget;
            if (target == null) return null;
            Vector3 pos = transform.TransformPoint(launchPoint);
            var m = HomingMissile.Launch(missile, Faction.Enemy, pos, transform.rotation, target, body.linearVelocity);
            active.Add(m);
            MissileLaunched?.Invoke(m);
            return m;
        }
    }
}
