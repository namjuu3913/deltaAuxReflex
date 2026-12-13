using System;
using UnityEngine;
using DeltaAux.Input;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 기만체 투하기 (기체에 부착). 조종 명령 chaff / flare (기본 C / X, HOTAS 왼손 햇 ← / →, keybindings.json) —
    /// FBW · AI는 DropChaff()/DropFlare()를 직접 부름.
    /// 한 번에 burstCount개를 burstInterval 간격으로 기체 아래 · 뒤쪽으로 뿌린다.
    /// </summary>
    public sealed class CountermeasureDispenser : MonoBehaviour
    {
        public int chaff = 30, flares = 30;
        public int burstCount = 2;
        public float burstInterval = 0.12f;
        [Tooltip("기체 기준 투하 속도 (로컬, m/s)")]
        public Vector3 ejectVelocity = new Vector3(0f, -12f, -8f);
        [Tooltip("조종사 입력(PilotInput)의 채프/플레어 명령으로 투하")]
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
