using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// Puts the map (terrain · water) on the World layer — collision avoidance (TacticalAssistBridge) and Vulcan rounds · sight lines (ShipTargeting)
    /// only see the World layer, so terrain on Default "does not exist" (Terrain.CreateTerrainGameObject defaults to Default).
    /// Fixed automatically when a scene opens (works even if the saved scene uses the old layer); the editor menu applies the same function to the scene.
    /// Missiles · radar already treat Default + World as terrain, so they are unaffected.
    /// </summary>
    public static class WorldLayer
    {
        public const string Name = "World";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void OnSceneLoaded() => ApplyToMap();

        /// <summary>Objects to change (terrain + water roots · children). Empty if the layer does not exist.</summary>
        public static List<GameObject> MapObjectsToFix()
        {
            var list = new List<GameObject>();
            int world = LayerMask.NameToLayer(Name);
            if (world < 0) return list;
            foreach (var t in Object.FindObjectsByType<Terrain>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (t.gameObject.layer != world) list.Add(t.gameObject);
            foreach (var w in Object.FindObjectsByType<WaterSurface>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                foreach (var tr in w.GetComponentsInChildren<Transform>(true))
                    if (tr.gameObject.layer != world) list.Add(tr.gameObject);
            return list;
        }

        /// <summary>Moves terrain · water to the World layer. Returns the number changed.</summary>
        public static int ApplyToMap()
        {
            int world = LayerMask.NameToLayer(Name);
            var list = MapObjectsToFix();
            foreach (var go in list) go.layer = world;
            if (list.Count > 0 && Application.isPlaying)
                Debug.Log($"[DeltaAux] Moved {list.Count} terrain · water objects to the World layer (collision avoidance · rounds · line of sight). " +
                          "To save it in the scene: DeltaAux > Map > Put Map On World Layer.");
            return list.Count;
        }
    }
}
