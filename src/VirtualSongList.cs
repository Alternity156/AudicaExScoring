using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using Harmony;
using MelonLoader;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnhollowerBaseLib;
using UnhollowerRuntimeLib;

namespace ExScoringMod
{
    public enum ViewRowKind { FolderHeader, Song, Action, DownloadableSong }

    /// <summary>
    /// A single row in the song-list view: a folder header, a song, or an action button
    /// (Back / Create / Marathon / Delete / Playlists). Headers and actions share the header
    /// pool's styled, shootable button; songs use the song pool.
    /// </summary>
    public struct ViewRow
    {
        public ViewRowKind kind;
        public string folderName; // header
        public int songCount;     // header
        public string songID;     // song
        public string label;      // action: button text
        public string subLabel;   // action: optional second line
        public Color color;       // header + action: quad color (applied at bind time)
        public Action onHit;      // action: callback when shot
        public string actionId;   // action: optional id for selection highlighting
        public string downloadUrl; // downloadable song: maudica download URL
        public int starDiff;      // star header: (int)KataConfig.Difficulty (gold uses Expert); ignored when starTier==0
        public int starTier;      // star header: 1..5 = N stars of starDiff, 6 = gold; 0 = pips only (no filled stars)
        public bool starHeader;   // true = render star icons (incl. pips-only); false = text title
        public string titleOverride; // song: text shown instead of the song's own title (e.g. "Destiny (Suggested by Bob)")
        public bool disabled;     // action/downloadable: shown but not shootable
        public bool labelOnly;    // action: plain label (e.g. playlist title) — not dimmed, colliders off so the gun can't highlight or hit it
        public string mapPath;    // song: community map file shown by this row (songID is the parent song), or null
        public string campaignLine; // song: text shown in place of the mapper line (campaign stars + challenges), or null
        internal FolderStyle style; // header: folder.json customization (display name, image, text color), or null

        /// <summary>
        /// Identity of a song row in the view: the songID, or for a community map row
        /// "cm:" + file path (several map rows share the same parent songID).
        /// </summary>
        public string Key => mapPath != null ? CommunityMapManager.ViewKeyPrefix + mapPath : songID;

        /// <summary>Default folder-header grey. Action rows override via their own color.</summary>
        public static Color FolderColor => ColorSettings.FolderOther.Value; // customisable (Options > Colors)

        public static ViewRow Header(string folder, int count, string subLabelOverride = null, Color? color = null)
            => new ViewRow { kind = ViewRowKind.FolderHeader, folderName = folder, songCount = count, color = color ?? FolderColor, subLabel = subLabelOverride };

        /// <summary>A folder header that displays the game's star icons instead of a text title.
        /// starTier 1..5 lights that many of starDiff's colored stars; 6 lights the gold set; 0 shows pips only.</summary>
        public static ViewRow StarHeader(string folder, int count, int starDiff, int starTier)
            => new ViewRow { kind = ViewRowKind.FolderHeader, folderName = folder, songCount = count, color = FolderColor, starDiff = starDiff, starTier = starTier, starHeader = true };

        public static ViewRow SongRow(string id)
            => new ViewRow { kind = ViewRowKind.Song, songID = id };

        /// <summary>A song row whose title line reads <paramref name="titleOverride"/> instead of the song's title.</summary>
        public static ViewRow SongRow(string id, string titleOverride)
            => new ViewRow { kind = ViewRowKind.Song, songID = id, titleOverride = titleOverride };

        /// <summary>
        /// A community map row: binds the parent song's item (art, artist, preview) and shows
        /// <paramref name="titleOverride"/> ("Title [map name]") as its title.
        /// </summary>
        public static ViewRow CommunityMapRow(string parentSongID, string mapPath, string titleOverride)
            => new ViewRow { kind = ViewRowKind.Song, songID = parentSongID, mapPath = mapPath, titleOverride = titleOverride };

        /// <summary>An action-style row that can't be shot (e.g. a song that can't be downloaded).</summary>
        public static ViewRow DisabledRow(string label, Color color, string subLabel = null, string actionId = null)
            => new ViewRow { kind = ViewRowKind.Action, label = label, color = color, subLabel = subLabel, actionId = actionId, disabled = true };

        /// <summary>
        /// A plain label row (e.g. the playlist title): drawn like an action row at full brightness,
        /// but its colliders are turned off so the gun can't highlight or shoot it, and it never
        /// gets the selection indicator (no actionId).
        /// </summary>
        public static ViewRow LabelRow(string label, Color color, string subLabel = null)
            => new ViewRow { kind = ViewRowKind.Action, label = label, color = color, subLabel = subLabel, labelOnly = true };

        public static ViewRow ActionRow(string label, Color color, Action onHit, string subLabel = null, string actionId = null)
            => new ViewRow { kind = ViewRowKind.Action, label = label, color = color, onHit = onHit, subLabel = subLabel, actionId = actionId };

        public static ViewRow DownloadableSongRow(string songID, string title, string artist, string mapper,
                                                  string downloadUrl, Color color, Action onHit)
            => new ViewRow
            {
                kind = ViewRowKind.DownloadableSong,
                songID = songID,
                label = title,
                subLabel = string.IsNullOrEmpty(mapper) ? (artist ?? "") : $"{artist} ({mapper})",
                downloadUrl = downloadUrl,
                color = color,
                onHit = onHit,
                actionId = songID   // lets UpdateActionRowText target this row for live progress (3b)
            };
    }

    /// <summary>
    /// PHASE 1 — Virtualized song list core.
    ///
    /// Owns the on-screen list. Instead of one GameObject per row (the old "build all,
    /// hide most" model, ~25s for big libraries), it keeps the full ordered row list as
    /// lightweight data plus one cheap empty placeholder GameObject per row, and binds a
    /// SMALL recycled pool of real visuals to whatever the scroller makes visible.
    ///
    /// Two pools, because rows are heterogeneous:
    ///   - song pool   : real SongSelectItems, rebound via Init() (~0.6 ms).
    ///   - header pool : real items repurposed as folder headers (toggle to expand/collapse).
    /// Both are sized ~displayCount+buffer, so total live visuals stay ~40 regardless of how
    /// many folders OR songs exist.
    ///
    /// SHARED SOURCE: CurrentView / CurrentViewSongIDs is the single source of truth for
    /// "what songs are in the list". AutoSelect / RandomSong read it (Phase 3). FolderRowManager
    /// pushes it via SetView (Phase 2). For now a small TEST HARNESS (F8) builds it from
    /// SongFolderManager so we can validate the core in isolation.
    /// </summary>
    internal static class VirtualSongList
    {
        private static bool active = false;
        public static bool IsActive => active;

        /// <summary>
        /// Invoked when a folder header is shot. FolderRowManager sets this to its ToggleFolder,
        /// keeping VirtualSongList independent of the folder logic. The int is the exact extended
        /// (un-wrapped) canonical index of the specific physical copy that was shot — physicalIndex
        /// minus wrapBuffer, with no modulo — so when Wrap Song List has the same header visible
        /// twice at once, the handler knows exactly which copy fired rather than having to guess.
        /// </summary>
        public static Action<string, int> FolderToggleHandler;

        /// <summary>
        /// Id of the action row that should show the selection highlight (e.g. "marathon"). When
        /// set, song rows suppress their own selection indicator so only the action looks selected.
        /// </summary>
        public static string SelectedActionId;

        /// <summary>Set (or clear with null) the selected action row, refreshing visible indicators.</summary>
        public static void SetSelectedAction(string id)
        {
            SelectedActionId = id;
            RefreshSelectionIndicators();
        }

        /// <summary>Live-update the visible text of the bound action row with the given id (e.g. while typing).</summary>
        public static void UpdateActionRowText(string actionId, string label, string subLabel)
        {
            if (string.IsNullOrEmpty(actionId)) return;
            foreach (var kv in rowBindings)
            {
                if (!kv.Value.isHeader) continue;
                int contentIdx = ContentIndexFor(kv.Key);
                if (contentIdx < 0) continue;
                var row = view[contentIdx];
                if ((row.kind != ViewRowKind.Action && row.kind != ViewRowKind.DownloadableSong)
                    || row.actionId != actionId) continue;

                var hi = headerPool[kv.Value.slot];
                if (hi.title != null) hi.title.text = label ?? "";
                if (hi.artist != null) hi.artist.text = subLabel ?? "";
                // No early return: a canonical row and its wraparound ghost mirror could in
                // principle both be bound at once, so keep every match in sync.
            }
        }

        private static SongSelect songSelect;
        private static ShellScrollable scroller;

        // Native pointer of the SongSelect the song pool was last wired to. VList_Hidden is
        // DontDestroyOnLoad, so pool items parked there survive the menu being rebuilt after a
        // song, still pointing (mSongSelect) at the destroyed SongSelect. When a new SongSelect
        // shows up, every pool item's bind cache is invalidated so the next BindRow re-Inits it.
        private static IntPtr wiredSongSelectPtr = IntPtr.Zero;

        /// <summary>
        /// The native song-row prefab (same one the header/action pools clone via StyleFolderQuad),
        /// for other systems that need to clone its shootable "Quad" child. Lazily resolves
        /// SongSelect if VirtualSongList hasn't been activated yet this session.
        ///
        /// Kept once found: it's a prefab asset, so it outlives the menu being switched off during a
        /// song, where FindObjectOfType (active objects only) can't see SongSelect any more. That's
        /// what kept the results screen's leaderboard rows from getting stats hit-boxes. If it was
        /// never found, Resources.FindObjectsOfTypeAll (inactive objects too) is the fallback.
        /// </summary>
        private static GameObject cachedSongItemPrefab;

        public static GameObject SongItemPrefab
        {
            get
            {
                if (cachedSongItemPrefab != null) return cachedSongItemPrefab; // Unity-null if unloaded: looked up again

                if (songSelect == null) songSelect = UnityEngine.Object.FindObjectOfType<SongSelect>();
                SongSelect source = songSelect;

                if (source == null || source.songSelectItemPrefab == null)
                {
                    source = null;
                    foreach (UnityEngine.Object o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<SongSelect>()))
                    {
                        SongSelect candidate = o.TryCast<SongSelect>();
                        if (candidate != null && candidate.songSelectItemPrefab != null)
                        {
                            source = candidate;
                            break;
                        }
                    }
                }

                if (source != null && source.songSelectItemPrefab != null)
                    cachedSongItemPrefab = source.songSelectItemPrefab.gameObject;
                return cachedSongItemPrefab;
            }
        }

        public static ShellScrollable Scroller => scroller;

        private static Transform scrollParent;
        private static GameObject hiddenHolder;
        private static bool hasSavedScroll = false;
        private static float savedScrollOffset = 0f; // canonical offset from that visit's own wrapBuffer
        private static int generation = 0; // bumped on every SetView/Teardown; select coroutines bail on mismatch

        // The last physical scroll index WE deliberately set (via SetView/SetScroll), and whether
        // real user input (grab/joystick, via ResolveScrollIndex) has touched the scroller since.
        // Something in the native song-page-appear pipeline can silently reset the scroller's index
        // shortly after we set it — observed only on a session's very first song-page entry, so
        // most likely a one-time native Start()/initialization side effect on the scroller
        // component — with no call of ours running in between to explain it. Teardown uses these to
        // tell a genuine live user position (trust the scroller) apart from that kind of unexplained
        // native reset (trust our own last-known-good record instead).
        private static float lastIntendedPhysicalScroll = 0f;
        private static bool scrollDirtiedByInput = false;

        /// <summary>Marks that real scroll/drag input has moved the list since the last SetView/
        /// SetScroll, so the live scroller value is authoritative again. Called from the
        /// ShellScrollable Scroll/SnapTo patches whenever they actually process input.</summary>
        public static void MarkScrollDirtiedByInput() => scrollDirtiedByInput = true;

        // ── The view (shared source of truth) ────────────────────────────────
        private static readonly List<ViewRow> view = new List<ViewRow>();
        private static readonly List<string> viewSongIDs = new List<string>();
        private static readonly List<string> viewMapKeys = new List<string>(); // community map rows' keys
        private static readonly Dictionary<string, int> songToViewIndex = new Dictionary<string, int>();

        public static IReadOnlyList<ViewRow> CurrentView => view;
        public static IReadOnlyList<string> CurrentViewSongIDs => viewSongIDs;

        /// <summary>
        /// Keys of the community map rows in the current view (kept out of CurrentViewSongIDs so
        /// Random Song / auto-select only ever pick real songs).
        /// </summary>
        public static IReadOnlyList<string> CurrentViewMapKeys => viewMapKeys;

        // Pooled SongSelectItem (instance id) -> community map path it currently shows. Set before
        // Init() so patches running inside Init (UpdateHighScoreInfo) already see it.
        private static readonly Dictionary<int, string> itemMapPaths = new Dictionary<int, string>();

        /// <summary>The community map a bound song-list item shows, or null for a normal song row.</summary>
        public static string MapPathForItem(SongSelectItem item)
        {
            if (item == null) return null;
            return itemMapPaths.TryGetValue(item.GetInstanceID(), out string p) ? p : null;
        }

