using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>튜닝 에셋 (Assets > Create > DeltaAux > FBW Tuning). 컨트롤러에 지정하면 컴포넌트 안의 값 대신 씀.</summary>
    [CreateAssetMenu(menuName = "DeltaAux/FBW Tuning", fileName = "FbwTuning")]
    public sealed class FbwTuning : ScriptableObject
    {
        public FbwModeTable table = new FbwModeTable();
        public FbwSharedSettings shared = new FbwSharedSettings();
        [SerializeField, HideInInspector] int cruiseSpecVersion;   // 0 = 옛 에셋 (아래에서 한 번 새 기본값으로)

        void OnEnable() => FbwModeTable.MigrateCruise(ref cruiseSpecVersion, table, shared);
        void OnValidate() => FbwModeTable.MigrateCruise(ref cruiseSpecVersion, table, shared);
    }
}
