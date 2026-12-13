using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// 맵(지형 · 수면)을 World 레이어에 둠 — 충돌 회피(TacticalAssistBridge), 발칸 탄 · 조준선 시야(ShipTargeting)는
    /// World 레이어만 보므로, Default에 있는 지형은 "없는 것"이 됨 (Terrain.CreateTerrainGameObject 기본값이 Default).
    /// 씬이 열릴 때 자동으로 맞춤 (저장된 씬이 예전 레이어여도 동작), 에디터 메뉴도 같은 함수로 씬에 반영.
    /// 미사일 · 레이더는 원래 Default + World를 지형으로 보므로 영향 없음.
    /// </summary>
    public static class WorldLayer
    {
        public const string Name = "World";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void OnSceneLoaded() => ApplyToMap();

        /// <summary>바꿔야 할 오브젝트 (지형 + 수면 루트 · 자식). 레이어가 없으면 빈 목록.</summary>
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

        /// <summary>지형 · 수면을 World 레이어로. 바꾼 개수.</summary>
        public static int ApplyToMap()
        {
            int world = LayerMask.NameToLayer(Name);
            var list = MapObjectsToFix();
            foreach (var go in list) go.layer = world;
            if (list.Count > 0 && Application.isPlaying)
                Debug.Log($"[DeltaAux] 지형 · 수면 {list.Count}개를 World 레이어로 (충돌 회피 · 탄 · 시야 판정). " +
                          "씬에 저장하려면 DeltaAux > Map > Put Map On World Layer.");
            return list.Count;
        }
    }
}
