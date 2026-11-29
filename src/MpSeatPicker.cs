using System;
using System.Collections.Generic;
using System.Text;
using Harmony;
using MelonLoader;
using UnhollowerBaseLib;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// Online play (v2.65, "freeSeats"): the Online Play screen's Change Seat toggle (next to Streamer
    /// Mode) shows a ghost platform on every empty seat of the lobby. Shooting one moves this player
    /// there (MpSession.MoveToSeat, setSeat with their own userId) and the ghosts go away.
    ///
    /// Picking (CanPick): in a lobby in the "lobby" phase, with "freeSeats" on the connection, with a
    /// seat of our own, outside songs (results screen included). Also when this player is alone.
    /// Picking stops by itself after a successful move, and when the Online Play screen closes, the
    /// lobby leaves the lobby phase, a song starts or we leave the lobby. A refusal (SEAT_TAKEN, ...)
    /// keeps it on so another seat can be chosen.
    ///
    /// Where: the same fixed grid as MpPresence (Spots, 2.5 m apart, shifted so this player's own
    /// spot is where they stand): a ghost for seat s sits at the local platform's world pose plus
    /// spot(s) - spot(mySeat), with no rotation, exactly where MpPresence would put that seat's
    /// player and disc. Empty = no player in the lobbyState holds it, disconnected players inside
    /// the 30 s grace included (their seat is still theirs, the server answers SEAT_TAKEN).
    ///
    /// Look: copies of the local platform's meshes (Static/Ground, objects named "platform"; a flat
    /// cylinder if none is found) with one Sprites/Default material per ghost. Idle: faint blue.
    /// Aimed at by either gun: brighter. Waiting for the server: pulsing. Refused: a short red flash.
    ///
    /// Colliders: each ghost carries a copy of Static/GroundCollider's box (the same copy MpPresence
    /// gives other players' discs, same layer), so the game's own shot stops on it and nothing behind
    /// it is pressed. They only exist while picking: the ghosts (and so their colliders) are inactive
    /// otherwise. A ghost that hides a menu button from the headset's view (any GunButton, the
    /// spectator window's included, checked like MpPresence's Fade Blocking Platforms but always on)
    /// turns see-through and drops its collider: shots go through to the button, and it can't be
    /// picked until it stops hiding one.
    ///
    /// Shooting: our own postfix on Gun.UpdateTrigger (independent of MpPresence's) queues the hand;
    /// LateTick casts the firepoint's ray (Physics.RaycastAll, triggers included) after every
    /// Gun.Update ran. The nearest hit decides: a ghost's collider moves us to that seat; anything
    /// else (a button or the menu glass in front) wins and nothing happens. Hits closer than
    /// OwnRigIgnoreDistance (our own hands and guns) and the local platform's collider don't count.
    /// One move at a time, at most every MoveCooldownSeconds.
    ///
    /// Debug: MpSeatPicker.DebugDump() from UnityExplorer.
    /// </summary>
    public static class MpSeatPicker
    {
        // ── Same grid as MpPresence (keep in step with MpPresence.Spots / SpotSpacing) ──

        private const float SpotSpacing = 2.5f;
        private static readonly Vector2[] Spots =
        {
            new Vector2(-1f, 1f),   // 1: front left
            new Vector2(0f, 1f),    // 2: front centre
            new Vector2(1f, 1f),    // 3: front right
            new Vector2(0f, 0f),    // 4: centre
            new Vector2(-1f, 0f),   // 5: middle left
            new Vector2(1f, 0f),    // 6: middle right
            new Vector2(-0.5f, -1f),// 7: back, between 5 and 4
            new Vector2(0.5f, -1f)  // 8: back, between 4 and 6
        };
        private const int SeatCount = 8;

        // ── Scene ──

        private const string GroundPath = "Static/Ground";               // as MpPresence.DiscPath
        private const string GroundColliderPath = "Static/GroundCollider"; // as MpPresence.DiscColliderPath
        private const string PlatformMeshName = "platform";
        private const string EyeName = "CenterEyeAnchor";
        private const string GhostShaderName = "Sprites/Default";
        private const float LookupSeconds = 2f;

        // ── Look ──

        private static readonly Color IdleColor = new Color(0.55f, 0.8f, 1f, 0.12f);
        private static readonly Color AimColor = new Color(0.65f, 0.9f, 1f, 0.35f);
        private static readonly Color PendingColor = new Color(0.65f, 0.9f, 1f, 0.25f);
        private static readonly Color ErrorColor = new Color(1f, 0.25f, 0.2f, 0.40f);
        private static readonly Color FadedColor = new Color(0.55f, 0.8f, 1f, 0.04f);
        private const float PendingPulseAmount = 0.15f;
        private const float PendingPulseSpeed = 6f;
        private const float ErrorFlashSeconds = 0.8f;
        private const float FallbackRadius = 1.13f;   // the platform is 2.26 m wide
        private const float FallbackThickness = 0.02f;
        private const float FallbackColliderThickness = 0.1f;

        // ── Ghosts hiding a menu button (as MpPresence's Fade Blocking Platforms) ──

        private const float ButtonRefreshSeconds = 1f;
        private const float BlockCheckSeconds = 0.1f;

        // ── Shots ──

        private const float MaxShotDistance = 40f;
        private const float OwnRigIgnoreDistance = 0.3f; // hits this close to the firepoint are the player's own hands/guns
        private const float MoveCooldownSeconds = 1f;
        private const int AllLayersMask = ~0;           // Physics.AllLayers isn't in the unhollowed assembly
        private const string MovedSoundEvent = "event:/shell/button_shatter";

        // ── State ──

        private class Ghost
        {
            public int Seat;
            public GameObject Holder;
            public Material Material;
            public Collider Collider;
            public MeshRenderer[] Renderers;
            public bool Aimed;
            public bool Faded;   // hides a menu button: see-through, no collider, can't be picked
        }

        private class MenuButton
        {
            public GunButton Button;
            public Collider Collider;
        }

        /// <summary>True while the Change Seat toggle is on and the ghosts are shown.</summary>
        public static bool Picking { get; private set; }

        private static GameObject root;
        private static readonly Ghost[] ghosts = new Ghost[SeatCount];
        private static IntPtr groundPointer = IntPtr.Zero;
        private static Vector3 groundPosition;
        private static Vector3 groundCenter;  // world centre of the platform's top, at our own spot
        private static float groundTop;
        private static float groundRadius = FallbackRadius;
        private static Quaternion groundRotation = Quaternion.identity;
        private static bool usedFallback, colliderFromGround;
        private static Shader ghostShader;
        private static bool shaderMissing;
        private static float nextLookup;
        private static bool visible;
        private static int shownSeat = -2;          // mySeat the ghosts were placed for

        private static Gun gunL, gunR;
        private static Transform eye;
        private static float nextRigLookup;
        private static readonly int[] pendingShotFrame = { -1, -1 };

        private static readonly List<MenuButton> menuButtons = new List<MenuButton>();
        private static readonly List<Vector3> buttonPoints = new List<Vector3>();
        private static float nextButtonRefresh, nextBlockCheck;

        private static int pendingSeat = -1;        // a MoveToSeat waiting for its answer
        private static float pendingSince;
        private static float lastMoveSent = -100f;
        private static int errorSeat = -1;
        private static float errorUntil;
        private static string lastError;
        private static string lastStopReason;
        private static int movesSent, movesDone, movesRefused, shotsBlocked, shotsThroughFaded;
        private static string lastBlocker;
        private static bool soundFailed;

        // ── Picking ──

        /// <summary>Whether a seat change can be offered right now (the toggle shows only then).</summary>
        public static bool CanPick
        {
            get
            {
                if (!MpSession.FreeSeatsEnabled || !MpSession.InLobby) return false;
                int mySeat = MpSession.MySeat;
                if (mySeat < 0 || mySeat >= SeatCount) return false;
                MpLobbyState lobby = MpSession.Lobby;
                if (lobby == null || lobby.phase != "lobby") return false;
                MenuState.State state = ExScoring.menuState;
                return state != MenuState.State.Launching && state != MenuState.State.Launched; // results screen too
            }
        }

        /// <summary>From the Change Seat toggle.</summary>
        public static void SetPicking(bool on)
        {
            if (on && !CanPick)
            {
                Log("can't pick a seat right now");
                OnlinePlayScreen.RedrawIfShowing(); // the toggle goes away
                return;
            }
            if (on == Picking) return;
            if (on)
            {
                Picking = true;
                errorSeat = -1;
                Log("picking a seat");
            }
            else
            {
                StopPicking("toggle off", false);
            }
        }

        /// <summary>Hides the ghosts. redraw: refreshes the Online Play screen so the toggle shows off.</summary>
        private static void StopPicking(string reason, bool redraw)
        {
            if (!Picking) return;
            Picking = false;
            lastStopReason = reason;
            Hide();
            Log($"stopped picking: {reason}");
            if (redraw) OnlinePlayScreen.RedrawIfShowing();
        }

        // ── Ticks ──

        /// <summary>From Main.OnUpdate, after MpPresence.Tick.</summary>
        public static void Tick()
        {
            try
            {
                TickInner();
            }
            catch (Exception ex)
            {
                Log($"tick failed: {ex.Message}");
            }
        }

        private static void TickInner()
        {
            if (Picking)
            {
                if (!CanPick) StopPicking("seat change no longer possible", true);
                else if (!OnlinePlayScreen.IsOpen) StopPicking("Online Play screen closed", false);
            }
            if (!Picking)
            {
                Hide();
                return;
            }

            float now = Time.unscaledTime;
            if (now >= nextLookup || !IsAlive(root))
            {
                nextLookup = now + LookupSeconds;
                EnsureBuilt();
            }
            if (!IsAlive(root)) return;

            FindRigIfDue();

            int mySeat = MpSession.MySeat;
            bool[] taken = TakenSeats();
            if (shownSeat != mySeat) PlaceGhosts(mySeat);

            for (int s = 0; s < SeatCount; s++)
            {
                Ghost ghost = ghosts[s];
                if (ghost == null || !IsAlive(ghost.Holder)) continue;
                bool show = s != mySeat && !taken[s];
                if (ghost.Holder.activeSelf != show) ghost.Holder.SetActive(show);
                if (!show) SetFaded(ghost, false);
                ghost.Aimed = false;
            }

            if (!visible)
            {
                root.SetActive(true);
                visible = true;
                nextBlockCheck = 0f; // check the buttons right away
            }

            UpdateFades(now);

            // Either gun pointing at a pickable ghost brightens it (no blocking test, only a hint).
            MarkAimed(gunL);
            MarkAimed(gunR);

            for (int s = 0; s < SeatCount; s++)
            {
                Ghost ghost = ghosts[s];
                if (ghost == null || ghost.Material == null || !IsAlive(ghost.Holder) || !ghost.Holder.activeSelf) continue;
                ghost.Material.color = ColorFor(ghost, now);
            }
        }

        /// <summary>From Main.OnLateUpdate, after MpPresence.LateTick: this frame's queued shots.</summary>
        public static void LateTick()
        {
            for (int h = 0; h < 2; h++)
            {
                int frame = pendingShotFrame[h];
                if (frame < 0) continue;
                pendingShotFrame[h] = -1;
                if (frame != Time.frameCount || !visible) continue;
                try
                {
                    HandleShot(h == 0 ? gunL : gunR);
                }
                catch (Exception ex)
                {
                    Log($"shot handling failed: {ex.Message}");
                }
            }
        }

        private static void Hide()
        {
            if (visible && IsAlive(root)) root.SetActive(false);
            visible = false;
            pendingShotFrame[0] = pendingShotFrame[1] = -1;
            for (int s = 0; s < SeatCount; s++)
            {
                Ghost ghost = ghosts[s];
                if (ghost == null) continue;
                ghost.Aimed = false;
                SetFaded(ghost, false);
            }
        }

        private static bool[] TakenSeats()
        {
            bool[] taken = new bool[SeatCount];
            MpPlayerState[] players = MpSession.Lobby?.players;
            if (players == null) return taken;
            foreach (MpPlayerState p in players)
            {
                if (p != null && p.seat >= 0 && p.seat < SeatCount) taken[p.seat] = true;
            }
            return taken;
        }

        private static Color ColorFor(Ghost ghost, float now)
        {
            if (ghost.Faded) return FadedColor;
            if (ghost.Seat == errorSeat && now < errorUntil) return ErrorColor;
            if (ghost.Seat == pendingSeat)
            {
                Color c = PendingColor;
                c.a = Mathf.Clamp01(c.a + PendingPulseAmount * Mathf.Sin((now - pendingSince) * PendingPulseSpeed));
                return c;
            }
            return ghost.Aimed ? AimColor : IdleColor;
        }

        // ── Building ──

        /// <summary>Builds the ghosts from the local platform, again when the environment swapped it.</summary>
        private static void EnsureBuilt()
        {
            GameObject ground = null;
            try
            {
                ground = GameObject.Find(GroundPath);
            }
            catch (Exception ex)
            {
                Log($"platform lookup failed: {ex.Message}");
            }

            IntPtr pointer = ground != null ? ground.Pointer : IntPtr.Zero;
            if (IsAlive(root) && pointer == groundPointer && GhostsAlive()) return;

            Destroy();
            groundPointer = pointer;
            if (!EnsureShader()) return;

            BoxCollider groundBox = null;
            try
            {
                GameObject colliderSource = GameObject.Find(GroundColliderPath);
                groundBox = colliderSource != null ? colliderSource.GetComponent<BoxCollider>() : null;
            }
            catch (Exception ex)
            {
                Log($"platform collider lookup failed: {ex.Message}");
            }
            colliderFromGround = groundBox != null;

            root = new GameObject("MpSeatPicker");
            UnityEngine.Object.DontDestroyOnLoad(root);
            root.SetActive(false);
            visible = false;

            List<MeshFilter> meshes = PlatformMeshes(ground);
            usedFallback = meshes.Count == 0;
            MeasurePlatform(ground, meshes);
            int layer = ground != null ? ground.layer : 0;

            for (int s = 0; s < SeatCount; s++)
            {
                Ghost ghost = new Ghost { Seat = s };
                ghost.Holder = new GameObject("EmptySeat_" + (s + 1));
                ghost.Holder.transform.SetParent(root.transform, false);
                ghost.Material = new Material(ghostShader) { name = "MpSeatGhost", color = IdleColor };
                // Only the mod holds it: without this, the game's Resources.UnloadUnusedAssets
                // destroys it and the ghost draws pink (as MpPresence's disc fade found).
                ghost.Material.hideFlags = HideFlags.DontUnloadUnusedAsset;

                if (usedFallback) AddFallbackDisc(ghost, layer);
                else foreach (MeshFilter mf in meshes) AddMeshCopy(ghost, mf);
                var renderers = ghost.Holder.GetComponentsInChildren<MeshRenderer>(true);
                ghost.Renderers = new MeshRenderer[renderers.Length];
                for (int r = 0; r < renderers.Length; r++) ghost.Renderers[r] = renderers[r];

                ghost.Collider = groundBox != null ? AddColliderCopy(ghost, groundBox) : AddFallbackCollider(ghost, layer);

                ghosts[s] = ghost;
            }
            shownSeat = -2;
            Log($"built {SeatCount} ghosts from {(ground != null ? GroundPath : "nothing")}: {(usedFallback ? "fallback cylinder" : meshes.Count + " platform mesh(es)")}, collider {(colliderFromGround ? "copied from " + GroundColliderPath + " (layer " + groundBox.gameObject.layer + ")" : "fallback box (layer " + layer + ")")}, top y={groundTop:F3}, radius={groundRadius:F2}");
        }

        private static bool EnsureShader()
        {
            if (ghostShader != null) return true;
            if (shaderMissing) return false;
            ghostShader = Shader.Find(GhostShaderName);
            if (ghostShader == null)
            {
                shaderMissing = true;
                Log($"no {GhostShaderName} shader, no empty-seat ghosts");
                return false;
            }
            return true;
        }

        /// <summary>The platform's own mesh objects (named "platform"), enabled and with a mesh.</summary>
        private static List<MeshFilter> PlatformMeshes(GameObject ground)
        {
            List<MeshFilter> kept = new List<MeshFilter>();
            if (ground == null) return kept;
            var filters = ground.GetComponentsInChildren<MeshFilter>(true);
            for (int i = 0; i < filters.Length; i++)
            {
                MeshFilter mf = filters[i];
                if (mf == null || mf.sharedMesh == null) continue;
                if (!string.Equals(mf.gameObject.name, PlatformMeshName, StringComparison.OrdinalIgnoreCase)) continue;
                MeshRenderer mr = mf.GetComponent<MeshRenderer>();
                if (mr == null || !mr.enabled || !mf.gameObject.activeInHierarchy) continue;
                kept.Add(mf);
            }
            return kept;
        }

        /// <summary>The platform's world pose, top and radius, at this player's own spot.</summary>
        private static void MeasurePlatform(GameObject ground, List<MeshFilter> meshes)
        {
            groundPosition = ground != null ? ground.transform.position : Vector3.zero;
            groundRotation = ground != null ? ground.transform.rotation : Quaternion.identity;
            groundCenter = groundPosition;
            groundTop = groundPosition.y;
            groundRadius = FallbackRadius;

            bool any = false;
            Bounds bounds = default;
            foreach (MeshFilter mf in meshes)
            {
                MeshRenderer mr = mf.GetComponent<MeshRenderer>();
                if (mr == null) continue;
                if (!any) { bounds = mr.bounds; any = true; }
                else bounds.Encapsulate(mr.bounds);
            }
            if (!any) return;
            groundCenter = bounds.center;
            groundTop = bounds.max.y;
            float r = Math.Min(bounds.extents.x, bounds.extents.z);
            groundRadius = r > 0.3f && r < 3f ? r : FallbackRadius;
        }

        /// <summary>
        /// A copy of one platform mesh at its exact world pose, under a holder at the origin, so moving
        /// the holder by the grid offset puts it where MpPresence puts that seat's disc.
        /// </summary>
        private static void AddMeshCopy(Ghost ghost, MeshFilter source)
        {
            Transform src = source.transform;
            GameObject copy = new GameObject("Ghost_" + source.gameObject.name);
            copy.layer = source.gameObject.layer;
            copy.transform.SetParent(ghost.Holder.transform, false);
            copy.transform.localPosition = src.position;
            copy.transform.localRotation = src.rotation;
            copy.transform.localScale = src.lossyScale;

            MeshFilter mf = copy.AddComponent<MeshFilter>();
            mf.sharedMesh = source.sharedMesh;
            MeshRenderer mr = copy.AddComponent<MeshRenderer>();
            int count = Math.Max(1, source.sharedMesh.subMeshCount);
            Material[] materials = new Material[count];
            for (int i = 0; i < count; i++) materials[i] = ghost.Material;
            mr.sharedMaterials = new Il2CppReferenceArray<Material>(materials);
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
        }

        /// <summary>No platform mesh found: a flat cylinder the platform's size, its own collider removed.</summary>
        private static void AddFallbackDisc(Ghost ghost, int layer)
        {
            GameObject disc = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            disc.name = "Ghost_Fallback";
            Collider collider = disc.GetComponent<Collider>();
            if (collider != null) UnityEngine.Object.DestroyImmediate(collider);
            disc.layer = layer;
            disc.transform.SetParent(ghost.Holder.transform, false);
            disc.transform.localPosition = new Vector3(groundCenter.x, groundTop - FallbackThickness * 0.5f, groundCenter.z);
            disc.transform.localRotation = groundRotation;
            // Unity's cylinder is 1 wide and 2 tall.
            disc.transform.localScale = new Vector3(groundRadius * 2f, FallbackThickness * 0.5f, groundRadius * 2f);
            MeshRenderer mr = disc.GetComponent<MeshRenderer>();
            if (mr != null)
            {
                mr.sharedMaterial = ghost.Material;
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                mr.receiveShadows = false;
            }
        }

        /// <summary>Static/GroundCollider's box at its world pose and layer (as MpPresence.AddColliderCopy).</summary>
        private static Collider AddColliderCopy(Ghost ghost, BoxCollider source)
        {
            Transform src = source.transform;
            GameObject go = new GameObject("Collider");
            go.transform.SetParent(ghost.Holder.transform, false);
            go.layer = source.gameObject.layer;
            go.transform.localPosition = src.position;
            go.transform.localRotation = src.rotation;
            go.transform.localScale = src.lossyScale;

            BoxCollider box = go.AddComponent<BoxCollider>();
            box.center = source.center;
            box.size = source.size;
            box.isTrigger = false;
            box.sharedMaterial = source.sharedMaterial;
            return box;
        }

        /// <summary>No Static/GroundCollider: a thin box the platform's size, just under its top.</summary>
        private static Collider AddFallbackCollider(Ghost ghost, int layer)
        {
            GameObject go = new GameObject("Collider");
            go.transform.SetParent(ghost.Holder.transform, false);
            go.layer = layer;
            go.transform.localPosition = new Vector3(groundCenter.x, groundTop - FallbackColliderThickness * 0.5f, groundCenter.z);
            go.transform.localRotation = groundRotation;
            BoxCollider box = go.AddComponent<BoxCollider>();
            box.size = new Vector3(groundRadius * 2f, FallbackColliderThickness, groundRadius * 2f);
            box.isTrigger = false;
            return box;
        }

        private static void PlaceGhosts(int mySeat)
        {
            for (int s = 0; s < SeatCount; s++)
            {
                Ghost ghost = ghosts[s];
                if (ghost == null || !IsAlive(ghost.Holder)) continue;
                ghost.Holder.transform.position = GridOffset(s, mySeat);
            }
            shownSeat = mySeat;
        }

        private static bool GhostsAlive()
        {
            for (int s = 0; s < SeatCount; s++)
            {
                if (ghosts[s] == null || !IsAlive(ghosts[s].Holder)) return false;
            }
            return true;
        }

        private static void Destroy()
        {
            for (int s = 0; s < SeatCount; s++)
            {
                Ghost ghost = ghosts[s];
                if (ghost == null) continue;
                if (ghost.Material != null) UnityEngine.Object.Destroy(ghost.Material);
                ghosts[s] = null;
            }
            if (root != null) UnityEngine.Object.Destroy(root);
            root = null;
            visible = false;
            shownSeat = -2;
        }

        private static Vector3 GridOffset(int seat, int mySeat)
        {
            Vector2 theirs = seat >= 0 && seat < Spots.Length ? Spots[seat] : Vector2.zero;
            Vector2 mine = mySeat >= 0 && mySeat < Spots.Length ? Spots[mySeat] : Vector2.zero;
            return new Vector3((theirs.x - mine.x) * SpotSpacing, 0f, (theirs.y - mine.y) * SpotSpacing);
        }

        // ── Ghosts hiding a menu button ──

        private static void SetFaded(Ghost ghost, bool faded)
        {
            if (ghost.Faded == faded) return;
            ghost.Faded = faded;
            if (IsAlive(ghost.Collider)) ghost.Collider.enabled = !faded;
        }

        /// <summary>
        /// Every BlockCheckSeconds: a shown ghost whose renderers cross the line from the headset to a
        /// visible menu button in front of it fades (no collider); the others come back.
        /// </summary>
        private static void UpdateFades(float now)
        {
            if (now >= nextButtonRefresh)
            {
                nextButtonRefresh = now + ButtonRefreshSeconds;
                RefreshMenuButtons();
            }
            if (now < nextBlockCheck) return;
            nextBlockCheck = now + BlockCheckSeconds;

            Transform head = eye;
            if (head == null)
            {
                Camera cam = Camera.main;
                head = cam != null ? cam.transform : null;
            }
            if (head == null) return;

            CollectButtonPoints(head);
            Vector3 eyePos = head.position;
            for (int s = 0; s < SeatCount; s++)
            {
                Ghost ghost = ghosts[s];
                if (ghost == null || !IsAlive(ghost.Holder) || !ghost.Holder.activeSelf) continue;
                SetFaded(ghost, HidesAButton(ghost, eyePos));
            }
        }

        private static void RefreshMenuButtons()
        {
            menuButtons.Clear();
            try
            {
                var found = UnityEngine.Object.FindObjectsOfType<GunButton>();
                for (int i = 0; i < found.Length; i++)
                {
                    GunButton button = found[i];
                    if (button == null) continue;
                    Collider collider = button.GetComponent<Collider>();
                    if (collider == null) collider = button.gameObject.GetComponentInChildren<Collider>(true); // the bool overload is on GameObject only (as MpPresence)
                    if (collider == null) continue;
                    menuButtons.Add(new MenuButton { Button = button, Collider = collider });
                }
            }
            catch (Exception ex)
            {
                Log($"button lookup failed: {ex.Message}");
            }
        }

        /// <summary>The centres of the visible buttons in front of the headset.</summary>
        private static void CollectButtonPoints(Transform head)
        {
            buttonPoints.Clear();
            Vector3 eyePos = head.position;
            Vector3 forward = head.forward;
            for (int i = 0; i < menuButtons.Count; i++)
            {
                MenuButton button = menuButtons[i];
                try
                {
                    if (!IsAlive(button.Button) || !IsAlive(button.Collider)) continue;
                    if (!button.Collider.enabled || !button.Collider.gameObject.activeInHierarchy) continue;
                    Vector3 point = button.Collider.bounds.center;
                    if (Vector3.Dot(point - eyePos, forward) <= 0f) continue; // behind the headset
                    buttonPoints.Add(point);
                }
                catch
                {
                    // destroyed between the refresh and now; dropped at the next refresh
                }
            }
        }

        private static bool HidesAButton(Ghost ghost, Vector3 eyePos)
        {
            if (buttonPoints.Count == 0 || ghost.Renderers == null) return false;
            for (int i = 0; i < buttonPoints.Count; i++)
            {
                Vector3 toButton = buttonPoints[i] - eyePos;
                float distance = toButton.magnitude;
                if (distance < 0.001f) continue;
                Ray ray = new Ray(eyePos, toButton / distance);
                for (int r = 0; r < ghost.Renderers.Length; r++)
                {
                    MeshRenderer mr = ghost.Renderers[r];
                    if (!IsAlive(mr)) continue;
                    if (mr.bounds.IntersectRay(ray, out float hit) && hit < distance) return true;
                }
            }
            return false;
        }

        // ── Aim and shots ──

        /// <summary>The nearest pickable ghost (shown, not faded) whose collider the ray hits, or null.</summary>
        private static Ghost GhostUnderRay(Vector3 origin, Vector3 direction, out float distance)
        {
            distance = float.MaxValue;
            Ghost best = null;
            Ray ray = new Ray(origin, direction);
            for (int s = 0; s < SeatCount; s++)
            {
                Ghost ghost = ghosts[s];
                if (ghost == null || ghost.Faded || !IsAlive(ghost.Holder) || !ghost.Holder.activeSelf || !IsAlive(ghost.Collider)) continue;
                if (!ghost.Collider.Raycast(ray, out RaycastHit hit, MaxShotDistance)) continue;
                if (hit.distance >= distance) continue;
                distance = hit.distance;
                best = ghost;
            }
            return best;
        }

        private static void MarkAimed(Gun gun)
        {
            if (!IsAlive(gun) || GunOutOfHand(gun)) return;
            Transform firepoint = gun.firepoint;
            if (firepoint == null) return;
            Ghost ghost = GhostUnderRay(firepoint.position, firepoint.forward, out _);
            if (ghost != null) ghost.Aimed = true;
        }

        private static void QueueShot(Gun gun)
        {
            if (!visible) return;
            int hand = HandOf(gun);
            if (hand < 0) return;
            if (hand == 0) gunL = gun; else gunR = gun;
            pendingShotFrame[hand] = Time.frameCount;
        }

        private static void HandleShot(Gun gun)
        {
            if (!IsAlive(gun)) return;
            Transform firepoint = gun.firepoint;
            if (firepoint == null) return;

            Vector3 origin = firepoint.position;
            Vector3 direction = firepoint.forward;
            Ghost ghost = GhostUnderRay(origin, direction, out float distance);
            if (ghost == null)
            {
                if (HitsFadedGhost(origin, direction)) shotsThroughFaded++;
                return;
            }

            string blocker = FindBlocker(origin, direction, distance);
            if (blocker != null)
            {
                shotsBlocked++;
                lastBlocker = blocker;
                Log($"shot at seat {ghost.Seat} (spot {ghost.Seat + 1}) stopped by {blocker} first");
                return;
            }

            float now = Time.unscaledTime;
            if (pendingSeat >= 0) return;                         // one move at a time
            if (now - lastMoveSent < MoveCooldownSeconds) return;

            int seat = ghost.Seat;
            pendingSeat = seat;
            pendingSince = now;
            lastMoveSent = now;
            movesSent++;
            Log($"moving from seat {MpSession.MySeat} to empty seat {seat} (spot {seat + 1})");
            MpSession.MoveToSeat(seat, error => OnMoveAnswered(seat, error));
        }

        private static void OnMoveAnswered(int seat, MpError error)
        {
            if (pendingSeat == seat) pendingSeat = -1;
            if (error == null)
            {
                movesDone++;
                PlayMovedSound();
                Log($"moved to seat {seat} (spot {seat + 1})");
                StopPicking("moved", true);
                return;
            }
            movesRefused++;
            lastError = error.ToString();
            errorSeat = seat;
            errorUntil = Time.unscaledTime + ErrorFlashSeconds;
            Log($"move to seat {seat} refused: {lastError}");
        }

        /// <summary>Debug count only: the shot went through a faded ghost (to the button behind it).</summary>
        private static bool HitsFadedGhost(Vector3 origin, Vector3 direction)
        {
            for (int s = 0; s < SeatCount; s++)
            {
                Ghost ghost = ghosts[s];
                if (ghost == null || !ghost.Faded || !IsAlive(ghost.Holder) || !ghost.Holder.activeSelf || ghost.Renderers == null) continue;
                Ray ray = new Ray(origin, direction);
                for (int r = 0; r < ghost.Renderers.Length; r++)
                {
                    MeshRenderer mr = ghost.Renderers[r];
                    if (IsAlive(mr) && mr.bounds.IntersectRay(ray)) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// The first collider on the ray before the ghost, triggers included (menu buttons, menu glass,
        /// other players' discs), or null. The ghosts' own colliders, this player's own rig right at
        /// the firepoint and the local platform's collider don't count.
        /// </summary>
        private static string FindBlocker(Vector3 origin, Vector3 direction, float distance)
        {
            var hits = Physics.RaycastAll(origin, direction, distance, AllLayersMask, QueryTriggerInteraction.Collide);
            if (hits == null) return null;
            string nearestName = null;
            float nearest = float.MaxValue;
            for (int i = 0; i < hits.Length; i++)
            {
                RaycastHit hit = hits[i];
                Collider c = hit.collider;
                if (c == null) continue;
                if (hit.distance < OwnRigIgnoreDistance) continue;
                if (IsGhostCollider(c) || IsLocalGroundCollider(c)) continue;
                if (hit.distance >= nearest) continue;
                nearest = hit.distance;
                nearestName = $"{PathOf(c.transform)} at {hit.distance:F2} m";
            }
            return nearestName;
        }

        private static bool IsGhostCollider(Collider c)
        {
            for (int s = 0; s < SeatCount; s++)
            {
                Ghost ghost = ghosts[s];
                if (ghost != null && ghost.Collider != null && ghost.Collider.Pointer == c.Pointer) return true;
            }
            return false;
        }

        private static bool IsLocalGroundCollider(Collider c)
        {
            Transform t = c.transform;
            if (t == null || t.name != "GroundCollider") return false;
            Transform parent = t.parent;
            return parent != null && parent.name == "Static";
        }

        private static void PlayMovedSound()
        {
            if (soundFailed) return;
            try
            {
                KataUtil.PlayFMODEvent(MovedSoundEvent);
            }
            catch (Exception ex)
            {
                soundFailed = true;
                Log($"move sound failed, not trying again: {ex.Message}");
            }
        }

        // ── Rig ──

        private static void FindRigIfDue()
        {
            if (IsAlive(gunL) && IsAlive(gunR) && IsAlive(eye)) return;
            float now = Time.unscaledTime;
            if (now < nextRigLookup) return;
            nextRigLookup = now + LookupSeconds;
            try
            {
                if (!IsAlive(eye))
                {
                    GameObject found = GameObject.Find(EyeName);
                    eye = found != null ? found.transform : null;
                }

                if (IsAlive(gunL) && IsAlive(gunR)) return;
                var guns = UnityEngine.Object.FindObjectsOfType<Gun>();
                for (int i = 0; i < guns.Length; i++)
                {
                    Gun gun = guns[i];
                    if (gun == null) continue;
                    int hand = HandOf(gun);
                    if (hand == 0) gunL = gun;
                    else if (hand == 1) gunR = gun;
                }
            }
            catch (Exception ex)
            {
                Log($"rig lookup failed: {ex.Message}");
            }
        }

        /// <summary>0 = left, 1 = right, -1 = not one of the player's guns (Gun.controller: 1 = left, 2 = right, as in PreciseTiming).</summary>
        private static int HandOf(Gun gun)
        {
            if (gun == null) return -1;
            if (gunL != null && gun.Pointer == gunL.Pointer) return 0;
            if (gunR != null && gun.Pointer == gunR.Pointer) return 1;
            int controller = (int)gun.controller;
            if (controller == 1) return 0;
            if (controller == 2) return 1;
            if (gun.name == "GunLeft") return 0;
            if (gun.name == "GunRight") return 1;
            return -1;
        }

        /// <summary>A thrown gun registers presses but doesn't fire (as MpPresence.GunOutOfHand).</summary>
        private static bool GunOutOfHand(Gun gun)
        {
            if (gun == null) return false;
            try
            {
                return gun.IsUsingPhysics();
            }
            catch
            {
                return false;
            }
        }

        // ── Helpers ──

        private static bool IsAlive(UnityEngine.Object obj)
        {
            return obj != null; // Unity's null check: false once destroyed
        }

        private static string PathOf(Transform t)
        {
            if (t == null) return "?";
            StringBuilder sb = new StringBuilder(t.name);
            Transform p = t.parent;
            int depth = 0;
            while (p != null && depth++ < 6)
            {
                sb.Insert(0, p.name + "/");
                p = p.parent;
            }
            return sb.ToString();
        }

        private static void Log(string message)
        {
            DebugLog.Log("[MpSeatPicker] " + message);
        }

        /// <summary>From UnityExplorer: the picker's whole state.</summary>
        public static void DebugDump()
        {
            int mySeat = MpSession.MySeat;
            bool[] taken = TakenSeats();
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"[MpSeatPicker] picking={Picking} canPick={CanPick} screenOpen={OnlinePlayScreen.IsOpen} freeSeats={MpSession.FreeSeatsEnabled} inLobby={MpSession.InLobby} phase={MpSession.Lobby?.phase ?? "-"} menuState={ExScoring.menuState} mySeat={mySeat} visible={visible} lastStop={lastStopReason ?? "-"}");
            sb.AppendLine($"[MpSeatPicker] built={IsAlive(root)} ground={(groundPointer != IntPtr.Zero ? "found" : "none")} fallbackMesh={usedFallback} colliderFromGround={colliderFromGround} groundPos={groundPosition} centre={groundCenter} top={groundTop:F3} radius={groundRadius:F2} shader={(ghostShader != null ? "ok" : shaderMissing ? "missing" : "-")}");
            sb.AppendLine($"[MpSeatPicker] eye={(IsAlive(eye) ? eye.name : "Camera.main")} guns L={IsAlive(gunL)} R={IsAlive(gunR)} buttons={menuButtons.Count} visibleButtons={buttonPoints.Count} pending={pendingSeat} sent={movesSent} done={movesDone} refused={movesRefused} blocked={shotsBlocked} throughFaded={shotsThroughFaded} lastError={lastError ?? "-"} lastBlocker={lastBlocker ?? "-"}");
            for (int s = 0; s < SeatCount; s++)
            {
                Ghost ghost = ghosts[s];
                string state = s == mySeat ? "mine" : taken[s] ? "taken" : "empty";
                string shown = ghost != null && IsAlive(ghost.Holder) ? (ghost.Holder.activeSelf ? "shown" : "hidden") : "none";
                string collider = ghost != null && IsAlive(ghost.Collider) ? $"collider layer {ghost.Collider.gameObject.layer} {(ghost.Collider.enabled ? "on" : "off")}" : "no collider";
                sb.AppendLine($"[MpSeatPicker]   seat {s} (spot {s + 1}) {state} ghost={shown} {collider}{(ghost != null && ghost.Faded ? " faded" : "")}{(ghost != null && ghost.Aimed ? " aimed" : "")}");
            }
            MelonLogger.Log(sb.ToString());
        }

        // ── Hooks ──

        /// <summary>
        /// Gun.UpdateTrigger returns true on the frame a press registers, which is when the gun fires
        /// (menus included). MpPresence and PreciseTiming have their own postfixes on it; this one is
        /// independent. The shot is looked at in LateTick, once Gun.Fire has run.
        /// </summary>
        [HarmonyPatch(typeof(Gun), "UpdateTrigger")]
        private static class Gun_UpdateTrigger_SeatPicker
        {
            private static void Postfix(Gun __instance, bool __result)
            {
                if (!__result || !visible) return;
                if (GunOutOfHand(__instance)) return;
                try
                {
                    QueueShot(__instance);
                }
                catch (Exception ex)
                {
                    Log($"queueing shot failed: {ex.Message}");
                }
            }
        }
    }
}