using UnityEngine;

namespace DeltaAux.Input
{
    public enum PilotWeapon { None = 0, Gun = 1, Rifle = 2, Missile = 3, Cannon = 4 }

    public enum BioMock { None, Calm, Focus, Panic }

    /// <summary>
    /// One frame of pilot input. A common format independent of the device (keyboard · mouse / HOTAS / VR).
    /// Maps 1:1 to the actions of Godot player.gd.
    ///
    /// All axes are -1..1 and + directions are by "meaning" (independent of the engine's coordinate frame):
    ///   pitch + = nose up, yaw + = right turn, roll + = right roll,
    ///   sway + = move right, heave + = up, surge + = forward.
    /// The flight model converts these into its own frame.
    /// </summary>
    public struct PilotCommand
    {
        // ── Continuous axes ──
        public float pitch, yaw, roll;
        public float sway, heave, surge;

        // ── Held while pressed ──
        public bool boost;      // Shift
        public bool shoot;      // left click
        public bool lockOn;     // right click
        public bool gazeAim;    // mouse forward button / Alt

        // ── True only this frame (one-shot) ──
        public bool fireMissile;  // F / wheel click
        public bool aiPriority;   // mouse back button / T
        public bool reload;       // R
        public bool toggleDebug;  // Tab
        public PilotWeapon weaponSelect;  // 1~4
        public int weaponCycle;           // +1 next weapon (for VR / HOTAS)
        public int speedLimitStep;        // wheel up +1 / down -1
        public BioMock bioMock;           // F1~F3
        public bool chaff, flare;         // C / X (countermeasure drop, one-shot)
        public int fbwModeSelect;         // direct FBW mode select: 0 none, 1 Cruise · 2 Normal · 3 Extreme · 4 Barebone
        public bool fbwModeCycle;         // cycle FBW mode (M)
        public int fbwLayerStep;          // assist layer +1 (L1→L2→L3) / -1 (PageUp / PageDown)

        // ── Absolute speed limit (HOTAS throttle slider). Only valid when hasSpeedLimitAxis, 0..1 ──
        public float speedLimitAxis;
        public bool hasSpeedLimitAxis;

        // ── Raw joystick base throttle slider value (-1..1, before inversion). For the Cruise throttle — FbwModeController normalizes · inverts ──
        public float throttleSliderRaw;
        public bool hasThrottleSlider;

        public Vector3 Rotation => new Vector3(pitch, yaw, roll);
        public Vector3 Translation => new Vector3(sway, heave, surge);

        /// <summary>Largest absolute value among the 6 axes — for the pilot unresponsive (L4) check.</summary>
        public float ControlMagnitude =>
            Mathf.Max(Mathf.Max(Mathf.Abs(pitch), Mathf.Abs(yaw), Mathf.Abs(roll)),
                      Mathf.Max(Mathf.Abs(sway), Mathf.Abs(heave), Mathf.Abs(surge)));

        public bool AnyHeld => boost || shoot || lockOn || gazeAim;

        public bool AnyOneShot => fireMissile || aiPriority || reload || toggleDebug
                                  || weaponSelect != PilotWeapon.None || weaponCycle != 0
                                  || speedLimitStep != 0 || bioMock != BioMock.None || chaff || flare
                                  || fbwModeSelect != 0 || fbwModeCycle || fbwLayerStep != 0;

        /// <summary>Merges input from several devices: axes are summed (clamped later), buttons are OR'ed.</summary>
        public static void Merge(ref PilotCommand acc, in PilotCommand s)
        {
            acc.pitch += s.pitch; acc.yaw += s.yaw; acc.roll += s.roll;
            acc.sway += s.sway; acc.heave += s.heave; acc.surge += s.surge;

            acc.boost |= s.boost; acc.shoot |= s.shoot;
            acc.lockOn |= s.lockOn; acc.gazeAim |= s.gazeAim;

            acc.fireMissile |= s.fireMissile; acc.aiPriority |= s.aiPriority;
            acc.reload |= s.reload; acc.toggleDebug |= s.toggleDebug;
            if (s.weaponSelect != PilotWeapon.None) acc.weaponSelect = s.weaponSelect;
            acc.weaponCycle += s.weaponCycle;
            acc.speedLimitStep += s.speedLimitStep;
            if (s.bioMock != BioMock.None) acc.bioMock = s.bioMock;
            acc.chaff |= s.chaff; acc.flare |= s.flare;
            if (s.fbwModeSelect != 0) acc.fbwModeSelect = s.fbwModeSelect;
            acc.fbwModeCycle |= s.fbwModeCycle;
            acc.fbwLayerStep += s.fbwLayerStep;

            if (s.hasThrottleSlider)
            {
                acc.throttleSliderRaw = s.throttleSliderRaw;
                acc.hasThrottleSlider = true;
            }
            if (s.hasSpeedLimitAxis)
            {
                acc.speedLimitAxis = s.speedLimitAxis;
                acc.hasSpeedLimitAxis = true;
            }
        }

        public void ClampAxes()
        {
            pitch = Mathf.Clamp(pitch, -1f, 1f); yaw = Mathf.Clamp(yaw, -1f, 1f); roll = Mathf.Clamp(roll, -1f, 1f);
            sway = Mathf.Clamp(sway, -1f, 1f); heave = Mathf.Clamp(heave, -1f, 1f); surge = Mathf.Clamp(surge, -1f, 1f);
        }

        /// <summary>Deadzone (respreads the remaining range to 0..1) + expo curve. expo 0 = linear, 1 = cubic.</summary>
        public static float Shape(float v, float deadzone, float expo)
        {
            float a = Mathf.Abs(v);
            if (a <= deadzone) return 0f;
            a = Mathf.Clamp01((a - deadzone) / (1f - deadzone));
            a = (1f - expo) * a + expo * a * a * a;
            return Mathf.Sign(v) * a;
        }
    }
}
