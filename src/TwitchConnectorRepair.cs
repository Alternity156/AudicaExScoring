using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using Harmony;
using MelonLoader;

namespace ExScoringMod
{
    /// <summary>
    /// Repairs TwitchConnectorMod's IRC client from the outside (its source is not ours to change).
    ///
    /// The connector's read loop only calls ReadLine() while NetworkStream.DataAvailable is true. The
    /// StreamReader pulls whole socket chunks, so when Twitch sends several lines in one packet the
    /// later ones sit in the reader's buffer while DataAvailable is false, stuck until the next packet
    /// (or forever in a quiet chat). It also never handles a disconnect, and both of its threads
    /// busy-spin.
    ///
    /// Two Harmony prefixes replace its two thread bodies (TwitchIRC.IRCInputProcedure and
    /// IRCOutputProcedure), keeping the same behaviour towards the connector and SongRequest:
    ///   - read: blocking ReadLine, PRIVMSG lines into the connector's receivedMsgs (its OnUpdate still
    ///     raises the chat event), PING/PONG, auth failure callback, JOIN after 001, and reconnect with
    ///     backoff when the connection drops (never after an auth failure).
    ///   - write: no busy-wait, and only chat lines (PRIVMSG) keep the connector's 1.75 s spacing;
    ///     PONG and other commands go out at once.
    /// A postfix on TwitchIRC.SendMsg reports what the connector sends, so TwitchChatFix can show the
    /// streamer's own lines (SongRequest replies) in the in-game chat.
    ///
    /// The patches must be in place before the connector starts its threads. It first validates its
    /// token over the network, so applying from OnApplicationStart is in time; if not, LoopInstalled stays
    /// false and TwitchChatFix doesn't use the connector.
    /// </summary>
    internal static class TwitchConnectorRepair
    {
        private const int ChatSpacingMs = 1750;      // the connector's own spacing between chat lines
        private const int ReadTimeoutMs = 7 * 60 * 1000; // Twitch PINGs about every 5 minutes
        private const int IdleSleepMs = 15;

        private static bool applied;

        public static Type ConnectorModType { get; private set; }
        public static Type IrcType { get; private set; }
        public static Type ParsedMessageType { get; private set; }

        private static FieldInfo stopThreadsField;
        private static FieldInfo commandQueueField;
        private static FieldInfo receivedMsgsField;
        private static FieldInfo logRawField;
        private static FieldInfo authFailedField;
        private static FieldInfo channelNameField;
        private static FieldInfo nickNameField;
        private static MethodInfo sendCommandMethod;
        private static MethodInfo enableMethod;

        private static volatile bool inputLoopRan;
        private static volatile bool joined;
        private static volatile bool authFailed;
        private static volatile string joinedChannel;

        /// <summary>TwitchConnectorMod is loaded.</summary>
        public static bool IsPresent => IrcType != null;

        /// <summary>Our read loop is the one running (the patch was in place before the connector connected).</summary>
        public static bool LoopInstalled => inputLoopRan;

        /// <summary>Connected and joined to the channel through our read loop.</summary>
        public static bool IsJoined => joined;

        /// <summary>The channel the connector joined (lowercase, no '#'); null before the first join.</summary>
        public static string JoinedChannel => joinedChannel;

        /// <summary>Twitch rejected the connector's token this session.</summary>
        public static bool AuthFailed => authFailed;

