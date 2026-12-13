using System;
using DeltaAux.AI;
using DeltaAux.Flight;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.XR;

namespace DeltaAux.Input
{
    /// <summary>
    /// Gaze aiming (the decision part of Godot hud/gaze_reticle.gd — drawing is in TacticalHud).
    ///
    /// Gaze coordinates sent by the external eye tracker (Backend_python/eyetracker/hybrid_eye_tracker.py) to UDP 127.0.0.1:4242:
    ///   8 bytes '&lt;ff' = (gaze_x, gaze_y), normalized 0~1 (top is 0) or monitor pixel coordinates (switches to pixel mode automatically above 1.5)
    /// While the gaze aim button (PilotCommand.gazeAim: mouse forward button · Alt · HOTAS left 2 · VR left stick click) is held:
    ///   · the actual gaze position (GazeViewport) follows smoothly (followSpeed)
    ///   · the aim circle (AimViewport) snaps to the lock target if there is one (snapSpeed), otherwise the gaze position
    ///   · ShipTargeting uses the gaze direction as the aiming reference (auto-locks enemies around the gaze without a right click)
    /// Without a signal for signalTimeout, it stays inactive even with the button held (HUD "HMD NO SIGNAL").
    /// VR headset gaze: with xrGaze = EyeTracking, reads OpenXR Eye Gaze Interaction (&lt;EyeGaze&gt;/pose) through the same path (FeedDirection)
    ///   (enable the Eye Gaze Interaction Profile in the OpenXR settings). HeadForward = head forward as gaze (headsets without eye tracking).
    ///   → lock decisions · aim circle · lock sounds behave exactly like with the desktop eye tracker.
    ///
    /// VR head aiming (vrHeadAim, on by default): with a headset, the head forward is used as gaze instead of the eyes, and
    ///   when the head leaves the central round UI (roll ring, autoAimEnterDeg 12.4° from the nose) gaze aiming starts automatically without a button (Y reticle · auto-lock nearby enemies);
    ///   coming back inside (with autoHysteresisDeg margin) ends it → normal nose lock.
    /// </summary>
    public sealed class GazeTracker : MonoBehaviour
    {
        public bool receive = true;
        public int listenPort = 4242;
        public float followSpeed = 25f;
        public float snapSpeed = 30f;
        public float signalTimeout = 0.5f;

        public enum XrGazeMode { Off, EyeTracking, HeadForward }
        [Tooltip("VR headset gaze input (ignored without a headset)")]
        public XrGazeMode xrGaze = XrGazeMode.EyeTracking;
        [Tooltip("Read the real headset (head direction · eyes). Off in tests — only gaze fed via Feed() is used even if a headset is connected")]
        public bool readXrDevices = true;

        [Header("VR head aiming")]
        [Tooltip("In VR, use the head direction as gaze, and start gaze aiming automatically without a button when it leaves the central lock zone")]
        public bool vrHeadAim = true;
        [Tooltip("Auto start angle (° from the nose) — default = central round UI (roll ring) radius 12.4°. 0 = ShipTargeting.lockConeDeg")]
        public float autoAimEnterDeg = 12.4f;
        [Tooltip("Must come this much further inside to end when returning (°, avoids flicker at the boundary)")]
        public float autoHysteresisDeg = 3f;

        /// <summary>The head (gaze) left the lock zone and automatic gaze aiming is active.</summary>
        public bool AutoActive { get; private set; }
        /// <summary>Angle at which automatic gaze aiming starts (°).</summary>
        public float AutoEnterAngle => autoAimEnterDeg > 0f ? autoAimEnterDeg : targeting != null ? targeting.lockConeDeg : 23.6f;

        /// <summary>Direction of the last gaze signal (world, regardless of aiming state) — for missile gaze locks.</summary>
        public Vector3 RawDirection => cam != null ? cam.ViewportPointToRay(new Vector3(RawNormalized.x, 1f - RawNormalized.y, 0f)).direction : transform.forward;

        /// <summary>Angle of the last gaze direction away from the nose (°).</summary>
        public float OffAxisDeg { get; private set; }

