using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>Tuning asset (Assets > Create > DeltaAux > FBW Tuning). When assigned to the controller, its values are used instead of the component's.</summary>
    [CreateAssetMenu(menuName = "DeltaAux/FBW Tuning", fileName = "FbwTuning")]
    public sealed class FbwTuning : ScriptableObject
    {
        public FbwModeTable table = new FbwModeTable();
        public FbwSharedSettings shared = new FbwSharedSettings();
        [SerializeField, HideInInspector] int cruiseSpecVersion;   // 0 = old asset (migrated once to the new defaults below)

        void OnEnable() => FbwModeTable.MigrateCruise(ref cruiseSpecVersion, table, shared);
        void OnValidate() => FbwModeTable.MigrateCruise(ref cruiseSpecVersion, table, shared);
    }
}
