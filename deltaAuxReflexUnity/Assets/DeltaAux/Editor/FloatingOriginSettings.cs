using UnityEditor;
using UnityEngine;

namespace DeltaAux.EditorTools
{
    /// <summary>
    /// Floating Origin (DeltaAux.Flight.FloatingOrigin) shifts the whole world, but meshes merged by static batching cannot move
    /// (407 canyon props are Static) → disables static batching when the editor opens (the URP SRP Batcher reduces draw calls instead).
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
                Debug.Log("[DeltaAux] Floating Origin: static batching disabled (merged meshes cannot follow world shifts). The SRP Batcher reduces draw calls instead.");
            }
        }
    }
}