        // ── Wraparound ring buffer ────────────────────────────────────────────
        // When Wrap Song List is on and the list is longer than one screen, the physical row
        // space is padded with a "ghost" copy of the tail before row 0 and a ghost copy of the
        // head after the last row (each `wrapBuffer` rows deep — one screen's worth). Physical
        // slot p displays view[(p - wrapBuffer) mod view.Count], so scrolling past either real
        // end smoothly reveals the other end instead of hard-stopping or snap-jumping. wrapBuffer
        // is 0 (identity mapping, byte-identical to the old behavior) whenever wrapping is off or
        // the list already fits on one screen.
        private static int wrapBuffer = 0;

        /// <summary>Depth of the wraparound ghost zone on each end (0 when not wrapping).</summary>
        public static int WrapBufferSize => wrapBuffer;

        /// <summary>Total rows currently backing the native scroller: the real rows plus the
        /// ghost buffer on each end (equals CurrentView.Count when not wrapping).</summary>
        public static int PhysicalRowCount => view.Count + 2 * wrapBuffer;

        /// <summary>Maps a physical scroller slot to the logical view-row index it should
        /// display. Identity when wrapBuffer is 0; wraps via modulo into the real
        /// [0, view.Count) range for slots that fall in a ghost zone. Returns -1 for an empty view.</summary>
        private static int ContentIndexFor(int physicalIndex)
        {
            int n = view.Count;
            if (n <= 0) return -1;
            if (wrapBuffer <= 0) return physicalIndex;
            int c = (physicalIndex - wrapBuffer) % n;
            if (c < 0) c += n;
            return c;
        }

        /// <summary>
        /// Resolves a raw (possibly out-of-range) scroll index a scroll/drag wants to move to,
        /// into the index that should actually be fed to the native scroller.
        ///
        /// With wrapping off (or no buffer room), this is a plain clamp to [0, maxScroll] — the
        /// original behavior. With wrapping on, running past either buffer zone re-anchors the
        /// index by exactly one full view.Count: since content repeats every view.Count physical
        /// rows, that shift changes nothing on screen but frees up another full buffer's worth of
        /// room to keep scrolling in that direction, so the loop never runs out of ghost rows to
        /// scroll through no matter how far the user keeps scrolling one way.
        /// </summary>
        public static float ResolveScrollIndex(float rawIndex)
        {
            float displayCount = scroller != null ? scroller.displayCount : 0f;
            float maxScroll = Mathf.Max(0f, PhysicalRowCount - displayCount);

            if (wrapBuffer <= 0 || view.Count <= 0)
                return Mathf.Clamp(rawIndex, 0f, maxScroll);

            int n = view.Count;
            if (rawIndex < 0f) { rawIndex += n; RemapBindingsForWrapShift(n); }
            else if (rawIndex > maxScroll) { rawIndex -= n; RemapBindingsForWrapShift(-n); }
            return Mathf.Clamp(rawIndex, 0f, maxScroll); // safety net; a single tick should never need this
        }

        /// <summary>
        /// Called right when ResolveScrollIndex re-anchors the scroll index by a full
        /// <paramref name="shift"/> (±view.Count). That re-anchor is content-invisible — physical
        /// slot p and p+shift always show the identical canonical row — but the native scroller
        /// doesn't know that: it just sees its index jump, deactivates the whole old physical
        /// window, and activates a different one. Left alone, Sync() would read that as every
        /// visible row's placeholder going inactive then a different one going active, releasing
        /// and re-binding (and re-Init()'ing) every song currently on screen — a visible reload
        /// of an already-open folder's songs on every full scroll loop.
        ///
        /// Instead, proactively move each currently-bound row's existing pooled GameObject over to
        /// its new physical slot (reparent + update the rowBindings key) so Sync() finds it already
        /// bound there next pass and never touches it.
        /// </summary>
        private static readonly List<KeyValuePair<int, Binding>> tmpBindingSnapshot = new List<KeyValuePair<int, Binding>>();

        private static void RemapBindingsForWrapShift(int shift)
        {
            if (rowBindings.Count == 0) return;

            // Snapshot first — we mutate rowBindings as we go, which a live dictionary
            // enumerator won't tolerate.
            tmpBindingSnapshot.Clear();
            foreach (var kv in rowBindings) tmpBindingSnapshot.Add(kv);

            // Pass 1: release whatever shifts clean out of the physical array — nothing to carry
            // it to. Its binding is still present at its old index here, so ReleaseBinding finds it.
            for (int i = 0; i < tmpBindingSnapshot.Count; i++)
            {
                int newIdx = tmpBindingSnapshot[i].Key + shift;
                if (newIdx < 0 || newIdx >= placeholders.Count)
                    ReleaseBinding(tmpBindingSnapshot[i].Key);
            }

            // Pass 2: move every survivor. The table is emptied first and refilled from the
            // snapshot, because old and new indices overlap whenever the shift (view.Count) is
            // smaller than the bound window — e.g. a short, all-header root view. Moving in place
            // there overwrote bindings that hadn't been moved yet, leaking their pooled items
            // (still parented, still showing their old text, never released).
            rowBindings.Clear();

            for (int i = 0; i < tmpBindingSnapshot.Count; i++)
            {
                var kv = tmpBindingSnapshot[i];
                int newIdx = kv.Key + shift;
                if (newIdx < 0 || newIdx >= placeholders.Count) continue; // released in pass 1

                var go = kv.Value.isHeader ? headerPool[kv.Value.slot].go : songPool[kv.Value.slot].go;
                if (Alive(go))
                {
                    var ph = placeholders[newIdx];
                    go.transform.SetParent(ph.transform, false);
                    go.transform.localPosition = Vector3.zero;
                    go.transform.localRotation = Quaternion.identity;
                }

                rowBindings[newIdx] = kv.Value;
            }

            tmpBindingSnapshot.Clear();
        }

        // ── Placeholders: one cheap empty GO per view row ────────────────────
        private static readonly List<GameObject> placeholders = new List<GameObject>();

        // Tier 1: idle empty placeholder GOs, parked inactive under hiddenHolder and reused across
        // SetView calls. Kept SEPARATE from `placeholders` (which must stay exactly view-ordered and
        // view.Count long for Sync/BindRow). Grows to the high-water mark and is never shrunk, so
        // once the largest folder has been shown once, SetView allocates nothing.
        private static readonly List<GameObject> placeholderPool = new List<GameObject>();

        // Tier 2: background pre-grow of the placeholder pool. While running, `warming` is true and
        // the coroutine grows the pool toward `warmTarget` a few hundred GOs per frame, off the hot
        // path, so the first open of the biggest folder doesn't allocate on the main thread.
        private static bool warming;
        private static int warmTarget;

        // Tier 3: background warm of the heavy item pools. The SongSelectItem prefab is ~3 ms per
        // Instantiate, so building the full pool synchronously froze the first entry ~127 ms. Instead
        // the coroutine creates a few per frame toward `poolTarget`; OnLateUpdate's Sync binds visible
        // rows progressively as the pool fills, so the list pops in over a few frames with no spike.
        private static bool poolWarming;
        private static int poolTarget;

        // ── Pools ─────────────────────────────────────────────────────────────
        private sealed class SongPoolItem
        {
            public GameObject go;
            public SongSelectItem ssi;
            public bool inUse;
            public string boundSong; // last song Init()'d, to skip redundant rebinds
            public string appliedTitle; // title override currently shown on this item, or null
            public string appliedCampaignLine; // campaign line currently shown in the mapper label, or null

            // Gold button for songs that have community maps: the Quad's own material
            // ("ButtonMirror (Instance)") is kept so a recycled item can be put back to silver.
            public bool quadLookedUp;
            public MeshRenderer quadRenderer;
            public Material quadOriginalMat;
            public bool quadGold;
        }

        private sealed class HeaderPoolItem
        {
            public GameObject go;
            public TextMeshProUGUI title;
            public TextMeshProUGUI artist;
            public GunButton button;
            public Material quadMat;   // recolored per bind
            public bool inUse;
            public List<Collider> colliders; // cached on first bind; turned off for label rows
            public bool collidersEnabled = true;

            // folder.json customization. The image sits on its own mesh just in front of the
            // colored Quad, so the folder color shows through transparent / uncovered parts.
            public Transform quadTransform;
            public Vector3 quadMeshCenter;  // Quad mesh bounds in Quad-local space; the image area is
            public Vector2 quadMeshSize;    // expressed as fractions of this rect (not the unit quad)
            public GameObject imageGo;     // child of Quad, hidden unless the bound row has an image
            public Material imageMat;
            public Mesh imageMesh;         // own mesh so crop can be done with UVs
            public Color titleColor;       // the button's default text colors, restored for rows without textColor
            public Color artistColor;

            // Star-display reuse (star-sort headers). Cached once at creation; toggled per bind.
            public GameObject starDisplay;                 // Canvas/StarDisplay (kept off except on star headers)
            public GameObject starPips;                    // StarDisplay/star_pips (the 5 empty slots)
            public Dictionary<string, GameObject> starObjs; // name -> StarDisplay/stars/<child>
        }

        private static readonly List<SongPoolItem> songPool = new List<SongPoolItem>();
        private static readonly List<HeaderPoolItem> headerPool = new List<HeaderPoolItem>();

        // physical row index (scroller slot) -> (isHeader, slot)
        private struct Binding { public bool isHeader; public int slot; }
        private static readonly Dictionary<int, Binding> rowBindings = new Dictionary<int, Binding>();
        private static readonly List<int> tmpRelease = new List<int>();

        private const int PoolBuffer = 6;

        // ══════════════════════════════════════════════════════════════════════
        //  CORE (the keeper — Phase 2/3 build on this)
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Replace the current view with a new ordered row list. Rebuilds placeholders to match,
        /// reusing the pools. This is the push entry point FolderRowManager will call in Phase 2.
        /// </summary>
        public static void SetView(List<ViewRow> rows) => SetView(rows, null, true);

        /// <summary>
        /// Replace the view, scrolling to <paramref name="targetScroll"/> if given. targetScroll
        /// (like every other public scroll-position value on this class — see GetScroll/SetScroll)
        /// is in CANONICAL, buffer-independent coordinates: 0 is always the real first row, whatever
        /// the current wrap buffer happens to be. Navigation level changes pass an explicit target
        /// (0 to drill in at the top, a previously-saved canonical index to back out to), since the
        /// live scroll position is meaningless across two different lists.
        /// </summary>
        public static void SetView(List<ViewRow> rows, float? targetScroll) => SetView(rows, targetScroll, true);

        /// <summary>
        /// Same as the two-argument overload, with <paramref name="allowWrap"/> controlling whether
        /// Wrap Song List may apply to this particular view — it's meant for the root song/folder
        /// list specifically, not admin views like Playlists, Playlist contents, Global Options, or
        /// the add-to-playlist picker, so FolderRowManager passes false for those.
        /// </summary>
        public static void SetView(List<ViewRow> rows, float? targetScroll, bool allowWrap)
        {
            if (!EnsureRefs())
            {
                SongListDiag.Event($"[VList] SetView skipped ({rows?.Count ?? -1} rows): refs missing, active={active}");
                return;
            }
            var swSetView = Stopwatch.StartNew();

            // The game's ShowSongList (skipped in folder mode) used to activate the list panel;
            // make sure it's visible.
            if (!scrollParent.gameObject.activeSelf)
            {
                SongListDiag.Event("[VList] SetView: scrollParent was inactive, re-activating it");
                scrollParent.gameObject.SetActive(true);
            }

            // Preserve scroll position, in canonical terms, with priority matching the original
            // (pre-wrap) behavior — an explicit target always wins:
            //  - A specific target was requested: used as-is (canonical, so 0 always means the
            //    real top regardless of wrap buffer).
            //  - No target, but already active (e.g. a folder toggle rebuilding the same view in
            //    place): keep the exact canonical position the live scroll currently represents,
            //    measured against the OLD wrapBuffer before this rebuild recomputes it.
            //  - No target, fresh (re)entry: whatever was saved on the way out (already
            //    canonical), or the top if nothing was saved yet.
            bool wasActive = active;
            float liveScrollCanonical = wasActive ? (scroller.GetScrollIndex() - wrapBuffer) : 0f;

            view.Clear();
            viewSongIDs.Clear();
            viewMapKeys.Clear();
            songToViewIndex.Clear();
            for (int i = 0; i < rows.Count; i++)
                view.Add(rows[i]);

            // Wraparound buffer: as long as wrapping is on, allowed for this view, and there's at
            // least one row, pad both ends with a repeating copy of the content. This works the
            // same whether the list is longer than one screen (the common case — scrolling past
            // either end reveals the other) or shorter than one (e.g. no custom folders yet — the
            // short list repeats to fill the screen and keeps scrolling through copies of itself
            // rather than sitting static): the content mapping is just "physical slot mod row
            // count" either way.
            wrapBuffer = (allowWrap && Config.WrapSongList && view.Count > 0)
                ? Mathf.CeilToInt(scroller.displayCount)
                : 0;

            float prevScrollCanonical;
            if (targetScroll.HasValue)
                prevScrollCanonical = targetScroll.Value;
            else if (wasActive)
                prevScrollCanonical = liveScrollCanonical;
            else
                prevScrollCanonical = hasSavedScroll ? savedScrollOffset : 0f;

            DebugLog.Log($"[VList-DIAG] SetView prevScroll calc: targetScroll={targetScroll?.ToString("0.00") ?? "null"}, " +
                            $"wasActive={wasActive}, liveScrollCanonical={liveScrollCanonical:0.00}, " +
                            $"hasSavedScroll={hasSavedScroll}, savedScrollOffset={savedScrollOffset:0.00}, " +
                            $"=> prevScrollCanonical={prevScrollCanonical:0.00}, newWrapBuffer={wrapBuffer}");

            for (int i = 0; i < view.Count; i++)
            {
                if (view[i].kind == ViewRowKind.Song)
                {
                    songToViewIndex[view[i].Key] = i; // canonical index
                    if (view[i].mapPath == null) viewSongIDs.Add(view[i].songID);
                    else viewMapKeys.Add(view[i].Key);
                }
            }

            ReleaseAllBindings();
            ClearPlaceholders();
            BuildPlaceholders();

            // Pools are created lazily on first SetView while active.
            EnsurePools();

            active = true;
            generation++; // a new view invalidates select coroutines targeting the old one

            float prevScrollPhysical = prevScrollCanonical + wrapBuffer;
            float maxScroll = Mathf.Max(0f, PhysicalRowCount - scroller.displayCount);
            float clampedPhysical = Mathf.Clamp(prevScrollPhysical, 0f, maxScroll);
            scroller.SnapTo(clampedPhysical, true);
            scroller.UpdateScroll(-1);
            lastIntendedPhysicalScroll = clampedPhysical;
            scrollDirtiedByInput = false;

            DebugLog.Log($"[VList] SetView: {view.Count} rows (physical={PhysicalRowCount}, wrapBuffer={wrapBuffer}), " +
                            $"scroll={clampedPhysical:0.0}/{maxScroll:0.0}, displayCount={scroller.displayCount:0.0}");

            SongListDiag.Event($"[VList] SetView: {view.Count} rows ({viewSongIDs.Count} songs), wasActive={wasActive}, " +
                               $"physical={PhysicalRowCount}, wrapBuffer={wrapBuffer}, scroll={clampedPhysical:0.0}/{maxScroll:0.0}, " +
                               $"target={targetScroll?.ToString("0.0") ?? "null"}, allowWrap={allowWrap}, gen={generation}");

            Sync();

            swSetView.Stop();
            DebugLog.Log($"[VList-PERF] SetView TOTAL {swSetView.Elapsed.TotalMilliseconds:0.0} ms ({view.Count} rows)");
        }

