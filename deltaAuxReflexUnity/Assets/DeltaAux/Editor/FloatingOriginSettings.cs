using UnityEditor;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// Floating Origin(DeltaAux.Flight.FloatingOrigin)은 월드 전체를 옮기는데, 정적 배칭으로 합쳐진 메시는 옮길 수 없다
    /// (캐니언 소품 407개가 Static) → 에디터를 열 때 정적 배칭이 켜져 있으면 끈다 (URP SRP Batcher가 드로콜을 대신 줄임).
    /// </summary>
    [InitializeOnLoad]
    static class FloatingOriginSettings
    {
        static readonly BuildTarget[] Targets = { BuildTarget.StandaloneWindows64, BuildTarget.StandaloneWindows, BuildTarget.StandaloneLinux64, BuildTarget.StandaloneOSX };

        static FloatingOriginSettings() => EditorApplication.delayCall += Ensure;

        [MenuItem("Tools/Floating Origin/Disable Static Batching")]
        static void Ensure()
        {
            bool changed = false;
            foreach (var t in Targets)
            {
                if (!PlayerSettings.GetStaticBatchingForPlatform(t)) continue;
                PlayerSettings.SetStaticBatchingForPlatform(t, false);
                changed = true;
            }
            if (changed)
            {
                AssetDatabase.SaveAssets();
                Debug.Log("[DeltaAux] Floating Origin: 정적 배칭을 껐습니다 (합쳐진 메시는 월드 이동을 따라가지 못함). SRP Batcher가 대신 드로콜을 줄입니다.");
            }
        }
    }
}
