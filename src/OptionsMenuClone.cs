using System;
using UnityEngine;
using MelonLoader;

namespace ExScoringMod
{
    /// <summary>
    /// Clones Audica's settings center panel (its own glass/frame + OptionsMenu) and parks it
    /// over the launch area. We drive it purely with ShowPage/AddButton/AddSlider/AddHeader —
    /// never SetPageActive/MenuState — so the menu state is never changed.
    /// </summary>
    internal static class OptionsMenuClone
    {
        private const string SettingsCenterPath = "ShellPage_Settings/page/ShellPanel_Center";
        private const string LaunchCenterPath = "ShellPage_Launch/page/ShellPanel_Center";

        internal static bool allowShowPage = false;
        private static GameObject cloneRoot;
        internal static ShellPage SongShellPage;
        internal static OptionsMenu Menu;

        /// <summary>Temporarily moves the shared clone (world space) — call RestoreDefaultPlacement()
        /// to put it back before showing it for its normal Options usage.</summary>
        public static void SetOverridePosition(Vector3 position, Vector3 eulerAngles)
        {
            if (cloneRoot == null) return;
            cloneRoot.transform.position = position;
            cloneRoot.transform.eulerAngles = eulerAngles;
        }

        /// <summary>
        /// Re-parents the clone under the live song page (via a fresh "menu" lookup each time,
        /// never a cached reference — a reference captured when the clone was originally built could
        /// itself become invalid later). Needed to regain the song page's "shootable" interactivity
        /// for normal Options-menu usage, in case anything else has moved the clone elsewhere.
        /// </summary>
        public static void RestoreDefaultPlacement()
        {
            if (cloneRoot == null) return;

            GameObject menuRoot = GameObject.Find("menu");
            if (menuRoot == null) { DebugLog.Log("[Options] RestoreDefaultPlacement: 'menu' root not found"); return; }

            Transform songPage = menuRoot.transform.Find("ShellPage_Song/page");
            Transform launchCenter = menuRoot.transform.Find(LaunchCenterPath);
            if (songPage == null || launchCenter == null)
            {
                DebugLog.Log($"[Options] RestoreDefaultPlacement: refs missing (songPage={(songPage != null)}, launchCenter={(launchCenter != null)})");
                return;
            }

            cloneRoot.transform.SetParent(songPage, false);
            cloneRoot.transform.localPosition = new Vector3(10.5f, 9.25f, 24f);
            cloneRoot.transform.rotation = launchCenter.rotation;
            Vector3 ls = launchCenter.lossyScale, ps = songPage.lossyScale;
            cloneRoot.transform.localScale = new Vector3(
                ps.x != 0 ? ls.x / ps.x : ls.x,
                ps.y != 0 ? ls.y / ps.y : ls.y,
                ps.z != 0 ? ls.z / ps.z : ls.z);
        }

