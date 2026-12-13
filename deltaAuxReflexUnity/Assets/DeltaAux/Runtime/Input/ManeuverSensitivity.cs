using System;
using UnityEngine;

namespace DeltaAux.Input
{
    /// <summary>
    /// 기동(회전) 감도 — 조종사 회전 입력(피치 · 요 · 롤)에 곱하는 배율. 모든 장치(마우스 · HOTAS · VR) 공통.
    ///   최종 축 = clamp(입력 × 전체 × 축별, -1, 1) → FBW가 최대 회전 속도로 바꿈.
    ///   · 1보다 작으면: 같은 입력에 더 느리게 돎 (끝까지 밀어도 최대 회전 속도 × 배율) — 정밀 조준
    ///   · 1보다 크면: 조금만 밀어도 빨리 돎 (최대 회전 속도에 더 일찍 도달, 상한은 기체 그대로)
    /// AI 입력에는 적용하지 않음 (조종사 입력만).
    /// </summary>
    [Serializable]
    public struct ManeuverSensitivity : IEquatable<ManeuverSensitivity>
    {
        public const float Min = 0.25f, Max = 2f;
        public const string PrefKey = "DeltaAux.ManeuverSensitivity";

        [Tooltip("전체 배율 (축별 배율에 곱함)")]
        [Range(Min, Max)] public float overall;
        [Range(Min, Max)] public float pitch;
        [Range(Min, Max)] public float yaw;
        [Range(Min, Max)] public float roll;

        public static ManeuverSensitivity Default => new ManeuverSensitivity { overall = 1f, pitch = 1f, yaw = 1f, roll = 1f };

        static float C(float v) => float.IsNaN(v) || v <= 0f ? 1f : Mathf.Clamp(v, Min, Max);

        /// <summary>범위 밖 · 0(직렬화 전 기본값) · NaN을 고친 값.</summary>
        public ManeuverSensitivity Clamped() => new ManeuverSensitivity { overall = C(overall), pitch = C(pitch), yaw = C(yaw), roll = C(roll) };

        /// <summary>(피치, 요, 롤) 최종 배율.</summary>
        public Vector3 Gain
        {
            get
            {
                var s = Clamped();
                return new Vector3(s.pitch, s.yaw, s.roll) * s.overall;
            }
        }

        /// <summary>조종 명령의 회전 축에 감도 적용 (-1..1로 자름). 이동 · 버튼은 그대로.</summary>
        public void Apply(ref PilotCommand c)
        {
            Vector3 g = Gain;
            c.pitch = Mathf.Clamp(c.pitch * g.x, -1f, 1f);
            c.yaw = Mathf.Clamp(c.yaw * g.y, -1f, 1f);
            c.roll = Mathf.Clamp(c.roll * g.z, -1f, 1f);
        }

        // ── 저장 (PlayerPrefs, JSON) ──
        public static bool TryLoad(out ManeuverSensitivity s)
        {
            s = Default;
            string json = PlayerPrefsSafe.GetString(PrefKey);
            if (string.IsNullOrEmpty(json)) return false;
            try
            {
                s = JsonUtility.FromJson<ManeuverSensitivity>(json).Clamped();
                return true;
            }
            catch
            {
                s = Default;
                return false;
            }
        }

        public void Save() => PlayerPrefsSafe.SetString(PrefKey, JsonUtility.ToJson(Clamped()));

        public static void DeleteSaved() => PlayerPrefsSafe.Delete(PrefKey);

        public bool Equals(ManeuverSensitivity o) =>
            Mathf.Approximately(overall, o.overall) && Mathf.Approximately(pitch, o.pitch) &&
            Mathf.Approximately(yaw, o.yaw) && Mathf.Approximately(roll, o.roll);

        public override bool Equals(object obj) => obj is ManeuverSensitivity o && Equals(o);
        public override int GetHashCode() => (overall, pitch, yaw, roll).GetHashCode();
        public override string ToString() => $"x{overall:0.00} (P {pitch:0.00} · Y {yaw:0.00} · R {roll:0.00})";
    }
}