        /// <summary>
        /// Reactive driver — call every LateUpdate. Binds whatever placeholders the scroller
        /// has made active to pooled visuals, releases the rest.
        ///
        /// Song binds are throttled to 1 per call: native
        /// SongSelectItem.Init() measured at ~25-40 ms per song (confirmed via [VList-PERF]
        /// logging + decompile — TMP_Text.set_text on title/artist/mapper, not something this
        /// mod can skip the way the leaderboard-rank lookups were). During ordinary scrolling
        /// only ~1 new song enters view per frame anyway, so this throttle is invisible there.
        /// It only bites when a bunch of rows go active at once — a fresh SetView (root list
        /// load, folder open) or a fast scroll fling — which is exactly when un-throttled binding
        /// used to stack many of those ~30 ms costs into a single frame (e.g. 287 ms for a
        /// 43-row folder open) and produce a visible VR reprojection "catch-up" hitch. Left
        /// unbound rows simply stay "active but unbound" and get picked up on a later Sync()
        /// call — this method is already ticked every LateUpdate (see Main.cs), so no coroutine
        /// or extra plumbing is needed to spread the remainder across frames. Total time to
        /// finish populating a view is about the same; it's just never all paid in one frame.
        /// Header rows are NOT throttled — no Init()/leaderboard cost, cheap to bind immediately.
        /// </summary>
        public static void Sync() => Sync(null);

        /// <summary>
        /// Same as the no-arg overload, but if <paramref name="priorityPhysicalIndex"/> names an
        /// active, not-yet-bound placeholder, that row is bound first and unconditionally —
        /// bypassing the per-call song-bind throttle. Used by ScrollToAndSelectCo/SelectInViewCo
        /// so the row they're specifically waiting on to select never gets stuck behind other
        /// rows' throttled binds (which could otherwise delay it past their own wait-frame limit).
        /// </summary>
        public static void Sync(int? priorityPhysicalIndex)
        {
            // Runs every LateUpdate: an exception here would repeat every frame and leave rows
            // unbound (the list looks empty), so catch it and report it (throttled) instead.
            try { SyncCore(priorityPhysicalIndex); }
            catch (Exception e) { SongListDiag.Error("VirtualSongList.Sync", e); }
        }

        private static void SyncCore(int? priorityPhysicalIndex)
        {
            if (!active || scroller == null) return;

            var st = MenuState.GetState();
            if (st != MenuState.State.SongPage && st != MenuState.State.LaunchPage)
                return; // idle off-list; teardown happens via the ShowSongList prefix

            // Release bindings whose placeholder is gone/inactive.
            tmpRelease.Clear();
            foreach (var kv in rowBindings)
            {
                int idx = kv.Key;
                if (idx < 0 || idx >= placeholders.Count || placeholders[idx] == null ||
                    !placeholders[idx].activeSelf)
                {
                    tmpRelease.Add(idx);
                }
            }
            for (int i = 0; i < tmpRelease.Count; i++) ReleaseBinding(tmpRelease[i]);

            // Priority row (if any) binds first, unconditionally — see doc comment above.
            if (priorityPhysicalIndex.HasValue)
            {
                int pIdx = priorityPhysicalIndex.Value;
                if (pIdx >= 0 && pIdx < placeholders.Count)
                {
                    var pPh = placeholders[pIdx];
                    if (pPh != null && pPh.activeSelf && !rowBindings.ContainsKey(pIdx))
                        BindRow(pIdx);
                }
            }

            // Bind active placeholders not yet bound. Song binds are capped per call (see doc
            // comment above); headers are never throttled. Already-bound rows (including the
            // priority row just handled) are skipped via the rowBindings check below.
            const int MaxSongBindsPerSync = 1;
            int songBindsThisCall = 0;
            for (int i = 0; i < placeholders.Count; i++)
            {
                var ph = placeholders[i];
                if (ph == null || !ph.activeSelf) continue;
                if (rowBindings.ContainsKey(i)) continue;

                int contentIdx = ContentIndexFor(i);
                bool isSongRow = contentIdx >= 0 && view[contentIdx].kind == ViewRowKind.Song;
                if (isSongRow)
                {
                    if (songBindsThisCall >= MaxSongBindsPerSync) continue; // pick up next Sync() call
                    songBindsThisCall++;
                }

                BindRow(i);
            }
        }

        public static int IndexOf(string songID)
            => songToViewIndex.TryGetValue(songID, out int i) ? i : -1;

        /// <summary>Current scroll index in CANONICAL (buffer-independent) terms — 0 is always the
        /// real top row, whatever the current wrap buffer is (0 when inactive). Used to snapshot
        /// per-level scroll; safe to save now and restore later even if wrapping is toggled
        /// in between.</summary>
        public static float GetScroll() => (active && scroller != null) ? scroller.GetScrollIndex() - wrapBuffer : 0f;

        /// <summary>
        /// Directly set the scroll position (canonical, like GetScroll), clamped to the current
        /// view's range. Used by FolderRowManager.ToggleFolder to restore a folder header's exact
        /// on-screen offset after a rebuild, when a raw scroll index wouldn't still point at the
        /// same place (e.g. a different, much larger folder collapsed/expanded in the same toggle,
        /// shifting every later header's row index).
        /// </summary>
        public static void SetScroll(float canonicalIndex)
        {
            if (!active || scroller == null) return;
            float physical = canonicalIndex + wrapBuffer;
            float maxScroll = Mathf.Max(0f, PhysicalRowCount - scroller.displayCount);
            float clamped = Mathf.Clamp(physical, 0f, maxScroll);
            scroller.SnapTo(clamped, true);
            lastIntendedPhysicalScroll = clamped;
            scrollDirtiedByInput = false;
        }

        // ── Scroll anchor (keep what's on screen in place across a rebuild) ────

        /// <summary>
        /// A snapshot of the rows currently on screen, taken before a rebuild, so the same rows can
        /// be put back at the same screen position afterwards. Holds each visible row's identity
        /// key and its (wrap-cycle-adjusted) canonical index at capture time.
        /// </summary>
        internal sealed class ScrollAnchor
        {
            public float scroll;      // canonical scroll at capture
            public int viewCount;     // view.Count at capture (to resolve the wrap cycle)
            public readonly List<string> keys = new List<string>();
            public readonly List<int> indices = new List<int>(); // canonical, may be outside [0, viewCount) when wrapping
        }

        /// <summary>Stable identity of a row across rebuilds, or null if the row has none.</summary>
        private static string RowKey(ViewRow row)
        {
            switch (row.kind)
            {
                case ViewRowKind.FolderHeader: return "H:" + row.folderName;
                case ViewRowKind.Song: return string.IsNullOrEmpty(row.songID) ? null : "S:" + row.Key;
                case ViewRowKind.DownloadableSong: return string.IsNullOrEmpty(row.songID) ? null : "D:" + row.songID;
                case ViewRowKind.Action:
                    if (!string.IsNullOrEmpty(row.actionId)) return "A:" + row.actionId;
                    return string.IsNullOrEmpty(row.label) ? null : "L:" + row.label;
            }
            return null;
        }

        /// <summary>
        /// Capture the rows currently on screen (top to bottom). Returns null when the list isn't
        /// shown or is empty. Pair with <see cref="RestoreScrollAnchor"/> after SetView.
        /// </summary>
        public static ScrollAnchor CaptureScrollAnchor()
        {
            if (!active || scroller == null || view.Count == 0) return null;

            var anchor = new ScrollAnchor { scroll = GetScroll(), viewCount = view.Count };
            int n = view.Count;
            int top = Mathf.FloorToInt(anchor.scroll);
            int rows = Mathf.CeilToInt(scroller.displayCount) + 1;

            for (int i = 0; i < rows; i++)
            {
                int idx = top + i;
                if (wrapBuffer <= 0 && (idx < 0 || idx >= n)) continue; // no ghost copies when not wrapping
                int m = ((idx % n) + n) % n;
                string key = RowKey(view[m]);
                if (key == null) continue;
                anchor.keys.Add(key);
                anchor.indices.Add(idx);
            }
            return anchor.keys.Count > 0 ? anchor : null;
        }

        /// <summary>
        /// After a rebuild, find the first captured row that still exists and scroll so it sits at
        /// the same screen position as before. Rows added or removed above the view (e.g. a new
        /// lobby suggestion in the pinned Suggested Songs folder) then no longer shift what the
        /// player is looking at. If none of the captured rows exist anymore, the scroll is left as
        /// SetView put it (same canonical index).
        /// </summary>
        public static void RestoreScrollAnchor(ScrollAnchor anchor)
        {
            if (anchor == null || !active || scroller == null || view.Count == 0) return;

            int newN = view.Count;
            for (int k = 0; k < anchor.keys.Count; k++)
            {
                int oldIdx = anchor.indices[k];
                int oldMod = ((oldIdx % anchor.viewCount) + anchor.viewCount) % anchor.viewCount;

                // Nearest match to where it used to be (a song can be listed more than once).
                int best = -1;
                int bestDist = int.MaxValue;
                for (int i = 0; i < newN; i++)
                {
                    if (RowKey(view[i]) != anchor.keys[k]) continue;
                    int d = Math.Abs(i - oldMod);
                    if (d < bestDist) { bestDist = d; best = i; }
                }
                if (best < 0) continue;

                // Keep the same wrap cycle the row was on screen in (0 when not wrapping).
                int cycle = (wrapBuffer > 0) ? Mathf.FloorToInt((float)oldIdx / anchor.viewCount) : 0;
                int newIdx = cycle * newN + best;

                float newScroll = anchor.scroll + (newIdx - oldIdx);
                if (Mathf.Abs(newScroll - GetScroll()) > 0.001f)
                    SetScroll(newScroll);
                return;
            }
        }

        /// <summary>
        /// Clears every pooled row's remembered binding (SongPoolItem.boundSong), so the next time
        /// each slot binds — even to the exact same song as before — BindRow sees a mismatch and
        /// does a genuine Init() rebind instead of skipping it.
        ///
        /// Needed for mod features (like a scoring-type toggle) that need every row to fully
        /// re-initialize: nothing is actually bound while an overlay like the Options menu is open
        /// (viewSongIDs is empty then), so a plain "refresh whatever's currently bound" call has
        /// nothing to act on. By the time the same folder reopens afterward, its rows land back on
        /// the exact songs they had before — which BindRow's boundSong check treats as "nothing
        /// changed" and skips entirely, so nothing we patch on Init()/UpdateHighScoreInfo would ever
        /// even get called. Clearing boundSong here removes that shortcut for one rebind.
        /// </summary>
        public static void InvalidateAllBoundSongs()
        {
            for (int i = 0; i < songPool.Count; i++)
                if (songPool[i] != null) songPool[i].boundSong = null;
        }