        /// <summary>Build the clone once. Returns false (and logs why) if a source isn't found yet.</summary>
        public static bool EnsureClone()
        {
            if (cloneRoot != null && Menu != null) return true;

            GameObject menuRoot = GameObject.Find("menu");
            if (menuRoot == null) { DebugLog.Log("[Options] 'menu' root not found"); return false; }

            Transform src = menuRoot.transform.Find(SettingsCenterPath);
            if (src == null) { DebugLog.Log("[Options] settings source not found: " + SettingsCenterPath); return false; }
            DebugLog.Log("[Options] settings source found");

            cloneRoot = GameObject.Instantiate(src.gameObject);
            cloneRoot.name = "ExScoringOptionsPanel";
            cloneRoot.hideFlags |= HideFlags.DontUnloadUnusedAsset;

            Menu = cloneRoot.GetComponentInChildren<OptionsMenu>(true);
            if (Menu == null)
            {
                DebugLog.Log("[Options] OptionsMenu component not found on clone");
                GameObject.Destroy(cloneRoot); cloneRoot = null; return false;
            }

            // Parent under the (active, interactable) song page so the buttons are shootable,
            // but position it at the launch center's world transform so it sits where the
            // launch panel was.
            Transform songPage = menuRoot.transform.Find("ShellPage_Song/page");
            Transform launchCenter = menuRoot.transform.Find(LaunchCenterPath);
            if (songPage != null && launchCenter != null)
            {
                cloneRoot.transform.SetParent(songPage, false);
                cloneRoot.transform.localPosition = new Vector3(10.5f, 9.25f, 24f);
                cloneRoot.transform.rotation = launchCenter.rotation;
                Vector3 ls = launchCenter.lossyScale, ps = songPage.lossyScale;
                cloneRoot.transform.localScale = new Vector3(
                    ps.x != 0 ? ls.x / ps.x : ls.x,
                    ps.y != 0 ? ls.y / ps.y : ls.y,
                    ps.z != 0 ? ls.z / ps.z : ls.z);

                DebugLog.Log($"[Options] clone under song page, placed at world {launchCenter.position}");
            }
            else
            {
                DebugLog.Log($"[Options] placement refs missing (songPage={(songPage != null)}, launchCenter={(launchCenter != null)})");
            }

            // Detach from the "menu" hierarchy entirely (preserving current world position/rotation/
            // scale) and mark it to survive scene changes. Confirmed via log timeline that leaving it
            // parented under songPage/"menu" gets it destroyed the moment a song actually starts —
            // "menu" (or songPage within it) appears to get destroyed, not just deactivated, at that
            // transition, and Unity cascades Destroy() down to children. That was silently nulling out
            // cloneRoot/Menu, forcing a full rebuild attempt later on the results screen that then
            // failed since "menu" no longer exists post-song at all.
            cloneRoot.transform.SetParent(null, true);
            GameObject.DontDestroyOnLoad(cloneRoot);

            cloneRoot.SetActive(false);
            DebugLog.Log("[Options] clone created");
            return true;
        }

        public static void Show()
        {
            if (cloneRoot == null) return;
            cloneRoot.transform.localRotation = Quaternion.identity;
            cloneRoot.SetActive(true);
        }
        public static void Hide() { if (cloneRoot != null) cloneRoot.SetActive(false); }

        // ── Independent Play History panel ────────────────────────────────────────────────
        // Completely separate GameObject from cloneRoot/Menu above. Sharing one clone between
        // Play History and the real Options menu caused real bugs — Play History's overridden
        // rotation and its graphs/labels were leaking onto the Options menu (and vice versa)
        // since they were literally the same object. This is its own independent instance: own
        // GameObject, own position, own rotation, own content, never touched by the Options-menu
        // code path at all.
        private static GameObject historyCloneRoot;

        private static bool EnsureHistoryClone()
        {
            if (historyCloneRoot != null) return true;

            GameObject menuRoot = GameObject.Find("menu");
            if (menuRoot == null) { DebugLog.Log("[Options] EnsureHistoryClone: 'menu' root not found"); return false; }

            Transform src = menuRoot.transform.Find(SettingsCenterPath);
            if (src == null) { DebugLog.Log("[Options] EnsureHistoryClone: settings source not found"); return false; }

            historyCloneRoot = GameObject.Instantiate(src.gameObject);
            historyCloneRoot.name = "ExScoringHistoryPanel";
            historyCloneRoot.hideFlags |= HideFlags.DontUnloadUnusedAsset;
            historyCloneRoot.transform.SetParent(null, true);
            GameObject.DontDestroyOnLoad(historyCloneRoot);
            historyCloneRoot.SetActive(false);

            DebugLog.Log("[Options] history clone created");
            return true;
        }

