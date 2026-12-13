using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using DeltaAux.Combat;
using DeltaAux.Flight;
using UnityEngine;
using UnityEngine.Networking;

namespace DeltaAux.AI
{
    /// <summary>Record of one LLM request (session log ai_llm).</summary>
    public sealed class LlmExchange
    {
        public string prompt, response, status;
        public float ms;
    }

    /// <summary>Threat type of a priority candidate (LOCAL score · LLM/NIL text).</summary>
    public enum ThreatType
    {
        /// <summary>Small unarmed drone (EnemyBot).</summary>
        Drone,
        /// <summary>Missile-launching craft (EnemyLauncher).</summary>
        Launcher,
        /// <summary>Large SAM site (SamSite).</summary>
        Sam,
        /// <summary>Self-propelled AA gun (SpaagSite) — radar/optical twin cannon, 2 km.</summary>
        Spaag,
        /// <summary>Man-portable infrared SAM gunner (ManpadsSite) — no warning before launch, 3 km.</summary>
        Manpads,
        /// <summary>Enemy missile targeting me.</summary>
        Missile,
    }

    /// <summary>
    /// AI target priority — "who do I need to hit first right now?" (mouse back button / T / right-hand stick button 4 / VR B)
    /// (Godot fbw/target_priority.gd).
    ///
    /// Candidates: enemy craft visible on radar (IRST) (E1, E2 …) + enemy missiles targeting me (M1, M2 …)
    /// Decision order (falls through when a stage fails):
    ///   1. LLM — OpenAI-compatible chat completions with an enforced JSON schema. Sees pilot state + enemy craft + enemy missiles at once and returns
    ///            order (most urgent first) · missiles (enemy craft to commit our guided missiles to, up to the available slots, may be 0) · why
    ///   2. NIL — OpenDecider "priority" set, scores each enemy craft (enemy missiles use the LOCAL score)
    ///   3. LOCAL — game rule score
    /// With missiles armed, locks automatically according to the result (when the response arrives, or when switching with button 4 during display).
    /// LLM endpoint comes from .env (LLM_BASE_URL) or ai_endpoints.json (both git-ignored).
    /// </summary>
    public sealed class TargetPriority : MonoBehaviour
    {
        [Tooltip("Max enemy craft per query (nearest first)")]
        public int maxTargets = 8;
        [Tooltip("Max enemy missiles per query (soonest impact first)")]
        public int maxMissileThreats = 4;
        [Tooltip("NIL response wait limit (s). After that, rank with what has arrived")]
        public float timeout = 0.8f;
        [Tooltip("How long the ranking stays displayed (s, P1 P2 … on markers)")]
        public float showTime = 8f;

        [Header("LLM")]
        public bool llmEnabled = true;
        [Tooltip("Fall through to NIL if there is no answer within this time (s)")]
        public float llmTimeout = 1.5f;
        public int llmMaxTokens = 160;
        [TextArea] public string llmMission = "Survive and destroy the enemy missile launchers.";

        const string LlmSystem = "You are the tactical targeting officer of a single-seat space fighter. " +
            "Decide what the pilot must hit FIRST right now. Targets are enemy ships (E#) and enemy homing missiles flying at us (M#). " +
            "An incoming missile close to impact can be shot down with guns or dodged; a launcher keeps firing until it is destroyed. " +
            "Consider the pilot's ship state (hull, stress, weapons). Our homing missiles can only be fired at ships (E#); one kills any ship. " +
            "Do not waste homing missiles on harmless targets when stock is low. " +
            "Ground air defenses: a SAM site fires long-range radar missiles; a SPAAG is a radar/optical twin-gun that is deadly inside 2 km; " +
            "a MANPADS team fires short-range heat-seeking missiles inside 3 km and gives no warning before launch. " +
            "Answer only JSON: 'order' = every target id, most urgent first; 'missiles' = ship ids to lock our homing missiles on " +
            "(at most the ready launch slots, may be empty); 'why' = one short sentence.";

