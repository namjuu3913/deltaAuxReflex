namespace DeltaAux
{
    /// <summary>Bio-FSM state (same as Godot player.gd BioState). F1~F3 mock for now; later fed by the BCI pipeline.</summary>
    public enum BioState { Calm, Focus, Panic }

    public static class BioStateExt
    {
        /// <summary>Thrust multiplier per state — applied to translational thrust, top speed and boost.</summary>
        public static float ThrustMultiplier(this BioState s) => s switch
        {
            BioState.Focus => 1.2f,
            BioState.Panic => 2.5f,
            _ => 1f,
        };
    }
}
