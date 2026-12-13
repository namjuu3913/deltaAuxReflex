using System.Collections.Generic;
using DeltaAux.Input;
using UnityEngine;

namespace DeltaAux.Combat
{
    /// <summary>
    /// 전투 상태 임시 표시 (데스크톱 창 전용 — 본 HUD는 VR 월드 공간 HUD로 새로 만든다).
    ///   적 마커: 레이더(IRST)에 보이는 적 [ ] + 지정명 · 거리, 락온 대상 빨간 ◇ + 리드 점, 미사일 락온 X,
    ///            나를 쫓는 미사일 !
    ///   아래: 무기 상태 · 선체 · 미사일 경보 · 전술 로그 (최근 8줄)
    /// Tab(디버그 토글)으로 숨김.
    /// </summary>
    public sealed class CombatDebugHUD : MonoBehaviour
    {
        public bool visible = true;
        public int logLines = 8;

        ShipWeapons weapons;
        ShipTargeting targeting;
        PlayerHull hull;
        PilotInput input;
        Camera cam;
        readonly Queue<string> log = new Queue<string>();
        GUIStyle label, center, warn;

        void Awake()
        {
            weapons = GetComponent<ShipWeapons>();
            targeting = GetComponent<ShipTargeting>();
            hull = GetComponent<PlayerHull>();
            input = GetComponent<PilotInput>();
            CombatLog.Message += OnLog;
        }

        void OnDestroy() => CombatLog.Message -= OnLog;

        void OnLog(string s)
        {
            log.Enqueue($"<color=#999999>{Time.time,6:0.0}</color>  {s}");
            while (log.Count > logLines) log.Dequeue();
        }

        void Update()
        {
            if (input != null && input.Current.toggleDebug) visible = !visible;
            if (cam == null) cam = targeting != null && targeting.viewCamera != null ? targeting.viewCamera : Camera.main;
        }

        void OnGUI()
        {
            if (!visible || weapons == null) return;
            label ??= new GUIStyle(GUI.skin.label) { fontSize = 13, richText = true };
            center ??= new GUIStyle(label) { alignment = TextAnchor.MiddleCenter };
            warn ??= new GUIStyle(label) { fontSize = 22, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };

            DrawMarkers();

            // 무기 · 선체 (아래 가운데)
            float w = 520f, x = (Screen.width - w) * 0.5f, y = Screen.height - 74f;
            GUI.Label(new Rect(x, y, w, 20), WeaponLine(), center);
            if (hull != null)
                GUI.Label(new Rect(x, y + 20, w, 20), $"HULL {hull.Hull:0}/{hull.maxHull:0}", center);
            if (targeting != null)
            {
                string sys = targeting.LockTarget != null ? "<color=#ff4444>SYS: TARGET LOCKED</color>"
                    : targeting.LockHeld ? "SYS: SCANNING" : "SYS: STANDBY";
                if (targeting.CursorModeActive) sys = "<color=#ffcc44>MSL CURSOR — 적 클릭 = 락온, 빈 곳 = 일제 발사</color>";
                GUI.Label(new Rect(x, y + 40, w, 20), sys, center);
                int inc = targeting.IncomingCount();
                if (inc > 0 && Time.time % 0.5f < 0.3f)
                    GUI.Label(new Rect(0, Screen.height * 0.22f, Screen.width, 30), $"<color=#ff3322>MISSILE x{inc}</color>", warn);
            }

            // 전술 로그 (왼쪽 아래)
            float ly = Screen.height - 20f * (log.Count + 1) - 10f;
            foreach (var line in log)
            {
                GUI.Label(new Rect(12, ly, 700, 20), line, label);
                ly += 20f;
            }
        }

        string WeaponLine()
        {
            var wp = weapons;
            string s = wp.Current switch
            {
                Weapon.Gun => wp.GunOverheatLeft > 0f ? $"<color=#ff5533>OVERHEAT {wp.GunOverheatLeft:0.0}s</color>" : $"HEAT {wp.GunHeat * 100f:0}%",
                Weapon.Rifle => wp.RifleReloadLeft > 0f ? $"<color=#ffaa33>RELOAD {wp.RifleReloadLeft:0.0}s</color>" : $"{wp.RifleAmmo}/{wp.rifleMagazineSize}",
                Weapon.Cannon => wp.CannonReloadLeft > 0f ? $"<color=#ffaa33>LOADING {wp.CannonReloadLeft:0.0}s</color>" : "READY",
                _ => $"{wp.MissilesLeft}/{wp.missileTotal}  slots {SlotBar(wp.MissileSlotStates())}  locks {targeting?.MissileLocks.Count ?? 0}",
            };
            string mode = wp.IsFireMode ? "" : "  <color=#77ddff>[SWORD]</color>";
            return $"<b>{(int)wp.Current + 1} {wp.WeaponName}</b>  {s}{mode}";
        }

        static string SlotBar(float[] st)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var v in st) sb.Append(v >= 1f ? "■" : v < 0f ? "·" : "□");
            return sb.ToString();
        }

        void DrawMarkers()
        {
            if (cam == null || targeting == null) return;
            foreach (var t in Targetable.All)
            {
                if (t.faction != Faction.Enemy || !t.IsAlive) continue;
                if (!ScreenPos(t.Position, out var p)) continue;
                float d = Vector3.Distance(transform.position, t.Position);
                bool locked = t == targeting.LockTarget;
                bool msl = Contains(targeting.MissileLocks, t);
                if (t.IsMissile)
                {
                    if (t.Missile.target != null && t.Missile.target.transform == transform)
                        GUI.Label(new Rect(p.x - 30, p.y - 10, 60, 20), $"<color=#ff3322><b>! {d:0}</b></color>", center);
                    if (locked) Box(p, 14f, "<color=#ff4444>◇</color>");
                    continue;
                }
                if (!targeting.IsIrstTracked(t) && !locked && !msl) continue;
                string col = locked ? "#ff4444" : "#ffcc44";
                Box(p, locked ? 18f : 12f, $"<color={col}>{(locked ? "◇" : "[ ]")}</color>");
                GUI.Label(new Rect(p.x + 14, p.y - 18, 160, 18), $"<color={col}>{t.Designation} {d:0}m</color>", label);
                if (msl) GUI.Label(new Rect(p.x - 12, p.y - 12, 24, 24), "<color=#ff4444><b>X</b></color>", center);
            }
            if (targeting.HasLead && ScreenPos(targeting.LeadPoint, out var lp))
                GUI.Label(new Rect(lp.x - 8, lp.y - 8, 16, 16), "<color=#ff4444>●</color>", center);
        }

        void Box(Vector2 p, float half, string glyph)
        {
            var st = new GUIStyle(center) { fontSize = Mathf.RoundToInt(half * 2f) };
            GUI.Label(new Rect(p.x - half * 2, p.y - half * 2, half * 4, half * 4), glyph, st);
        }

        bool ScreenPos(Vector3 world, out Vector2 p)
        {
            Vector3 s = cam.WorldToScreenPoint(world);
            p = new Vector2(s.x, Screen.height - s.y);
            return s.z > 0f;
        }

        static bool Contains(IReadOnlyList<Targetable> list, Targetable t)
        {
            for (int i = 0; i < list.Count; i++) if (list[i] == t) return true;
            return false;
        }
    }
}