        /// <summary>(candidate count, "llm" / "nil" / "local")</summary>
        public event Action<int, string> PriorityRequested;
        /// <summary>(ranking, scores, source "LLM" / "NIL" / "NIL+LOCAL" / "LOCAL" / "NONE")</summary>
        public event Action<List<Targetable>, List<float>, string> PriorityReady;
        public event Action<LlmExchange> LlmExchanged;
        /// <summary>Automatic missile lock from the AI result (lock count, source).</summary>
        public event Action<int, string> MissileLocksApplied;

        public List<Targetable> Ranking { get; private set; } = new List<Targetable>();
        public List<float> Scores { get; private set; } = new List<float>();
        public string Source { get; private set; } = "";
        public List<Targetable> MissilePick { get; private set; } = new List<Targetable>();
        public string Reason { get; private set; } = "";
        public bool Pending { get; private set; }
        public bool IsShowing => showLeft > 0f && Ranking.Count > 0;

        ShipFlight ship;
        ShipTargeting targeting;
        ShipWeapons weapons;
        PlayerHull hull;
        Targetable self;
        FbwModeController modes;
        NilLink link;
        BCIStateReceiver eeg;
        List<Targetable> cands = new List<Targetable>(), threats = new List<Targetable>();
        string stage = "";
        readonly Dictionary<uint, Targetable> req = new Dictionary<uint, Targetable>();
        readonly Dictionary<Targetable, float> nilScores = new Dictionary<Targetable, float>();
        readonly Dictionary<string, Targetable> llmIds = new Dictionary<string, Targetable>();
        float waitLeft, showLeft, llmT0;
        string llmPrompt = "";
        UnityWebRequest http;

        void Awake()
        {
            ship = GetComponent<ShipFlight>();
            targeting = GetComponent<ShipTargeting>();
            weapons = GetComponent<ShipWeapons>();
            hull = GetComponent<PlayerHull>();
            self = GetComponent<Targetable>();
            modes = GetComponent<FbwModeController>();
            link = GetComponent<NilLink>();
            eeg = GetComponent<BCIStateReceiver>();
            if (link != null)
            {
                link.CommandReceived += OnCmd;
                link.CommandFailed += OnFail;
            }
            if (weapons != null) weapons.WeaponChanged += OnWeaponChanged;
            AIEndpoints.Load();
        }

        void Update()
        {
            if (ship.Command.aiPriority) Request();
            showLeft = Mathf.Max(showLeft - Time.deltaTime, 0f);
            if (!Pending) return;
            waitLeft -= Time.deltaTime;
            if (waitLeft > 0f) return;
            if (stage == "llm") LlmFailed("timeout", "");
            else Finish();
        }

        /// <summary>Priority request. false if there are no candidates or a request is already pending.</summary>
        public bool Request()
        {
            if (Pending || ship.controlsSuspended) return false;
            cands = VisibleEnemies();
            threats = IncomingMissiles();
            req.Clear();
            nilScores.Clear();
            MissilePick = new List<Targetable>();
            Reason = "";
            if (cands.Count == 0 && threats.Count == 0)
            {
                Ranking = new List<Targetable>();
                Scores = new List<float>();
                Source = "NONE";
                CombatLog.Post("<color=#ffcc44>AI PRIORITY: NO CONTACTS</color>");
                PriorityReady?.Invoke(Ranking, Scores, Source);
                return false;
            }
            Pending = true;
            if (llmEnabled && LlmAllowed && !string.IsNullOrEmpty(AIEndpoints.LlmUrl)) SendLlm();
            else StartNil();
            return true;
        }

