using System;
using System.Collections.Generic;
using UnityEngine;

namespace DeltaAux.Input
{
    /// <summary>
    /// Single entry point for pilot input. Reads every connected device (keyboard · mouse / HOTAS / VR) each frame
    /// and merges them into one PilotCommand. Game code does not need to know about devices; it only looks at this.
    ///
    /// Usage:
    ///   · axes · held buttons: reading Current in FixedUpdate is fine.
    ///   · one-shots (missile · weapon select etc.): read in Update or receive via the CommandUpdated event.
    ///     (FixedUpdate runs 0 or several times per frame, so it can miss or double-read one-shots)
    ///
    /// AI intervention (L1~L4) never changes these values — they stay the raw pilot input; blending happens in the flight layer.
    /// </summary>
    [DefaultExecutionOrder(-100)]
    public sealed class PilotInput : MonoBehaviour
    {
        [Tooltip("Leave empty for defaults")]
        public PilotInputSettings settings;

        [Tooltip("Maneuver sensitivity currently applied (changed at runtime via the Inspector · F1 menu). At start, overwritten by settings defaults → saved values")]
        [SerializeField] ManeuverSensitivity maneuverSensitivity = ManeuverSensitivity.Default;

        /// <summary>Maneuver (rotation) sensitivity — applied immediately on change, saved if rememberManeuverSensitivity.</summary>
        public ManeuverSensitivity Sensitivity
        {
            get => maneuverSensitivity.Clamped();
            set
            {
                var v = value.Clamped();
                if (v.Equals(maneuverSensitivity)) return;
                maneuverSensitivity = v;
                if (settings != null && settings.rememberManeuverSensitivity) v.Save();
                SensitivityChanged?.Invoke(v);
            }
        }

        /// <summary>Resets sensitivity to the settings defaults (also clears the saved value).</summary>
        public void ResetSensitivity()
        {
            ManeuverSensitivity.DeleteSaved();
            maneuverSensitivity = (settings != null ? settings.maneuverSensitivity : ManeuverSensitivity.Default).Clamped();
            SensitivityChanged?.Invoke(maneuverSensitivity);
        }

        public event Action<ManeuverSensitivity> SensitivityChanged;

        public PilotCommand Current { get; private set; }

        /// <summary>Name of the device that last gave meaningful input ("none" = none yet).</summary>
        public string ActiveSource { get; private set; } = "none";

        /// <summary>Time of the last control input (axis or button) (Time.time).</summary>
        public float LastActiveTime { get; private set; }

        /// <summary>Seconds since the pilot last gave input — for the L4 (pilot unresponsive) check.</summary>
        public float SecondsSinceInput => Time.time - LastActiveTime;

        public KeyboardMouseSource KeyboardMouse { get; private set; }
        public HotasDuoSource Hotas { get; private set; }
        public XRControllerSource XR { get; private set; }
        public IReadOnlyList<IPilotInputSource> Sources => sources;

        /// <summary>Set true while a UI panel is open so clicks do not capture the cursor.</summary>
        public bool InputLocked
        {
            get => KeyboardMouse != null && KeyboardMouse.InputLocked;
            set { if (KeyboardMouse != null) KeyboardMouse.InputLocked = value; }
        }

        /// <summary>
        /// When true, outputs an all-zero control command (while the HOSAS binding menu is open — so clicks · stick input do not leak into flight).
        /// Devices are still read, so things like hand assignment keep working.
        /// </summary>
        public bool Suspended { get; set; }

        public event Action<PilotCommand> CommandUpdated;
        public event Action<string> ActiveSourceChanged;

        readonly List<IPilotInputSource> sources = new List<IPilotInputSource>();
        bool ownsSettings;

        void Awake()
        {
            if (settings == null)
            {
                settings = ScriptableObject.CreateInstance<PilotInputSettings>();
                ownsSettings = true;
            }
            maneuverSensitivity = settings.maneuverSensitivity.Clamped();
            if (settings.rememberManeuverSensitivity && ManeuverSensitivity.TryLoad(out var saved)) maneuverSensitivity = saved;
            if (settings.enableKeyboardMouse) sources.Add(KeyboardMouse = new KeyboardMouseSource(settings));
            if (settings.enableHotas) sources.Add(Hotas = new HotasDuoSource(settings));
            if (settings.enableXR) sources.Add(XR = new XRControllerSource(settings));
            LastActiveTime = Time.time;
        }

        /// <summary>Changing sensitivity in the Inspector at runtime applies · saves immediately (the F1 menu sliders follow).</summary>
        void OnValidate()
        {
            maneuverSensitivity = maneuverSensitivity.Clamped();
            if (!Application.isPlaying) return;
            if (settings != null && settings.rememberManeuverSensitivity) maneuverSensitivity.Save();
            SensitivityChanged?.Invoke(maneuverSensitivity);
        }

        void OnEnable()
        {
            foreach (var src in sources) src.Enable();
        }

        void OnDisable()
        {
            foreach (var src in sources) src.Disable();
            Current = default;
        }

        void OnDestroy()
        {
            foreach (var src in sources) src.Dispose();
            sources.Clear();
            if (ownsSettings) Destroy(settings);
        }

        void Update()
        {
            float dt = Time.unscaledDeltaTime;
            var total = new PilotCommand();
            float best = 0f;
            string bestName = null;

            foreach (var src in sources)
            {
                if (!src.IsConnected) continue;
                var c = new PilotCommand();
                src.Read(ref c, dt);

                float mag = c.ControlMagnitude;
                bool active = mag > settings.activityThreshold || c.AnyHeld || c.AnyOneShot;
                if (active && (bestName == null || mag > best))
                {
                    best = mag;
                    bestName = src.Name;
                }
                PilotCommand.Merge(ref total, c);
            }

            total.ClampAxes();
            maneuverSensitivity.Apply(ref total);   // maneuver sensitivity (rotation axes only)
            if (Suspended)
            {
                total = default;
                bestName = null;
            }
            Current = total;

            if (bestName != null)
            {
                LastActiveTime = Time.time;
                if (bestName != ActiveSource)
                {
                    ActiveSource = bestName;
                    ActiveSourceChanged?.Invoke(bestName);
                }
            }
            CommandUpdated?.Invoke(total);
        }
    }
}