        /// <summary>
        /// Shows the independent Play History panel at the given world position/rotation, with the
        /// given title. Switches its own OptionsMenu instance to a blank Customization page and
        /// clears its native rows first (otherwise it shows whatever real Settings content was
        /// active on the source panel at the moment it was cloned). Matches its scale to
        /// launchCenter's world scale (this clone is parentless, so localScale IS its world scale).
        /// Returns the nested OptionsMenu's own transform (not the clone root) as the content
        /// parent — graphs/labels were originally parented onto OptionsMenuClone.Menu.transform,
        /// which may sit at its own offset from the clone root, so using the root instead made
        /// everything land at the wrong position ("too low"). Clears any previously-added
        /// "(Clone)"-tagged content from that same transform. Returns null if the clone couldn't be
        /// built.
        /// </summary>
        public static Transform ShowHistoryPanel(Vector3 position, Vector3 eulerAngles, string title)
        {
            if (!EnsureHistoryClone()) return null;

            GameObject menuRoot = GameObject.Find("menu");
            Transform launchCenter = menuRoot != null ? menuRoot.transform.Find(LaunchCenterPath) : null;
            if (launchCenter != null)
            {
                historyCloneRoot.transform.localScale = launchCenter.lossyScale;
            }

            historyCloneRoot.transform.position = position;
            historyCloneRoot.transform.eulerAngles = eulerAngles;
            historyCloneRoot.SetActive(true);

            var menu = historyCloneRoot.GetComponentInChildren<OptionsMenu>(true);
            if (menu != null)
            {
                menu.ShowPage(OptionsMenu.Page.Customization);
                menu.mRows.Clear();
                menu.scrollable.ClearRows();
                menu.scrollable.mRows.Clear();
                menu.scrollable.mIndex = 0;
                menu.scrollable.destroyChildren = true;
                if (menu.screenTitle != null) menu.screenTitle.text = title ?? "";
            }

            Transform contentParent = menu != null ? menu.transform : historyCloneRoot.transform;
            for (int i = contentParent.childCount - 1; i >= 0; i--)
            {
                Transform child = contentParent.GetChild(i);
                if (child.gameObject.name.Contains("(Clone)"))
                    GameObject.DestroyImmediate(child.gameObject);
            }

            return contentParent;
        }

        public static void HideHistoryPanel()
        {
            if (historyCloneRoot != null) historyCloneRoot.SetActive(false);
        }
        // ── End independent Play History panel ────────────────────────────────────────────

        // ── Independent Leaderboard Stats panel ───────────────────────────────────────────
        // Third completely independent GameObject, same reasoning as the Play History clone above
        // — this one is deliberately NOT shared with historyCloneRoot even though the two panels
        // are visually mirrored counterparts of each other, because the mod's leaderboard-stats
        // feature needs History and Leaderboard stats to be open at the same time showing two
        // different runs (see LeaderboardStatsButton.cs / PlayHistoryButton.cs). Sharing either
        // clone between them would reintroduce exactly the cross-contamination bug this file's
        // history/Options split was already built to avoid.
        private static GameObject leaderboardStatsCloneRoot;

        // The "menu" root, kept once found: GameObject.Find only sees active objects, and the menu is
        // switched off during a song, where the results screen's leaderboard can open the stats panel.
        private static GameObject menuRootCache;

        private static GameObject FindMenuRoot()
        {
            if (menuRootCache == null) menuRootCache = GameObject.Find("menu"); // Unity-null if destroyed: looked up again
            return menuRootCache;
        }

        /// <summary>
        /// Builds the leaderboard stats panel's clone if it isn't there yet. Also called whenever a
        /// leaderboard row gets its hit-box (LeaderboardStatsButton.EnsureLeaderboardHitbox), so the
        /// clone already exists from the menu when the results screen needs it.
        /// </summary>
        internal static bool EnsureLeaderboardStatsClone()
        {
            if (leaderboardStatsCloneRoot != null) return true;

            GameObject menuRoot = FindMenuRoot();
            if (menuRoot == null) { DebugLog.Log("[Options] EnsureLeaderboardStatsClone: 'menu' root not found"); return false; }

            Transform src = menuRoot.transform.Find(SettingsCenterPath);
            if (src == null) { DebugLog.Log("[Options] EnsureLeaderboardStatsClone: settings source not found"); return false; }

            leaderboardStatsCloneRoot = GameObject.Instantiate(src.gameObject);
            leaderboardStatsCloneRoot.name = "ExScoringLeaderboardStatsPanel";
            leaderboardStatsCloneRoot.hideFlags |= HideFlags.DontUnloadUnusedAsset;
            leaderboardStatsCloneRoot.transform.SetParent(null, true);
            GameObject.DontDestroyOnLoad(leaderboardStatsCloneRoot);
            leaderboardStatsCloneRoot.SetActive(false);

            DebugLog.Log("[Options] leaderboard stats clone created");
            return true;
        }

