using System;
using System.Collections.Generic;
using System.Reflection;
using Harmony;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// Line chain (chart behavior 9 on the ChainStart): a chain drawn as one lit line instead of
    /// chain nodes. The head is shot like any ChainStart (timing + aim judgement); the line is then
    /// traced like a chain (each node's aim feeds the chain average, letting go of the trigger breaks
    /// it like a chain). The nodes are invisible and silent; while the line runs, the hand's sustain
    /// sound plays and the gun's sustain beam follows a point that moves along the line with the song.
    /// The part of the line behind that point turns black. A Chain Sustain (8) tail takes over at its
    /// tick and keeps the sustain going without tracing (ChainSustain.cs).
    ///
    /// Design and findings: project doc claude/Line-Chain-Findings.md (Ghidra Target.Update,
    /// Target.OnHit, Gun.Update, Gun.UpdateSustainFX, Gun.IsSustaining, 2026-12-14).
    ///
    /// How it's done:
    ///  1. Load (from ChainSustain's LoadCuesFromJson postfix): each 9 becomes a ChainStart (4), so
    ///     HookUpChains, the spawner, judgement, chain average, run data and the server all treat it
    ///     as an ordinary chain. Heads are remembered by cue pointer (HeadTicks). A head with no
    ///     Chain node after it on its hand stays an ordinary ChainStart.
    ///  2. Nodes (and an 8 tail) stay native chain targets: native Target.Update fires at them
    ///     (Gun.Fire with useChainBeam), so scoring and breaks are untouched. The mod:
    ///      - never schedules their hitsound (Target.ScheduleEmitter prefix; every native use of the
    ///        emitters null-checks them);
    ///      - hides plain nodes (mesh, timing indicator, chain line, trail; TargetUpdateHooks
    ///        postfix re-hides what native Update turns back on) and the tail's chain line;
    ///      - hides the per-node fire: while a member's native Target.Update runs (InMemberUpdate),
    ///        ChainBeam.Fire, MuzzleFlash.Play and Target.ExplodeUGPU are skipped. Gun.Fire and
    ///        Target.OnHit are never patched (wrong-colour hits, see ChainSustain.cs).
    ///  3. Sustain: once the head is hit, the gun's own SustainBeam is Init'ed the way Target.OnHit
    ///     does for a Hold, aimed at a proxy Transform that Tick moves along the line, and switched
    ///     on. Gun.IsSustaining is reported true for that gun (postfix), so Gun.UpdateSustainFX
    ///     unmutes the hand's sustain track and crackle loop natively (with its native twist / move
    ///     parameters), and the gun's sustain animation runs. Not during a member's native Update,
    ///     so Gun.Fire on a node sees the native value.
    ///  4. End: a break (a member passed), the last plain node hit, or an 8 tail hit (hand over: its
    ///     own OnHit re-Inits the beam to the tail and its mIsSustaining keeps the gun sustaining).
    ///     Leaving the song (any menu state other than Launching/Launched) clears everything (Reset).
    ///  5. Curve: the line is a centripetal Catmull-Rom spline through the head and every node; the
    ///     moving point reaches each node at its tick and moves at an even speed along the curve.
    ///
    /// Debug "Line Chain Test Mode" (Options > Debug, session only, <see cref="TestMode"/>): every
    /// chain becomes a line chain at load; no fail and no saving/uploading, like the Chain Sustain
    /// test mode (ChainSustain.TestModeActive).
    ///
    /// The hooks here are patched on demand (EnsurePatched), only for songs with line chains, like
    /// TargetUpdateHooks (claude/Chain-Lag-Findings.md).
    /// </summary>
    internal static class LineChain
    {
        private const string Tag = "[LineChain] ";

        /// <summary>The chart value of a line chain head.</summary>
        public const int ChartBehavior = 9;

        /// <summary>Debug test mode, session only: every chain becomes a line chain at load.</summary>
        public static bool TestMode;

        // Look. Tunable.
        private const float LineWidth = 0.05f;
        private const float TowardPlayerZ = 0.15f;   // native chain lines are pulled 0.15 toward the player
        private const int CurveSamples = 10;          // curve samples per segment between two points
        private static readonly Color DarkColor = new Color(0.03f, 0.03f, 0.03f, 1f);

        private const int MaxChainWalk = 1024;
        private const int MaxRememberedHeads = 20000;

        // ══════════════════════════════════════════════════════════════════
        //  1. Load
        // ══════════════════════════════════════════════════════════════════

        /// <summary>Line chain head cues by native pointer → their tick (a reused pointer must match it).</summary>
        private static readonly Dictionary<IntPtr, int> HeadTicks = new Dictionary<IntPtr, int>();

        /// <summary>Heads converted from 9 in the chart being loaded (between the two load calls).</summary>
        private static readonly List<SongCues.Cue> pendingHeads = new List<SongCues.Cue>();

        /// <summary>Whether the last loaded chart has line chains (for TargetUpdateHooks.PrepareForSong).</summary>
        public static bool LoadedHasLineChains { get; private set; }

        public static bool IsLineHead(SongCues.Cue cue)
        {
            try
            {
                if ((object)cue == null || cue.behavior != Target.TargetBehavior.ChainStart) return false;
                return HeadTicks.TryGetValue(cue.Pointer, out int tick) && tick == cue.tick;
            }
            catch { return false; }
        }

        /// <summary>
        /// Called by ChainSustain.ConvertCues right after its 8 → Chain pass, before it looks at chain
        /// links: every 9 becomes a ChainStart (so the 8 → tail checks see a chain link).
        /// </summary>
        internal static void ConvertHeads(SongCues.Cue[] all)
        {
            pendingHeads.Clear();
            for (int i = 0; i < all.Length; i++)
            {
                SongCues.Cue c = all[i];
                if (c == null || (int)c.behavior != ChartBehavior) continue;
                c.behavior = Target.TargetBehavior.ChainStart;
                pendingHeads.Add(c);
            }
        }

        /// <summary>
        /// Called by ChainSustain.ConvertCues after its tail checks, before TargetUpdateHooks.NoteLoadedCues.
        /// Test mode adds every ChainStart. A head is kept only when the next cue of its hand is a Chain.
        /// </summary>
        internal static void FinishHeads(SongCues.Cue[] all, int[] nextSameHand)
        {
            int fromChart = pendingHeads.Count, fromTest = 0, kept = 0, plain = 0;
            try
            {
                var candidates = new HashSet<IntPtr>();
                foreach (SongCues.Cue c in pendingHeads) candidates.Add(c.Pointer);

                if (TestMode)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        SongCues.Cue c = all[i];
                        if (c == null || c.behavior != Target.TargetBehavior.ChainStart) continue;
                        if (candidates.Add(c.Pointer)) fromTest++;
                    }
                }

                if (HeadTicks.Count > MaxRememberedHeads) HeadTicks.Clear();

                for (int i = 0; i < all.Length; i++)
                {
                    SongCues.Cue c = all[i];
                    if (c == null || !candidates.Contains(c.Pointer)) continue;
                    int next = nextSameHand[i];
                    if (next >= 0 && all[next] != null && all[next].behavior == Target.TargetBehavior.Chain)
                    {
                        HeadTicks[c.Pointer] = c.tick;
                        kept++;
                    }
                    else
                    {
                        HeadTicks.Remove(c.Pointer);
                        plain++;
                    }
                }
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "head registration failed: " + e);
            }
            finally
            {
                pendingHeads.Clear();
            }

            LoadedHasLineChains = kept > 0;
            if (kept > 0 || plain > 0)
            {
                DebugLog.Log($"{Tag}Loaded {kept} line chain(s) ({fromChart} in the chart, {fromTest} from test mode)" +
                             (plain > 0 ? $", {plain} with no chain node after (played as plain chain starts)" : ""));
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Runtime state
        // ══════════════════════════════════════════════════════════════════

        /// <summary>What a spawned target is to a line chain (TargetUpdateHooks.OnSpawned).</summary>
        internal enum Member { None, Head, Node, Tail }

        private class Point
        {
            public SongCues.Cue Cue;
            public Target Target;
            public Vector3 Position;
            public bool HasPosition;
            public int Tick;
        }

        private class Line
        {
            public SongCues.Cue Head;
            public Target.TargetHandType Hand;
            public readonly List<Point> Points = new List<Point>(); // sorted by tick, head first
            public SongCues.Cue TailSustain;                      // an 8 tail, if any
            public bool Started;
            public bool Done;
            public Gun Gun;
            public Transform Proxy;
            public GameObject Root;
            public LineRenderer Lit;
            public LineRenderer Dark;
            public readonly List<Vector3> Curve = new List<Vector3>(128);       // sampled curve, world
            public readonly List<float> CurveLength = new List<float>(128);    // length along it to each sample
            public int[] SegmentStart;                                          // curve index of each point
            public bool CurveValid;
        }

        private class NodeLook
        {
            public Renderer Timing;
        }

        /// <summary>Lines by head cue pointer.</summary>
        private static readonly Dictionary<IntPtr, Line> Lines = new Dictionary<IntPtr, Line>();

        /// <summary>Nodes and 8 tails of line chains, by target pointer (silent; Update hooks).</summary>
        private static readonly HashSet<IntPtr> Members = new HashSet<IntPtr>();

        /// <summary>Plain nodes (hidden), by target pointer.</summary>
        private static readonly Dictionary<IntPtr, NodeLook> Nodes = new Dictionary<IntPtr, NodeLook>();

        /// <summary>Guns with a running line: Gun.IsSustaining reports true for them.</summary>
        private static readonly HashSet<IntPtr> SustainingGuns = new HashSet<IntPtr>();

        /// <summary>Beam targets, one per gun pointer.</summary>
        private static readonly Dictionary<IntPtr, Transform> Proxies = new Dictionary<IntPtr, Transform>();

        /// <summary>True while a line member's native Target.Update runs (its Gun.Fire is hidden).</summary>
        internal static bool InMemberUpdate { get; private set; }

        private static Material sharedMaterial;
        private static readonly List<Vector3> scratch = new List<Vector3>(64);
        private static bool tickErrorLogged;

        /// <summary>
        /// Clears every line, its beam and sound. Called when a song is Launching and whenever the game
        /// leaves the song (any other menu state, e.g. Song List from the pause menu).
        /// </summary>
        internal static void Reset()
        {
            foreach (Line line in Lines.Values)
            {
                try { StopBeam(line); } catch { }
                try { if (line.Root != null) GameObject.Destroy(line.Root); } catch { }
            }
            Lines.Clear();
            Members.Clear();
            Nodes.Clear();
            SustainingGuns.Clear();
            InMemberUpdate = false;
        }

        // ══════════════════════════════════════════════════════════════════
        //  2. Spawn and hooks (called from TargetUpdateHooks)
        // ══════════════════════════════════════════════════════════════════

        /// <summary>Registers a spawned target with its line chain, and hides it if it is a plain node.</summary>
        internal static Member OnSpawned(Target target, SongCues.Cue cue)
        {
            if (HeadTicks.Count == 0) return Member.None;

            if (cue.behavior == Target.TargetBehavior.ChainStart)
            {
                if (!IsLineHead(cue)) return Member.None;
                Line line = GetLine(cue);
                AddPoint(line, cue, target);
                EnsurePatched("a line chain spawned");
                return Member.Head;
            }

            if (cue.behavior != Target.TargetBehavior.Chain) return Member.None;

            SongCues.Cue head = FindHead(target, cue);
            if (head == null || !IsLineHead(head)) return Member.None;

            Line l = GetLine(head);
            AddPoint(l, cue, target);
            IntPtr key = target.Pointer;
            Members.Add(key);
            EnsurePatched("a line chain node spawned");

            if (ChainSustain.IsChainSustain(cue))
            {
                l.TailSustain = cue;
                HideChainLine(target); // the sustain itself stays visible
                return Member.Tail;
            }

            Nodes[key] = HideNodeAtSpawn(target);
            return Member.Node;
        }

        internal static void Forget(IntPtr key)
        {
            Members.Remove(key);
            Nodes.Remove(key);
        }

        internal static bool IsMember(Target target)
        {
            try { return (object)target != null && Members.Contains(target.Pointer); }
            catch { return false; }
        }

        /// <summary>TargetUpdateHooks prefix: a member's native Update is about to run.</summary>
        internal static void BeginMemberUpdate() => InMemberUpdate = true;

        /// <summary>TargetUpdateHooks postfix (and the start of every prefix, in case Update threw).</summary>
        internal static void EndMemberUpdate() => InMemberUpdate = false;

        /// <summary>TargetUpdateHooks postfix for plain nodes: native Update turns these back on.</summary>
        internal static void HideNode(Target target)
        {
            try
            {
                MeshRenderer mr = target.mMeshRenderer;
                if (mr != null && mr.enabled) mr.enabled = false;
                if (Nodes.TryGetValue(target.Pointer, out NodeLook look) && look.Timing != null && look.Timing.enabled)
                    look.Timing.enabled = false;
            }
            catch { }
        }

        private static SongCues.Cue FindHead(Target target, SongCues.Cue cue)
        {
            SongCues.Cue head = null;
            try { head = target.mChainHead; } catch { }
            if ((object)head != null) return head;

            SongCues.Cue c = cue.chainPrevious;
            for (int i = 0; i < MaxChainWalk && (object)c != null; i++)
            {
                if (c.behavior == Target.TargetBehavior.ChainStart) return c;
                c = c.chainPrevious;
            }
            return null;
        }

        private static Line GetLine(SongCues.Cue head)
        {
            IntPtr key = head.Pointer;
            if (!Lines.TryGetValue(key, out Line line))
            {
                line = new Line { Head = head, Hand = head.handType };
                Lines[key] = line;
            }
            return line;
        }

        private static void AddPoint(Line line, SongCues.Cue cue, Target target)
        {
            IntPtr key = cue.Pointer;
            for (int i = 0; i < line.Points.Count; i++)
            {
                if (line.Points[i].Cue.Pointer == key) { line.Points[i].Target = target; return; }
            }

            var p = new Point { Cue = cue, Target = target, Tick = cue.tick };
            int at = line.Points.Count;
            while (at > 0 && line.Points[at - 1].Tick > p.Tick) at--;
            line.Points.Insert(at, p);
        }

        private static NodeLook HideNodeAtSpawn(Target target)
        {
            var look = new NodeLook();
            try
            {
                HideChainLine(target);
                MeshRenderer root = target.mMeshRenderer;
                var renderers = target.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer r = renderers[i];
                    if (r == null) continue;
                    if (root != null && r.Pointer == root.Pointer) continue;
                    if (r.gameObject.name == "timing_shootable") look.Timing = r;
                    r.enabled = false;
                }
                if (root != null) root.enabled = false;
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "hiding a node failed: " + e.Message);
            }
            return look;
        }

        private static void HideChainLine(Target target)
        {
            try
            {
                LineRenderer line = target.chainLine;
                if (line != null) line.gameObject.SetActive(false); // native never turns it back on
                ChainArrow.Hide(target);
            }
            catch { }
        }

        // ══════════════════════════════════════════════════════════════════
        //  3. Every frame (Main.OnUpdate)
        // ══════════════════════════════════════════════════════════════════

        private static readonly List<IntPtr> finished = new List<IntPtr>();

        internal static void Tick()
        {
            if (Lines.Count == 0) return;
            try
            {
                AudioDriver audio = AudioDriver.I;
                if (audio == null) { Reset(); return; } // no song playing: nothing may stay on screen
                float now = audio.GetTick((AudioDriver.TickContext)1);

                finished.Clear();
                foreach (KeyValuePair<IntPtr, Line> kv in Lines)
                {
                    Line line = kv.Value;
                    if (line.Done)
                    {
                        if (AllTargetsGone(line)) finished.Add(kv.Key);
                        continue;
                    }
                    RefreshPositions(line);
                    BuildCurve(line);
                    Step(line, now);
                    Draw(line, now);
                }
                for (int i = 0; i < finished.Count; i++)
                {
                    if (Lines.TryGetValue(finished[i], out Line line) && line.Root != null) GameObject.Destroy(line.Root);
                    Lines.Remove(finished[i]);
                }
            }
            catch (Exception e)
            {
                if (!tickErrorLogged)
                {
                    tickErrorLogged = true;
                    MelonLogger.Log(Tag + "update failed (logged once): " + e);
                }
            }
        }

        private static void RefreshPositions(Line line)
        {
            for (int i = 0; i < line.Points.Count; i++)
            {
                Point p = line.Points[i];
                try
                {
                    if (p.Target != null)
                    {
                        p.Position = p.Target.transform.position;
                        p.HasPosition = true;
                    }
                    else p.Target = null;
                }
                catch { p.Target = null; }
            }
        }

        private static bool AllTargetsGone(Line line)
        {
            for (int i = 0; i < line.Points.Count; i++)
            {
                try { if (line.Points[i].Target != null) return false; }
                catch { }
            }
            return true;
        }

        private static void Step(Line line, float now)
        {
            SongCues.Cue head = line.Head;

            if (!line.Started)
            {
                if (head.success) Start(line, now);
                else if (head.passed) Finish(line, false, "head missed");
                return;
            }

            // A break: native fails every node left once the trigger is released.
            for (int i = 1; i < line.Points.Count; i++)
            {
                SongCues.Cue c = line.Points[i].Cue;
                if (c.passed && !c.success) { Finish(line, false, "broken"); return; }
            }

            if ((object)line.TailSustain != null)
            {
                if (line.TailSustain.success) { Finish(line, true, "handed over to the chain sustain"); return; }
            }
            else
            {
                Point last = line.Points[line.Points.Count - 1];
                if (last.Cue.success && now >= last.Tick) { Finish(line, false, "complete"); return; }
            }

            if (line.Proxy != null) line.Proxy.position = PointAt(line, now, out _);
        }

        private static void Start(Line line, float now)
        {
            line.Started = true;
            if (line.Points.Count < 2) { Finish(line, false, "no nodes"); return; }

            Gun gun = null;
            try { Target ht = line.Points[0].Target; if (ht != null) gun = ht.mShotByGun; } catch { }
            if (gun == null) gun = GunFor(line.Hand);
            if (gun == null) { DebugLog.Log(Tag + "no gun for a line chain: no sustain"); return; }
            line.Gun = gun;

            try
            {
                Transform proxy = GetProxy(gun);
                proxy.position = PointAt(line, now, out _);
                line.Proxy = proxy;

                SustainBeam beam = gun.mSustainBeam;
                if (beam != null && InitBeam(beam, gun, proxy, line.Hand))
                {
                    bool effect = true;
                    try { effect = Target.sEnableSustainEffect; } catch { }
                    if (effect) beam.gameObject.SetActive(true);
                }
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "starting the sustain beam failed: " + e.Message);
            }

            SustainingGuns.Add(gun.Pointer);
        }

        /// <param name="handedOver">An 8 tail took over the beam and the sound: leave them on.</param>
        private static void Finish(Line line, bool handedOver, string why)
        {
            line.Done = true;
            if (line.Root != null) line.Root.SetActive(false);
            if (line.Gun != null)
            {
                SustainingGuns.Remove(line.Gun.Pointer);
                if (!handedOver) StopBeam(line);
            }
            if (Config.DebugLogs) DebugLog.Log($"{Tag}line chain at tick {line.Head.tick}: {why}");
        }

        /// <summary>Switches the gun's beam off, only if it is still aimed at this line's proxy.</summary>
        private static void StopBeam(Line line)
        {
            if (line.Gun == null || line.Proxy == null) return;
            if (SustainingGuns.Contains(line.Gun.Pointer)) SustainingGuns.Remove(line.Gun.Pointer);
            SustainBeam beam = line.Gun.mSustainBeam;
            if (beam == null) return;
            Transform aimed = beam.mTarget;
            if (aimed != null && aimed.Pointer == line.Proxy.Pointer) beam.gameObject.SetActive(false);
        }

        // ── Curve ──
        //
        // A centripetal Catmull-Rom spline through the head and every node (it passes exactly through
        // each of them, and the centripetal form doesn't loop or overshoot on tight or uneven turns).
        // Each segment between two points is sampled CurveSamples times; the moving point reaches each
        // node exactly at its tick and moves at an even speed along the curve in between.

        /// <summary>Rebuilds the line's curve from the current point positions (every frame).</summary>
        private static void BuildCurve(Line line)
        {
            line.CurveValid = false;
            List<Point> pts = line.Points;
            int n = pts.Count;
            if (n < 2) return;
            for (int i = 0; i < n; i++) if (!pts[i].HasPosition) return;

            line.Curve.Clear();
            line.CurveLength.Clear();
            if (line.SegmentStart == null || line.SegmentStart.Length != n) line.SegmentStart = new int[n];

            for (int i = 0; i < n - 1; i++)
            {
                Vector3 p1 = pts[i].Position;
                Vector3 p2 = pts[i + 1].Position;
                Vector3 p0 = i > 0 ? pts[i - 1].Position : p1 + (p1 - p2);       // mirrored end
                Vector3 p3 = i + 2 < n ? pts[i + 2].Position : p2 + (p2 - p1);   // mirrored end

                line.SegmentStart[i] = line.Curve.Count;
                for (int j = 0; j < CurveSamples; j++)
                    AddCurvePoint(line, CatmullRom(p0, p1, p2, p3, j / (float)CurveSamples));
            }
            line.SegmentStart[n - 1] = line.Curve.Count;
            AddCurvePoint(line, pts[n - 1].Position);
            line.CurveValid = true;
        }

        private static void AddCurvePoint(Line line, Vector3 p)
        {
            int c = line.Curve.Count;
            float length = c == 0 ? 0f : line.CurveLength[c - 1] + Vector3.Distance(line.Curve[c - 1], p);
            line.Curve.Add(p);
            line.CurveLength.Add(length);
        }

        /// <summary>Centripetal Catmull-Rom (alpha 0.5, Barry-Goldman) between p1 and p2, u in 0..1.</summary>
        private static Vector3 CatmullRom(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float u)
        {
            const float Eps = 1e-4f;
            float t0 = 0f;
            float t1 = t0 + Mathf.Max(Mathf.Sqrt(Vector3.Distance(p0, p1)), Eps);
            float t2 = t1 + Mathf.Max(Mathf.Sqrt(Vector3.Distance(p1, p2)), Eps);
            float t3 = t2 + Mathf.Max(Mathf.Sqrt(Vector3.Distance(p2, p3)), Eps);
            float t = Mathf.Lerp(t1, t2, u);

            Vector3 a1 = (t1 - t) / (t1 - t0) * p0 + (t - t0) / (t1 - t0) * p1;
            Vector3 a2 = (t2 - t) / (t2 - t1) * p1 + (t - t1) / (t2 - t1) * p2;
            Vector3 a3 = (t3 - t) / (t3 - t2) * p2 + (t - t2) / (t3 - t2) * p3;
            Vector3 b1 = (t2 - t) / (t2 - t0) * a1 + (t - t0) / (t2 - t0) * a2;
            Vector3 b2 = (t3 - t) / (t3 - t1) * a2 + (t - t1) / (t3 - t1) * a3;
            return (t2 - t) / (t2 - t1) * b1 + (t - t1) / (t2 - t1) * b2;
        }

        /// <summary>
        /// The point on the line at a song tick, and the index of the curve sample just before it
        /// (or of the point before it when the curve isn't built).
        /// </summary>
        private static Vector3 PointAt(Line line, float tick, out int index)
        {
            List<Point> pts = line.Points;
            index = 0;
            if (tick <= pts[0].Tick) return pts[0].Position;

            int seg = -1;
            float f = 1f;
            for (int i = 0; i < pts.Count - 1; i++)
            {
                if (tick <= pts[i + 1].Tick)
                {
                    seg = i;
                    float span = pts[i + 1].Tick - pts[i].Tick;
                    f = span > 0f ? (tick - pts[i].Tick) / span : 1f;
                    break;
                }
            }

            if (!line.CurveValid)
            {
                if (seg < 0) { index = pts.Count - 1; return pts[pts.Count - 1].Position; }
                index = seg;
                return Vector3.Lerp(pts[seg].Position, pts[seg + 1].Position, f);
            }

            List<Vector3> curve = line.Curve;
            List<float> length = line.CurveLength;
            if (seg < 0) { index = curve.Count - 1; return curve[curve.Count - 1]; }

            // Even speed inside the segment: the same fraction of its length as of its ticks.
            int from = line.SegmentStart[seg], to = line.SegmentStart[seg + 1];
            float target = Mathf.Lerp(length[from], length[to], f);
            for (int k = from; k < to; k++)
            {
                if (target <= length[k + 1])
                {
                    index = k;
                    float piece = length[k + 1] - length[k];
                    float g = piece > 0f ? (target - length[k]) / piece : 1f;
                    return Vector3.Lerp(curve[k], curve[k + 1], g);
                }
            }
            index = to;
            return curve[to];
        }

        // ── Drawing ──

        private static void Draw(Line line, float now)
        {
            if (line.Points.Count < 2) return;

            bool visible = (line.Started || HeadShowing(line)) && line.CurveValid;
            if (!visible)
            {
                if (line.Root != null && line.Root.activeSelf) line.Root.SetActive(false);
                return;
            }

            EnsureRenderers(line);
            if (!line.Root.activeSelf) line.Root.SetActive(true);

            Vector3 toward = new Vector3(0f, 0f, -TowardPlayerZ);
            List<Vector3> curve = line.Curve;

            if (!line.Started || now <= line.Points[0].Tick)
            {
                scratch.Clear();
                for (int i = 0; i < curve.Count; i++) scratch.Add(curve[i] + toward);
                SetPositions(line.Lit, scratch);
                line.Lit.enabled = true;
                line.Dark.enabled = false;
                return;
            }

            Vector3 progress = PointAt(line, now, out int k) + toward;

            scratch.Clear();
            for (int i = 0; i <= k && i < curve.Count; i++) scratch.Add(curve[i] + toward);
            scratch.Add(progress);
            SetPositions(line.Dark, scratch);
            line.Dark.enabled = true;

            scratch.Clear();
            scratch.Add(progress);
            for (int i = k + 1; i < curve.Count; i++) scratch.Add(curve[i] + toward);
            if (scratch.Count >= 2)
            {
                SetPositions(line.Lit, scratch);
                line.Lit.enabled = true;
            }
            else line.Lit.enabled = false;
        }

        private static bool HeadShowing(Line line)
        {
            try
            {
                Target ht = line.Points[0].Target;
                if (ht == null || line.Points[0].Cue.Pointer != line.Head.Pointer) return false;
                MeshRenderer mr = ht.mMeshRenderer;
                return mr != null && mr.enabled;
            }
            catch { return false; }
        }

        private static void SetPositions(LineRenderer lr, List<Vector3> points)
        {
            lr.positionCount = points.Count;
            for (int i = 0; i < points.Count; i++) lr.SetPosition(i, points[i]);
        }

        private static void EnsureRenderers(Line line)
        {
            if (line.Root != null && line.Lit != null && line.Dark != null) return;
            if (line.Root != null) GameObject.Destroy(line.Root);

            if (sharedMaterial == null) sharedMaterial = new Material(Shader.Find("Sprites/Default"));

            line.Root = new GameObject("ExLineChain " + line.Head.tick);
            Color lit = ChainArrow.GetHandColor(line.Hand);
            lit.a = 1f;
            line.Lit = NewRenderer(line.Root.transform, "Lit", lit, 1);
            line.Dark = NewRenderer(line.Root.transform, "Dark", DarkColor, 0);
        }

        private static LineRenderer NewRenderer(Transform parent, string name, Color color, int sortingOrder)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            LineRenderer lr = go.AddComponent<LineRenderer>();
            lr.sharedMaterial = sharedMaterial;
            lr.useWorldSpace = true;
            lr.widthMultiplier = LineWidth;
            lr.numCapVertices = 2;
            lr.numCornerVertices = 2;
            lr.startColor = color;
            lr.endColor = color;
            lr.sortingOrder = sortingOrder;
            lr.positionCount = 0;
            return lr;
        }

        // ── Beam ──

        private static Transform GetProxy(Gun gun)
        {
            IntPtr key = gun.Pointer;
            if (Proxies.TryGetValue(key, out Transform t) && t != null) return t;
            var go = new GameObject("ExLineChainBeamTarget " + gun.hand);
            Proxies[key] = go.transform;
            return go.transform;
        }

        private static bool initSearched;
        private static MethodInfo initMethod;

        /// <summary>SustainBeam.Init(gun, target, hand, tracker, particles), as Target.OnHit calls it for a Hold.</summary>
        private static bool InitBeam(SustainBeam beam, Gun gun, Transform target, Target.TargetHandType hand)
        {
            if (!initSearched)
            {
                initSearched = true;
                foreach (MethodInfo m in typeof(SustainBeam).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (m.Name != "Init") continue;
                    ParameterInfo[] p = m.GetParameters();
                    if (p.Length == 5 && p[0].ParameterType == typeof(Gun)) { initMethod = m; break; }
                }
                if (initMethod == null) MelonLogger.Log(Tag + "SustainBeam.Init not found: line chains have no sustain beam");
            }
            if (initMethod == null) return false;

            AudioDriver audio = AudioDriver.I;
            SustainAudioTracker tracker = null;
            if (audio != null)
                tracker = gun.hand == Target.TargetHandType.Right ? audio.sustainAudioTrackerRight : audio.sustainAudioTrackerLeft;

            GPUParticleSystem dust = null;
            UGPUManager gpu = UGPUManager.I;
            if (gpu != null) dust = gun.hand == Target.TargetHandType.Left ? gpu.beamDustLeft : gpu.beamDustRight;

            Type handParam = initMethod.GetParameters()[2].ParameterType;
            object handArg = handParam == typeof(int) ? (object)(int)hand : hand;

            initMethod.Invoke(beam, new object[] { gun, target, handArg, tracker, dust });
            return true;
        }

        /// <summary>The gun native's chain branch picks: guns[0] for Either, else the one of that hand.</summary>
        private static Gun GunFor(Target.TargetHandType hand)
        {
            KataConfig kc = KataConfig.I;
            if (kc == null || kc.guns == null || kc.guns.Length == 0) return null;
            if ((int)hand == 0) return kc.guns[0];
            for (int i = 0; i < kc.guns.Length; i++)
            {
                Gun g = kc.guns[i];
                if (g != null && g.hand == hand) return g;
            }
            return null;
        }

        // ══════════════════════════════════════════════════════════════════
        //  4. On-demand patches
        // ══════════════════════════════════════════════════════════════════

        private static bool patched;
        private static HarmonyInstance harmony;

        /// <summary>Patches this file's hooks once, for the rest of the session (songs with line chains).</summary>
        internal static void EnsurePatched(string reason)
        {
            if (patched) return;
            patched = true;
            harmony = HarmonyInstance.Create("ExScoring.LineChain");
            int ok = 0;

            ok += Patch(typeof(Target), "ScheduleEmitter", nameof(ScheduleEmitterPrefix), null, Type.EmptyTypes);
            ok += Patch(typeof(Target), "ExplodeUGPU", nameof(SkipDuringMemberUpdate), null, null);
            ok += Patch(typeof(ChainBeam), "Fire", nameof(SkipDuringMemberUpdate), null, null);
            ok += Patch(typeof(MuzzleFlash), "Play", nameof(SkipDuringMemberUpdate), null, null);
            ok += Patch(typeof(Gun), "IsSustaining", null, nameof(IsSustainingPostfix), Type.EmptyTypes);

            MelonLogger.Log($"{Tag}hooks patched for the rest of the session ({reason}), {ok} method(s).");
        }

        /// <summary>
        /// Patches every method of that name (or the one with exactly <paramref name="args"/>), void
        /// methods only when skipping with a prefix. Returns how many were patched.
        /// </summary>
        private static int Patch(Type type, string name, string prefix, string postfix, Type[] args)
        {
            int count = 0;
            try
            {
                HarmonyMethod pre = prefix != null ? new HarmonyMethod(typeof(LineChain).GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic)) : null;
                HarmonyMethod post = postfix != null ? new HarmonyMethod(typeof(LineChain).GetMethod(postfix, BindingFlags.Static | BindingFlags.NonPublic)) : null;

                foreach (MethodInfo m in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m.Name != name) continue;
                    if (args != null && !SameParameters(m, args)) continue;
                    if (pre != null && m.ReturnType != typeof(void)) continue;
                    harmony.Patch(m, pre, post);
                    count++;
                }
                if (count == 0) MelonLogger.Log($"{Tag}{type.Name}.{name} not found: that part of line chains is off.");
            }
            catch (Exception e)
            {
                MelonLogger.LogError($"{Tag}patching {type.Name}.{name} failed: {e}");
            }
            return count;
        }

        private static bool SameParameters(MethodInfo m, Type[] args)
        {
            ParameterInfo[] p = m.GetParameters();
            if (p.Length != args.Length) return false;
            for (int i = 0; i < p.Length; i++) if (p[i].ParameterType != args[i]) return false;
            return true;
        }

        /// <summary>Line chain nodes and tails never schedule their hitsound.</summary>
        private static bool ScheduleEmitterPrefix(Target __instance)
        {
            if (Members.Count == 0) return true;
            return !IsMember(__instance);
        }

        /// <summary>ChainBeam.Fire, MuzzleFlash.Play and Target.ExplodeUGPU during a member's native Update.</summary>
        private static bool SkipDuringMemberUpdate() => !InMemberUpdate;

        /// <summary>While a line runs, its gun is sustaining (sound, crackle, animation, shot block).</summary>
        private static void IsSustainingPostfix(Gun __instance, ref bool __result)
        {
            if (__result || InMemberUpdate || SustainingGuns.Count == 0) return;
            try
            {
                if ((object)__instance != null && SustainingGuns.Contains(__instance.Pointer)) __result = true;
            }
            catch { }
        }
    }
}