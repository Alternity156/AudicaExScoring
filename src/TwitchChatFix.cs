using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Harmony;
using MelonLoader;
using TwitchChatter;
using UnhollowerBaseLib;

namespace ExScoringMod
{
    /// <summary>
    /// Fixes the in-game Twitch chat (TwitchChatter) dropping messages, and feeds it from
    /// TwitchConnectorMod when that mod is connected.
    ///
    /// The bug: the read thread stores every line Twitch sends (chat, PING, notices...) in a 100-slot
    /// ring (TwitchChatStream.m_chat_msg_buffer) and wraps its write cursor to 0 at the end.
    /// TwitchChatClientInternal.ProcessStream only reads when read &lt; write; after a wrap it just sets
    /// read = write, so every wrap throws away the unread lines at the end and the start of the ring.
    /// See claude/Twitch-Chat-Missed-Messages-Findings.md.
    ///
    /// The fix: a prefix on ProcessStream reads the pending lines itself (wrap included), marks them read
    /// so the original sees nothing new, and handles each one the way ProcessStream does (tokenize, then
    /// server handling, server/chat/whisper listeners). The original still runs for the connection state,
    /// its keep-alive ping and the outgoing queue. Only once connected (CapabilitiesAcknowledged); the
    /// login handshake is left to the original.
    ///
    /// Bridge: while TwitchConnectorMod is joined through our repaired read loop, native chat lines are
    /// dropped and the connector's lines are shown instead (its channel wins over the game's setting).
    /// The streamer's own lines, which Twitch doesn't echo to the sender, are added when the connector
    /// sends them. Whispers and server lines still come from the native connection.
    ///
    /// Emotes: every chat line goes through TwitchEmotes.Submit, which rewrites its emotes tag
    /// (Twitch, BTTV, FFZ, 7TV) and hands it back to DeliverChatLine once its images are loaded.
    /// Other lines have their emotes tag emptied before tokenize, whose Int32.Parse throws on
    /// Twitch's newer "emotesv2_" IDs.
    ///
    /// Byref struct calls (tokenize, the listener delegates) go through il2cpp_runtime_invoke directly
    /// with pointers into GC-allocated boxes: the unhollowed wrappers pass the box pointer for "ref
    /// struct" parameters where il2cpp expects the struct's data.
    /// </summary>
    internal static class TwitchChatFix
    {
        [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr il2cpp_runtime_invoke(IntPtr method, IntPtr obj, IntPtr args, ref IntPtr exc);

        // TwitchServerMessage.TwitchServerMessageType values (see the dump).
        private const int ServerNone = -1;
        private const int ServerConnectionError = 1;
        private const int ServerInvalidOAuth = 2;
        private const int ServerBadCredentials = 3;
        private const int ServerAuthAcknowledged = 500;
        private const int ServerCapsAcknowledged = 501;
        private const int ServerPing = 502;
        // TwitchChatMessage.TwitchChatMessageType values.
        private const int ChatUserMessage = 0;
        private const int ChatWhisper = 1;

        private static bool initialized;
        private static bool nativeResolved;
        private static bool nativeReady;
        private static bool broken;            // an unexpected error turned the fix off for the session
        private static bool connectorWired;    // subscribed to TwitchConnectorMod's chat event
        private static bool warnedLateConnector;

        private static IntPtr tokenizeMethod;
        private static IntPtr chatInvokeMethod;
        private static IntPtr whisperInvokeMethod;
        private static IntPtr serverInvokeMethod;
        private static IntPtr chatMessageClass;
        private static IntPtr serverMessageClass;

        private static FieldInfo rawMessageField;   // TwitchConnectorMod.ParsedTwitchMessage.RawMessage

        private static readonly List<string> pending = new List<string>(128);
        private static readonly Queue<string> ownMessages = new Queue<string>();

        /// <summary>The in-game chat shows TwitchConnectorMod's messages instead of its own connection's.</summary>
        public static bool BridgeActive => connectorWired && TwitchConnectorRepair.IsJoined && !broken;

        /// <summary>The game's chat client is running (Show Chat is on).</summary>
        public static bool ChatEnabled
        {
            get
            {
                TwitchChatClientInternal ci = TwitchChatClientInternal._singleton;
                return ci != null && ci._isInitialized;
            }
        }

        public static void Init()
        {
            if (initialized) return;
            initialized = true;

            TwitchEmotes.Init();
            TwitchConnectorRepair.Apply();
            if (TwitchConnectorRepair.IsPresent)
                WireConnector();
        }

        /// <summary>Called from ExScoring.OnUpdate.</summary>
        public static void Tick()
        {
            if (ownMessages.Count == 0) return;

            List<string> lines = null;
            lock (ownMessages)
            {
                if (ownMessages.Count > 0)
                {
                    lines = new List<string>(ownMessages);
                    ownMessages.Clear();
                }
            }
            if (lines == null || !BridgeActive) return;

            foreach (string line in lines)
                TwitchEmotes.Submit(line);
        }

        // ── Native ring fix ────────────────────────────────────────────────────────

        [HarmonyPatch(typeof(TwitchChatClientInternal), "ProcessStream")]
        public static class ProcessStreamPatch
        {
            public static void Prefix(TwitchChatClientInternal __instance)
            {
                if (broken || __instance == null) return;
                try
                {
                    DrainNativeBuffer(__instance);
                }
                catch (Exception e)
                {
                    broken = true;
                    MelonLogger.LogError("[TwitchChatFix] Disabled after an error, the in-game chat is back to its own handling: " + e);
                }
            }
        }

        private static void DrainNativeBuffer(TwitchChatClientInternal ci)
        {
            TwitchChatServerConnection conn = ci._serverConnection;
            if (conn == null || conn._state != TwitchChatServerConnection.ConnectionState.CapabilitiesAcknowledged)
                return;
            TwitchChatStream stream = conn._stream;
            if (stream == null) return;
            Il2CppStringArray buffer = stream.m_chat_msg_buffer;
            if (buffer == null) return;

            int length = buffer.Length;
            int read = stream.m_chat_read_cursor;
            int write = stream.m_chat_write_cursor; // single snapshot; the read thread keeps writing after it
            if (read == write || length <= 0) return;
            if (read < 0 || read >= length || write < 0 || write >= length)
            {
                stream.m_chat_read_cursor = write;
                return;
            }
            if (!EnsureNative()) return;

            pending.Clear();
            for (int i = read; i != write; i = (i + 1) % length)
            {
                string line = buffer[i];
                if (!string.IsNullOrEmpty(line)) pending.Add(line);
            }
            // The original ProcessStream now finds nothing new to read.
            stream.m_chat_read_cursor = write;

            if (write < read)
                DebugLog.Log("[TwitchChatFix] Ring wrapped: handled " + pending.Count + " lines the game would have dropped.");

            for (int i = 0; i < pending.Count; i++)
            {
                // One bad line must not turn the whole fix off.
                try { HandleNativeLine(ci, conn, pending[i]); }
                catch (Exception e) { DebugLog.Log("[TwitchChatFix] Line skipped (" + e.Message + "): " + pending[i]); }
            }
            pending.Clear();
        }

        // Same per-line handling as TwitchChatClientInternal.ProcessStream. Chat lines (PRIVMSG) go
        // to the chat listeners through TwitchEmotes instead; the server side still sees them.
        private static void HandleNativeLine(TwitchChatClientInternal ci, TwitchChatServerConnection conn, string line)
        {
            TwitchEmotes.ObserveServerLine(line);
            bool privmsg = IsPrivmsg(line);

            Tokenized t = Tokenize(TwitchEmotes.StripEmotesTag(line));
            if (t == null) return;

            int serverType = (int)t.Server.type;
            if (serverType != ServerNone)
            {
                if (serverType == ServerAuthAcknowledged)
                {
                    conn.acknowledgeAuthentication();
                }
                else if (serverType == ServerConnectionError || serverType == ServerInvalidOAuth || serverType == ServerBadCredentials)
                {
                    DebugLog.Log("[TwitchChatFix] Native chat connection error (" + serverType + "): " + t.Server.rawText);
                    KillConnection(conn);
                }
                else if (serverType == ServerCapsAcknowledged)
                {
                    if (conn._state == TwitchChatServerConnection.ConnectionState.RequestingCapabilities)
                        conn._capsAcknowledged = conn._capsAcknowledged + 1;
                }
                else
                {
                    NotifyChannelJoined(ci, t.Server.rawText);
                    if (serverType == ServerPing)
                        ci.QueueOutgoingMessage(PongFor(line));
                }

                InvokeAll(ci._serverMessageListeners, serverInvokeMethod, t.ServerData);
            }

            int chatType = (int)t.Chat.type;
            if (privmsg)
            {
                // While bridged, chat comes from TwitchConnectorMod instead.
                if (!BridgeActive)
                    TwitchEmotes.Submit(line);
            }
            else if (chatType == ChatUserMessage)
            {
                if (!BridgeActive)
                    InvokeAll(ci._chatMessageListeners, chatInvokeMethod, t.ChatData);
            }
            else if (chatType == ChatWhisper && ci._whispersRequested)
            {
                InvokeAll(ci._whisperMessageListeners, whisperInvokeMethod, t.ChatData);
            }
        }

        private static void NotifyChannelJoined(TwitchChatClientInternal ci, string raw)
        {
            if (string.IsNullOrEmpty(raw)) return;
            string marker = TwitchChatClientInternal.C_ROOMSTATE_MSG;
            if (string.IsNullOrEmpty(marker)) return;
            int idx = raw.IndexOf(marker, StringComparison.Ordinal);
            if (idx < 0) return;

            string channel = raw.Substring(idx + marker.Length);
            var listeners = ci._channelJoinedListeners;
            if (listeners == null) return;
            var snapshot = new List<ChannelJoinedNotificationDelegate>();
            for (int i = 0; i < listeners.Count; i++) snapshot.Add(listeners[i]);
            foreach (var d in snapshot)
            {
                try { d?.Invoke(channel); }
                catch (Exception e) { DebugLog.Log("[TwitchChatFix] Channel-joined listener failed: " + e.Message); }
            }
        }

        // What ProcessStream does for the connection errors: stop the read thread and drop the stream.
        private static void KillConnection(TwitchChatServerConnection conn)
        {
            TwitchChatStream s = conn._stream;
            if (s != null)
            {
                if (s.m_is_connected && !s.m_kill_thread)
                {
                    s.m_kill_thread = true;
                    try { s.m_tcp_client?.Close(); } catch { }
                }
                conn._stream = null;
            }
            conn._state = TwitchChatServerConnection.ConnectionState.INVALID;
            conn._wasConnected = false;
        }

        // "[@tags] [:prefix] PRIVMSG ..."
        private static bool IsPrivmsg(string line)
        {
            if (string.IsNullOrEmpty(line)) return false;
            int i = 0;
            if (line[0] == '@')
            {
                i = line.IndexOf(' ');
                if (i < 0) return false;
                i++;
            }
            if (i < line.Length && line[i] == ':')
            {
                i = line.IndexOf(' ', i);
                if (i < 0) return false;
                i++;
            }
            return string.CompareOrdinal(line, i, "PRIVMSG ", 0, 8) == 0;
        }

        private static string PongFor(string pingLine)
        {
            if (pingLine != null && pingLine.StartsWith("PING", StringComparison.Ordinal))
                return "PONG" + pingLine.Substring(4);
            return "PONG :tmi.twitch.tv";
        }

        // ── Bridge (TwitchConnectorMod → in-game chat) ─────────────────────────────

        private static void WireConnector()
        {
            try
            {
                rawMessageField = TwitchConnectorRepair.ParsedMessageType.GetField("RawMessage",
                    BindingFlags.Public | BindingFlags.Instance);
                Type handlerType = TwitchConnectorRepair.IrcType.GetNestedType("MessageReceivedEventHandler",
                    BindingFlags.Public | BindingFlags.NonPublic);
                MethodInfo addHandler = TwitchConnectorRepair.ConnectorModType.GetMethod("AddChatMsgReceivedEventHandler",
                    BindingFlags.Public | BindingFlags.Static);
                if (rawMessageField == null || handlerType == null || addHandler == null)
                {
                    DebugLog.Log("[TwitchChatFix] TwitchConnectorMod chat API not found; bridge off.");
                    return;
                }

                MethodInfo handler = typeof(TwitchChatFix).GetMethod(nameof(OnConnectorMessage),
                    BindingFlags.Static | BindingFlags.NonPublic);
                addHandler.Invoke(null, new object[] { Delegate.CreateDelegate(handlerType, handler) });
                connectorWired = true;
                DebugLog.Log("[TwitchChatFix] Listening to TwitchConnectorMod for the in-game chat.");
            }
            catch (Exception e)
            {
                DebugLog.Log("[TwitchChatFix] Could not subscribe to TwitchConnectorMod: " + e.Message);
            }
        }

        // Raised from TwitchConnectorMod.OnUpdate (main thread), one per PRIVMSG line.
        private static void OnConnectorMessage(object sender, object eventArgs)
        {
            try
            {
                if (!BridgeActive)
                {
                    if (!TwitchConnectorRepair.LoopInstalled && !warnedLateConnector)
                    {
                        warnedLateConnector = true;
                        MelonLogger.Log("[TwitchChatFix] TwitchConnectorMod connected before its read loop could be repaired; "
                            + "the in-game chat keeps its own connection this session.");
                    }
                    return;
                }
                string raw = eventArgs != null ? rawMessageField.GetValue(eventArgs) as string : null;
                if (!string.IsNullOrEmpty(raw)) TwitchEmotes.Submit(raw);
            }
            catch (Exception e)
            {
                DebugLog.Log("[TwitchChatFix] Bridged message failed: " + e.Message);
            }
        }

        /// <summary>Called by TwitchConnectorRepair (any thread) when the connector sends a chat line.</summary>
        public static void QueueOwnMessage(string nick, string channel, string message)
        {
            string login = nick.ToLowerInvariant();
            string chan = channel.TrimStart('#').ToLowerInvariant();
            string badges = login == chan ? "broadcaster/1" : "";
            long ts = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            string line = "@badge-info=;badges=" + badges + ";color=;display-name=" + nick + ";emotes=;flags=;id="
                + Guid.NewGuid().ToString() + ";mod=0;room-id=;subscriber=0;tmi-sent-ts=" + ts
                + ";turbo=0;user-id=;user-type= :" + login + "!" + login + "@" + login + ".tmi.twitch.tv PRIVMSG #"
                + chan + " :" + message;
            lock (ownMessages) ownMessages.Enqueue(line);
        }

        /// <summary>
        /// Shows a chat line (its emotes tag already rewritten by TwitchEmotes) in the in-game chat:
        /// tokenize, then every chat listener, as ProcessStream does.
        /// </summary>
        public static void DeliverChatLine(string line)
        {
            if (broken) return;
            TwitchChatClientInternal ci = TwitchChatClientInternal._singleton;
            if (ci == null || !ci._isInitialized) return;   // in-game chat not enabled
            if (!EnsureNative()) return;

            try
            {
                Tokenized t = Tokenize(line);
                if (t == null || (int)t.Chat.type != ChatUserMessage) return;
                InvokeAll(ci._chatMessageListeners, chatInvokeMethod, t.ChatData);
            }
            catch (Exception e)
            {
                DebugLog.Log("[TwitchChatFix] Chat line not shown (" + e.Message + "): " + line);
            }
        }

        // ── Il2Cpp plumbing ────────────────────────────────────────────────────────

        private sealed class Tokenized
        {
            public TwitchChatMessage Chat;      // hold the boxes (and their GC handles) while in use
            public TwitchServerMessage Server;
            public IntPtr ChatData;             // the struct data inside each box, as ProcessStream passes it
            public IntPtr ServerData;
        }

        private static Tokenized Tokenize(string line)
        {
            IntPtr chatBox = IL2CPP.il2cpp_object_new(chatMessageClass);
            IntPtr serverBox = IL2CPP.il2cpp_object_new(serverMessageClass);
            if (chatBox == IntPtr.Zero || serverBox == IntPtr.Zero) return null;

            var t = new Tokenized
            {
                Chat = new TwitchChatMessage(chatBox),
                Server = new TwitchServerMessage(serverBox),
                ChatData = IL2CPP.il2cpp_object_unbox(chatBox),
                ServerData = IL2CPP.il2cpp_object_unbox(serverBox),
            };
            // Both start zeroed, like ProcessStream's locals (types 0); tokenize sets what applies.
            IntPtr text = IL2CPP.ManagedStringToIl2Cpp(line);
            Invoke(tokenizeMethod, IntPtr.Zero, text, t.ChatData, t.ServerData);
            return t;
        }

        // Invokes each delegate of a listener list with one byref struct argument, on a snapshot so a
        // listener that (un)registers during the call can't break the loop.
        private static void InvokeAll<T>(Il2CppSystem.Collections.Generic.List<T> listeners, IntPtr invokeMethod, IntPtr data)
            where T : Il2CppObjectBase
        {
            if (listeners == null || listeners.Count == 0) return;
            var snapshot = new List<IntPtr>(listeners.Count);
            var keepAlive = new List<T>(listeners.Count);
            for (int i = 0; i < listeners.Count; i++)
            {
                T d = listeners[i];
                if (d == null) continue;
                keepAlive.Add(d);
                snapshot.Add(d.Pointer);
            }
            foreach (IntPtr d in snapshot)
            {
                try { Invoke(invokeMethod, d, data); }
                catch (Exception e) { DebugLog.Log("[TwitchChatFix] Listener failed: " + e.Message); }
            }
            GC.KeepAlive(keepAlive);
        }

        private static void Invoke(IntPtr method, IntPtr obj, params IntPtr[] args)
        {
            IntPtr argBuffer = Marshal.AllocHGlobal(IntPtr.Size * Math.Max(1, args.Length));
            try
            {
                for (int i = 0; i < args.Length; i++)
                    Marshal.WriteIntPtr(argBuffer, i * IntPtr.Size, args[i]);
                IntPtr exc = IntPtr.Zero;
                il2cpp_runtime_invoke(method, obj, argBuffer, ref exc);
                Il2CppException.RaiseExceptionIfNecessary(exc);
            }
            finally
            {
                Marshal.FreeHGlobal(argBuffer);
            }
        }

        private static bool EnsureNative()
        {
            if (nativeResolved) return nativeReady;
            nativeResolved = true;
            try
            {
                RuntimeHelpers.RunClassConstructor(typeof(TwitchChatMessage).TypeHandle);
                RuntimeHelpers.RunClassConstructor(typeof(TwitchServerMessage).TypeHandle);

                tokenizeMethod = MethodInfoPtr(typeof(TwitchChatMessageTokenizer), "NativeMethodInfoPtr_tokenize_");
                chatInvokeMethod = MethodInfoPtr(typeof(ChatMessageNotificationDelegate), "NativeMethodInfoPtr_Invoke_");
                whisperInvokeMethod = MethodInfoPtr(typeof(WhisperMessageNotificationDelegate), "NativeMethodInfoPtr_Invoke_");
                serverInvokeMethod = MethodInfoPtr(typeof(ServerMessageNotificationDelegate), "NativeMethodInfoPtr_Invoke_");
                chatMessageClass = Il2CppClassPointerStore<TwitchChatMessage>.NativeClassPtr;
                serverMessageClass = Il2CppClassPointerStore<TwitchServerMessage>.NativeClassPtr;

                nativeReady = tokenizeMethod != IntPtr.Zero && chatInvokeMethod != IntPtr.Zero
                    && whisperInvokeMethod != IntPtr.Zero && serverInvokeMethod != IntPtr.Zero
                    && chatMessageClass != IntPtr.Zero && serverMessageClass != IntPtr.Zero;
            }
            catch (Exception e)
            {
                MelonLogger.LogError("[TwitchChatFix] Could not resolve TwitchChatter methods: " + e.Message);
                nativeReady = false;
            }

            if (!nativeReady)
            {
                broken = true;
                MelonLogger.LogError("[TwitchChatFix] TwitchChatter methods not found; the in-game chat fix is off.");
            }
            return nativeReady;
        }

        // The unhollowed classes keep each method's il2cpp MethodInfo* in a private static field.
        private static IntPtr MethodInfoPtr(Type type, string fieldPrefix)
        {
            RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            foreach (FieldInfo f in type.GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
            {
                if (f.FieldType == typeof(IntPtr) && f.Name.StartsWith(fieldPrefix, StringComparison.Ordinal))
                    return (IntPtr)f.GetValue(null);
            }
            return IntPtr.Zero;
        }
    }
}