        /// <summary>
        /// Leaderboard-stats equivalent of ShowHistoryPanel — same behavior (blank Customization
        /// page, native rows cleared, previous "(Clone)"-tagged content swept), its own independent
        /// clone/scale/position so it never touches historyCloneRoot's state.
        /// </summary>
        public static Transform ShowLeaderboardStatsPanel(Vector3 position, Vector3 eulerAngles, string title)
        {
            if (!EnsureLeaderboardStatsClone()) return null;

            // Without the menu (during a song) the panel keeps the scale it last had.
            GameObject menuRoot = FindMenuRoot();
            Transform launchCenter = menuRoot != null ? menuRoot.transform.Find(LaunchCenterPath) : null;
            if (launchCenter != null)
            {
                leaderboardStatsCloneRoot.transform.localScale = launchCenter.lossyScale;
            }

            leaderboardStatsCloneRoot.transform.position = position;
            leaderboardStatsCloneRoot.transform.eulerAngles = eulerAngles;
            leaderboardStatsCloneRoot.SetActive(true);

            var menu = leaderboardStatsCloneRoot.GetComponentInChildren<OptionsMenu>(true);
            if (menu != null)
            {
                menu.ShowPage(OptionsMenu.Page.Customization);
                menu.mRows.Clear();
                menu.scrollable.ClearRows();
                menu.scrollable.mRows.Clear();
                menu.scrollable.mIndex = 0;
                menu.scrollable.destroyChildren = true;
                if (menu.screenTitle != null) menu.screenTitle.text = title ?? "";
            }

            Transform contentParent = menu != null ? menu.transform : leaderboardStatsCloneRoot.transform;
            for (int i = contentParent.childCount - 1; i >= 0; i--)
            {
                Transform child = contentParent.GetChild(i);
                if (child.gameObject.name.Contains("(Clone)"))
                    GameObject.DestroyImmediate(child.gameObject);
            }

            return contentParent;
        }

        public static void HideLeaderboardStatsPanel()
        {
            if (leaderboardStatsCloneRoot != null) leaderboardStatsCloneRoot.SetActive(false);
        }
        // ── End independent Leaderboard Stats panel ───────────────────────────────────────

        /// <summary>Reset to a blank custom page, set the title, then let the category emit rows.</summary>
        // in OptionsMenuClone.Draw, at the top and bottom
        public static void Draw(string title, Action build)
        {
            if (Menu == null) return;
            allowShowPage = true;
            Menu.ShowPage(OptionsMenu.Page.Customization);
            allowShowPage = false;
            Wipe();
            if (Menu.screenTitle != null) Menu.screenTitle.text = title ?? "";
            build?.Invoke();
            Menu.scrollable.SnapTo(0, true);
        }

        /// <summary>
        /// Shows a page's real, native content as built by the game's own OptionsMenu logic —
        /// no Wipe(), no custom Build(). Used for pages we want to present unmodified (e.g. Customization).
        /// </summary>
        public static void DrawNativePage(string title, OptionsMenu.Page page)
        {
            if (Menu == null) return;
            allowShowPage = true;
            Menu.ShowPage(page);
            allowShowPage = false;
            if (title != null && Menu.screenTitle != null) Menu.screenTitle.text = title;
            Menu.scrollable.SnapTo(0, true);
        }

        public static void Wipe()
        {
            WipeMenu(Menu);
        }

        /// <summary>Wipe() for any OptionsMenu this mod draws on (the song-page clone or another one).</summary>
        public static void WipeMenu(OptionsMenu menu)
        {
            if (menu == null) return;
            Transform t = menu.transform;
            for (int i = t.childCount - 1; i >= 0; i--)
            {
                Transform child = t.GetChild(i);
                if (child.gameObject.name.Contains("(Clone)"))
                    GameObject.DestroyImmediate(child.gameObject); // Destroy is end-of-frame; DestroyImmediate clears them now
            }
            menu.mRows.Clear();
            menu.scrollable.ClearRows();
            menu.scrollable.mRows.Clear();
            menu.scrollable.mIndex = 0;
            menu.scrollable.destroyChildren = true;
        }

