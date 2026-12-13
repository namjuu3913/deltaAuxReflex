using System;
using UnityEngine;
using DeltaAux.Input;

namespace DeltaAux.Combat
{
    /// <summary>
    /// Countermeasure dispenser (attached to the ship). Pilot commands chaff / flare (default C / X, HOTAS left hat ← / →, keybindings.json) —
    /// the FBW · AI call DropChaff()/DropFlare() directly.
    /// Each drop releases burstCount items at burstInterval, below and behind the ship.
    /// </summary>
    public sealed class CountermeasureDispenser : MonoBehaviour
    {
        public int chaff = 30, flares = 30;
        public int burstCount = 2;
        public float burstInterval = 0.12f;
        [Tooltip("Ejection velocity relative to the ship (local, m/s)")]
        public Vector3 ejectVelocity = new Vector3(0f, -12f, -8f);
        [Tooltip("Drop on chaff/flare commands from pilot input (PilotInput)")]
        public bool pilotControls = true;

        public event Action<CountermeasureType> Dispensed;

        Rigidbody body;
        Targetable self;
        PilotInput input;
        int queuedChaff, queuedFlare;
        float nextChaff, nextFlare;

        void Awake()
        {
            body = GetComponent<Rigidbody>();
            self = GetComponent<Targetable>();
            input = GetComponent<PilotInput>();
        }

        public bool DropChaff() { if (chaff <= 0) return false; queuedChaff += burstCount; return true; }
        public bool DropFlare() { if (flares <= 0) return false; queuedFlare += burstCount; return true; }

        void Update()
        {
            if (!pilotControls || input == null) return;
            var c = input.Current;
            if (c.chaff) DropChaff();
            if (c.flare) DropFlare();
        }

        void FixedUpdate()
        {
            float t = Time.time;
            if (queuedChaff > 0 && chaff > 0 && t >= nextChaff) { Eject(CountermeasureType.Chaff); queuedChaff--; chaff--; nextChaff = t + burstInterval; }
            if (queuedFlare > 0 && flares > 0 && t >= nextFlare) { Eject(CountermeasureType.Flare); queuedFlare--; flares--; nextFlare = t + burstInterval; }
            if (chaff <= 0) queuedChaff = 0;
            if (flares <= 0) queuedFlare = 0;
        }

        void Eject(CountermeasureType type)
        {
            Vector3 v = body != null ? body.linearVelocity : Vector3.zero;
            Vector3 side = transform.right * UnityEngine.Random.Range(-3f, 3f);
            Countermeasure.Spawn(type, self != null ? self.faction : Faction.Player,
                transform.position - transform.up * 0.8f - transform.forward * 1.5f,
                v + transform.TransformDirection(ejectVelocity) + side);
            Dispensed?.Invoke(type);
            CombatLog.Post(type == CountermeasureType.Chaff ? "<color=#cfd8e0>CHAFF</color>" : "<color=#ffd080>FLARE</color>");
        }
    }
}