        bool Gated => modes != null && modes.isActiveAndEnabled;
        /// <summary>The AI layer allows the LLM (L2 · L3, not Barebone). Allowed if there is no FBW mode controller.</summary>
        public bool LlmAllowed => !Gated || modes.AllowsLlm;
        /// <summary>The AI layer allows the NIL priority stage (L3 only — L1 · L2 PANIC only query evasion). Allowed if there is no controller.</summary>
        public bool NilAllowed => !Gated || (modes.AiSystemsEnabled && modes.EffectiveLayer.UsesNil());

        public int RankOf(Targetable t) => showLeft > 0f && t != null ? Ranking.IndexOf(t) : -1;

        List<Targetable> VisibleEnemies()
        {
            var list = new List<Targetable>();
            if (targeting != null) foreach (var t in targeting.IrstTracked) if (t.IsAlive) list.Add(t);
            list.Sort((a, b) => Dist(a).CompareTo(Dist(b)));
            if (list.Count > maxTargets) list.RemoveRange(maxTargets, list.Count - maxTargets);
            return list;
        }

        List<Targetable> IncomingMissiles()
        {
            var list = new List<Targetable>();
            foreach (var t in Targetable.All)
                if (t.IsMissile && t.faction == Faction.Enemy && t.IsAlive && t.Missile.target != null && t.Missile.target.transform == transform)
                    list.Add(t);
            list.Sort((a, b) => TimeToImpact(a).CompareTo(TimeToImpact(b)));
            if (list.Count > maxMissileThreats) list.RemoveRange(maxMissileThreats, list.Count - maxMissileThreats);
            return list;
        }

        // ─── 1. LLM ───
        void SendLlm()
        {
            stage = "llm";
            waitLeft = llmTimeout;
            llmIds.Clear();
            var lines = new List<string>();
            var shipIds = new List<object>();
            for (int i = 0; i < cands.Count; i++)
            {
                string id = $"E{i + 1}";
                llmIds[id] = cands[i];
                shipIds.Add(id);
                lines.Add($"{id} {cands[i].Designation}: {Describe(cands[i])}");
            }
            for (int i = 0; i < threats.Count; i++)
            {
                string id = $"M{i + 1}";
                llmIds[id] = threats[i];
                lines.Add($"{id} {threats[i].Designation}: {DescribeMissile(threats[i])}");
            }
            llmPrompt = $"{DescribeSelf()}\nMission: {llmMission}\nTargets:\n{string.Join("\n", lines)}";
            var allIds = new List<object>(llmIds.Keys);
            var shipItems = shipIds.Count > 0
                ? new Dictionary<string, object> { ["type"] = "string", ["enum"] = shipIds }
                : new Dictionary<string, object> { ["type"] = "string" };
            var schema = new Dictionary<string, object>
            {
                ["type"] = "object",
                ["properties"] = new Dictionary<string, object>
                {
                    ["order"] = new Dictionary<string, object> { ["type"] = "array", ["items"] = new Dictionary<string, object> { ["type"] = "string", ["enum"] = allIds } },
                    ["missiles"] = new Dictionary<string, object> { ["type"] = "array", ["items"] = shipItems, ["maxItems"] = shipIds.Count > 0 ? ReadySlots : 0 },
                    ["why"] = new Dictionary<string, object> { ["type"] = "string", ["maxLength"] = 100 },
                },
                ["required"] = new List<object> { "order", "missiles", "why" },
            };
            var body = new Dictionary<string, object>
            {
                ["model"] = AIEndpoints.LlmModel,
                ["messages"] = new List<object>
                {
                    new Dictionary<string, object> { ["role"] = "system", ["content"] = LlmSystem },
                    new Dictionary<string, object> { ["role"] = "user", ["content"] = llmPrompt },
                },
                ["temperature"] = 0,
                ["max_tokens"] = llmMaxTokens,
                ["chat_template_kwargs"] = new Dictionary<string, object> { ["enable_thinking"] = false },
                ["response_format"] = new Dictionary<string, object>
                {
                    ["type"] = "json_schema",
                    ["json_schema"] = new Dictionary<string, object> { ["name"] = "priority", ["schema"] = schema },
                },
            };
            llmT0 = Time.realtimeSinceStartup;
            PriorityRequested?.Invoke(cands.Count + threats.Count, "llm");
            StartCoroutine(PostLlm(MiniJson.Serialize(body)));
        }

