using System;
using UnityEngine;

namespace DeltaAux.Input
{
    /// <summary>Which control axis one physical HOTAS axis maps to.</summary>
    public enum HotasAxisTarget { None, Pitch, Yaw, Roll, Sway, Heave, Surge, SpeedLimit }

    [Serializable]
    public struct HotasAxisBinding
    {
        public HotasAxisTarget target;
        public bool invert;

        public HotasAxisBinding(HotasAxisTarget target, bool invert = false)
        {
            this.target = target;
            this.invert = invert;
        }
    }

    /// <summary>
    /// Input sensitivity · deadzones · axis mapping. Create one via Project window Create → DeltaAux → Pilot Input Settings
    /// and assign it to PilotInput. If left empty, the defaults below are used.
    /// </summary>
    [CreateAssetMenu(menuName = "DeltaAux/Pilot Input Settings", fileName = "PilotInputSettings")]
    public sealed class PilotInputSettings : ScriptableObject
    {
        [Header("Keyboard + Mouse (same values as Godot player.gd)")]
        public bool enableKeyboardMouse = true;
        [Tooltip("Virtual stick change per pixel of mouse movement")]
        public float mouseSensitivity = 0.015f;
        [Tooltip("Speed at which the virtual stick returns to center (0 = never)")]
        public float stickRecenterSpeed = 10f;
        public float mouseDeadzone = 0.03f;
        public bool invertMouseY = false;

        [Header("HOTAS — Thrustmaster T.16000M FCS Space Sim Duo")]
        public bool enableHotas = true;
        [Tooltip("Only joysticks whose name contains this are used automatically. Other devices (keyboard receivers · pedal shakers etc.) need F9 then a trigger pull to be allowed")]
        public string[] hotasAllowProducts = { "T.16000M", "T16000M", "Thrustmaster" };
        public float hotasDeadzone = 0.05f;
        [Range(0f, 1f)] public float hotasExpo = 0.3f;
        [Tooltip("Right-hand stick (rotation)")]
        public HotasAxisBinding rightX = new HotasAxisBinding(HotasAxisTarget.Roll);
        [Tooltip("Invert so pushing forward (+Y) gives nose down")]
        public HotasAxisBinding rightY = new HotasAxisBinding(HotasAxisTarget.Pitch, invert: true);
        public HotasAxisBinding rightTwist = new HotasAxisBinding(HotasAxisTarget.Yaw);
        public HotasAxisBinding rightSlider = new HotasAxisBinding(HotasAxisTarget.None);
        [Tooltip("Left-hand stick (translation)")]
        public HotasAxisBinding leftX = new HotasAxisBinding(HotasAxisTarget.Sway);
        public HotasAxisBinding leftY = new HotasAxisBinding(HotasAxisTarget.Surge);
        public HotasAxisBinding leftTwist = new HotasAxisBinding(HotasAxisTarget.Heave);
        [Tooltip("Throttle slider → max speed limit (push forward for faster)")]
        public HotasAxisBinding leftSlider = new HotasAxisBinding(HotasAxisTarget.SpeedLimit, invert: true);

        [Header("VR controllers (OpenXR)")]
        public bool enableXR = true;
        public float xrDeadzone = 0.15f;
        [Range(0f, 1f)] public float xrExpo = 0.2f;
        [Tooltip("Right stick forward = nose down (airplane style). Off = forward is nose up")]
        public bool xrAviationPitch = true;

        [Header("Maneuver sensitivity (rotation — shared by all devices, also adjustable in the in-game F1 menu)")]
        [Tooltip("Default pitch · yaw · roll input multipliers (0.25 ~ 2). Below 1 = slower and precise, above 1 = turns fast with a small push (max rotation rate stays the ship's)")]
        public ManeuverSensitivity maneuverSensitivity = ManeuverSensitivity.Default;
        [Tooltip("Save sensitivity changed in the F1 menu and load it on the next run (off = always start with the defaults above)")]
        public bool rememberManeuverSensitivity = true;

        [Header("Common")]
        [Tooltip("Axis input must exceed this to count as 'flying' (L4 unresponsiveness check)")]
        public float activityThreshold = 0.05f;
    }
}
