using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Harmony;
using Hmx.Audio;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// TEMPORARY diagnostics for in-song lag (claude/Chain-Lag-Findings.md). Self-contained:
    /// delete this file (and its csproj line) to remove it. Nothing else references it; it only
    /// reads TargetUpdateHooks' live target counts.
    ///
    /// One session per song, from MenuState Launched until the state changes. Only the part with
    /// live targets is reported (the results / save / upload frames after the last target are
    /// left out). One [ChainPerf] block is written with MelonLogger.Log at the end, so it shows
    /// even with debug logs off. Sessions under MinSongSeconds write nothing.
    ///
    /// What it measures, per frame and per timed method:
    ///  - frame time; live targets and live chain nodes (TargetUpdateHooks' registry);
    ///  - Mono allocations on the main thread (GC.GetAllocatedBytesForCurrentThread when this Mono
    ///    has it, otherwise a rougher heap-size delta), Mono collections, IL2CPP collections;
    ///  - for every game method the mod already patches that runs during play: time and Mono
    ///    allocations in the mod's patches (outer timer − inner timer) and in the native body
    ///    (inner timer). Outer = a prefix that runs before all others and a postfix that runs
    ///    after all others; inner = the reverse. They are patched by hand at runtime with explicit
    ///    priorities (the first version's method-level [HarmonyPriority] was ignored), and the
    ///    report counts calls where the order was wrong;
    ///  - for the mod's own per-frame code (OnUpdate / OnLateUpdate and every Tick in them, and
    ///    TargetUpdateHooks' hooks): time and allocations.
    ///
    /// Target.Update and Target.UpdateChainLineAnim are deliberately NOT timed: patching them is
    /// the cost being removed (TargetUpdateHooks patches them only when a song needs them).
    ///
    /// Not measurable here: the managed wrapper Harmony makes for a patched call before the first
    /// prefix runs. It lands in "unattributed" allocations, so the report gives calls per frame
    /// for every timed method to see where it comes from.
    /// </summary>
    internal static class ChainPerf
    {
        private const string Tag = "[ChainPerf] ";
        private const float MinSongSeconds = 5f;
        private const int WorstFrameLines = 20;
        private const int SlotLines = 40;
        private const long Il2CppCollectDropBytes = 256 * 1024;

        // Harmony: higher priority runs first, for prefixes and postfixes alike. Priority.First
        // is 800 and Priority.Last 0. Ties go in patch order, and these are patched after every
        // attribute patch, so 0 also runs after the mod's own Priority.Last patches.
        private const int OuterPrefixPriority = 1000;
        private const int InnerPrefixPriority = 0;
        private const int InnerPostfixPriority = 1000;
        private const int OuterPostfixPriority = 0;

        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        // ══════════════════════════════════════════════════════════════════
        //  Allocation counter
        // ══════════════════════════════════════════════════════════════════

        private static Func<long> allocCounter;
        private static string allocSource = "not set up";

        private static void InitAllocCounter()
        {
            try
            {
                MethodInfo m = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", BindingFlags.Public | BindingFlags.Static);
                if (m != null && m.ReturnType == typeof(long) && m.GetParameters().Length == 0)
                {
                    allocCounter = (Func<long>)Delegate.CreateDelegate(typeof(Func<long>), m);
                    allocCounter();
                    allocSource = "GC.GetAllocatedBytesForCurrentThread (exact, main thread)";
                    return;
                }
            }
            catch (Exception e)
            {
                MelonLogger.Log(Tag + "GetAllocatedBytesForCurrentThread unusable: " + e.Message);
                allocCounter = null;
            }
            allocSource = "GC.GetTotalMemory deltas (rough: Mono hands out memory in blocks, and a collection hides that frame's allocations)";
        }

        private static long Bytes() => allocCounter != null ? allocCounter() : GC.GetTotalMemory(false);

        [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
        private static extern long il2cpp_gc_get_used_size();

        private static bool il2Available = true;

        private static long Il2CppUsed()
        {
            if (!il2Available) return -1;
            try { return il2cpp_gc_get_used_size(); }
            catch (Exception e)
            {
                il2Available = false;
                MelonLogger.Log(Tag + "il2cpp_gc_get_used_size unavailable, IL2CPP GC not tracked: " + e.Message);
                return -1;
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Timed methods
        // ══════════════════════════════════════════════════════════════════

        private sealed class Slot
        {
            public string name;
            public bool game;       // has a native body (outer + inner timers)
            public bool failed;

            // Session totals (frames up to the last one with live targets: the snap* copies).
            public long calls, topCalls, modTicks, modBytes, nativeTicks, nativeBytes, orderErrors;
            public long snapCalls, snapTopCalls, snapModTicks, snapModBytes, snapNativeTicks, snapNativeBytes, snapOrderErrors;

            // The call in progress.
            public long oT, oB, iT, iB, inT, inB;
            public bool innerRan, top;
        }

        private static readonly Dictionary<MethodBase, Slot> slotByMethod = new Dictionary<MethodBase, Slot>();
        private static readonly List<Slot> slots = new List<Slot>();
        private static bool installed;
        private static bool prioritySet = true;
        private static int failedPatches;

        // Depth of "inside a timed call's mod code". A timed call that starts at depth 0 is
        // top-level, and only top-level mod time / allocations count towards the frame's
        // attributed totals (so nested calls aren't counted twice). The native body of a game
        // method drops the depth back, so a patched game method called from native code is
        // top-level again.
        private static int modDepth;

        private static void OuterPrefix(MethodBase __originalMethod)
        {
            if (!sessionActive || __originalMethod == null || !slotByMethod.TryGetValue(__originalMethod, out Slot s)) return;
            s.top = modDepth == 0;
            modDepth++;
            s.innerRan = false;
            s.inT = 0;
            s.inB = 0;
            s.oB = Bytes();
            s.oT = Stopwatch.GetTimestamp();
        }

        private static void InnerPrefix(MethodBase __originalMethod)
        {
            if (!sessionActive || __originalMethod == null || !slotByMethod.TryGetValue(__originalMethod, out Slot s)) return;
            modDepth--;
            s.iB = Bytes();
            s.iT = Stopwatch.GetTimestamp();
        }

        private static void InnerPostfix(MethodBase __originalMethod)
        {
            long t = Stopwatch.GetTimestamp();
            if (!sessionActive || __originalMethod == null || !slotByMethod.TryGetValue(__originalMethod, out Slot s)) return;
            s.inT = t - s.iT;
            s.inB = Math.Max(0, Bytes() - s.iB);
            s.innerRan = true;
            modDepth++;
        }

        private static void OuterPostfix(MethodBase __originalMethod)
        {
            long t = Stopwatch.GetTimestamp();
            if (!sessionActive || __originalMethod == null || !slotByMethod.TryGetValue(__originalMethod, out Slot s)) return;
            if (s.oT == 0) return; // the session started inside this call
            long b = Bytes();
            modDepth--;

            long modT = Math.Max(0, t - s.oT - s.inT);
            long modB = Math.Max(0, b - s.oB - s.inB);
            if (s.game && !s.innerRan) s.orderErrors++;

            s.calls++;
            s.modTicks += modT;
            s.modBytes += modB;
            s.nativeTicks += s.inT;
            s.nativeBytes += s.inB;
            if (s.top)
            {
                s.topCalls++;
                fAttribTicks += modT;
                fAttribBytes += modB;
            }
            s.oT = 0;
        }

        private static void Install()
        {
            installed = true;
            InitAllocCounter();

            HarmonyInstance h = HarmonyInstance.Create("ExScoring.ChainPerf");
            HarmonyMethod outerPre = Hm(nameof(OuterPrefix), OuterPrefixPriority);
            HarmonyMethod outerPost = Hm(nameof(OuterPostfix), OuterPostfixPriority);
            HarmonyMethod innerPre = Hm(nameof(InnerPrefix), InnerPrefixPriority);
            HarmonyMethod innerPost = Hm(nameof(InnerPostfix), InnerPostfixPriority);

            // ── Game methods the mod already patches that run during play ──
            // (Never Gun.Fire or Target.OnHit, never Target.Update / UpdateChainLineAnim.)
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Gun), "Update", Type.EmptyTypes);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Gun), "UpdateTrigger", null);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Gun), "FindBestIntersection", null);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Gun), "CalculateAim", new Type[] { typeof(Target), typeof(Vector3) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Gun), "GetCurrentTrick", null);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Gun), "GetAutoaimTargeted", null);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Gun), "IsMeleeAllowed", new Type[] { typeof(Target) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Gun), "AdjustAutoaimedPosition", new Type[] { typeof(Target), typeof(Vector3), typeof(int), typeof(bool) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Gun), "GetRewindFirepointIndex", new Type[] { typeof(bool) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(KataConfig), "GetSecondsLookahead", new Type[] { typeof(Target.TargetBehavior) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(AudioDriver), "Update", Type.EmptyTypes);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(ScoreKeeperDisplay), "Update", null);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(InGameUI), "Update", null);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(GameplayStats), "Update", null);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(ShaderGlobals), "UpdateGameState", null);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(PauseHandler), "CheckForPause", Type.EmptyTypes);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(PlayerCorral), "Update", null);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(CueDartManager), "Update", Type.EmptyTypes);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(AudioAmbience), "Update", null);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(SpectatorCam), "Update", null);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(UGPUEmitter), "Emit", new Type[] { typeof(int), typeof(bool) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(UGPUEmitter), "EmitBurst", new Type[] { typeof(int) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(ParticlePool), "Play", new Type[] { typeof(Vector3), typeof(Quaternion), typeof(float) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(KataUtil), "PlayFMODEvent", new Type[] { typeof(string), typeof(Hmx.Audio.UAudioEmitterCom) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Hmx.Audio.Sound), "SetGain", new Type[] { typeof(uint), typeof(float) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Hmx.Audio.Sound), "SetGain", new Type[] { typeof(uint), typeof(float), typeof(float) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(ScoreData), "GetScoreForCue", new Type[] { typeof(SongCues.Cue), typeof(float), typeof(float), typeof(float) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(ScoreKeeper), "OnSuccess", new Type[] { typeof(SongCues.Cue) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(ScoreKeeper), "OnFailure", new Type[] { typeof(SongCues.Cue), typeof(bool), typeof(bool) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(ScoreKeeper), "IncreaseStreak", null);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Target), "InitFromSpawner", new Type[] { typeof(TargetSpawner.SpawnInfo), typeof(SongCues.Cue) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Target), "OnCreated", new Type[] { typeof(Target.TargetBehavior), typeof(Target.TargetHandType) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Target), "OnDestroy", Type.EmptyTypes);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Target), "CompleteTarget", null);
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(TextPopupPool), "CreatePopup", new Type[] { typeof(Vector3), typeof(Quaternion), typeof(Vector3), typeof(string), typeof(string) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(Animation), "Play", new Type[] { typeof(string) });
            Game(h, outerPre, outerPost, innerPre, innerPost, typeof(PostprocController), "OnShotHead", new Type[] { typeof(Vector3), typeof(Gun) });

            // ── The mod's own per-frame code ──
            Mod(h, outerPre, outerPost, typeof(ExScoring), "OnUpdate", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(ExScoring), "OnLateUpdate", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(TrippyMenu), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(ExScoring), "TickGradeVisualAnimation", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(MpSession), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(MpPresence), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(MpSeatPicker), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(AvatarPreview), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(MpGameplay), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(LobbyPanel), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(Replays), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(SpectatorWindow), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(SpectatorSong), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(SpectatorTargets), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(SpectatorSounds), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(LobbyLaunchButton), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(LobbySongList), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(OnlinePlayButton), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(FolderRowManager), "TickSortLabels", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(FolderEditMode), "Update", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(RigJumpWatcher), "LateTick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(MpPresence), "LateTick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(MpSeatPicker), "LateTick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(SpectatorDiorama), "LateTick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(VirtualSongList), "Sync", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(ScrollIndicator), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(ExScoring), "EnforceLaunchPanelBlank", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(ExScoring), "SyncDisplayingDifficulty", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(CommunityMapUploadButton), "Tick", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(MarathonSetup), "Enforce", Type.EmptyTypes);
            Mod(h, outerPre, outerPost, typeof(TargetUpdateHooks), "OnSpawned", null);
            Mod(h, outerPre, outerPost, typeof(TargetUpdateHooks), "UpdatePrefix", null);
            Mod(h, outerPre, outerPost, typeof(TargetUpdateHooks), "UpdatePostfix", null);
            Mod(h, outerPre, outerPost, typeof(TargetUpdateHooks), "ChainLinePostfix", null);

            PatchMethodsOfHotPatches(h, outerPre, outerPost);

            MelonLogger.Log(Tag + $"installed: {slots.Count} methods timed, {failedPatches} failed, " +
                            $"priorities {(prioritySet ? "set" : "NOT set (HarmonyMethod has no priority field)")}, allocations from {allocSource}");
        }

        private static HarmonyMethod Hm(string name, int priority)
        {
            var hm = new HarmonyMethod(typeof(ChainPerf).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
            // Harmony 1 spells the field "prioritiy"; newer builds "priority" (field or property).
            FieldInfo f = typeof(HarmonyMethod).GetField("priority") ?? typeof(HarmonyMethod).GetField("prioritiy");
            PropertyInfo p = f == null ? typeof(HarmonyMethod).GetProperty("priority") : null;
            if (f != null) f.SetValue(hm, priority);
            else if (p != null && p.CanWrite) p.SetValue(hm, priority, null);
            else prioritySet = false;
            return hm;
        }

        private const BindingFlags AnyMethod = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static List<MethodBase> Find(Type type, string name, Type[] args)
        {
            var found = new List<MethodBase>();
            if (args != null)
            {
                MethodInfo m = type.GetMethod(name, AnyMethod, null, args, null);
                if (m != null) found.Add(m);
            }
            else
            {
                foreach (MethodInfo m in type.GetMethods(AnyMethod))
                    if (m.Name == name) found.Add(m);
            }
            if (found.Count == 0)
            {
                failedPatches++;
                MelonLogger.Log(Tag + $"not found: {type.Name}.{name}");
            }
            return found;
        }

        // Game methods timed above, as "Type|method", so each mod patch on them is timed too.
        private static readonly HashSet<string> hotMethods = new HashSet<string>();

        /// <summary>
        /// Every [HarmonyPatch] class of the mod that patches one of the timed game methods: its
        /// Prefix / Postfix is timed on its own ("[patch] Class.Prefix"), so the report says which
        /// patch costs what. These run inside the game method's outer timer, so they show as '>'.
        /// </summary>
        private static void PatchMethodsOfHotPatches(HarmonyInstance h, HarmonyMethod outerPre, HarmonyMethod outerPost)
        {
            Type[] types;
            try { types = typeof(ChainPerf).Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types; }

            foreach (Type t in types)
            {
                if (t == null || t.DeclaringType == typeof(ChainPerf) || t == typeof(ChainPerf)) continue;
                string target = null;
                try
                {
                    foreach (CustomAttributeData a in CustomAttributeData.GetCustomAttributes(t))
                    {
                        if (a.Constructor.DeclaringType == null || a.Constructor.DeclaringType.Name != "HarmonyPatch") continue;
                        IList<CustomAttributeTypedArgument> args = a.ConstructorArguments;
                        if (args.Count < 2 || !(args[0].Value is Type pt) || !(args[1].Value is string pm)) continue;
                        if (hotMethods.Contains(pt.FullName + "|" + pm)) { target = pt.Name + "." + pm; break; }
                    }
                }
                catch { continue; }
                if (target == null) continue;

                foreach (string name in new[] { "Prefix", "Postfix" })
                {
                    MethodInfo m = t.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    if (m == null) continue;
                    Slot s = AddSlot(m, "[patch] " + t.Name + "." + name, false);
                    try { h.Patch(m, outerPre, outerPost); }
                    catch (Exception e)
                    {
                        s.failed = true;
                        failedPatches++;
                        MelonLogger.Log(Tag + $"patching {s.name} ({target}) failed: {e.Message}");
                    }
                }
            }
        }

        private static void Game(HarmonyInstance h, HarmonyMethod outerPre, HarmonyMethod outerPost,
            HarmonyMethod innerPre, HarmonyMethod innerPost, Type type, string name, Type[] args)
        {
            hotMethods.Add(type.FullName + "|" + name);
            foreach (MethodBase m in Find(type, name, args))
            {
                Slot s = AddSlot(m, type.Name + "." + name + Signature(m, args), true);
                try
                {
                    h.Patch(m, outerPre, outerPost);
                    h.Patch(m, innerPre, innerPost);
                }
                catch (Exception e)
                {
                    s.failed = true;
                    failedPatches++;
                    MelonLogger.Log(Tag + $"patching {s.name} failed: {e.Message}");
                }
            }
        }

        private static void Mod(HarmonyInstance h, HarmonyMethod outerPre, HarmonyMethod outerPost, Type type, string name, Type[] args)
        {
            foreach (MethodBase m in Find(type, name, args))
            {
                Slot s = AddSlot(m, "[mod] " + type.Name + "." + name, false);
                try { h.Patch(m, outerPre, outerPost); }
                catch (Exception e)
                {
                    s.failed = true;
                    failedPatches++;
                    MelonLogger.Log(Tag + $"patching {s.name} failed: {e.Message}");
                }
            }
        }

        private static string Signature(MethodBase m, Type[] args)
        {
            // Only overloaded names need telling apart.
            if (args == null || (m.Name != "SetGain")) return "";
            var parts = new List<string>();
            foreach (ParameterInfo p in m.GetParameters()) parts.Add(p.ParameterType.Name);
            return "(" + string.Join(", ", parts.ToArray()) + ")";
        }

        private static Slot AddSlot(MethodBase m, string name, bool game)
        {
            var s = new Slot { name = name, game = game };
            slotByMethod[m] = s;
            slots.Add(s);
            return s;
        }

        // ══════════════════════════════════════════════════════════════════
        //  Session
        // ══════════════════════════════════════════════════════════════════

        private struct FrameSample
        {
            public float time, ms;
            public int targets, chainNodes;
            public float allocKB, attribKB, attribMs;
            public bool monoGc, il2Gc;
        }

        private static bool sessionActive;
        private static float sessionStart;
        private static string sessionSong;
        private static readonly List<FrameSample> frames = new List<FrameSample>(0);
        private static long fAttribTicks, fAttribBytes;
        private static int lastMonoCount;
        private static long lastAlloc, lastIl2Mem;
        private static float lastFrameTime;
        private static bool sawTargets;

        [HarmonyPatch(typeof(MenuState), "SetState", new Type[] { typeof(MenuState.State) })]
        private static class SetStatePatch
        {
            private static void Postfix(MenuState.State state)
            {
                try
                {
                    if (!installed) Install();
                    if (state == MenuState.State.Launched && !sessionActive) StartSession();
                }
                catch (Exception e)
                {
                    MelonLogger.Log(Tag + "start failed: " + e);
                }
            }
        }

        private static void StartSession()
        {
            frames.Clear();
            if (frames.Capacity < 60000) frames.Capacity = 60000; // ~8 min at 120 Hz, allocated once
            foreach (Slot s in slots)
            {
                s.calls = s.topCalls = s.modTicks = s.modBytes = s.nativeTicks = s.nativeBytes = s.orderErrors = 0;
                s.snapCalls = s.snapTopCalls = s.snapModTicks = s.snapModBytes = s.snapNativeTicks = s.snapNativeBytes = s.snapOrderErrors = 0;
                s.oT = 0;
            }
            fAttribTicks = fAttribBytes = 0;
            modDepth = 0;
            sawTargets = false;

            try
            {
                var holder = SongDataHolder.I;
                sessionSong = holder != null && holder.songData != null ? holder.songData.songID : "?";
            }
            catch { sessionSong = "?"; }

            lastFrameTime = Time.realtimeSinceStartup;
            sessionStart = lastFrameTime;
            lastMonoCount = GC.CollectionCount(0);
            lastAlloc = Bytes();
            lastIl2Mem = Il2CppUsed();
            sessionActive = true;
            MelonCoroutines.Start(SessionCo());
        }

        private static IEnumerator SessionCo()
        {
            while (ExScoring.menuState == MenuState.State.Launched)
            {
                yield return null;
                try { Sample(); }
                catch (Exception e) { MelonLogger.Log(Tag + "sample failed: " + e.Message); }
            }

            sessionActive = false;
            try { WriteReport(); }
            catch (Exception e) { MelonLogger.Log(Tag + "report failed: " + e); }
        }

        private static void Sample()
        {
            float now = Time.realtimeSinceStartup;
            float frameMs = (now - lastFrameTime) * 1000f;
            lastFrameTime = now;

            int monoCount = GC.CollectionCount(0);
            bool monoGc = monoCount != lastMonoCount;
            lastMonoCount = monoCount;

            long alloc = Bytes();
            long allocDelta = Math.Max(0, alloc - lastAlloc);
            lastAlloc = alloc;

            bool il2Gc = false;
            long il2Mem = Il2CppUsed();
            if (il2Mem >= 0 && lastIl2Mem >= 0 && il2Mem - lastIl2Mem < -Il2CppCollectDropBytes) il2Gc = true;
            lastIl2Mem = il2Mem;

            int targets = TargetUpdateHooks.LiveTargets;
            frames.Add(new FrameSample
            {
                time = now - sessionStart,
                ms = frameMs,
                targets = targets,
                chainNodes = TargetUpdateHooks.LiveChainNodes,
                allocKB = allocDelta / 1024f,
                attribKB = fAttribBytes / 1024f,
                attribMs = (float)(fAttribTicks * MsPerTick),
                monoGc = monoGc,
                il2Gc = il2Gc
            });
            fAttribTicks = fAttribBytes = 0;
            modDepth = 0; // never let an exception inside a timed call skew it for good

            // Per-method totals up to the last frame with live targets.
            if (targets > 0)
            {
                sawTargets = true;
                foreach (Slot s in slots)
                {
                    s.snapCalls = s.calls;
                    s.snapTopCalls = s.topCalls;
                    s.snapModTicks = s.modTicks;
                    s.snapModBytes = s.modBytes;
                    s.snapNativeTicks = s.nativeTicks;
                    s.snapNativeBytes = s.nativeBytes;
                    s.snapOrderErrors = s.orderErrors;
                }
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Report
        // ══════════════════════════════════════════════════════════════════

        private static void WriteReport()
        {
            int last = -1;
            for (int i = frames.Count - 1; i >= 0; i--)
                if (frames[i].targets > 0) { last = i; break; }
            if (!sawTargets || last < 0) return;

            int n = last + 1;
            float songSeconds = frames[last].time;
            if (songSeconds < MinSongSeconds) return;

            var sorted = new List<float>(n);
            for (int i = 0; i < n; i++) sorted.Add(frames[i].ms);
            sorted.Sort();
            float median = sorted[n / 2];
            float p95 = sorted[Math.Min(n - 1, (int)(n * 0.95f))];
            float p99 = sorted[Math.Min(n - 1, (int)(n * 0.99f))];
            float slowMs = median * 1.5f;

            double sumMs = 0, sumAlloc = 0, sumAttribKB = 0, sumAttribMs = 0;
            int slow = 0, slowMono = 0, slowIl2 = 0, monoFrames = 0, il2Frames = 0, maxTargets = 0, maxChain = 0;
            for (int i = 0; i < n; i++)
            {
                FrameSample f = frames[i];
                sumMs += f.ms;
                sumAlloc += f.allocKB;
                sumAttribKB += f.attribKB;
                sumAttribMs += f.attribMs;
                if (f.monoGc) monoFrames++;
                if (f.il2Gc) il2Frames++;
                if (f.targets > maxTargets) maxTargets = f.targets;
                if (f.chainNodes > maxChain) maxChain = f.chainNodes;
                if (f.ms >= slowMs)
                {
                    slow++;
                    if (f.monoGc) slowMono++;
                    if (f.il2Gc) slowIl2++;
                }
            }

            long orderErrors = 0;
            foreach (Slot s in slots) orderErrors += s.snapOrderErrors;

            var sb = new StringBuilder();
            sb.AppendLine(Tag + "===== Song performance report (v4) =====");
            sb.AppendLine($"  Song: {sessionSong}, {songSeconds:0.0} s with targets, {n} frames ({frames.Count - n} frames after the last target left out)");
            sb.AppendLine("  Settings: " + SettingsString());
            sb.AppendLine($"  Hooks: Target.Update patched={TargetUpdateHooks.UpdatePatched}, UpdateChainLineAnim patched={TargetUpdateHooks.ChainLinePatched}");
            sb.AppendLine($"  Probe: allocations from {allocSource}; priorities {(prioritySet ? "set" : "NOT set")}; " +
                          $"{failedPatches} methods not timed; outer/inner order errors {orderErrors}" +
                          (orderErrors > 0 ? " (!! mod/native split unreliable for those methods)" : ""));
            sb.AppendLine($"  Frame time: median {median:0.0} ms, avg {sumMs / n:0.0}, p95 {p95:0.0}, p99 {p99:0.0}, worst {sorted[n - 1]:0.0}");
            sb.AppendLine($"  Slow frames (>= 1.5x median = {slowMs:0.0} ms): {slow} ({100.0 * slow / n:0.0}%), with a Mono GC: {slowMono}, with an IL2CPP GC: {slowIl2}");
            sb.AppendLine($"  GC: Mono {monoFrames} frames with a collection ({monoFrames / songSeconds:0.0}/s), IL2CPP {(il2Available ? il2Frames + " detected" : "not tracked")}");
            sb.AppendLine($"  Live targets: max {maxTargets}, max chain nodes {maxChain}");
            sb.AppendLine($"  Mono allocations, main thread: {sumAlloc / songSeconds:0} KB/s total; " +
                          $"in timed mod code {sumAttribKB / songSeconds:0} KB/s ({sumAttribMs / n:0.00} ms/frame); " +
                          $"not attributed {(sumAlloc - sumAttribKB) / songSeconds:0} KB/s (Harmony wrappers, coroutines, untimed code)");

            AppendTimeline(sb, n, slowMs);
            AppendDensityTable(sb, n, slowMs);
            AppendSlots(sb, n, songSeconds);
            AppendWorstFrames(sb, n);

            sb.Append(Tag + "====================================");
            MelonLogger.Log(sb.ToString());
        }

        private const float TimelineSeconds = 20f;

        /// <summary>Song time in 20 s windows: does it get worse as the song goes on?</summary>
        private static void AppendTimeline(StringBuilder sb, int n, float slowMs)
        {
            sb.AppendLine($"  By song time ({TimelineSeconds:0} s windows, avg per frame):");
            sb.AppendLine("    from     frames  frame ms  slow %  Mono GC/s  targets  chain  alloc KB  timed-mod ms");
            int k = 0;
            while (k < n)
            {
                float from = (float)Math.Floor(frames[k].time / TimelineSeconds) * TimelineSeconds;
                float to = from + TimelineSeconds;
                int count = 0, slow = 0, gc = 0;
                double ms = 0, targets = 0, chain = 0, alloc = 0, mod = 0;
                while (k < n && frames[k].time < to)
                {
                    FrameSample f = frames[k++];
                    count++;
                    if (f.ms >= slowMs) slow++;
                    if (f.monoGc) gc++;
                    ms += f.ms;
                    targets += f.targets;
                    chain += f.chainNodes;
                    alloc += f.allocKB;
                    mod += f.attribMs;
                }
                if (count == 0) continue;
                sb.AppendLine($"    {from,5:0}s  {count,7}  {ms / count,8:0.0}  {100.0 * slow / count,6:0.0}  {gc / TimelineSeconds,9:0.0}  " +
                              $"{targets / count,7:0}  {chain / count,5:0}  {alloc / count,8:0.0}  {mod / count,12:0.00}");
            }
        }

        private static readonly int[] BucketFloors = { 0, 1, 25, 50, 100, 200 };

        private static void AppendDensityTable(StringBuilder sb, int n, float slowMs)
        {
            int b = BucketFloors.Length;
            var count = new int[b];
            var slow = new int[b];
            var gc = new int[b];
            var ms = new double[b];
            var targets = new double[b];
            var alloc = new double[b];
            var attrib = new double[b];
            var attribMs = new double[b];

            for (int k = 0; k < n; k++)
            {
                FrameSample f = frames[k];
                int i = b - 1;
                while (i > 0 && f.chainNodes < BucketFloors[i]) i--;
                count[i]++;
                if (f.ms >= slowMs) slow[i]++;
                if (f.monoGc) gc[i]++;
                ms[i] += f.ms;
                targets[i] += f.targets;
                alloc[i] += f.allocKB;
                attrib[i] += f.attribKB;
                attribMs[i] += f.attribMs;
            }

            sb.AppendLine("  By live chain nodes (avg per frame):");
            sb.AppendLine("    chain nodes  frames  frame ms  slow %  Mono GC %  targets  alloc KB  timed-mod KB  other KB  timed-mod ms");
            for (int i = 0; i < b; i++)
            {
                if (count[i] == 0) continue;
                string label = i == 0 ? "0" : i == b - 1 ? BucketFloors[i] + "+" : $"{BucketFloors[i]}-{BucketFloors[i + 1] - 1}";
                double c = count[i];
                sb.AppendLine($"    {label,-11}  {count[i],6}  {ms[i] / c,8:0.0}  {100.0 * slow[i] / c,6:0.0}  {100.0 * gc[i] / c,9:0.0}  {targets[i] / c,7:0}  " +
                              $"{alloc[i] / c,8:0.0}  {attrib[i] / c,12:0.0}  {(alloc[i] - attrib[i]) / c,8:0.0}  {attribMs[i] / c,12:0.00}");
            }
        }

        private static void AppendSlots(StringBuilder sb, int n, float songSeconds)
        {
            var list = new List<Slot>();
            foreach (Slot s in slots) if (s.snapCalls > 0) list.Add(s);
            list.Sort((a, c) => c.snapModBytes != a.snapModBytes
                ? c.snapModBytes.CompareTo(a.snapModBytes)
                : c.snapModTicks.CompareTo(a.snapModTicks));

            sb.AppendLine($"  Timed methods, by mod allocations (top {SlotLines}; '>' = always called inside another timed call, already in its parent):");
            sb.AppendLine("      method                                          calls/frame  mod KB/s  mod B/call  mod us/frame  native us/frame");
            for (int k = 0; k < list.Count && k < SlotLines; k++)
            {
                Slot s = list[k];
                string nested = s.snapTopCalls == 0 ? ">" : " ";
                string native = s.game ? $"{s.snapNativeTicks * MsPerTick * 1000.0 / n,15:0.0}" : $"{"-",15}";
                sb.AppendLine($"    {nested} {Trim(s.name, 48),-48}  {(double)s.snapCalls / n,11:0.00}  {s.snapModBytes / 1024.0 / songSeconds,8:0.0}  " +
                              $"{(double)s.snapModBytes / s.snapCalls,10:0}  {s.snapModTicks * MsPerTick * 1000.0 / n,12:0.0}  {native}" +
                              (s.snapOrderErrors > 0 ? $"  !! {s.snapOrderErrors} order errors" : ""));
            }

            var silent = new List<string>();
            foreach (Slot s in slots) if (s.failed) silent.Add(s.name);
            if (silent.Count > 0) sb.AppendLine("    Not timed (patch failed): " + string.Join(", ", silent.ToArray()));
        }

        private static string Trim(string s, int max) => s.Length <= max ? s : s.Substring(0, max - 1) + "…";

        private static void AppendWorstFrames(StringBuilder sb, int n)
        {
            var idx = new List<int>(n);
            for (int i = 0; i < n; i++) idx.Add(i);
            idx.Sort((a, c) => frames[c].ms.CompareTo(frames[a].ms));

            sb.AppendLine($"  Worst {Math.Min(WorstFrameLines, n)} frames:");
            for (int k = 0; k < WorstFrameLines && k < n; k++)
            {
                FrameSample f = frames[idx[k]];
                string gc = f.monoGc && f.il2Gc ? "Mono+IL2CPP GC" : f.monoGc ? "Mono GC" : f.il2Gc ? "IL2CPP GC" : "-";
                sb.AppendLine($"    +{f.time,7:0.00}s {f.ms,6:0.0} ms | targets {f.targets,4} (chain {f.chainNodes,4}) | " +
                              $"alloc {f.allocKB,6:0.0} KB (timed mod {f.attribKB:0.0} KB, {f.attribMs:0.00} ms) | {gc}");
            }
        }

        private static string SettingsString()
        {
            try
            {
                return $"chainArrow={Config.EnableChainArrow} arrowStyle={Config.ChainArrowStyle} " +
                       $"chainLineColorMode={Config.ChainLineColorMode} linear={Config.LinearCalculation} debugLogs={Config.DebugLogs}";
            }
            catch { return "?"; }
        }
    }
}