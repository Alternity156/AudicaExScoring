using System;
using System.Collections.Generic;
using System.Text;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// Always-on diagnostics for the song list ("the song list vanished until a reboot" reports).
    ///
    /// - Event(): records a breadcrumb in an in-memory ring buffer (last <see cref="Capacity"/>
    ///   entries). Not written to the log by itself (only echoed through DebugLog when Enable Logs
    ///   is on), so it costs next to nothing.
    /// - Error(): an exception in a song list path. Always logged (MelonLogger.LogError), throttled
    ///   per source so a per-frame failure can't flood the log.
    /// - Warn(): an anomaly. Always logged, with the recent event history.
    /// - Tick(): watchdog, once a second while on the song page. If the list stays empty or hidden
    ///   for <see cref="EmptyGraceSeconds"/>, it writes one report (state snapshot + event history),
    ///   even with Enable Logs off, then a "recovered" line if the list comes back.
    /// - Dump(): the same report on demand (F8).
    ///
    /// None of this runs during gameplay: the watchdog only looks at the song page.
    /// </summary>
    internal static class SongListDiag
    {
        private const int Capacity = 150;
        private const float CheckInterval = 1f;
        private const float EmptyGraceSeconds = 2.5f;
        private const float ErrorThrottleSeconds = 5f;

        private static readonly string[] ring = new string[Capacity];
        private static int head;
        private static int count;

        private static readonly Dictionary<string, float> lastErrorTime = new Dictionary<string, float>();
        private static readonly Dictionary<string, int> suppressedErrors = new Dictionary<string, int>();

        private static float nextCheck;
        private static float emptySince = -1f;   // realtime the list was first seen empty, -1 = healthy
        private static bool reported;            // a report was written for the current empty stretch
        private static string lastReason;

        // ── Breadcrumbs ───────────────────────────────────────────────────────

        public static void Event(string message)
        {
            string stamp;
            try { stamp = $"{DateTime.Now:HH:mm:ss.fff} f{Time.frameCount}"; }
            catch { stamp = "?"; }

            // The same message again (e.g. "pool exhausted" every frame): fold it into the previous
            // entry instead of pushing the rest of the history out of the buffer.
            if (count > 0 && message == lastMessage)
            {
                repeats++;
                ring[(head - 1 + Capacity) % Capacity] = $"{firstStamp} {message} (x{repeats + 1}, last {stamp})";
                return;
            }

            lastMessage = message;
            firstStamp = stamp;
            repeats = 0;

            ring[head] = stamp + " " + message;
            head = (head + 1) % Capacity;
            if (count < Capacity) count++;

            DebugLog.Log("[SongListDiag] " + message);
        }

        private static string lastMessage;
        private static string firstStamp;
        private static int repeats;

        public static void Error(string source, Exception e)
        {
            Event($"ERROR in {source}: {e?.GetType().Name}: {e?.Message}"); // repeats fold into one entry

            float now = Time.realtimeSinceStartup;
            if (lastErrorTime.TryGetValue(source, out float last) && now - last < ErrorThrottleSeconds)
            {
                suppressedErrors.TryGetValue(source, out int n);
                suppressedErrors[source] = n + 1;
                return;
            }
            lastErrorTime[source] = now;

            suppressedErrors.TryGetValue(source, out int skipped);
            suppressedErrors[source] = 0;

            MelonLogger.LogError($"[SongListDiag] Exception in {source}" +
                                 (skipped > 0 ? $" ({skipped} more since the last report)" : "") +
                                 ": " + e);
        }

        public static void Warn(string message, bool withHistory)
        {
            Event("WARN " + message);
            var sb = new StringBuilder();
            sb.Append("[SongListDiag] WARNING: ").Append(message);
            if (withHistory)
            {
                sb.AppendLine();
                AppendHistory(sb);
            }
            MelonLogger.Log(sb.ToString());
        }

        // ── Watchdog ──────────────────────────────────────────────────────────

        /// <summary>Called every LateUpdate (after VirtualSongList.Sync). Only checks once a second.</summary>
        public static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            if (now < nextCheck) return;
            nextCheck = now + CheckInterval;

            try
            {
                if (MenuState.GetState() != MenuState.State.SongPage)
                {
                    // Left the page: forget the current stretch (a report already written stays written).
                    if (emptySince >= 0f && reported)
                        Event($"Left the song page while the list was still empty ({now - emptySince:0.0}s)");
                    emptySince = -1f;
                    reported = false;
                    return;
                }

                string reason = VirtualSongList.EmptyReason();
                if (reason == null)
                {
                    if (emptySince >= 0f)
                    {
                        if (reported)
                            MelonLogger.Log($"[SongListDiag] Song list recovered after {now - emptySince:0.0}s.");
                        Event($"List healthy again after {now - emptySince:0.0}s (was: {lastReason})");
                    }
                    emptySince = -1f;
                    reported = false;
                    return;
                }

                if (emptySince < 0f)
                {
                    emptySince = now;
                    lastReason = reason;
                    Event("Watchdog: list looks empty: " + reason);
                    return;
                }

                if (!reported && now - emptySince >= EmptyGraceSeconds)
                {
                    reported = true;
                    WriteReport($"Song list has been empty/hidden on the song page for {now - emptySince:0.0}s: {reason}");
                }
            }
            catch (Exception e)
            {
                Error("SongListDiag.Tick", e);
            }
        }

        /// <summary>Manual dump (F8).</summary>
        public static void Dump()
        {
            string reason = null;
            try { reason = VirtualSongList.EmptyReason(); } catch { }
            WriteReport("Manual dump (F8). Empty check: " + (reason ?? "list looks fine"));
        }

        private static void WriteReport(string headline)
        {
            var sb = new StringBuilder();
            sb.AppendLine("[SongListDiag] ===== SONG LIST REPORT =====");
            sb.AppendLine(headline);

            sb.AppendLine("-- Menu --");
            Safe(sb, () => $"MenuState={MenuState.GetState()}, ExScoring.menuState={ExScoring.menuState}");
            Safe(sb, () => $"Config: DebugLogs={Config.DebugLogs}, WrapSongList={Config.WrapSongList}, ExType={Config.ExType}");

            sb.AppendLine("-- Songs / folders --");
            Safe(sb, SongFolderManager.DiagState);

            sb.AppendLine("-- FolderRowManager --");
            Safe(sb, FolderRowManager.DiagState);

            sb.AppendLine("-- VirtualSongList --");
            Safe(sb, VirtualSongList.DiagState);

            AppendHistory(sb);
            sb.Append("[SongListDiag] ===== END REPORT =====");
            MelonLogger.Log(sb.ToString());
        }

        private static void Safe(StringBuilder sb, Func<string> f)
        {
            try { sb.AppendLine(f()); }
            catch (Exception e) { sb.AppendLine("  (failed: " + e.GetType().Name + ": " + e.Message + ")"); }
        }

        private static void AppendHistory(StringBuilder sb)
        {
            sb.AppendLine($"-- Last {count} song list events (oldest first) --");
            int start = (head - count + Capacity) % Capacity;
            for (int i = 0; i < count; i++)
                sb.Append("  ").AppendLine(ring[(start + i) % Capacity]);
        }

        // ── Formatting helpers (Vector3.ToString(format) is unreliable under Il2Cpp interop) ──

        public static string V3(Vector3 v) => $"({v.x:0.##}, {v.y:0.##}, {v.z:0.##})";

        public static string Obj(UnityEngine.Object o)
        {
            if ((object)o == null) return "null";
            try { return o == null ? "DESTROYED" : "'" + o.name + "'"; }
            catch { return "DESTROYED?"; }
        }

        public static string GoState(GameObject go)
        {
            if ((object)go == null) return "null";
            try
            {
                if (go == null) return "DESTROYED";
                return $"'{go.name}' activeSelf={go.activeSelf} activeInHierarchy={go.activeInHierarchy}";
            }
            catch (Exception e) { return "error " + e.Message; }
        }

        /// <summary>Path of a transform up to its root, for "where did the list end up" questions.</summary>
        public static string PathOf(Transform t)
        {
            if ((object)t == null) return "null";
            try
            {
                if (t == null) return "DESTROYED";
                var parts = new List<string>();
                for (Transform c = t; c != null && parts.Count < 12; c = c.parent) parts.Add(c.name);
                parts.Reverse();
                return string.Join("/", parts);
            }
            catch (Exception e) { return "error " + e.Message; }
        }
    }
}