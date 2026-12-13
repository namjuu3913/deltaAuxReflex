namespace DeltaAux
{
    /// <summary>Bio-FSM 상태 (Godot player.gd BioState와 같음). 지금은 F1~F3 목업, 나중에 BCI 파이프라인이 넣음.</summary>
    public enum BioState { Calm, Focus, Panic }

    public static class BioStateExt
    {
        /// <summary>상태별 추력 배율 — 병진 추력 · 최고속 · 부스트 모두에 적용.</summary>
        public static float ThrustMultiplier(this BioState s) => s switch
        {
            BioState.Focus => 1.2f,
            BioState.Panic => 2.5f,
            _ => 1f,
        };
    }
}
