using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// Missile launcher enemy (Godot enemy_launcher.gd) — reuses EnemyBot movement · aiming and
    /// periodically fires homing missiles at the player (pure pursuit, slow → evadable with boost).
    /// Default distance · health · thrust values come from Godot enemy_launcher.tscn (a battery circling slowly at range).
    /// </summary>
    public sealed class EnemyLauncher : EnemyBot
    {
        [Header("Launcher")]
        public MissileSpec missile = MissileSpec.Enemy();
        [Tooltip("Launch position (local)")]
        public Vector3 launchPoint = new Vector3(0f, 3.2f, 1.5f);
        [Tooltip("Player must be within this distance to fire (m) — missile lifetime (MissileSpec.lifetime) must be long enough to cover it")]
        public float launchRange = 1800f;
        public float launchInterval = 7f;
        [Tooltip("Delay before the first launch (s, plus a random 0–2 s)")]
        public float firstLaunchDelay = 4f;
        public int maxActiveMissiles = 2;

        public event Action<HomingMissile> MissileLaunched;

        float timer;
        readonly List<HomingMissile> active = new List<HomingMissile>();

        void Reset() => UseLauncherDefaults();

        /// <summary>Godot enemy_launcher.tscn values.</summary>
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

        /// <summary>How many of this launcher's missiles are currently chasing target.</summary>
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
