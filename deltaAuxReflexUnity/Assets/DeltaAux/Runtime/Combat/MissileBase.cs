using System;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>추진 단계 (MissileController). 단순 유도탄(HomingMissile)은 항상 Sustain.</summary>
    public enum MotorPhase { Boost, Sustain, Coast }

    /// <summary>
    /// 미사일 공통 (기존 HomingMissile · 새 MissileController). Targetable · HUD · RWR · AI 회피 · 세션 로그 ·
    /// 탄 요격(BulletSystem) · ThreatManager가 이 형태만 본다 → 미사일 종류가 늘어도 그쪽은 안 고쳐도 됨.
    /// </summary>
    public abstract class MissileBase : MonoBehaviour, IShootDown
    {
        public Faction faction = Faction.Player;
        [Tooltip("노리는 표적 (기만체로 넘어가면 null — 조종사 입장에선 '회피 성공')")]
        public Targetable target;

        public abstract float Speed { get; }
        public abstract Vector3 Velocity { get; }
        public bool Done { get; protected set; }
        /// <summary>지금까지 날아간 거리 (m).</summary>
        public float Traveled { get; protected set; }
        /// <summary>이 거리를 날아가면 자폭 (0 = 시간 기준).</summary>
        public float MaxDistance { get; protected set; }

        /// <summary>모터 연소 중 (부스트 · 순항). false = 활공 — 에너지만 남음 (FBW 회피 타이밍).</summary>
        public virtual bool IsMotorBurning => !Done;
        public virtual MotorPhase Phase => MotorPhase.Sustain;
        /// <summary>RWR/위협 분류.</summary>
        public virtual ThreatCategory Category => ThreatCategory.ARH_Missile;
        /// <summary>미사일 자체 레이더가 켜져 표적을 조사 중 (ARH Pitbull) — RWR에 바로 잡힘.</summary>
        public virtual bool IsSeekerRadiating => false;
        /// <summary>표적까지 남은 대략적 시간 계산에 쓰는 현재 가속 능력 (m/s², 0 = 모름).</summary>
        public virtual float AvailableAccel => 0f;

        /// <summary>기폭 (맞은 대상, 없으면 null).</summary>
        public event Action<MissileBase, Component> Detonated;
        /// <summary>표적을 놓침 (시야 이탈 · 노치 · 지형 · 기만체) = 회피당함.</summary>
        public event Action<MissileBase> TargetLost;
        public event Action<MissileBase> ShotDown;

        protected void RaiseDetonated(Component hit) => Detonated?.Invoke(this, hit);
        protected void RaiseTargetLost() => TargetLost?.Invoke(this);
        protected void RaiseShotDown() => ShotDown?.Invoke(this);

        /// <summary>요격당함 (탄 · 미사일).</summary>
        public abstract void ShootDown();
    }
}