        /// <summary>Source of the last gaze input: "udp" · "xr-eye" · "xr-head" · "feed".</summary>
        public string Source { get; private set; } = "";

        /// <summary>The button is held.</summary>
        public bool Held { get; private set; }
        /// <summary>Gaze aiming active (button + signal + not suppressed).</summary>
        public bool IsActive { get; private set; }
        /// <summary>The aim circle is snapped to the lock target.</summary>
        public bool IsSnapped { get; private set; }
        /// <summary>Inactive when true (during the missile Alt cursor) — set by ShipTargeting.</summary>
        public bool Suppressed { get; set; }
        /// <summary>Actual gaze (viewport 0~1, bottom is 0 — Unity convention). Center when inactive.</summary>
        public Vector2 GazeViewport { get; private set; } = new Vector2(0.5f, 0.5f);
        /// <summary>Aim circle (viewport 0~1).</summary>
        public Vector2 AimViewport { get; private set; } = new Vector2(0.5f, 0.5f);
        /// <summary>Last received normalized gaze (0~1, top is 0 — eye tracker convention).</summary>
        public Vector2 RawNormalized { get; private set; } = new Vector2(0.5f, 0.5f);
        public bool HasSignal => sincePacket < signalTimeout;

        public event Action<bool> SignalChanged;

        /// <summary>World position the aim circle snaps to (filled by ShipTargeting). null if none.</summary>
        public Func<Vector3?> SnapTarget { get; set; }

        ShipFlight ship;
        Camera cam;
        UdpEndpoint udp;
        float sincePacket = float.PositiveInfinity;
        bool pixelMode, prevSignal;
        Combat.ShipTargeting targeting;
        InputAction eyeRotation, eyeTracked;

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            cam = GetComponentInChildren<Camera>();
        }

        void OnEnable()
        {
            if (xrGaze == XrGazeMode.EyeTracking)
            {
                eyeRotation = new InputAction("EyeGazeRotation", InputActionType.Value, "<EyeGaze>/pose/rotation", expectedControlType: "Quaternion");
                eyeTracked = new InputAction("EyeGazeTracked", InputActionType.Value, "<EyeGaze>/pose/isTracked", expectedControlType: "Button");
                eyeRotation.Enable();
                eyeTracked.Enable();
            }
            if (!receive) return;
            udp = UdpEndpoint.Listen(listenPort);
            UdpEndpoint.Warn("GazeTracker", $"bind 127.0.0.1:{listenPort}", udp);
        }

        void OnDisable()
        {
            udp?.Dispose();
            udp = null;
            eyeRotation?.Dispose();
            eyeTracked?.Dispose();
            eyeRotation = eyeTracked = null;
        }

        /// <summary>
        /// One gaze direction (world). Converted to the camera viewport and sent through the same path as Feed — for VR gaze · tests.
        /// Ignored if behind the camera.
        /// </summary>
        public void FeedDirection(Vector3 worldDir, string source = "feed")
        {
            if (cam == null || worldDir.sqrMagnitude < 1e-8f) return;
            Vector3 vp = cam.WorldToViewportPoint(cam.transform.position + worldDir.normalized * 100f);
            if (vp.z <= 0f) return;
            RawNormalized = new Vector2(Mathf.Clamp01(vp.x), Mathf.Clamp01(1f - vp.y));   // skips the pixel mode check
            sincePacket = 0f;
            Source = source;
            OffAxisDeg = Vector3.Angle(transform.forward, worldDir);   // relative to the ship (cockpit) nose
        }

        void PollXrGaze()
        {
            if (cam == null || !readXrDevices) return;
            if (vrHeadAim && XRSettings.isDeviceActive)
            {
                FeedDirection(cam.transform.forward, "xr-head");   // head forward = gaze
                return;
            }
            if (xrGaze == XrGazeMode.Off) return;
            if (xrGaze == XrGazeMode.EyeTracking)
            {
                if (eyeTracked == null || eyeTracked.activeControl == null || eyeTracked.ReadValue<float>() < 0.5f) return;
                Quaternion q = eyeRotation.ReadValue<Quaternion>();
                if (Mathf.Abs(q.x) + Mathf.Abs(q.y) + Mathf.Abs(q.z) + Mathf.Abs(q.w) < 1e-4f) return;
                // gaze pose is relative to the tracking space (= the camera's parent, the cockpit rig)
                Transform space = cam.transform.parent != null ? cam.transform.parent : transform;
                FeedDirection(space.rotation * (q * Vector3.forward), "xr-eye");
            }
            else if (XRSettings.isDeviceActive) FeedDirection(cam.transform.forward, "xr-head");
        }

