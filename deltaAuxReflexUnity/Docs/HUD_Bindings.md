# HUD data bindings per element — Godot → Unity all-around display cockpit

Based on an analysis of the Godot `delta-aux-reflex/hud/` scripts (hud.gd · hud_center.gd · target_markers.gd · aim_hex.gd · gaze_reticle.gd · hud_map.gd · hud_wave.gd)
and `_build_*_text` in `player.gd`. In Unity, `TacticalHud` uses the same drawing code and renders into one of these layouts:

- **Collimated**: a single 50 m collimated HUD, same as Godot
- **Cockpit**: uses `CockpitDisplay`. All UI appears only on the 360° all-around monitor (3 instrument windows + AR layer)

Abbreviations in the layout column:

| Abbr. | Location |
|---|---|
| C | Central HUD at the front of the monitor (true angles 1:1, together with the AR front face) |
| L | Left panel (−22°, scene-edited panel or runtime window) |
| R | Right panel (+22°, scene-edited panel or runtime window) |
| AR | Monitor AR layer. Textures of a hull-fixed cube's 6 faces sampled by direction → true direction on the monitor |
| MON | Panoramic monitor shader |

## 1. Elements that existed in Godot

| Element | Godot source | Data (Unity binding) | Layout |
|---|---|---|---|
| Curved pitch tape with hex pointer | hud_center `_draw_pitch_tape` ← `hud.update_attitude` | In the scene HUD, **the monitor shader draws 2 tapes in the same style** (31.7° left/right of the nose): bands wrapping the sphere (do not converge at the poles) — spine + inner ticks (2° · 10°) + numbers every 10°, continuing over the head to the back (shown as 180 - θ), always truly vertical + current pitch diamond pointer (not hidden by the main panel) | MON |
| Double heading rail | hud_center `_draw_heading_rail` | In the scene HUD, **the monitor shader draws 1 rail in the same style**: double line + 5° ticks slanted toward the nose + numbers every 10° (N E S W), always locked to the true horizon, outside the left/right pitch bands (starting at the bands toward the sides/back; the front between the bands stays empty) | MON |
| Roll ring (green horizontal ticks) | hud_center `_draw_ring` | `right.y`, `up.y` → roll | C |
| Top pentagon and honeycomb hexagons | hud_center `_draw_top_side` · `_draw_top_center` | Decorative, no data | C |
| Crosshair: altitude · speed · MAX | hud_center `_draw_crosshair` ← `set_crosshair_status` | `ShipFlight.Speed`, `EffectiveSpeedLimit`. Altitude shows `----` (no terrain) | C |
| Crosshair: 6 missile slots | `_draw_missile_slots` | `ShipWeapons.MissileSlotStates()` | C |
| Crosshair: Vulcan heat · overheat gauge | `_draw_vgauge` | `GunHeat`, `GunOverheatLeft` | C |
| Crosshair: rifle ammo · reload gauge | `_draw_vgauge` | `RifleAmmo`, `RifleReloadLeft` | C |
| Crosshair: AI status line (OFF/AUTO/ASSIST/EVADE) | `_ai_color` | `TacticalAssistBridge.aiEnabled` · `IsEvading` · `EffectiveAuthority`, `ShipFlight.IsAiBoosting` | C |
| SYS text | player `_build_crosshair_status` | `ShipTargeting` (lock-on · scan · missile lock · gaze), `TargetPriority`, `AiOverrideStatus.Text` | C |
| 4 warning arrows | hud_center `_draw_warning_arrow` ← `set_threat` | Threat direction: IRST-tracked and within threatRange, or a missile targeting me | AR — nose ring + true-bearing arrows |
| Enemy ▽ (in/out of range · engaged · locked · distance) | target_markers `_draw_enemy` | `Targetable.All`, `IsIrstTracked`, `LockRange`, `EnemyBot.Engaged` | AR |
| Enemy missile △ (red blinking if inbound to me) | target_markers `_draw_missile` | `HomingMissile.target` | AR |
| Missile lock brackets and M numbers | `_draw_missile_lock` | `ShipTargeting.MissileLocks` | AR |
| AI priority P1 · P2 | target_markers | `TargetPriority.RankOf` | AR |
| Aim X (search · lead · missile lock) | aim_hex · gaze_reticle `draw_x` | `LockHeld`, `LockTarget`, `HasLead` · `LeadPoint` | AR |
| Gaze Y reticle (HMD · HMD LOCK) | gaze_reticle | `GazeTracker.AimDirection` · `GazeDirection` · `IsSnapped` | AR |
| Round 3D map | hud_map ← `update_map_contacts` · `set_map_range` | Body-relative positions of IRST contacts, `irstRange` | R |
| BRAINWAVE (state · waveform · VAD) | hud.gd `update_brainwave` · `_vad` + hud_wave | `ShipFlight.Bio`, `bioVad` | L |
| MAIN CONSOLE (3 status lines and log) | player `_build_status_text`, `update_console_log` | `PlayerHull.Hull`, speed, Bio, boost, FBW, contacts, NIL RTT, `CombatLog` | L |
| WEAPON SYSTEM | player `_build_weapon_text` | The 4 `ShipWeapons` and the sword, lock state, missile lock count | R |
| Missile warning text | hud.gd `set_missile_warning` | `ShipTargeting.IncomingCount()` | C |
| Hit flash | hud.gd `flash_damage` | `PlayerHull.Damaged` | Collimated: full-screen red overlay; Cockpit: MON `_Hit` · `_Glitch` |
| Terrain warning (PULL UP) | hud.gd `set_terrain_warning` | Not shown yet because there is no terrain. Only the warning sound hook (`CockpitAudio.PullUpProvider`) exists | On the new map |