        // ── Drawing on another OptionsMenu ──
        // The Create*/Add* helpers below build on Target: the song-page clone (Menu) normally, or,
        // for the duration of a DrawOn call, another OptionsMenu (e.g. the Main page's Online Play
        // screen, OnlinePlayScreen.cs), with its buttons tied to that menu's own ShellPage.
        private static OptionsMenu drawTarget;
        private static ShellPage drawTargetShellPage;
        private static OptionsMenu Target => drawTarget ?? Menu;
        private static ShellPage TargetShellPage => drawTarget != null ? drawTargetShellPage : SongShellPage;

        /// <summary>
        /// Draw() for another OptionsMenu: blank custom page, title, then build's rows. The menu
        /// must be one the OptionsMenu.ShowPage patch (Hooks.cs) lets through only while
        /// allowShowPage is set, so the game never swaps its content for a native page.
        /// </summary>
        public static void DrawOn(OptionsMenu menu, ShellPage shellPage, string title, Action build)
        {
            if (menu == null) return;

            OptionsMenu previousTarget = drawTarget;
            ShellPage previousShellPage = drawTargetShellPage;
            drawTarget = menu;
            drawTargetShellPage = shellPage;
            try
            {
                allowShowPage = true;
                menu.ShowPage(OptionsMenu.Page.Customization);
                allowShowPage = false;
                WipeMenu(menu);
                if (menu.screenTitle != null) menu.screenTitle.text = title ?? "";
                build?.Invoke();
                menu.scrollable.SnapTo(0, true);
            }
            finally
            {
                allowShowPage = false;
                drawTarget = previousTarget;
                drawTargetShellPage = previousShellPage;
            }
        }

        /// <summary>
        /// Adds build's rows after whatever the menu already shows: no page switch, no wipe, no
        /// title change. Used to put the category buttons at the bottom of the game's own Settings
        /// Main page (GlobalOptions), with their buttons tied to that menu's ShellPage.
        /// </summary>
        public static void AppendOn(OptionsMenu menu, ShellPage shellPage, Action build)
        {
            if (menu == null) return;

            OptionsMenu previousTarget = drawTarget;
            ShellPage previousShellPage = drawTargetShellPage;
            drawTarget = menu;
            drawTargetShellPage = shellPage;
            try
            {
                build?.Invoke();
            }
            finally
            {
                drawTarget = previousTarget;
                drawTargetShellPage = previousShellPage;
            }
        }

        /// <summary>
        /// Adds the game's own hidden debug rows (OptionsMenu.AddDebugOptions, never called in retail)
        /// to Target after the rows already there. AddDebugOptions only builds them into mRows (via
        /// AddItem and the per-column mRowCount counters), so: point the counters at the end of mRows,
        /// call it, push the new mRows entries to the scroll list, and tie their GunButtons to the
        /// page's ShellPage. DebugOverlay.I is created first if missing, in case its toggles read it.
        /// Returns the number of rows added (0 on failure, logged).
        /// </summary>
        public static int AppendNativeDebugOptions()
        {
            OptionsMenu menu = Target;
            if (menu == null) return 0;

            try
            {
                EnsureDebugOverlay();

                var rows = menu.mRows;
                int before = rows != null ? rows.Count : 0;

                var counts = menu.mRowCount;
                if (counts != null)
                    for (int c = 0; c < counts.Length; c++) counts[c] = before;

                menu.AddDebugOptions();

                rows = menu.mRows;
                int after = rows != null ? rows.Count : 0;
                ShellPage shellPage = TargetShellPage;
                for (int i = before; i < after; i++)
                {
                    var row = rows[i];
                    if (row == null || row.Count == 0) continue;
                    menu.scrollable.AddRow(row);

                    for (int j = 0; j < row.Count; j++)
                    {
                        GameObject item = row[j];
                        if (item == null) continue;
                        var buttons = item.GetComponentsInChildren<GunButton>(true);
                        for (int k = 0; k < buttons.Length; k++)
                        {
                            GunButton gb = buttons[k];
                            if (gb == null) continue;
                            if (shellPage != null) gb.mShellPage = shellPage;
                            gb.SetInteractable(true);
                        }
                    }
                }

                DebugLog.Log($"[Options] game debug options: {after - before} rows added");
                return after - before;
            }
            catch (Exception ex)
            {
                MelonLogger.Log("[Options] game debug options failed: " + ex);
                return 0;
            }
        }