        /// <summary>One gaze coordinate (0~1 with top 0, or pixels). For replay · tests · HMD gaze.</summary>
        public void Feed(Vector2 raw)
        {
            if (raw.x > 1.5f || raw.y > 1.5f) pixelMode = true;
            if (pixelMode)
            {
                var d = Display.main;
                raw = new Vector2(raw.x / Mathf.Max(d.systemWidth, 1), raw.y / Mathf.Max(d.systemHeight, 1));
            }
            RawNormalized = new Vector2(Mathf.Clamp01(raw.x), Mathf.Clamp01(raw.y));
            sincePacket = 0f;
            Source = "feed";
        }

        void Update()
        {
            if (udp != null)
            {
                byte[] latest = null;
                foreach (var p in udp.Poll()) if (p.Length == 8) latest = p;   // drop backlog, keep only the latest
                if (latest != null)
                {
                    Feed(new Vector2(BitConverter.ToSingle(latest, 0), BitConverter.ToSingle(latest, 4)));
                    Source = "udp";
                }
            }
            PollXrGaze();
            float dt = Time.deltaTime;
            sincePacket += dt;
            if (HasSignal != prevSignal)
            {
                prevSignal = HasSignal;
                SignalChanged?.Invoke(prevSignal);
            }

            // automatic gaze aiming: when the VR head direction leaves the central lock zone (no button needed)
            if (targeting == null) targeting = GetComponent<Combat.ShipTargeting>();
            float enter = AutoEnterAngle;
            bool head = vrHeadAim && HasSignal && Source == "xr-head";
            AutoActive = head && (AutoActive ? OffAxisDeg > enter - autoHysteresisDeg : OffAxisDeg > enter);
            Held = (ship != null && ship.Command.gazeAim) || AutoActive;
            bool was = IsActive;
            IsActive = Held && HasSignal && !Suppressed;
            Vector2 target = new Vector2(RawNormalized.x, 1f - RawNormalized.y);
            if (IsActive && !was)
            {
                // first frame: start right at the gaze position instead of sliding in from the center (so nothing wrong is grabbed on the way)
                GazeViewport = target;
                AimViewport = target;
            }
            if (IsActive)
            {
                GazeViewport = Vector2.Lerp(GazeViewport, target, Mathf.Min(dt * followSpeed, 1f));
                Vector3? snap = SnapTarget?.Invoke();
                IsSnapped = false;
                if (snap.HasValue && cam != null)
                {
                    Vector3 vp = cam.WorldToViewportPoint(snap.Value);
                    if (vp.z > 0f)
                    {
                        IsSnapped = true;
                        AimViewport = Vector2.Lerp(AimViewport, new Vector2(vp.x, vp.y), Mathf.Min(dt * snapSpeed, 1f));
                    }
                }
                if (!IsSnapped) AimViewport = Vector2.Lerp(AimViewport, GazeViewport, Mathf.Min(dt * snapSpeed, 1f));
            }
            else
            {
                GazeViewport = AimViewport = new Vector2(0.5f, 0.5f);
                IsSnapped = false;
            }
        }

        /// <summary>Actual gaze direction (world).</summary>
        public Vector3 GazeDirection => cam != null ? cam.ViewportPointToRay(new Vector3(GazeViewport.x, GazeViewport.y, 0f)).direction : transform.forward;

        /// <summary>Aim circle direction (world).</summary>
        public Vector3 AimDirection => cam != null ? cam.ViewportPointToRay(new Vector3(AimViewport.x, AimViewport.y, 0f)).direction : transform.forward;

        public Vector3 Origin => cam != null ? cam.transform.position : transform.position;
    }
}