        /// <summary>
        /// The pooled SongSelectItem currently displaying songID (or a row key), or null if
        /// off-screen. A community map leaderboard ID also finds that map's row.
        /// </summary>
        public static SongSelectItem GetBoundItem(string songID)
        {
            int idx = IndexOf(songID);
            if (idx < 0 && !string.IsNullOrEmpty(songID) && CommunityMapManager.Count > 0)
            {
                string mapKey = CommunityMapManager.ViewKeyForLeaderboardId(songID);
                if (mapKey != null) idx = IndexOf(mapKey);
            }
            if (idx < 0) return null;
            if (!rowBindings.TryGetValue(idx + wrapBuffer, out Binding b) || b.isHeader) return null;
            return songPool[b.slot].ssi;
        }

        /// <summary>
        /// Scroll the view to a song and select it. Replaces the old mSongButtons-based
        /// scroll+OnSelect used by AutoSelect / RandomSong (wired up in Phase 3).
        /// </summary>
        public static void ScrollToAndSelect(string songID) => ScrollToAndSelect(songID, false);

        /// <summary>
        /// Select songID, scrolling to center it. If preserveIfVisible is true and the row is
        /// already within the current window, the scroll position is left untouched (used by the
        /// leave/return restore so an in-view song keeps your exact prior position).
        /// </summary>
        private static int selectSeq = 0; // newest-wins: each select bumps this; older coroutines bail

        public static void ScrollToAndSelect(string songID, bool preserveIfVisible)
        {
            int idx0 = IndexOf(songID);
            if (!active) return;
            if (idx0 < 0) { DebugLog.Log($"[VList] ScrollToAndSelect: '{songID}' not in current view."); return; }
            int mySeq = ++selectSeq;
            MelonCoroutines.Start(ScrollToAndSelectCo(songID, idx0 + wrapBuffer, preserveIfVisible, generation, mySeq));
        }

        private static bool IsRowInWindow(int physicalIndex)
        {
            float top = scroller.GetScrollIndex();
            float bottom = top + scroller.displayCount - 1;
            return physicalIndex >= top && physicalIndex <= bottom;
        }

        private static IEnumerator ScrollToAndSelectCo(string songID, int physicalIndex, bool preserveIfVisible, int gen, int seq)
        {
            // Decide whether to scroll. If restoring and the row is already visible at the current
            // (restored) position, don't move — keeps the user's exact prior scroll. Otherwise
            // center the row.
            bool doScroll = !(preserveIfVisible && IsRowInWindow(physicalIndex));
            if (doScroll)
            {
                float maxScroll = Mathf.Max(0f, PhysicalRowCount - scroller.displayCount);
                float target = Mathf.Clamp(physicalIndex - scroller.displayCount / 2f, 0f, maxScroll);
                scroller.SnapTo(target, true);
                scroller.UpdateScroll(-1);
                lastIntendedPhysicalScroll = target;
                scrollDirtiedByInput = false;
            }

            // Wait for the row to bind (placeholders/scroller settle over a few frames on re-entry).
            const int maxFrames = 30;
            SongSelectItem item = null;
            for (int f = 0; f < maxFrames; f++)
            {
                yield return null;
                // Bail if: torn down, the view was rebuilt under us (stale session — the guard
                // against a pre-leave/return coroutine resuming mid-rebuild), or a newer select
                // superseded this one (rapid Random Song presses — newest wins).
                if (!active || gen != generation || seq != selectSeq) yield break;
                Sync(physicalIndex); // priority: our target row binds now, others still throttled
                item = GetBoundItem(songID);
                if (item != null) break;
            }

            if (item == null) { DebugLog.Log($"[VList] ScrollToAndSelect: '{songID}' did not bind after {maxFrames} frames."); yield break; }
            if (gen != generation || seq != selectSeq) yield break;

            SelectBoundItem(songID, item);
        }

        /// <summary>
        /// Select a song that's already within the visible window (e.g. the first song of a
        /// just-opened folder) WITHOUT moving the scroll. Falls back to scroll+select if the
        /// row isn't currently bound.
        /// </summary>
        public static void SelectInView(string songID)
        {
            int idx0 = IndexOf(songID);
            if (!active || idx0 < 0) return;
            MelonCoroutines.Start(SelectInViewCo(songID, idx0 + wrapBuffer, generation));
        }

        private static IEnumerator SelectInViewCo(string songID, int physicalIndex, int gen)
        {
            yield return null;
            if (!active || gen != generation) yield break;
            Sync(physicalIndex); // priority: our target row binds now, others still throttled
            yield return null;
            if (!active || gen != generation) yield break;

            var item = GetBoundItem(songID);
            if (item == null) { ScrollToAndSelect(songID); yield break; } // not actually visible → scroll to it

            SelectBoundItem(songID, item);
        }

        private static void SelectBoundItem(string songID, SongSelectItem item)
        {
            // A community map row's key isn't a songID: track its parent song (the OnSelect
            // postfix sets the map selection itself).
            ExScoring.selectedSong = CommunityMapManager.ParentForViewKey(songID) ?? songID;
            ExScoring.isAutoSelecting = true;
            try
            {
                item.OnSelect();
                ExScoring.UpdateLaunchPanelInfo();
            }
            finally { ExScoring.isAutoSelecting = false; }

            ExScoring.menuState = MenuState.State.SongPage;
        }

        /// <summary>
        /// After opening a folder, keep the current scroll position if the folder's songs are
        /// already visible; otherwise scroll just enough to reveal them, in whichever direction
        /// they actually are. Reused by the Phase 2 FolderRowManager hand-off.
        /// </summary>
        public static void RevealFolderIfNeeded(string folderName)
        {
            if (!active || scroller == null) return;

            float curCanonical = scroller.GetScrollIndex() - wrapBuffer;

            // Wrap-cycle-adjusted: if the header that's actually on screen near the current
            // scroll is a mirrored ghost copy, this lands on that copy's true canonical index
            // (which can be outside [0, view.Count)) rather than always the raw modulo one.
            int hdr = HeaderIndexNear(folderName, curCanonical);
            if (hdr < 0 || view.Count <= 0) return;

            int n = view.Count;
            int hdrMod = ((hdr % n) + n) % n; // back into [0, n) just to check the row kind
            if (hdrMod + 1 >= n || view[hdrMod + 1].kind != ViewRowKind.Song)
                return; // folder empty or not actually open

            int firstSong = hdr + 1; // wrap-cycle-adjusted, comparable against curCanonical
            float maxScroll = Mathf.Max(0f, PhysicalRowCount - scroller.displayCount);

            // Genuinely already visible (both bounds) → leave the scroll alone.
            if (firstSong >= curCanonical && firstSong < curCanonical + scroller.displayCount) return;

            // Otherwise scroll just enough to reveal it, in whichever direction it
            // actually is. Previously this only checked the bottom bound, so a stale
            // scroll position left over from a much taller folder (e.g. collapsing a
            // large expanded folder shrinks the view a lot) could sit ABOVE where the
            // newly-opened folder now lives and be wrongly treated as "already visible",
            // stranding the view far from the folder instead of revealing it.
            float targetCanonical = (firstSong < curCanonical)
                ? firstSong                                    // above window → scroll up just enough
                : firstSong - scroller.displayCount + 1;       // below window → scroll down just enough
            float targetPhysical = Mathf.Clamp(targetCanonical + wrapBuffer, 0f, maxScroll);
            scroller.SnapTo(targetPhysical, true);
            lastIntendedPhysicalScroll = targetPhysical;
            scrollDirtiedByInput = false;
        }

        /// <summary>DIAGNOSTIC: log the game-side list state the original ShowSongList will see.</summary>
        public static void LogStateBeforeRebuild()
        {
            var ss = songSelect ?? UnityEngine.Object.FindObjectOfType<SongSelect>();
            if (ss == null) { DebugLog.Log("[VList-DIAG] no SongSelect"); return; }

            int btnCount = -1, btnNulls = 0;
            try
            {
                var b = ss.mSongButtons;
                if (b != null)
                {
                    btnCount = b.Count;
                    for (int i = 0; i < b.Count; i++) if (b[i] == null) btnNulls++;
                }
            }
            catch (Exception e) { DebugLog.Log("[VList-DIAG] mSongButtons threw: " + e.Message); }

            int rows = -1;
            try { if (ss.scroller != null && ss.scroller.mRows != null) rows = ss.scroller.mRows.Count; }
            catch { }

            float scrollIdx = -999f, mIdx = -999f, mDestIdx = -999f;
            try
            {
                if (ss.scroller != null)
                {
                    scrollIdx = ss.scroller.GetScrollIndex();
                    mIdx = ss.scroller.mIndex;
                    mDestIdx = ss.scroller.mDestinationIndex;
                }
            }
            catch { }

            DebugLog.Log($"[VList-DIAG] before rebuild: mSongButtons={btnCount} (nulls={btnNulls}), " +
                            $"mRows={rows}, active={active}, songPool={songPool.Count}, headerPool={headerPool.Count}, " +
                            $"scrollIdx={scrollIdx:0.00}, mIndex={mIdx:0.00}, mDestIdx={mDestIdx:0.00}, wrapBuffer={wrapBuffer}");
        }

        public static void Teardown()
        {
            // Capture the scroll position FIRST, before anything below touches the native
            // scroller (ClearPlaceholders() calls scroller.ClearRows(), which resets the
            // scroller's index to 0 as a side effect of clearing all rows).
            //
            // Prefer the scroller's live value ONLY if real user input has actually touched it
            // since our last deliberate SetView/SetScroll/etc — otherwise trust our own recorded
            // intent instead. Something in the native song-page pipeline can silently reset the
            // scroller's index shortly after we set it (observed only on a session's very first
            // song-page entry, with no call of ours in between to explain it — most likely a
            // one-time native Start()/init side effect on the scroller component), and re-reading
            // the live value at that moment would capture that spurious reset instead of the
            // position we actually meant to be at.
            if (scroller != null)
            {
                try
                {
                    float physical = scrollDirtiedByInput ? scroller.GetScrollIndex() : lastIntendedPhysicalScroll;
                    savedScrollOffset = physical - wrapBuffer;
                    hasSavedScroll = true;
                    DebugLog.Log($"[VList-DIAG] Teardown captured: scrollIdx={scroller.GetScrollIndex():0.00}, " +
                                    $"dirtiedByInput={scrollDirtiedByInput}, lastIntended={lastIntendedPhysicalScroll:0.00}, " +
                                    $"using={physical:0.00}, wrapBuffer={wrapBuffer}, savedScrollOffset={savedScrollOffset:0.00}");
                }
                catch { hasSavedScroll = false; }
            }

            SongListDiag.Event($"[VList] Teardown: had {view.Count} rows, bindings={rowBindings.Count}, placeholders={placeholders.Count}");

            active = false;
            generation++; // invalidate any in-flight select coroutines from this session

            ReleaseAllBindings(); // pooled visuals (incl. the just-selected one) go back to hiddenHolder, inactive
            ClearPlaceholders();  // destroys only the empty placeholder GOs and empties mRows

            // CRITICAL: SongSelectItem.Init() registered our pooled items into songSelect.mSongButtons.
            // The game's ShowSongList (which runs right after this teardown, from the patch prefix)
            // DESTROYS every item in that list as part of its rebuild — which would destroy our
            // pooled GameObjects and crash BindRow on .transform next frame. Remove ours first.
            if (songSelect != null && songSelect.mSongButtons != null)
            {
                try
                {
                    for (int i = 0; i < songPool.Count; i++)
                        if (songPool[i] != null && songPool[i].ssi != null)
                            songSelect.mSongButtons.Remove(songPool[i].ssi);
                }
                catch (Exception e) { SongListDiag.Error("VirtualSongList.Teardown mSongButtons purge", e); }
            }

            // Reset the live scroll position for the game's imminent empty rebuild (scroll was
            // already captured above, before this).
            if (scroller != null)
            {
                scroller.mIndex = 0f;
                scroller.mDestinationIndex = 0f;
            }

            // NOTE: pools are deliberately NOT destroyed. The game caches the SongSelectItem
            // the user last selected; destroying it here left a dangling reference that crashed
            // the game's own ShowSongList on the next entry. Keeping pooled items alive (inactive,
            // under hiddenHolder) avoids that and makes re-activation instant (no re-cloning).

            view.Clear();
            viewSongIDs.Clear();
            songToViewIndex.Clear();
        }

        // ── Binding ──────────────────────────────────────────────────────────

