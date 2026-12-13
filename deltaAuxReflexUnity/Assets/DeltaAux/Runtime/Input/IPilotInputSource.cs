using System;

namespace DeltaAux.Input
{
    /// <summary>One input device (keyboard · mouse / HOTAS / VR controller).</summary>
    public interface IPilotInputSource : IDisposable
    {
        string Name { get; }

        /// <summary>Whether the device is currently connected.</summary>
        bool IsConnected { get; }

        void Enable();
        void Disable();

        /// <summary>Fills cmd with this frame's input (cmd arrives empty).</summary>
        void Read(ref PilotCommand cmd, float dt);
    }
}