        // The one we spawned: DebugOverlay.I is only set in its Start(), so it can still be null the
        // frame after spawning, and a redraw then mustn't spawn a second one.
        private static GameObject spawnedDebugOverlay;

        private static void EnsureDebugOverlay()
        {
            if (DebugOverlay.I != null || spawnedDebugOverlay != null) return;
            var go = new GameObject("DebugOverlay");
            spawnedDebugOverlay = go;
            GameObject.DontDestroyOnLoad(go);
            go.AddComponent<DebugOverlay>();
            DebugLog.Log($"[Options] DebugOverlay created (I set: {DebugOverlay.I != null})");
        }

        // ── Create-only (returns the control's GameObject, does NOT add a row) ──

        public static GameObject CreateHeader(int col, string text)
        {
            return Target.AddHeader(col, text);
        }

        public static GameObject CreateToggle(int col, string label, Func<bool> get, Action<bool> set, string hover = null)
        {
            var omb = Target.AddButton(col, label,
                new Action(() => { set(!get()); }),
                new Func<bool>(() => get()),
                hover ?? label);

            var gb = omb.button;
            if (gb != null)
            {
                if (TargetShellPage != null) gb.mShellPage = TargetShellPage;
                gb.SetInteractable(true);
            }

            var help = omb.help;
            if (help != null)
            {
                if (help.text != null) help.text.text = hover ?? label;
                help.forceDisable = false;
            }

            return omb.gameObject;
        }

        /// <summary>
        /// A plain, momentary action button — click and it just runs onClick. No on/off state and
        /// no checkbox square (null isChecked). Same underlying Target.AddButton as CreateToggle.
        /// </summary>
        public static GameObject CreateButton(int col, string label, Action onClick, string hover = null)
        {
            // A null isChecked makes OptionsMenu build a plain button, with no checkbox square
            // (same as the Mod Settings mod's category buttons). Toggles use CreateToggle.
            var omb = Target.AddButton(col, label,
                new Action(onClick),
                (OptionsMenuButton.IsCheckedDelegate)null,
                hover ?? label);

            var gb = omb.button;
            if (gb != null)
            {
                if (TargetShellPage != null) gb.mShellPage = TargetShellPage;
                gb.SetInteractable(true);
            }

            var help = omb.help;
            if (help != null)
            {
                if (help.text != null) help.text.text = hover ?? label;
                help.forceDisable = false;
            }

            return omb.gameObject;
        }

        public static GameObject CreateSlider(int col, string label, Func<float> get, Action<float> set,
                                              float min, float max, float step, float def,
                                              string format = "N0", string hover = null)
        {
            var sl = Target.AddSlider(col, label, format,
                new Action<float>((amount) =>
                {
                    float v = get() + amount * step;
                    if (v > max) v = max; else if (v < min) v = min;
                    set(v);
                }),
                new Func<float>(() => get()),
                new Action(() => set(def)),
                hover ?? label,
                new Func<float, string>((v) => v.ToString(format)));
            return sl.gameObject;
        }

        public static GameObject CreateSlider(int col, string label, Func<float> get, Action<float> set,
                                              float min, float max, float step, float def,
                                              Func<float, string> displayFormatter, string hover = null)
        {
            var sl = Target.AddSlider(col, label, "N0",
                new Action<float>((amount) =>
                {
                    float v = get() + amount * step;
                    if (v > max) v = max; else if (v < min) v = min;
                    set(v);
                }),
                new Func<float>(() => get()),
                new Action(() => set(def)),
                hover ?? label,
                new Func<float, string>((v) => displayFormatter(v)));
            return sl.gameObject;
        }