        private static void BindRow(int physicalIndex)
        {
            int contentIdx = ContentIndexFor(physicalIndex);
            if (contentIdx < 0) return; // empty view; nothing to bind
            var row = view[contentIdx];
            var ph = placeholders[physicalIndex];

            if (row.kind == ViewRowKind.Song)
            {
                int slot = AcquireSongSlot();
                if (slot < 0)
                {
                    if (!poolWarming) SongListDiag.Event($"[VList] Song pool exhausted (pool={songPool.Count}, rows waiting to bind).");
                    return; // ALWAYS bail when there's no slot — never fall through to songPool[slot]
                }
                var pi = songPool[slot];

                // The game's ShowSongList can destroy items we registered via Init. If this slot's
                // GameObject was destroyed, rebuild it before use (touching .transform would throw).
                if (!Alive(pi.go) || (pi.ssi != null && !Alive(pi.ssi)))
                {
                    RevivePoolItem(slot);
                    pi = songPool[slot];
                }

                pi.go.transform.SetParent(ph.transform, false);
                pi.go.transform.localPosition = Vector3.zero;
                pi.go.transform.localRotation = Quaternion.identity;
                pi.go.SetActive(true);

                // Which community map (if any) this item shows — before Init, so the high-score
                // patch running inside Init looks up the map's score instead of the parent's.
                if (pi.ssi != null)
                {
                    int itemId = pi.ssi.GetInstanceID();
                    if (row.mapPath != null) itemMapPaths[itemId] = row.mapPath;
                    else itemMapPaths.Remove(itemId);
                }

                // Re-Init also when this item still shows another row's title override and this row
                // doesn't want that same text (Init puts the song's own title back). Keyed on the
                // row key, so a parent song row and its community map rows never skip a rebind.
                string rowKey = row.Key;
                // Also re-Init when the item isn't wired to the live SongSelect: a pooled item that
                // survived a menu rebuild (parked in the DontDestroyOnLoad holder) keeps a dead
                // mSongSelect, and native OnSelect then throws before selecting the song.
                // A campaign line (mapper label) that this row doesn't want also needs a re-Init.
                if (pi.boundSong != rowKey || (pi.appliedTitle != null && pi.appliedTitle != row.titleOverride)
                    || pi.appliedCampaignLine != row.campaignLine
                    || !IsWiredToCurrentSelect(pi.ssi))
                {
                    if (pi.ssi != null) pi.ssi.Init(row.songID, songSelect);
                    pi.boundSong = rowKey;
                    pi.appliedTitle = null;
                    pi.appliedCampaignLine = null;
                }

                if (row.titleOverride != null && pi.appliedTitle != row.titleOverride)
                    ApplyTitleOverride(pi, row);

                // Community map rows: Init shows the parent song's mapper, who didn't make the map.
                // (A later normal row has a different key, so its Init puts the mapper back.)
                if (row.mapPath != null && pi.ssi != null && pi.ssi.mapperLabel != null)
                    pi.ssi.mapperLabel.text = "";

                // Campaign view rows: the song's campaign stars and challenges in the mapper line.
                if (row.campaignLine != null && pi.ssi != null && pi.ssi.mapperLabel != null)
                {
                    pi.ssi.mapperLabel.text = row.campaignLine;
                    pi.appliedCampaignLine = row.campaignLine;
                }

                // Gold button (the early-access contest look) on songs that have community maps.
                // Only the song's own row; the map rows in the Community Maps folder stay silver.
                ApplyCommunityMapGold(pi, WantsCommunityMapGold(row));

                // SongSelectItem.Init registers the item into songSelect.mSongButtons. Since the
                // game now builds an empty list and we own the display, keep our recycled pool
                // items OUT of that list — otherwise the game's own ShowSongList iterates a
                // deactivated/reparented pooled item on re-entry and NREs. (Idempotent; harmless
                // if the item isn't present.)
                try
                {
                    if (songSelect != null && songSelect.mSongButtons != null && pi.ssi != null)
                        songSelect.mSongButtons.Remove(pi.ssi);
                }
                catch (Exception e) { DebugLog.Log("[VList] mSongButtons.Remove failed: " + e.Message); }

                if (pi.ssi != null && pi.ssi.button != null)
                {
                    pi.ssi.button.destroyOnShot = false;
                    pi.ssi.button.disableOnShot = false;
                    pi.ssi.button.doMeshExplosion = false;
                    pi.ssi.button.SetInteractable(true);
                }

                // Selection indicator follows the SONG, not the GameObject (suppressed while an
                // action row is selected).
                if (pi.ssi != null)
                    ApplySongIndicator(pi, row);

                pi.inUse = true;
                rowBindings[physicalIndex] = new Binding { isHeader = false, slot = slot };
            }
            else // FolderHeader or Action — both use the header pool's styled button
            {
                int slot = AcquireHeaderSlot();
                if (slot < 0)
                {
                    if (!poolWarming) SongListDiag.Event($"[VList] Header pool exhausted (pool={headerPool.Count}, rows waiting to bind).");
                    return; // ALWAYS bail when there's no slot — never fall through to headerPool[slot]
                }
                var hi = headerPool[slot];

                if (!Alive(hi.go))
                {
                    headerPool[slot] = CreateHeaderPoolItem(songSelect.songSelectItemPrefab.gameObject, slot);
                    hi = headerPool[slot];
                    SongListDiag.Event($"[VList] Revived destroyed header pool slot {slot}.");
                }

                hi.go.transform.SetParent(ph.transform, false);
                hi.go.transform.localPosition = Vector3.zero;
                hi.go.transform.localRotation = Quaternion.identity;
                hi.go.SetActive(true);

                // Per-row color (folder grey, or the action row's own color).
                if (hi.quadMat != null) hi.quadMat.color = row.color;

                // Default: star icons off (header pool is shared with text folders / action rows).
                if (hi.starDisplay != null) hi.starDisplay.SetActive(false);

                // Label rows can't be hit or highlighted; every other row turns its colliders back
                // on, so a pooled item that last showed a label never stays unshootable.
                SetHeaderCollidersEnabled(hi, !(row.kind == ViewRowKind.Action && row.labelOnly));

                if (row.kind == ViewRowKind.FolderHeader)
                {
                    if (row.starHeader && hi.starDisplay != null && hi.starObjs != null)
                    {
                        // Star-icon header: no text title, count on the second line, lit star icons (pips only when tier==0).
                        if (hi.title != null) hi.title.text = "";
                        if (hi.artist != null) hi.artist.text = row.subLabel ?? $"{row.songCount} song{(row.songCount != 1 ? "s" : "")}";
                        ApplyStarIcons(hi, row.starDiff, row.starTier);
                    }
                    else
                    {
                        if (hi.title != null)
                            hi.title.text = row.style == null ? row.folderName
                                : row.style.hideName ? ""
                                : !string.IsNullOrEmpty(row.style.displayName) ? row.style.displayName
                                : row.folderName;
                        if (hi.artist != null) hi.artist.text = row.subLabel ?? $"{row.songCount} song{(row.songCount != 1 ? "s" : "")}";
                    }

                    if (hi.button != null)
                    {
                        string captured = row.folderName;
                        int capturedIndex = physicalIndex - wrapBuffer; // exact, no modulo — identifies this specific copy
                        hi.button.onHitEvent = new UnityEvent();
                        hi.button.onHitEvent.AddListener(new Action(() => FolderToggleHandler?.Invoke(captured, capturedIndex)));
                        hi.button.SetInteractable(true);
                    }
                }
                else // Action
                {
                    if (hi.title != null) hi.title.text = row.label ?? "";
                    if (hi.artist != null) hi.artist.text = row.subLabel ?? "";

                    if (hi.button != null)
                    {
                        Action cb = (row.disabled || row.labelOnly) ? null : row.onHit;
                        hi.button.onHitEvent = new UnityEvent();
                        hi.button.onHitEvent.AddListener(new Action(() => cb?.Invoke()));
                        // Pooled: always set, so a disabled row's state never leaks to the next bind.
                        // Label rows stay "interactable" so they aren't dimmed; their colliders are off instead.
                        hi.button.SetInteractable(row.labelOnly || !row.disabled);
                    }
                }

                // Always applied (style may be null) so a pooled item never keeps another row's image/text color.
                ApplyFolderStyle(hi, row.kind == ViewRowKind.FolderHeader && !row.starHeader ? row.style : null);

                hi.inUse = true;
                rowBindings[physicalIndex] = new Binding { isHeader = true, slot = slot };
                ApplyHeaderIndicator(hi, row);
            }
        }

        /// <summary>
        /// Swaps the song item's title text for row.titleOverride. The item's title label is found
        /// as the text currently showing the song's own title (set by SongSelectItem.Init).
        /// </summary>
        private static void ApplyTitleOverride(SongPoolItem pi, ViewRow row)
        {
            try
            {
                if (pi.ssi == null) return;
                SongList.SongData data = SongList.I != null ? SongList.I.GetSong(row.songID) : null;
                string title = data != null ? data.title : null;
                if (string.IsNullOrEmpty(title)) return;

                var texts = pi.go.GetComponentsInChildren<TextMeshProUGUI>(true);
                for (int i = 0; i < texts.Length; i++)
                {
                    if (texts[i] != null && texts[i].text == title)
                    {
                        texts[i].text = row.titleOverride;
                        pi.appliedTitle = row.titleOverride;
                        return;
                    }
                }
            }
            catch (Exception e) { DebugLog.Log("[VList] ApplyTitleOverride failed: " + e.Message); }
        }

        /// <summary>Turns a header-pool item's colliders on/off (cached on first use).</summary>
        private static void SetHeaderCollidersEnabled(HeaderPoolItem hi, bool enabled)
        {
            try
            {
                if (hi.colliders == null)
                {
                    hi.colliders = new List<Collider>();
                    var found = hi.go.GetComponentsInChildren<Collider>(true);
                    for (int i = 0; i < found.Length; i++)
                    {
                        if (found[i] != null) hi.colliders.Add(found[i]);
                    }
                }
                if (hi.collidersEnabled == enabled) return;

                for (int i = 0; i < hi.colliders.Count; i++)
                {
                    if (hi.colliders[i] != null) hi.colliders[i].enabled = enabled;
                }
                hi.collidersEnabled = enabled;
            }
            catch (Exception e) { DebugLog.Log("[VList] SetHeaderCollidersEnabled failed: " + e.Message); }
        }

        // ── Selection indicators ───────────────────────────────────────────────

        /// <summary>Re-apply selection highlights to all currently-bound rows.</summary>
        public static void RefreshSelectionIndicators()
        {
            foreach (var kv in rowBindings)
            {
                int contentIdx = ContentIndexFor(kv.Key);
                // Bindings can be stale here (SetView bailed early, or a scene change destroyed
                // the pooled objects before the next rebuild), so bounds-check against the view.
                if (contentIdx < 0 || contentIdx >= view.Count) continue;
                var b = kv.Value;
                if (b.isHeader) ApplyHeaderIndicator(headerPool[b.slot], view[contentIdx]);
                else ApplySongIndicator(songPool[b.slot], view[contentIdx]);
            }
        }

        // ── Community map gold button ────────────────────────────────────────

        private const string GoldMaterialName = "ButtonMirror_Gold";
        private static Material goldMaterial;
        private static float goldNextSearchTime;
        private static bool goldMissingLogged;

        /// <summary>
        /// The game's own gold mirror material (used by the early-access community map contest
        /// song; same shader as the normal ButtonMirror). Looked up by name among loaded
        /// materials; when it isn't loaded, retried at most every 5 s.
        /// </summary>
        private static Material GetGoldMaterial()
        {
            if (goldMaterial != null) return goldMaterial;
            if (Time.realtimeSinceStartup < goldNextSearchTime) return null;
            goldNextSearchTime = Time.realtimeSinceStartup + 5f;

            try
            {
                foreach (UnityEngine.Object o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<Material>()))
                {
                    if (o == null || o.name != GoldMaterialName) continue;
                    Material m = o.TryCast<Material>();
                    if (m == null) continue;
                    goldMaterial = m;
                    DebugLog.Log($"[VList] Found '{GoldMaterialName}' for community map songs.");
                    return goldMaterial;
                }
            }
            catch (Exception e) { DebugLog.Log($"[VList] '{GoldMaterialName}' lookup failed: " + e.Message); }