## 2. Elements in the request that the Godot HUD did not have

These were newly built from existing data. The table maps the requested names to the actual data.

| Requested name | Actual implementation | Data | Layout |
|---|---|---|---|
| LAYA AI override authority | **AI OVERRIDE AUTHORITY**. The name "LAYA" does not appear in code | `TacticalAssistBridge.EffectiveAuthority` · `maxAuthority` cap tick, `AiState()`, `OverrideLayers` L1 EEG · L2 LATCH · L3 SOFT · L4 FREEZE | L |
| 4-channel EEG state gauge | **EEG 4CH**: PANIC · RELAX · LOAD · READY | passive BCI UDP 5007 → `BCIStateReceiver.Panic` · `Relax` · `Load`, `OverrideLayers.EegReadiness()`, link and calibration status | L |
| Left thrust | **THRUST**: THR · SPD · BOOST | `FlyByWire.LastOutput.force_body` / (`thrustForce` × `mainThrustRatio`), `Speed` / `EffectiveSpeedLimit`, boost, Bio multiplier | L |
| RWR warning | **RWR**: up is the nose, closer toward the center. M = missile targeting me, B · L = bot · launcher, ◇ = detecting me (engaged) | `Targetable.All`, `HomingMissile.target`, `EnemyBot.Engaged`, IRST | R |
| Tunnel vision gauge and effect | **TUNNEL · G** gauge, monitor `_Tunnel` (peripheral blackout · UI dims too) | `CockpitDisplay.Tunnel` = max(panic × 0.85, normalized G) with rise/recovery smoothing. Panic is EEG panic while EEG is received, otherwise Bio-FSM. G is the rate of speed change | C · MON |

## 3. Panoramic monitor shader parameters (`DeltaAux/PanoramicMonitor`)

| Parameter | When | Source |
|---|---|---|
| `_Columns` · `_ColumnOffsetDeg` · `_BandDeg` | Always. The middle band (±`_BandDeg`) is `_Columns` tall rectangular panels (edges = thin light lines). Above/below the band is a seamless dome | Material |
| `_GaugeOn` · `_GaugeColor` · `_GaugeLineDeg` · `_LabelDeg` · `_LabelOpacity` · `_RailOpacity` · `_RailHalfDeg` · `_HatchDeg` · `_RailGapDeg` · `_TapeOpacity` · `_TapeOffsetDeg` · `_PointerDeg` · `_HideOnMainPanel` | Always. White; no heading rail inside the front main panel. Draws the existing HUD-style heading rail (1, 360°) and pitch tapes (2, -90..+90) in the monitor's world direction (`UNITY_MATRIX_M`), locked to true horizontal/vertical regardless of hull attitude | Material |
| `_SeamDeg` · `_SeamOpacity` · `_SeamColor` | Always — thin, slightly floating light lines at panel edges (no screen effect · no dark bezel) | Material |
| `_HudBrightness` (global) | Brightness of all UI on the monitor (night default 0.5) | `PanoramicMonitor.uiBrightness` |
| `_Tunnel` | Panic · high G | `CockpitDisplay.Tunnel` |
| `_Hit` | On hit, a red ring spreads from the nose toward the rear with a brief flash. Also once when entering panic | `PlayerHull.Damaged` → `PanoramicMonitor.Hit()` |
| `_Glitch` | At the moment of a hit, and during sustained panic (0.22 × panic) | The larger of `PanoramicMonitor.glitch` and `HitGlitch` |
| `_WarnWave` | A warning border ripple spreading outward at the periphery during panic (≥ 0.6) | `CockpitDisplay` |

## 4. Gaze input

`GazeTracker` has three input sources, all feeding the same decision path. Gaze lock-on, aim circle snapping, the lock sound (`lock`) and the gaze candidate sound (`gaze_tick`) behave the same regardless of source.

1. Desktop eye tracker (UDP 4242)
2. OpenXR Eye Gaze: `xrGaze = EyeTracking`. Enable the Eye Gaze Interaction Profile in the OpenXR settings.
3. Head forward: `xrGaze = HeadForward`

It still only works while the gaze aim button is held (pilot first).

## 5. Threat data (`ThreatManager`) — for RWR · warnings · FBW

Currently the RWR window and missile warnings still read the `Targetable` list directly (new missiles are `MissileBase`, so they show up as before).
To switch the RWR/HUD to sensor-based data, read the player's `ThreatManager.Threats` (sorted by Urgency, highest first).

| Display | Value |
|---|---|
| RWR symbol position | `ThreatInfo.Direction` (local: +X right, +Z forward) · `Distance` |
| RWR symbol type | `Category` — RadarLock (lock-on) · ARH_Missile · IR_Missile · SAM_Heavy · CIWS_Fire |
| Detection path | `DetectedBy` — Rwr (radar emission) / Maws (motor plume) / Truth (ignore-sensors option) |
| SPIKE warning | `ThreatManager.IsSpiked` |
| Missile warning · time left | `MissileInbound`, `TryGetSoonestMissile(out t)` → `t.TimeToImpact` |
| Motor burning / gliding | `IsMotorBurning` |
| Pitbull · command guided | `IsActiveTerminal` |
| Recommended evasion arrow | `RecommendedManeuver` · `RecommendedEvasion` (local unit vector) · `RecommendTerrainDescent` |
| Remaining chaff · flares | `CountermeasureDispenser.chaff` · `.flares` |