        public static GameObject CreateCycle(int col, string label, string[] options,
                                             Func<int> get, Action<int> set, int def = 0, string hover = null)
        {
            int n = options != null ? options.Length : 0;
            var sl = Target.AddSlider(col, label, "0",
                new Action<float>((amount) =>
                {
                    if (n == 0) return;
                    int dir = amount > 0f ? 1 : (amount < 0f ? -1 : 0);
                    int idx = ((get() + dir) % n + n) % n;
                    set(idx);
                }),
                new Func<float>(() => get()),
                new Action(() => set(def)),
                hover ?? label,
                new Func<float, string>((v) =>
                {
                    if (n == 0) return "";
                    int idx = ((Mathf.RoundToInt(v) % n) + n) % n;
                    return options[idx];
                }));
            return sl.gameObject;
        }

        public static GameObject CreateWideSlider(string label, Func<float> get, Action<float> set,
                                          float min, float max, float step, float def,
                                          string format = "N0", string hover = null)
        {
            var sl = Target.AddSlider(0, label, format,
                new Action<float>((amount) =>
                {
                    float v = get() + amount * step;
                    if (v > max) v = max; else if (v < min) v = min;
                    set(v);
                }),
                new Func<float>(() => get()),
                new Action(() => set(def)),
                hover ?? label,
                new Func<float, string>((v) => v.ToString(format)));

            var go = sl.gameObject;
            MelonCoroutines.Start(ApplyWideSliderLayout(go));
            return go;
        }

        private static System.Collections.IEnumerator ApplyWideSliderLayout(GameObject go)
        {
            yield return null;

            if (go == null) yield break;

            Transform panelT = go.transform.Find("panel");
            Transform labelT = go.transform.Find("label");
            Transform leftT = go.transform.Find("left");
            Transform rightT = go.transform.Find("right");
            Transform resetT = go.transform.Find("reset");

            if (panelT != null)
            {
                panelT.localPosition = new Vector3(4.2f, panelT.localPosition.y, panelT.localPosition.z);
                panelT.localScale = new Vector3(1.95f, panelT.localScale.y, panelT.localScale.z);
            }

            if (leftT != null)
                leftT.localPosition = new Vector3(0.4f, leftT.localPosition.y, leftT.localPosition.z);

            if (rightT != null)
                rightT.localPosition = new Vector3(8.0f, rightT.localPosition.y, rightT.localPosition.z);

            if (resetT != null)
                resetT.localPosition = new Vector3(4.2f, resetT.localPosition.y, resetT.localPosition.z);

            if (labelT != null)
            {
                labelT.localPosition = new Vector3(4.2f, labelT.localPosition.y, labelT.localPosition.z);
                var rt = labelT.GetComponent<RectTransform>();
                if (rt != null)
                    rt.sizeDelta = new Vector2(8.0f, rt.sizeDelta.y);
            }
        }

        // ── Row adders ──

        public static void AddRow(GameObject single)
        {
            Target.scrollable.AddRow(single);
        }

        public static void AddRow(GameObject left, GameObject right)
        {
            var list = new Il2CppSystem.Collections.Generic.List<GameObject>();
            list.Add(left);
            if (right != null) list.Add(right);
            Target.scrollable.AddRow(list);
        }

        // ── Single-row convenience (unchanged signatures) ──

        public static void AddHeader(int col, string text)
            => AddRow(CreateHeader(col, text));

        public static void AddToggle(int col, string label, Func<bool> get, Action<bool> set, string hover = null)
            => AddRow(CreateToggle(col, label, get, set, hover));

        public static void AddButton(int col, string label, Action onClick, string hover = null)
            => AddRow(CreateButton(col, label, onClick, hover));

        public static void AddSlider(int col, string label, Func<float> get, Action<float> set,
                                     float min, float max, float step, float def, string format = "N0", string hover = null)
            => AddRow(CreateSlider(col, label, get, set, min, max, step, def, format, hover));

        public static void AddCycle(int col, string label, string[] options,
                                    Func<int> get, Action<int> set, int def = 0, string hover = null)
            => AddRow(CreateCycle(col, label, options, get, set, def, hover));

        public static void AddWideSlider(string label, Func<float> get, Action<float> set,
                                 float min, float max, float step, float def,
                                 string format = "N0", string hover = null)
            => AddRow(CreateWideSlider(label, get, set, min, max, step, def, format, hover));
    }
}