        IEnumerator PostLlm(string json)
        {
            var r = new UnityWebRequest(AIEndpoints.LlmUrl, "POST")
            {
                uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json)),
                downloadHandler = new DownloadHandlerBuffer(),
                timeout = Mathf.CeilToInt(llmTimeout + 1f),
            };
            r.SetRequestHeader("Content-Type", "application/json");
            var auth = AIEndpoints.AuthorizationHeader;
            if (auth != null) r.SetRequestHeader("Authorization", auth);
            http = r;
            yield return r.SendWebRequest();
            if (http != r)   // a late answer after already timing out to NIL
            {
                r.Dispose();
                yield break;
            }
            http = null;
            string text = r.downloadHandler != null ? r.downloadHandler.text : "";
            if (r.result != UnityWebRequest.Result.Success || r.responseCode != 200)
            {
                LlmFailed($"http {r.result} code {r.responseCode} {r.error}", Left(text, 200));
                r.Dispose();
                yield break;
            }
            r.Dispose();
            OnLlmText(text);
        }

        void OnLlmText(string text)
        {
            string content = "";
            var choices = MiniJson.ParseObject(text).Arr("choices");
            if (choices != null && choices.Count > 0)
                content = (choices[0] as Dictionary<string, object>).Obj("message").Str("content");
            var ans = MiniJson.ParseObject(content);
            var orderIds = ans.Arr("order");
            if (orderIds == null)
            {
                LlmFailed("bad json", content);
                return;
            }
            // ranking: in LLM order, missing candidates appended by LOCAL score
            var order = new List<Targetable>();
            foreach (var id in orderIds)
                if (llmIds.TryGetValue(Convert.ToString(id), out var n) && Targetable.Valid(n) && !order.Contains(n)) order.Add(n);
            var rest = new List<Targetable>();
            foreach (var n in Concat()) if (Targetable.Valid(n) && !order.Contains(n)) rest.Add(n);
            rest.Sort((a, b) => ScoreLocal(b).CompareTo(ScoreLocal(a)));
            order.AddRange(rest);
            if (order.Count == 0)
            {
                LlmFailed("empty order", content);
                return;
            }
            var pick = new List<Targetable>();
            foreach (var id in ans.Arr("missiles") ?? new List<object>())
                if (llmIds.TryGetValue(Convert.ToString(id), out var n) && Targetable.Valid(n) && n.IsEnemyShip && !pick.Contains(n)) pick.Add(n);
            int slots = ReadySlots;
            if (pick.Count > slots) pick.RemoveRange(slots, pick.Count - slots);
            MissilePick = pick;
            Reason = ans.Str("why");
            foreach (var kv in llmIds)   // E2 → the name shown on the HUD, e.g. LNC-422
                if (Targetable.Valid(kv.Value)) Reason = Reason.Replace(kv.Key, kv.Value.Designation);
            LlmExchanged?.Invoke(new LlmExchange { prompt = llmPrompt, response = content, ms = (Time.realtimeSinceStartup - llmT0) * 1000f, status = "ok" });
            Ranking = order;
            Scores = new List<float>();
            for (int i = 0; i < order.Count; i++) Scores.Add(1f - (float)i / order.Count);   // the LLM only gives an order → scores for display
            Done("LLM");
        }

        void LlmFailed(string why, string response)
        {
            if (http != null)
            {
                http.Abort();
                http = null;
            }
            LlmExchanged?.Invoke(new LlmExchange { prompt = llmPrompt, response = response, ms = (Time.realtimeSinceStartup - llmT0) * 1000f, status = "fail: " + why });
            StartNil();
        }

        // ─── 2. NIL (enemy craft only) → 3. LOCAL ───
        void StartNil()
        {
            stage = "nil";
            req.Clear();
            if (NilAllowed && link != null && link.HasSet("priority"))
                foreach (var e in cands)
                {
                    uint id = link.SendCommand(Describe(e), null, "priority");
                    if (id != 0) req[id] = e;
                }
            PriorityRequested?.Invoke(cands.Count + threats.Count, req.Count > 0 ? "nil" : "local");
            waitLeft = timeout;
            if (req.Count == 0) Finish();
        }

        void OnCmd(NilCommand cmd)
        {
            if (cmd.set != "priority" || !req.TryGetValue(cmd.id, out var e)) return;
            req.Remove(cmd.id);
            if (Targetable.Valid(e)) nilScores[e] = 0.5f * cmd.Value("attack_first.prob") + 0.5f * cmd.Value("threat.value");
            if (Pending && stage == "nil" && req.Count == 0) Finish();
        }

        void OnFail(uint id, string reason)
        {
            if (!req.Remove(id)) return;
            if (Pending && stage == "nil" && req.Count == 0) Finish();
        }

        void Finish()
        {
            req.Clear();
            var rows = new List<(float s, Targetable t)>();
            bool anyNil = false;
            int nilCount = 0;
            foreach (var e in Concat())
            {
                if (!Targetable.Valid(e)) continue;
                if (nilScores.TryGetValue(e, out float s)) { anyNil = true; nilCount++; }
                else s = ScoreLocal(e);
                rows.Add((s, e));
            }
            rows.Sort((a, b) => b.s.CompareTo(a.s));
            Ranking = new List<Targetable>();
            Scores = new List<float>();
            foreach (var r in rows) { Ranking.Add(r.t); Scores.Add(r.s); }
            Done(anyNil ? (nilCount == rows.Count ? "NIL" : "NIL+LOCAL") : "LOCAL");
        }

        void Done(string src)
        {
            Pending = false;
            stage = "";
            Source = src;
            showLeft = showTime;
            Log();
            if (weapons != null && weapons.Current == Weapon.Missile) ApplyMissileLocks();
            PriorityReady?.Invoke(Ranking, Scores, Source);
        }

        void Log()
        {
            var parts = new List<string>();
            for (int i = 0; i < Mathf.Min(Ranking.Count, 3); i++)
                parts.Add(Source == "LLM" ? $"{i + 1}.{Ranking[i].Designation}" : $"{i + 1}.{Ranking[i].Designation} {Mathf.RoundToInt(Scores[i] * 100f)}%");
            string col = Source == "LLM" ? "#cc99ff" : Source.StartsWith("NIL") ? "#77ddff" : "#ffcc44";
            CombatLog.Post($"<color=#ffaa33>AI PRIORITY</color> <color={col}>[{Source}]</color>  {string.Join("  ", parts)}");
            if (Source == "LLM" && Reason != "") CombatLog.Post($"<color=#cc99ff>AI:</color> {Reason}");
        }

        /// <summary>
        /// Missile locks from the result. LLM: only the enemy craft the LLM picked (0 = decided to save them) / NIL · LOCAL: enemy craft in ranking order.
        /// </summary>
        public int ApplyMissileLocks()
        {
            if (targeting == null || !IsShowing) return 0;
            var pick = Source == "LLM" ? MissilePick : Ranking;
            int n = targeting.SetMissileLocks(pick);
            MissileLocksApplied?.Invoke(n, Source);
            CombatLog.Post($"<color=#ff5544>MSL AUTO LOCK</color>  {n}/{targeting.MaxMissileLocks}  (AI {(Source == "LLM" ? "pick" : "order")})" +
                           (n == 0 && Source == "LLM" ? "  - AI: save missiles" : ""));
            return n;
        }

        /// <summary>Switching with button 4 during ranking display locks automatically from that result (existing locks are kept).</summary>
        void OnWeaponChanged(Weapon w)
        {
            if (w == Weapon.Missile && targeting != null && targeting.MissileLocks.Count == 0 && IsShowing) ApplyMissileLocks();
        }

        IEnumerable<Targetable> Concat()
        {
            foreach (var c in cands) yield return c;
            foreach (var t in threats) yield return t;
        }

        int ReadySlots => weapons != null ? weapons.ReadySlots : 0;

        // ─── Situation text (English — model input) ───
        public string DescribeSelf()
        {
            string alt = "unknown";
            string weapon = weapons != null ? weapons.WeaponName : "none";
            string gun = weapons != null && weapons.GunOverheatLeft > 0f ? "overheated" : "ready";
            string rifle = weapons != null && weapons.RifleReloadLeft > 0f ? "reloading" : $"{(weapons != null ? weapons.RifleAmmo : 0)} rounds";
            string cannon = weapons != null && weapons.CannonReloadLeft > 0f ? "reloading" : "ready";
            float hullPct = hull != null ? hull.Hull / hull.maxHull * 100f : 100f;
            var s = $"Own ship: hull {Mathf.RoundToInt(hullPct)}%, pilot stress {ship.Bio.ToString().ToUpperInvariant()}, " +
                    $"speed {Mathf.RoundToInt(ship.Speed)} m/s, altitude {alt}, boost {ship.BoostTimeLeft:0.0} s left, weapon {weapon}. " +
                    $"Homing missiles left {(weapons != null ? weapons.MissilesLeft : 0)}, ready launch slots {ReadySlots}. " +
                    $"Gun {gun}, rifle {rifle}, 120 mm cannon {cannon}.";
            if (eeg != null && eeg.IsActive) s += " " + eeg.Describe();
            return s;
        }

        public string Describe(Targetable e)
        {
            float d = Dist(e);
            switch (Classify(e))
            {
                case ThreatType.Spaag:
                {
                    var g = e.GetComponent<SpaagSite>();
                    var s1 = $"Self-propelled anti-aircraft gun (SPAAG) at {Clock(e)}, {Height(e)}, {RangeWords(d)} ({Mathf.RoundToInt(d)} m).";
                    s1 += d <= g.CurrentRange ? $" We are inside its {Mathf.RoundToInt(g.CurrentRange)} m gun range." : $" Its gun range is {Mathf.RoundToInt(g.CurrentRange)} m.";
                    if (self != null && g.IsEngaging(self)) s1 += g.Mode == SpaagMode.Optical ? " It is firing at us with optical aiming." : " It is firing at us with radar aiming.";
                    else if (self != null && g.RadarLocking(self)) s1 += " Its fire-control radar is locked on us.";
                    return s1;
                }
                case ThreatType.Manpads:
                {
                    var m = e.GetComponent<ManpadsSite>();
                    var s2 = $"MANPADS team (shoulder-launched heat-seeking missiles) at {Clock(e)}, {Height(e)}, {RangeWords(d)} ({Mathf.RoundToInt(d)} m).";
                    s2 += d <= m.engagementRange ? " We are inside its 3 km launch range." : " We are outside its launch range.";
                    int n = InFlightAt(m.InFlight);
                    if (n > 0) s2 += $" It has {n} missile{(n == 1 ? "" : "s")} flying at us.";
                    return s2;
                }
                case ThreatType.Sam:
                {
                    var sam = e.GetComponent<SamSite>();
                    var s3 = $"SAM site at {Clock(e)}, {Height(e)}, {RangeWords(d)} ({Mathf.RoundToInt(d)} m).";
                    if (self != null && sam.Radar != null && sam.Radar.IsLocking(self)) s3 += " Its radar is locked on us.";
                    int n = InFlightAt(sam.InFlight);
                    if (n > 0) s3 += $" It has {n} missile{(n == 1 ? "" : "s")} flying at us.";
                    return s3;
                }
            }
            var l = e.GetComponent<EnemyLauncher>();
            var s = $"{(l != null ? "Missile launcher" : "Small attack drone")} at {Clock(e)}, {Height(e)}, {RangeWords(d)} ({Mathf.RoundToInt(d)} m), {Motion(e)}.";
            if (l != null)
            {
                s += l.Engaged && d <= l.launchRange ? " It is inside its missile range and aiming at us." : " It is outside its missile range.";
                int n = l.ActiveMissilesAt(transform);
                if (n > 0) s += $" It has {n} missile{(n == 1 ? "" : "s")} flying at us.";
            }
            else s += d > 60f ? " It has no weapons but can ram us." : " It is right next to us and can ram us.";
            return s;
        }

        public string DescribeMissile(Targetable m)
        {
            float d = Dist(m), tti = TimeToImpact(m);
            bool manpads = m.Missile != null && m.Missile.Category == ThreatCategory.MANPADS_IR;
            var s = $"{(manpads ? "Enemy heat-seeking MANPADS missile (seen by IRST)" : "Enemy homing missile")} at {Clock(m)}, {Height(m)}, {RangeWords(d)} ({Mathf.RoundToInt(d)} m), closing at {Mathf.RoundToInt(Closing(m))} m/s, ";
            s += float.IsInfinity(tti) ? "not closing right now." : $"impact in about {tti:0.0} s{(tti < 2f ? " - impact imminent" : "")}.";
            return s + (manpads ? " Flares and a hard break can defeat it." : " It can be shot down with guns or dodged with a boost.");
        }

        float ScoreLocal(Targetable t) => t.IsMissile ? MissileScore(t) : LocalScore(t);

        /// <summary>Threat type of a candidate (by component — all ground air defense is ContactKind.Launcher).</summary>
        public static ThreatType Classify(Targetable t)
        {
            if (t == null) return ThreatType.Drone;
            if (t.IsMissile) return ThreatType.Missile;
            if (t.GetComponent<SpaagSite>() != null) return ThreatType.Spaag;
            if (t.GetComponent<ManpadsSite>() != null) return ThreatType.Manpads;
            if (t.GetComponent<SamSite>() != null) return ThreatType.Sam;
            if (t.GetComponent<EnemyLauncher>() != null) return ThreatType.Launcher;
            return t.kind == ContactKind.Launcher ? ThreatType.Launcher : ThreatType.Drone;
        }

        /// <summary>
        /// Ground air defense score — higher when in range · active (firing · locking · launching).
        ///   SPAAG: in range (per mode) +0.2, firing at me +0.25 (radar lock only +0.1). Low threat out of range.
        ///   MANPADS: within 3 km · altitude ceiling +0.2, infrared lock in progress +0.15, +0.1 per missile from that gunner flying at me.
        ///   SAM: locked +0.15, +0.1 per missile in flight.
        /// </summary>
        public float AirDefenseScore(Targetable e, float d)
        {
            float s = 0.2f;
            switch (Classify(e))
            {
                case ThreatType.Spaag:
                {
                    var g = e.GetComponent<SpaagSite>();
                    float range = Mathf.Max(g.CurrentRange, 1f);
                    s += 0.3f * (1f - Mathf.Clamp01(d / (range * 2f)));
                    if (d <= range) s += 0.2f;
                    if (self != null && g.IsEngaging(self)) s += 0.25f;
                    else if (self != null && g.RadarLocking(self)) s += 0.1f;
                    break;
                }
                case ThreatType.Manpads:
                {
                    var m = e.GetComponent<ManpadsSite>();
                    s += 0.25f * (1f - Mathf.Clamp01(d / (m.engagementRange * 2f)));
                    if (d <= m.engagementRange && transform.position.y - e.Position.y <= m.altitudeCeiling) s += 0.2f;
                    if (m.Target != null && m.Target.transform == transform && m.LockProgress > 0f) s += 0.15f;
                    s += 0.1f * Mathf.Min(InFlightAt(m.InFlight), 2);
                    break;
                }
                case ThreatType.Sam:
                {
                    var sam = e.GetComponent<SamSite>();
                    s += 0.2f * (1f - Mathf.Clamp01(d / Mathf.Max(sam.maxLaunchRange, 1f)));
                    if (self != null && sam.Radar != null && sam.Radar.IsLocking(self)) s += 0.15f;
                    s += 0.1f * Mathf.Min(InFlightAt(sam.InFlight), 2);
                    break;
                }
            }
            return Mathf.Clamp01(s);
        }

        int InFlightAt(IReadOnlyList<MissileController> list)
        {
            int n = 0;
            if (list == null) return 0;
            foreach (var m in list) if (m != null && !m.Done && m.target != null && m.target.transform == transform) n++;
            return n;
        }

        /// <summary>Game rule score — launcher > drone, higher when in range · launching missiles · closer.</summary>
        public float LocalScore(Targetable e)
        {
            float d = Dist(e);
            var type = Classify(e);
            if (type == ThreatType.Spaag || type == ThreatType.Manpads || type == ThreatType.Sam) return AirDefenseScore(e, d);
            float range = targeting != null ? targeting.irstRange : 2000f;
            float s = 0.15f + 0.25f * (1f - Mathf.Clamp01(d / range));
            var l = e.GetComponent<EnemyLauncher>();
            if (l != null)
            {
                s += 0.25f;
                if (l.Engaged && d <= l.launchRange) s += 0.2f;
                s += 0.1f * Mathf.Min(l.ActiveMissilesAt(transform), 2);
            }
            else if (d < 80f) s += 0.2f;
            return Mathf.Clamp01(s);
        }

        /// <summary>Enemy missile score — higher the sooner the impact (≈ 0.95 within 2 s, 0.5 at 6 s or more).</summary>
        public float MissileScore(Targetable m) => 0.5f + 0.45f * (1f - Mathf.Clamp01((TimeToImpact(m) - 2f) / 4f));

        float Closing(Targetable m) => Vector3.Dot(m.Velocity - ship.Body.linearVelocity, (transform.position - m.Position).normalized);
        float TimeToImpact(Targetable m)
        {
            float c = Closing(m);
            return c > 1f ? Dist(m) / c : float.PositiveInfinity;
        }

        float Dist(Targetable e) => Vector3.Distance(transform.position, e.Position);

        string Clock(Targetable e)
        {
            Vector3 lp = transform.InverseTransformPoint(e.Position);
            float ang = Mathf.Atan2(lp.x, lp.z);   // 0 = head-on, + = right
            int h = ((Mathf.RoundToInt(ang / (Mathf.PI * 2f) * 12f) % 12) + 12) % 12;
            return $"{(h == 0 ? 12 : h)} o'clock";
        }

        string Height(Targetable e)
        {
            float r = (e.Position.y - transform.position.y) / Mathf.Max(Dist(e), 1f);
            return r > 0.35f ? "high above us" : r > 0.1f ? "slightly above us" : r < -0.35f ? "far below us" : r < -0.1f ? "slightly below us" : "level with us";
        }

        static string RangeWords(float d) => d < 100f ? "very close" : d < 400f ? "close" : d < 1000f ? "medium range" : "far away";

        string Motion(Targetable e)
        {
            Vector3 to = (transform.position - e.Position).normalized;
            float closing = Vector3.Dot(e.Velocity - ship.Body.linearVelocity, to);
            return closing > 15f ? "closing in fast" : closing > 3f ? "closing in" : closing < -3f ? "moving away" : "holding distance";
        }

        static string Left(string s, int n) => s.Length <= n ? s : s.Substring(0, n);
    }
}