            if (!goldMissingLogged)
            {
                goldMissingLogged = true;
                DebugLog.Log($"[VList] '{GoldMaterialName}' not loaded; songs with community maps stay silver for now.");
            }
            return null;
        }

        /// <summary>Gold only on a song's own row, when the option is on and the song has maps
        /// (the map rows in the Community Maps folder stay silver).</summary>
        private static bool WantsCommunityMapGold(ViewRow row)
            => Config.GoldCommunityMapSongs && row.mapPath == null && CommunityMapManager.HasMaps(row.songID);

        /// <summary>Re-applies the gold/silver button to the rows on screen (option toggled).</summary>
        public static void RefreshCommunityMapGold()
        {
            try
            {
                foreach (var kv in rowBindings)
                {
                    if (kv.Value.isHeader) continue;
                    int contentIdx = ContentIndexFor(kv.Key);
                    if (contentIdx < 0 || contentIdx >= view.Count) continue;
                    if (kv.Value.slot < 0 || kv.Value.slot >= songPool.Count) continue;
                    ApplyCommunityMapGold(songPool[kv.Value.slot], WantsCommunityMapGold(view[contentIdx]));
                }
            }
            catch (Exception e) { DebugLog.Log("[VList] RefreshCommunityMapGold failed: " + e.Message); }
        }

        /// <summary>
        /// Puts the gold material on the item's Quad, or its own original material back. The
        /// original is captured the first time, before anything is changed.
        /// </summary>
        private static void ApplyCommunityMapGold(SongPoolItem pi, bool wantGold)
        {
            if (pi == null || !Alive(pi.go)) return;

            if (!pi.quadLookedUp)
            {
                pi.quadLookedUp = true;
                Transform quad = FindChild(pi.go.transform, "Quad");
                if (quad != null)
                {
                    pi.quadRenderer = quad.GetComponent<MeshRenderer>();
                    if (pi.quadRenderer != null) pi.quadOriginalMat = pi.quadRenderer.sharedMaterial;
                }
                if (pi.quadRenderer == null) DebugLog.Log($"[VList] No Quad renderer on '{pi.go.name}', gold button skipped.");
            }
            if (pi.quadRenderer == null || !Alive(pi.quadRenderer)) return;

            if (wantGold)
            {
                if (pi.quadGold) return;
                Material gold = GetGoldMaterial();
                if (gold == null) return;
                pi.quadRenderer.sharedMaterial = gold;
                pi.quadGold = true;
            }
            else if (pi.quadGold)
            {
                if (pi.quadOriginalMat != null) pi.quadRenderer.sharedMaterial = pi.quadOriginalMat;
                pi.quadGold = false;
            }
        }

        /// <summary>Song selection highlight — shown for the selected song unless an action is selected.</summary>
        private static void ApplySongIndicator(SongPoolItem pi, ViewRow row)
        {
            if (pi.ssi == null) return;
            string selectedKey = CommunityMapManager.SelectedViewKey(ExScoring.selectedSong);
            if (SelectedActionId == null && row.Key == selectedKey)
            {
                ExScoring.UpdateSongSelectionIndicator(pi.ssi, selectedKey);
            }
            else
            {
                var stale = pi.ssi.transform.Find("SelectedIndicator");
                if (stale != null) stale.gameObject.SetActive(false);
            }
        }

        /// <summary>Action/header selection highlight — shown when the row's actionId is selected.</summary>
        private static void ApplyHeaderIndicator(HeaderPoolItem hi, ViewRow row)
        {
            // Pooled GameObject destroyed (e.g. after calibration) — BindRow revives the slot and
            // re-applies the indicator on the next bind, so just skip it here.
            if (hi == null || !Alive(hi.go)) return;

            bool sel = !string.IsNullOrEmpty(row.actionId) && row.actionId == SelectedActionId;
            Transform existing = hi.go.transform.Find("SelectedIndicator");

            if (!sel)
            {
                if (existing != null) existing.gameObject.SetActive(false);
                return;
            }

            if (existing == null)
            {
                if (ExScoring.difficultyIndicatorSource == null) return;
                var ind = UnityEngine.Object.Instantiate(ExScoring.difficultyIndicatorSource, hi.go.transform);
                ind.name = "SelectedIndicator";
                ind.transform.localPosition = new Vector3(0f, 0f, -0.05f);
                ind.transform.localRotation = Quaternion.identity;
                ind.transform.localScale = new Vector3(3.625f, 1.5f, 1f); // match song-row indicator
                var r = ind.GetComponent<MeshRenderer>();
                if (r != null) { r.material.color = ExScoring.IndicatorPurple; r.sortingOrder = -1; }
                existing = ind.transform;
            }
            existing.gameObject.SetActive(true);
        }

        private static void ReleaseBinding(int viewIndex)
        {
            if (!rowBindings.TryGetValue(viewIndex, out Binding b)) return;
            rowBindings.Remove(viewIndex);

            if (b.isHeader)
            {
                var hi = headerPool[b.slot];
                if (Alive(hi.go))
                {
                    hi.go.SetActive(false);
                    hi.go.transform.SetParent(hiddenHolder.transform, false);
                }
                hi.inUse = false;
            }
            else
            {
                var pi = songPool[b.slot];
                if (Alive(pi.go))
                {
                    pi.go.SetActive(false);
                    pi.go.transform.SetParent(hiddenHolder.transform, false);
                }
                pi.inUse = false;
            }
        }

        private static void ReleaseAllBindings()
        {
            tmpRelease.Clear();
            foreach (var kv in rowBindings) tmpRelease.Add(kv.Key);
            for (int i = 0; i < tmpRelease.Count; i++) ReleaseBinding(tmpRelease[i]);
            tmpRelease.Clear();
        }

        private static int AcquireSongSlot()
        {
            for (int i = 0; i < songPool.Count; i++) if (!songPool[i].inUse) return i;
            return -1;
        }

        private static int AcquireHeaderSlot()
        {
            for (int i = 0; i < headerPool.Count; i++) if (!headerPool[i].inUse) return i;
            return -1;
        }

        // ── Placeholders ───────────────────────────────────────────────────────

        private static void BuildPlaceholders()
        {
            var sw = Stopwatch.StartNew();
            int reused = 0, created = 0;
            int total = PhysicalRowCount;

            for (int i = 0; i < total; i++)
            {
                GameObject go = RentPlaceholder(ref reused, ref created);
                go.transform.SetParent(scrollParent, false);
                go.transform.localPosition = Vector3.zero;
                go.transform.localRotation = Quaternion.identity;
                go.transform.localScale = Vector3.one;
                go.SetActive(true); // scroller deactivates off-window rows in the UpdateScroll that follows
                placeholders.Add(go);
                scroller.AddRow(go);
            }

            sw.Stop();
            DebugLog.Log($"[VList-PERF] BuildPlaceholders: {total} rows " +
                            $"(reused={reused}, created={created}, poolFree={placeholderPool.Count}) " +
                            $"in {sw.Elapsed.TotalMilliseconds:0.0} ms");
        }

        /// <summary>Take an idle placeholder from the pool, or create one if the pool is empty
        /// (or the pooled GO was destroyed out from under us).</summary>
        private static GameObject RentPlaceholder(ref int reused, ref int created)
        {
            int last = placeholderPool.Count - 1;
            if (last >= 0)
            {
                var go = placeholderPool[last];
                placeholderPool.RemoveAt(last);
                if (Alive(go)) { reused++; return go; }
                DebugLog.Log("[VList] Pooled placeholder was destroyed; creating a replacement.");
            }

            created++;
            return new GameObject("VList_Row");
        }

        private static void ClearPlaceholders()
        {
            var sw = Stopwatch.StartNew();
            EnsureHiddenHolder(); // the Teardown path doesn't call EnsureRefs; be defensive

            // Empty the scroller's row list WITHOUT destroying the GOs (we reuse them next SetView).
            if (scroller != null)
            {
                bool prev = scroller.destroyChildren;
                scroller.destroyChildren = false;
                try { scroller.ClearRows(); }
                catch (Exception e) { SongListDiag.Error("VirtualSongList.ClearRows", e); }
                scroller.destroyChildren = prev;
            }

            // Return placeholders to the pool (deactivated, parked under hiddenHolder).
            int returned = 0;
            for (int i = 0; i < placeholders.Count; i++)
            {
                var go = placeholders[i];
                if (!Alive(go)) continue;
                go.SetActive(false);
                go.transform.SetParent(hiddenHolder.transform, false);
                placeholderPool.Add(go);
                returned++;
            }
            placeholders.Clear();

            sw.Stop();
            DebugLog.Log($"[VList-PERF] ClearPlaceholders: returned {returned} to pool " +
                            $"(poolFree={placeholderPool.Count}) in {sw.Elapsed.TotalMilliseconds:0.0} ms");
        }

        /// <summary>
        /// Tier 2: pre-create empty placeholder GameObjects in the background so the first open of
        /// the largest folder rents instead of allocating. Cheap empty GOs only — needs just the
        /// hidden holder, no SongSelect refs. Safe to call on every song-page entry: no-ops once
        /// capacity (free pool + in-use) already meets the target, and raises an in-flight warm's
        /// target if a later call asks for more (e.g. a reload grew a folder).
        /// </summary>
        public static void WarmPlaceholderPool(int target)
        {
            if (target <= 0) return;
            EnsureHiddenHolder();
            if (placeholderPool.Count + placeholders.Count >= target) return;
            warmTarget = Mathf.Max(warmTarget, target);
            if (warming) return;
            warming = true;
            MelonCoroutines.Start(WarmPlaceholderPoolCo());
        }

        private static IEnumerator WarmPlaceholderPoolCo()
        {
            const int perFrame = 250; // empty GOs are cheap; lower this if a frame still spikes
            int created = 0, frames = 0;
            double workMs = 0;

            try
            {
                while (placeholderPool.Count + placeholders.Count < warmTarget)
                {
                    var sw = Stopwatch.StartNew();
                    int batch = 0;
                    while (batch < perFrame && placeholderPool.Count + placeholders.Count < warmTarget)
                    {
                        var go = new GameObject("VList_Row");
                        go.SetActive(false);
                        go.transform.SetParent(hiddenHolder.transform, false);
                        placeholderPool.Add(go);
                        batch++; created++;
                    }
                    sw.Stop();
                    workMs += sw.Elapsed.TotalMilliseconds;
                    frames++;
                    yield return null;
                }
            }
            finally
            {
                warming = false;
            }

            DebugLog.Log($"[VList-PERF] WarmPlaceholderPool: pre-created {created} over {frames} frame(s), " +
                            $"{workMs:0.0} ms total work (poolFree={placeholderPool.Count}, target={warmTarget})");
        }

        // ── Pools (created once per activation, reused across SetView calls) ────

        private static void EnsurePools()
        {
            int target = Mathf.CeilToInt(scroller.displayCount) + PoolBuffer;
            poolTarget = Mathf.Max(poolTarget, target);

            if (songPool.Count >= poolTarget && headerPool.Count >= poolTarget) return;
            if (poolWarming) return; // a warm is already filling toward poolTarget
            poolWarming = true;
            MelonCoroutines.Start(EnsurePoolsCo());
        }

        private static IEnumerator EnsurePoolsCo()
        {
            const int perFrame = 4; // ~3 ms each; don't go below 2 (auto-select waits ~30 frames)
            var prefabGO = songSelect.songSelectItemPrefab.gameObject;
            int created = 0, frames = 0;
            double workMs = 0;

            try
            {
                while (songPool.Count < poolTarget || headerPool.Count < poolTarget)
                {
                    var sw = Stopwatch.StartNew();
                    int batch = 0;
                    while (batch < perFrame && (songPool.Count < poolTarget || headerPool.Count < poolTarget))
                    {
                        // Fill the smaller pool first so both grow together — the visible window may
                        // be all headers (collapsed root) or include songs (open folder).
                        if (songPool.Count <= headerPool.Count && songPool.Count < poolTarget)
                            songPool.Add(CreateSongPoolItem(prefabGO, songPool.Count));
                        else if (headerPool.Count < poolTarget)
                            headerPool.Add(CreateHeaderPoolItem(prefabGO, headerPool.Count));
                        else if (songPool.Count < poolTarget)
                            songPool.Add(CreateSongPoolItem(prefabGO, songPool.Count));
                        batch++; created++;
                    }
                    sw.Stop();
                    workMs += sw.Elapsed.TotalMilliseconds;
                    frames++;
                    yield return null; // OnLateUpdate's Sync binds newly-servable rows each frame
                }
            }
            finally
            {
                poolWarming = false; // never let a thrown frame strand the warm flag
            }

            DebugLog.Log($"[VList-PERF] EnsurePools(async): created {created} over {frames} frame(s), " +
                            $"{workMs:0.0} ms work (song={songPool.Count}, header={headerPool.Count}, target={poolTarget})");
        }

        private static SongPoolItem CreateSongPoolItem(GameObject prefabGO, int index)
        {
            var clone = UnityEngine.Object.Instantiate(prefabGO, hiddenHolder.transform);
            clone.name = "VList_SongPool_" + index;
            clone.SetActive(false);
            return new SongPoolItem
            {
                go = clone,
                ssi = clone.GetComponent<SongSelectItem>(),
                inUse = false,
                boundSong = null
            };
        }

        /// <summary>
        /// IL2CPP-safe "is this object still alive" check. A destroyed Il2Cpp object's managed
        /// wrapper is non-null but compares equal to null via the Unity == override; touching its
        /// .transform throws. Use this before reusing any pooled GameObject.
        /// </summary>
        private static bool Alive(UnityEngine.Object o) => o != null;

        /// <summary>Rebuild a song pool slot whose GameObject was destroyed (e.g. by the game).</summary>
        private static void RevivePoolItem(int slot)
        {
            var prefabGO = songSelect.songSelectItemPrefab.gameObject;
            songPool[slot] = CreateSongPoolItem(prefabGO, slot);
            SongListDiag.Event($"[VList] Revived destroyed song pool slot {slot}.");
        }

        private static HeaderPoolItem CreateHeaderPoolItem(GameObject prefabGO, int index)
        {
            var clone = UnityEngine.Object.Instantiate(prefabGO, hiddenHolder.transform);
            clone.name = "VList_HeaderPool_" + index;
            clone.SetActive(false);

            // A header has no song data — remove SongSelectItem so its Update/OnSelect never run.
            var ssi = clone.GetComponent<SongSelectItem>();
            if (ssi != null) UnityEngine.Object.Destroy(ssi);

            // Cache the title/artist labels before re-styling.
            TextMeshProUGUI title = null, artist = null;
            var tmps = clone.GetComponentsInChildren<TextMeshProUGUI>(true);
            foreach (var tmp in tmps)
            {
                if (tmp.name == "title") { title = tmp; tmp.fontStyle = FontStyles.Bold; }
                else if (tmp.name == "artist") artist = tmp;
            }

            HideDecorations(clone);
            HideCanvasElements(clone);
            DisableBloom(clone);
            GunButton button = StyleFolderQuad(clone, out Material quadMat);

            // Cache the StarDisplay subtree so star-sort headers can light icons later.
            // HideCanvasElements left StarDisplay inactive; we re-enable it only on star headers.
            GameObject starDisplay = null, starPips = null;
            Dictionary<string, GameObject> starObjs = null;
            Transform sd = FindChild(clone.transform, "StarDisplay");
            if (sd != null)
            {
                starDisplay = sd.gameObject;
                Transform pips = FindChild(sd, "star_pips");
                if (pips != null) starPips = pips.gameObject;
                Transform starsRoot = FindChild(sd, "stars");
                if (starsRoot != null)
                {
                    starObjs = new Dictionary<string, GameObject>();
                    for (int i = 0; i < starsRoot.childCount; i++)
                    {
                        Transform c = starsRoot.GetChild(i);
                        if (!starObjs.ContainsKey(c.name)) starObjs.Add(c.name, c.gameObject);
                    }
                }
            }

            var item = new HeaderPoolItem
            {
                go = clone,
                title = title,
                artist = artist,
                button = button,
                quadMat = quadMat,
                inUse = false,
                starDisplay = starDisplay,
                starPips = starPips,
                starObjs = starObjs,
                titleColor = title != null ? title.color : Color.white,
                artistColor = artist != null ? artist.color : Color.white
            };
            CreateFolderImageLayer(item);
            return item;
        }

        // ── folder.json image layer ──────────────────────────────────────────

        private static Shader folderImageShader;

        /// <summary>
        /// Adds a hidden, collider-less image mesh as a child of the header's Quad. The Quad's mesh
        /// is NOT a unit quad (measured ~4x), so the image mesh is built to the Quad mesh's bounds:
        /// scale (1,1) at localPosition = bounds center covers the whole button, and
        /// imageSize / imagePosition are fractions of that rect.
        /// </summary>
        private static void CreateFolderImageLayer(HeaderPoolItem hi)
        {
            try
            {
                Transform quad = FindChild(hi.go.transform, "Quad");
                if (quad == null) return;
                hi.quadTransform = quad;

                if (folderImageShader == null)
                    folderImageShader = Shader.Find("Sprites/Default") ?? Shader.Find("Unlit/Transparent");
                if (folderImageShader == null)
                {
                    DebugLog.Log("[VList] No shader for folder images (Sprites/Default, Unlit/Transparent).");
                    return;
                }

                var go = new GameObject("FolderImage");
                go.layer = quad.gameObject.layer;
                go.transform.SetParent(quad, false);
                go.transform.localRotation = Quaternion.identity;
                go.transform.localScale = Vector3.one;

                // Button rect in Quad-local space, from the Quad's own mesh (fallback: unit quad).
                Vector3 center = Vector3.zero;
                Vector2 size = Vector2.one;
                var quadFilter = quad.GetComponent<MeshFilter>();
                if (quadFilter != null && quadFilter.sharedMesh != null)
                {
                    Bounds b = quadFilter.sharedMesh.bounds;
                    if (b.size.x > 1e-5f && b.size.y > 1e-5f)
                    {
                        center = b.center;
                        size = new Vector2(b.size.x, b.size.y);
                    }
                }
                hi.quadMeshCenter = center;
                hi.quadMeshSize = size;

                // Just in front of the Quad (verified in-game: -0.01 local z is the player's side),
                // so it draws over the folder color but under the labels.
                go.transform.localPosition = new Vector3(center.x, center.y, center.z - 0.01f);

                float hx = size.x * 0.5f, hy = size.y * 0.5f;
                var mesh = new Mesh { name = "FolderImageMesh" };
                mesh.vertices = new Vector3[]
                {
                    new Vector3(-hx, -hy, 0f), new Vector3(hx, -hy, 0f),
                    new Vector3(-hx,  hy, 0f), new Vector3(hx,  hy, 0f)
                };
                mesh.uv = new Vector2[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(0f, 1f), new Vector2(1f, 1f) };
                mesh.triangles = new int[] { 0, 2, 1, 2, 3, 1 };
                mesh.RecalculateBounds();
                mesh.hideFlags = HideFlags.DontUnloadUnusedAsset;

                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                var renderer = go.AddComponent<MeshRenderer>();
                var mat = new Material(folderImageShader) { color = Color.white };
                mat.hideFlags = HideFlags.DontUnloadUnusedAsset;
                renderer.sharedMaterial = mat;

                go.SetActive(false);
                hi.imageGo = go;
                hi.imageMat = mat;
                hi.imageMesh = mesh;
            }
            catch (Exception e)
            {
                DebugLog.Log("[VList] CreateFolderImageLayer failed: " + e.Message);
            }
        }

        /// <summary>Applies (or clears, with null) a folder.json style on a bound header.</summary>
        private static void ApplyFolderStyle(HeaderPoolItem hi, FolderStyle style)
        {
            try
            {
                Color? textColor = style != null ? style.textColor : null;
                if (hi.title != null) hi.title.color = textColor ?? hi.titleColor;
                if (hi.artist != null) hi.artist.color = textColor ?? hi.artistColor;

                bool show = style != null && style.image != null
                            && hi.imageGo != null && hi.imageMat != null && hi.imageMesh != null && hi.quadTransform != null;
                if (!show)
                {
                    if (hi.imageGo != null && hi.imageGo.activeSelf) hi.imageGo.SetActive(false);
                    return;
                }

                Texture2D tex = style.image;
                float bright = 1f - style.imageDim;
                hi.imageMat.mainTexture = tex;
                hi.imageMat.color = new Color(bright, bright, bright, 1f);

                // Aspect ratios: the button's (its mesh rect measured in world space, so parent
                // scale/rotation is accounted for), the image area's, the texture's.
                Vector2 area = style.imageSize;
                float worldW = hi.quadTransform.TransformVector(new Vector3(hi.quadMeshSize.x, 0f, 0f)).magnitude;
                float worldH = hi.quadTransform.TransformVector(new Vector3(0f, hi.quadMeshSize.y, 0f)).magnitude;
                float buttonAspect = worldH > 1e-5f ? worldW / worldH : 1f;
                float areaAspect = buttonAspect * area.x / area.y;
                float texAspect = tex.height > 0 ? (float)tex.width / tex.height : 1f;

                Vector2 scale = area;
                float u0 = 0f, u1 = 1f, v0 = 0f, v1 = 1f;
                switch (style.imageFit)
                {
                    case FolderImageFit.Crop:
                        if (texAspect > areaAspect)
                        {
                            float w = areaAspect / texAspect; // visible fraction of the texture width
                            u0 = (1f - w) * 0.5f; u1 = u0 + w;
                        }
                        else
                        {
                            float h = texAspect / areaAspect;
                            v0 = (1f - h) * 0.5f; v1 = v0 + h;
                        }
                        break;
                    case FolderImageFit.Fit:
                        if (texAspect > areaAspect) scale.y = area.y * (areaAspect / texAspect);
                        else scale.x = area.x * (texAspect / areaAspect);
                        break;
                        // Stretch: full texture over the full area.
                }

                hi.imageMesh.uv = new Vector2[] { new Vector2(u0, v0), new Vector2(u1, v0), new Vector2(u0, v1), new Vector2(u1, v1) };

                Transform t = hi.imageGo.transform;
                t.localPosition = new Vector3(
                    hi.quadMeshCenter.x + style.imagePosition.x * hi.quadMeshSize.x,
                    hi.quadMeshCenter.y + style.imagePosition.y * hi.quadMeshSize.y,
                    t.localPosition.z);
                t.localScale = new Vector3(scale.x, scale.y, 1f);

                if (!hi.imageGo.activeSelf) hi.imageGo.SetActive(true);
            }
            catch (Exception e)
            {
                DebugLog.Log("[VList] ApplyFolderStyle failed: " + e.Message);
            }
        }

        private static void DestroyPool()
        {
            for (int i = 0; i < songPool.Count; i++)
                if (songPool[i].go != null) UnityEngine.Object.Destroy(songPool[i].go);
            songPool.Clear();

            for (int i = 0; i < headerPool.Count; i++)
                if (headerPool[i].go != null) UnityEngine.Object.Destroy(headerPool[i].go);
            headerPool.Clear();
        }

        // ── Header styling (ported from FolderRowManager; consolidated in Phase 2) ──

        private static void HideDecorations(GameObject row)
        {
            Transform t = row.transform;
            for (int i = 0; i < t.childCount; i++)
            {
                Transform child = t.GetChild(i);
                if (child.name == "Quad" || child.name == "Canvas") continue;
                child.gameObject.SetActive(false);
            }
        }

        private static void HideCanvasElements(GameObject row)
        {
            string[] toHide = { "StarDisplay", "mapper", "high_score", "percent",
                                "friends", "friends_icon", "global", "global_icon" };
            foreach (string name in toHide)
            {
                Transform target = FindChild(row.transform, name);
                if (target != null) target.gameObject.SetActive(false);
            }
        }

        private static void DisableBloom(GameObject row)
        {
            var all = row.GetComponentsInChildren<Transform>(true);
            foreach (var t in all)
            {
                string n = t.name;
                if (n.Contains("Bloom") || n.Contains("bloom") || n.Contains("Glow") || n.Contains("glow"))
                    t.gameObject.SetActive(false);
            }
        }

        private static GunButton StyleFolderQuad(GameObject row, out Material mat)
        {
            mat = null;
            Transform quad = FindChild(row.transform, "Quad");
            if (quad == null) return null;

            var renderer = quad.GetComponent<MeshRenderer>();
            if (renderer != null)
            {
                Shader sh = Shader.Find("Unlit/Color") ?? Shader.Find("Standard");
                if (sh != null)
                {
                    mat = new Material(sh) { color = ViewRow.FolderColor };
                    renderer.material = mat;
                }
            }

            var gunButton = quad.GetComponent<GunButton>();
            if (gunButton != null)
            {
                gunButton.destroyOnShot = false;
                gunButton.disableOnShot = false;
                gunButton.doMeshExplosion = false;
                gunButton.doParticles = false;
                gunButton.fakeBloom = null;
                gunButton.highlightFakeBloom = null;
                gunButton.onHitEvent = new UnityEvent();
            }
            return gunButton;
        }

        /// <summary>Light the star icons on a star-sort header: enable the StarDisplay, show the 5
        /// background pips, then turn on starDiff's first `tier` stars (or all 5 gold stars when tier==6).</summary>
        private static void ApplyStarIcons(HeaderPoolItem hi, int starDiff, int tier)
        {
            hi.starDisplay.SetActive(true);
            if (hi.starPips != null) hi.starPips.SetActive(true);

            // Reset every star child off, then light the ones we want.
            foreach (var kv in hi.starObjs) kv.Value.SetActive(false);

            if (tier <= 0) return; // pips only (Unplayed)

            if (tier >= 6)
            {
                for (int n = 1; n <= 5; n++)
                    if (hi.starObjs.TryGetValue($"star_gold_{n:00}", out var g)) g.SetActive(true);
                return;
            }

            string prefix = "star_" + DiffPrefix(starDiff) + "_";
            int count = tier > 5 ? 5 : tier;
            for (int n = 1; n <= count; n++)
                if (hi.starObjs.TryGetValue($"{prefix}{n:00}", out var s)) s.SetActive(true);
        }

        /// <summary>GameObject name prefix for each difficulty's star set (Normal uses "medium").</summary>
        private static string DiffPrefix(int diff)
        {
            switch ((KataConfig.Difficulty)diff)
            {
                case KataConfig.Difficulty.Easy: return "easy";
                case KataConfig.Difficulty.Normal: return "medium";
                case KataConfig.Difficulty.Hard: return "hard";
                default: return "expert";
            }
        }

        private static Transform FindChild(Transform parent, string childName)
        {
            Transform found = parent.Find(childName);
            if (found != null) return found;
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform child = parent.GetChild(i);
                if (child.name == childName) return child;
                found = FindChild(child, childName);
                if (found != null) return found;
            }
            return null;
        }

        // ── Refs / lifecycle helpers ────────────────────────────────────────────

        private static bool EnsureRefs()
        {
            if (songSelect == null) songSelect = UnityEngine.Object.FindObjectOfType<SongSelect>();
            if (songSelect == null) { SongListDiag.Event("[VList] EnsureRefs failed: no SongSelect (not on the song page?)"); return false; }
            InvalidatePoolIfSongSelectChanged();
            scroller = songSelect.scroller;
            if (scroller == null) { SongListDiag.Event("[VList] EnsureRefs failed: no scroller on SongSelect " + SongListDiag.Obj(songSelect)); return false; }
            scrollParent = scroller.scrollParent;
            if (scrollParent == null) { SongListDiag.Event("[VList] EnsureRefs failed: no scrollParent"); return false; }
            if (songSelect.songSelectItemPrefab == null) { SongListDiag.Event("[VList] EnsureRefs failed: no songSelectItemPrefab"); return false; }
            EnsureHiddenHolder();
            return true;
        }

        /// <summary>
        /// True when this item's mSongSelect is the live SongSelect. A destroyed Il2Cpp object
        /// compares equal to null, so a stale reference to the old menu's SongSelect fails here.
        /// </summary>
        private static bool IsWiredToCurrentSelect(SongSelectItem ssi)
        {
            if (ssi == null || songSelect == null) return true; // nothing to re-wire against
            try
            {
                var current = ssi.mSongSelect;
                return current != null && current.Pointer == songSelect.Pointer;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// When the menu was rebuilt (new SongSelect instance), drop every pool item's bind cache so
        /// BindRow re-Inits it against the new SongSelect, even if it gets the same song back.
        /// </summary>
        private static void InvalidatePoolIfSongSelectChanged()
        {
            if (songSelect == null) return;
            IntPtr ptr = songSelect.Pointer;
            if (ptr == wiredSongSelectPtr) return;

            bool hadPrevious = wiredSongSelectPtr != IntPtr.Zero;
            wiredSongSelectPtr = ptr;
            if (!hadPrevious) return;

            int cleared = 0;
            foreach (var pi in songPool)
            {
                if (pi == null) continue;
                if (pi.boundSong != null) cleared++;
                pi.boundSong = null;
            }
            SongListDiag.Event($"[VList] New SongSelect instance; cleared bind cache on {cleared} song pool item(s).");
        }

        private static void EnsureHiddenHolder()
        {
            if (hiddenHolder == null)
            {
                hiddenHolder = new GameObject("VList_Hidden");
                hiddenHolder.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(hiddenHolder);
            }
        }

        public static int HeaderIndex(string folderName)
        {
            for (int i = 0; i < view.Count; i++)
                if (view[i].kind == ViewRowKind.FolderHeader && view[i].folderName == folderName)
                    return i; // canonical index
            return -1;
        }

        /// <summary>
        /// Like <see cref="HeaderIndex"/>, but when Wrap Song List has the content repeating
        /// (mirrored ghost copies before/after the real list), resolves to whichever wrap-cycle
        /// copy is actually nearest <paramref name="nearScroll"/> instead of always the raw
        /// [0, view.Count) index. Without this, a header shot in a mirrored copy gets treated as
        /// if it were the primary copy, producing a huge bogus offset from the real canonical
        /// scroll and snapping the view to the wrong place after a rebuild.
        /// Falls back to the plain <see cref="HeaderIndex"/> result when not wrapping.
        /// </summary>
        public static int HeaderIndexNear(string folderName, float nearScroll)
        {
            int baseIndex = HeaderIndex(folderName);
            if (baseIndex < 0 || wrapBuffer <= 0 || view.Count <= 0) return baseIndex;

            int n = view.Count;
            int k = Mathf.RoundToInt((nearScroll - baseIndex) / n);
            return baseIndex + k * n;
        }

        // ── Diagnostics (SongListDiag) ──────────────────────────────────────────

        /// <summary>
        /// Null if the list looks fine, otherwise why it looks empty or hidden. Only meaningful on
        /// the song page (SongListDiag.Tick checks that first).
        /// </summary>
        public static string EmptyReason()
        {
            if (!active) return "virtual list not active (no SetView since the last Teardown)";
            if (view.Count == 0) return "view has 0 rows";
            if (songSelect == null) return "SongSelect missing or destroyed";
            if (scroller == null) return "scroller missing or destroyed";
            if (scrollParent == null) return "scrollParent missing or destroyed";
            if (!scrollParent.gameObject.activeInHierarchy) return "scrollParent not active in hierarchy";
            if (placeholders.Count == 0) return "no placeholders";

            int activePh = 0, boundVisible = 0;
            for (int i = 0; i < placeholders.Count; i++)
            {
                var ph = placeholders[i];
                if (ph == null || !ph.activeSelf) continue;
                activePh++;
                if (rowBindings.TryGetValue(i, out Binding b) && BoundGo(b) is GameObject go && go != null && go.activeInHierarchy)
                    boundVisible++;
            }
            if (activePh == 0) return $"0 of {placeholders.Count} placeholders active (scroller window empty)";
            if (boundVisible == 0) return $"{activePh} active placeholders but none has a visible bound row";
            return null;
        }

        private static GameObject BoundGo(Binding b)
        {
            if (b.isHeader) return b.slot >= 0 && b.slot < headerPool.Count ? headerPool[b.slot].go : null;
            return b.slot >= 0 && b.slot < songPool.Count ? songPool[b.slot].go : null;
        }

        /// <summary>Full state snapshot for SongListDiag reports.</summary>
        public static string DiagState()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"  active={active}, generation={generation}, view={view.Count} rows ({viewSongIDs.Count} songs, {viewMapKeys.Count} maps), " +
                          $"wrapBuffer={wrapBuffer}, physical={PhysicalRowCount}");

            int kHeader = 0, kSong = 0, kAction = 0, kDl = 0;
            for (int i = 0; i < view.Count; i++)
            {
                switch (view[i].kind)
                {
                    case ViewRowKind.FolderHeader: kHeader++; break;
                    case ViewRowKind.Song: kSong++; break;
                    case ViewRowKind.Action: kAction++; break;
                    case ViewRowKind.DownloadableSong: kDl++; break;
                }
            }
            sb.AppendLine($"  row kinds: headers={kHeader}, songs={kSong}, actions={kAction}, downloadable={kDl}");
            if (view.Count > 0)
            {
                var first = new List<string>();
                for (int i = 0; i < view.Count && i < 5; i++) first.Add($"{view[i].kind}:{RowKey(view[i])}");
                sb.AppendLine("  first rows: " + string.Join(", ", first));
            }

            sb.AppendLine("  songSelect=" + SongListDiag.Obj(songSelect) +
                          (songSelect != null ? $" path={SongListDiag.PathOf(songSelect.transform)} activeInHierarchy={songSelect.gameObject.activeInHierarchy}" : "") +
                          $", wiredPtr={(wiredSongSelectPtr == IntPtr.Zero ? "none" : "set")}");
            try
            {
                var live = UnityEngine.Object.FindObjectOfType<SongSelect>();
                sb.AppendLine("  FindObjectOfType<SongSelect>=" + SongListDiag.Obj(live) +
                              (live != null && songSelect != null ? $" sameAsCached={live.Pointer == songSelect.Pointer}" : ""));
            }
            catch (Exception e) { sb.AppendLine("  FindObjectOfType<SongSelect> failed: " + e.Message); }

            if (scroller != null)
            {
                int mRows = -1;
                try { if (scroller.mRows != null) mRows = scroller.mRows.Count; } catch { }
                sb.AppendLine($"  scroller: go={SongListDiag.GoState(scroller.gameObject)}, mRows={mRows}, scrollIdx={scroller.GetScrollIndex():0.00}, " +
                              $"mIndex={scroller.mIndex:0.00}, mDest={scroller.mDestinationIndex:0.00}, displayCount={scroller.displayCount:0.0}, " +
                              $"lastIntended={lastIntendedPhysicalScroll:0.00}, dirtiedByInput={scrollDirtiedByInput}");
            }
            else sb.AppendLine("  scroller=" + SongListDiag.Obj(scroller));

            if (scrollParent != null)
            {
                sb.AppendLine($"  scrollParent: {SongListDiag.GoState(scrollParent.gameObject)}, path={SongListDiag.PathOf(scrollParent)}, " +
                              $"localPos={SongListDiag.V3(scrollParent.localPosition)}, localScale={SongListDiag.V3(scrollParent.localScale)}, " +
                              $"lossyScale={SongListDiag.V3(scrollParent.lossyScale)}, childCount={scrollParent.childCount}");
            }
            else sb.AppendLine("  scrollParent=" + SongListDiag.Obj(scrollParent));

            int phNull = 0, phActive = 0, boundVisible = 0, boundHidden = 0, unbound = 0;
            string firstBound = null;
            for (int i = 0; i < placeholders.Count; i++)
            {
                var ph = placeholders[i];
                if (ph == null) { phNull++; continue; }
                if (!ph.activeSelf) continue;
                phActive++;
                if (!rowBindings.TryGetValue(i, out Binding b)) { unbound++; continue; }
                var go = BoundGo(b);
                if (go != null && go.activeInHierarchy)
                {
                    boundVisible++;
                    if (firstBound == null)
                        firstBound = $"row {i} {(b.isHeader ? "header" : "song")} slot {b.slot}, phLocalPos={SongListDiag.V3(ph.transform.localPosition)}, " +
                                     $"goParentIsPh={(go.transform.parent != null && go.transform.parent.gameObject.Pointer == ph.Pointer)}";
                }
                else boundHidden++;
            }
            sb.AppendLine($"  placeholders={placeholders.Count} (null/destroyed={phNull}, active={phActive}), bindings={rowBindings.Count}, " +
                          $"activeBoundVisible={boundVisible}, activeBoundHidden={boundHidden}, activeUnbound={unbound}, placeholderPoolFree={placeholderPool.Count}");
            if (firstBound != null) sb.AppendLine("  first visible bound: " + firstBound);

            int songUse = 0, songDead = 0, hdrUse = 0, hdrDead = 0;
            foreach (var pi in songPool) { if (pi.inUse) songUse++; if (pi.go == null) songDead++; }
            foreach (var hi in headerPool) { if (hi.inUse) hdrUse++; if (hi.go == null) hdrDead++; }
            sb.AppendLine($"  songPool={songPool.Count} (inUse={songUse}, destroyed={songDead}), headerPool={headerPool.Count} (inUse={hdrUse}, destroyed={hdrDead}), " +
                          $"warming={warming}, poolWarming={poolWarming}, hiddenHolder={SongListDiag.Obj(hiddenHolder)}");

            int btnCount = -1;
            try { if (songSelect != null && songSelect.mSongButtons != null) btnCount = songSelect.mSongButtons.Count; } catch { }
            sb.Append($"  mSongButtons={btnCount}, hasSavedScroll={hasSavedScroll}, savedScrollOffset={savedScrollOffset:0.00}, selectedAction={SelectedActionId ?? "none"}");
            return sb.ToString();
        }

        /// <summary>Re-applies the last position we deliberately set, directly to the native fields.
        /// Used to undo a native reset (see ShellScrollableStartRestorePatch below) without going
        /// through SnapTo's own clamping, which could behave oddly if called at an odd moment
        /// mid-initialization.</summary>
        internal static void ReapplyLastIntendedScroll()
        {
            if (scroller == null) return;
            scroller.mIndex = lastIntendedPhysicalScroll;
            scroller.mDestinationIndex = lastIntendedPhysicalScroll;
        }
    }

    /// <summary>
    /// ShellScrollable.Start() resets mIndex/mDestinationIndex to 0 as part of its own native
    /// initialization — observed only on a session's very first song-page entry (Start() only
    /// fires once per component lifetime), shortly after our own SetView had already positioned it
    /// correctly, with no call of ours in between to explain it otherwise. Re-apply our last
    /// intended position immediately after Start() runs, so nothing downstream (including
    /// Teardown's capture) ever sees the spurious reset.
    /// </summary>
    [HarmonyPatch(typeof(ShellScrollable), "Start", new Type[0])]
    internal static class ShellScrollableStartRestorePatch
    {
        private static void Postfix(ShellScrollable __instance)
        {
            if (VirtualSongList.Scroller == null || __instance.Pointer != VirtualSongList.Scroller.Pointer)
                return;
            VirtualSongList.ReapplyLastIntendedScroll();
        }
    }

    /// <summary>
    /// The game's ShowSongList must run (it sets up the scroller's input/scroll machinery), but
    /// we tear our virtual list down and reset the scroll position FIRST, so the original's body
    /// doesn't index a stale scroll position against the (intentionally empty) id list — that was
    /// the recurring NRE. The FolderRowManager.Rebuild postfix then repopulates via SetView.
    /// </summary>
    [HarmonyPatch(typeof(SongSelect), "ShowSongList", new Type[0])]
    internal static class VListShowSongListPatch
    {
        private static void Prefix(SongSelect __instance)
        {
            // The native campaign page has its own SongSelect: it isn't ours.
            if (CampaignFolders.IsCampaignSongSelect(__instance)) return;
            SongListDiag.Event($"[VList] ShowSongList prefix: SongSelect={SongListDiag.Obj(__instance)}, vlistActive={VirtualSongList.IsActive}, " +
                               $"menuState={MenuState.GetState()}");
            VirtualSongList.LogStateBeforeRebuild();
            if (VirtualSongList.IsActive) VirtualSongList.Teardown();
        }

        /// <summary>
        /// The game's ShowSongList body intermittently NREs after pooled song items have been
        /// Init'd (it touches some game-side state that our recycling invalidates — the failure
        /// is inside its compiled body with no usable IL2CPP stack). In folder mode that body has
        /// nothing useful to build (we suppress its ids) and the scroll setup it does runs before
        /// the throw, so we swallow the exception. Because the original threw, the normal
        /// FolderRowManager.Rebuild POSTFIX is skipped — so we rebuild here instead.
        /// </summary>
        private static Exception Finalizer(SongSelect __instance, Exception __exception)
        {
            if (__exception == null) return null; // success path: the postfix handled the rebuild
            if (CampaignFolders.IsCampaignSongSelect(__instance)) return __exception; // not ours

            DebugLog.Log("[VList] Swallowed ShowSongList exception: " + __exception.Message);
            SongListDiag.Event($"[VList] ShowSongList threw (swallowed): {__exception.GetType().Name}: {__exception.Message}; rebuilding from the finalizer");
            try { FolderRowManager.Rebuild(__instance); }
            catch (Exception e) { SongListDiag.Error("ShowSongList finalizer rebuild", e); }
            return null; // suppress
        }
    }
}