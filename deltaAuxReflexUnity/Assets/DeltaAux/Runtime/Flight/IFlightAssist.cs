using UnityEngine;

namespace DeltaAux.Flight
{
    /// <summary>
    /// Layer 2 — AI maneuver assist (the Godot TacticalAssistBridge slot). Not implemented yet; ShipFlight only has the hook point.
    /// Pilot input takes priority, and when off, pilot input goes straight to the FBW.
    /// </summary>
    public interface IFlightAssist
    {
        /// <summary>Takes pilot input (semantic -1..1) and returns the command to send to the FBW.</summary>
        void Blend(Vector3 pilotTranslate, Vector3 pilotRotate, float dt, out Vector3 translate, out Vector3 rotate);

        /// <summary>Whether collision avoidance is blocking movement in this world direction — so boost does not charge into obstacles.</summary>
        bool IsBlockingDirection(Vector3 worldDir);
    }
}