        public static void Apply()
        {
            if (applied) return;
            applied = true;

            ConnectorModType = FindType("TwitchConnectorMod.TwitchConnectorMod");
            IrcType = FindType("TwitchConnectorMod.TwitchIRC");
            ParsedMessageType = FindType("TwitchConnectorMod.ParsedTwitchMessage");
            if (ConnectorModType == null || IrcType == null || ParsedMessageType == null)
            {
                IrcType = null;
                DebugLog.Log("[TwitchConnectorRepair] TwitchConnectorMod not found; nothing to repair.");
                return;
            }

            const BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            stopThreadsField = IrcType.GetField("stopThreads", inst);
            commandQueueField = IrcType.GetField("commandQueue", inst);
            receivedMsgsField = IrcType.GetField("receivedMsgs", inst);
            logRawField = IrcType.GetField("logRawMessages", inst);
            authFailedField = IrcType.GetField("AuthFailedCallback", inst);
            channelNameField = IrcType.GetField("channelName", inst);
            nickNameField = IrcType.GetField("nickName", inst);
            sendCommandMethod = IrcType.GetMethod("SendCommand", inst, null, new[] { typeof(string) }, null);
            enableMethod = IrcType.GetMethod("Enable", inst, null, Type.EmptyTypes, null);

            MethodInfo inputTarget = IrcType.GetMethod("IRCInputProcedure", inst, null,
                new[] { typeof(TextReader), typeof(NetworkStream) }, null);
            MethodInfo outputTarget = IrcType.GetMethod("IRCOutputProcedure", inst, null,
                new[] { typeof(TextWriter) }, null);
            MethodInfo sendMsgTarget = IrcType.GetMethod("SendMsg", inst, null, new[] { typeof(string) }, null);

            if (stopThreadsField == null || commandQueueField == null || receivedMsgsField == null
                || sendCommandMethod == null || enableMethod == null || channelNameField == null
                || inputTarget == null || outputTarget == null)
            {
                IrcType = null;
                MelonLogger.LogError("[TwitchConnectorRepair] TwitchConnectorMod has an unexpected layout; repair disabled.");
                return;
            }

            try
            {
                HarmonyInstance harmony = HarmonyInstance.Create("ExScoring.TwitchConnectorRepair");
                harmony.Patch(inputTarget, new HarmonyMethod(typeof(TwitchConnectorRepair)
                    .GetMethod(nameof(InputPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                harmony.Patch(outputTarget, new HarmonyMethod(typeof(TwitchConnectorRepair)
                    .GetMethod(nameof(OutputPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                if (sendMsgTarget != null)
                    harmony.Patch(sendMsgTarget, null, new HarmonyMethod(typeof(TwitchConnectorRepair)
                        .GetMethod(nameof(SendMsgPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
                DebugLog.Log("[TwitchConnectorRepair] TwitchConnectorMod IRC loops patched.");
            }
            catch (Exception e)
            {
                IrcType = null;
                MelonLogger.LogError("[TwitchConnectorRepair] Failed to patch TwitchConnectorMod: " + e.Message);
            }
        }

        // ── Read loop ──────────────────────────────────────────────────────────────

        // Replaces TwitchIRC.IRCInputProcedure(TextReader input, NetworkStream networkStream).
        private static bool InputPrefix(object __instance, TextReader input, NetworkStream networkStream)
        {
            inputLoopRan = true;
            try
            {
                RunInput(__instance, input, networkStream);
            }
            catch (Exception e)
            {
                joined = false;
                MelonLogger.LogError("[TwitchConnectorRepair] Read loop stopped: " + e.Message);
            }
            return false;
        }

        private static void RunInput(object irc, TextReader input, NetworkStream networkStream)
        {
            try { networkStream.ReadTimeout = ReadTimeoutMs; } catch { }

            var received = (List<string>)receivedMsgsField.GetValue(irc);
            bool dropped = false;

            while (!Stopped(irc))
            {
                string line;
                try { line = input.ReadLine(); }
                catch (IOException) { line = null; }            // read timeout or socket closed
                catch (ObjectDisposedException) { line = null; }
                if (line == null) { dropped = true; break; }
                if (line.Length == 0) continue;

                if (logRawField != null && (bool)logRawField.GetValue(irc))
                    MelonLogger.Log("Twitch IRC: " + line);

                if (line.Contains("PRIVMSG #"))
                {
                    lock (received) received.Add(line);
                    continue;
                }

                if (line.StartsWith("PING", StringComparison.Ordinal))
                {
                    SendCommand(irc, "PONG" + line.Substring(4));
                    continue;
                }

                if (line.Contains("Login authentication failed") ||
                    line.Contains("Login unsuccessful") ||
                    line.Contains("Improperly formatted auth"))
                {
                    authFailed = true;
                    MelonLogger.Log("Twitch login failed - the chat token was rejected.");
                    try { (authFailedField?.GetValue(irc) as Action)?.Invoke(); } catch { }
                    continue;
                }

                string[] parts = line.Split(' ');
                if (parts.Length > 1)
                {
                    if (parts[1] == "001")
                    {
                        SendCommand(irc, "JOIN #" + (string)channelNameField.GetValue(irc));
                        MelonLogger.Log("Connected to Twitch.");
                    }
                    else if (parts[1] == "JOIN")
                    {
                        // Without the membership capability the only JOIN Twitch sends is our own.
                        joined = true;
                        if (parts.Length > 2) joinedChannel = parts[2].TrimStart('#').Trim().ToLowerInvariant();
                        DebugLog.Log("[TwitchConnectorRepair] Joined " + (parts.Length > 2 ? parts[2] : "channel"));
                    }
                }
            }

            joined = false;
            try { networkStream.Close(); } catch { }   // also ends this connection's write loop

            if (dropped && !Stopped(irc) && !authFailed)
                Reconnect(irc);
        }

        private static void Reconnect(object irc)
        {
            int delayMs = 2000;
            while (!Stopped(irc) && !authFailed)
            {
                MelonLogger.Log("[TwitchConnectorRepair] Twitch chat connection lost; reconnecting in " + (delayMs / 1000) + " s.");
                for (int waited = 0; waited < delayMs && !Stopped(irc); waited += 250)
                    Thread.Sleep(250);
                if (Stopped(irc)) return;

                try
                {
                    // Opens a new socket, starts new read/write threads (ours, via the patches) and logs in.
                    enableMethod.Invoke(irc, null);
                    return;
                }
                catch (Exception e)
                {
                    Exception inner = e.InnerException ?? e;
                    MelonLogger.Log("[TwitchConnectorRepair] Reconnect failed: " + inner.Message);
                    delayMs = Math.Min(delayMs * 2, 60000);
                }
            }
        }

        // ── Write loop ─────────────────────────────────────────────────────────────

        // Replaces TwitchIRC.IRCOutputProcedure(TextWriter output).
        private static bool OutputPrefix(object __instance, TextWriter output)
        {
            try
            {
                RunOutput(__instance, output);
            }
            catch (Exception e)
            {
                MelonLogger.LogError("[TwitchConnectorRepair] Write loop stopped: " + e.Message);
            }
            return false;
        }

        private static void RunOutput(object irc, TextWriter output)
        {
            var queue = (Queue<string>)commandQueueField.GetValue(irc);
            var sinceChat = new Stopwatch();

            while (!Stopped(irc) && !IsDead(output))
            {
                string cmd = null;
                lock (queue)
                {
                    if (queue.Count > 0)
                    {
                        string next = queue.Peek();
                        bool isChat = next != null && next.StartsWith("PRIVMSG ", StringComparison.Ordinal);
                        if (!isChat || !sinceChat.IsRunning || sinceChat.ElapsedMilliseconds >= ChatSpacingMs)
                        {
                            cmd = queue.Dequeue();
                            if (isChat) sinceChat.Restart();
                        }
                    }
                }

                if (cmd == null)
                {
                    Thread.Sleep(IdleSleepMs);
                    continue;
                }

                if (logRawField != null && (bool)logRawField.GetValue(irc))
                    MelonLogger.Log("Twitch IRC SEND: " + cmd);

                try
                {
                    output.WriteLine(cmd);
                    output.Flush();
                }
                catch (Exception)
                {
                    break; // the connection is gone; the read loop reconnects
                }
            }
        }

        // This writer's connection was closed by its read loop (reconnect started a new one).
        private static bool IsDead(TextWriter output)
        {
            var sw = output as StreamWriter;
            if (sw == null) return false;
            try
            {
                Stream s = sw.BaseStream;
                return s == null || !s.CanWrite;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }

        // ── Own messages ───────────────────────────────────────────────────────────

        // Postfix on TwitchIRC.SendMsg(string msg). Not reached when SongRequestInterceptor suppresses a
        // message (its prefix skips TwitchConnectorMod.SendMessage, so SendMsg is never called).
        private static void SendMsgPostfix(object __instance, string msg)
        {
            try
            {
                if (string.IsNullOrEmpty(msg)) return;
                string channel = channelNameField.GetValue(__instance) as string;
                string nick = nickNameField?.GetValue(__instance) as string;
                if (string.IsNullOrEmpty(channel) || string.IsNullOrEmpty(nick)) return;
                TwitchChatFix.QueueOwnMessage(nick, channel, msg);
            }
            catch (Exception e)
            {
                DebugLog.Log("[TwitchConnectorRepair] SendMsg postfix failed: " + e.Message);
            }
        }

        // ── Helpers ────────────────────────────────────────────────────────────────

        private static bool Stopped(object irc)
        {
            try { return (bool)stopThreadsField.GetValue(irc); }
            catch { return true; }
        }

        private static void SendCommand(object irc, string cmd)
        {
            try { sendCommandMethod.Invoke(irc, new object[] { cmd }); }
            catch (Exception e) { DebugLog.Log("[TwitchConnectorRepair] SendCommand failed: " + e.Message); }
        }

        private static Type FindType(string fullName)
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = null;
                try { t = asm.GetType(fullName); }
                catch { }
                if (t != null) return t;
            }
            return null;
        }
    }
}