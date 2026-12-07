using System;
using System.Reflection;
using Harmony;
using TMPro;
using UnityEngine;
using UnityEngine.Events;

namespace ExScoringMod
{
    /// <summary>
    /// Audica Mode / EX Mode switch buttons that set Config.AudicaType / Config.ExType and light a
    /// SelectedIndicator on the active mode's button. There are two pairs:
    ///
    /// - Main page: on the center panel, left and right of Solo, cloned from the panel's native
    ///   Campaign button (lit with Campaign's own SelectedIndicator). Created from
    ///   ReleaseNotesPanel.Setup() (every Main page entry).
    /// - Song page: above the per-song leaderboard (menu/ShellPage_Launch/.../ShellPanel_Right),
    ///   cloned from the launch panel's PracticeToggle (same source as the Take Requests toggle,
    ///   SongRequestQueueToggle.cs) and lit with the same purple indicator as the Favorite
    ///   toggle (difficultyIndicatorSource). Parented next to the leaderboard's Friends button
    ///   (Self as a fallback) so they show and hide with the leaderboard. Created from a Postfix on
    ///   OnlineLeaderboard.UpdateLeaderboard (every leaderboard refresh). Cloning Campaign there
    ///   didn't work: it's copied off the hidden Main page and stays invisible.
    ///
    /// Both pairs are re-synced from Config.SetScoringType, so changing the scoring type from the
    /// options menu keeps them in step.
    /// </summary>
    internal static class ModeButtons
    {
        private const string CenterPanelPath = "menu/ShellPage_Main/page/ShellPanel_Center";
        private const string TemplateName = "Campaign";
        private const string IndicatorName = "SelectedIndicator";
        private const string LaunchPageName = "ShellPage_Launch";
        private const string LaunchCenterPath = "menu/ShellPage_Launch/page/ShellPanel_Center";
        private const string PracticeTogglePath = "NoFailPracticeToggle/PracticeToggle";

        private const string AudicaButtonName = "ExScoring_AudicaModeButton";
        private const string ExButtonName = "ExScoring_ExModeButton";
        private const string SongAudicaButtonName = "ExScoring_SongAudicaModeButton";
        private const string SongExButtonName = "ExScoring_SongExModeButton";

        // Same columns/angles as Party/Tutorial and Settings/Quit, on Solo's row.
        private static readonly Vector3 AudicaButtonPos = new Vector3(-8f, 1f, -1.5f);
        private static readonly Vector3 AudicaButtonRot = new Vector3(0f, 340f, 0f);
        private static readonly Vector3 ExButtonPos = new Vector3(8f, 1f, -1.5f);
        private static readonly Vector3 ExButtonRot = new Vector3(0f, 20f, 0f);
        private static readonly Vector3 ButtonScale = new Vector3(2f, 2f, 2f);

        // ── Song page placement (tuned in UnityExplorer, 2026-12-07) ──────────────────────────
        // Local transform under the leaderboard's Friends button's parent.
        private static readonly Vector3 SongAudicaButtonPos = new Vector3(-5f, 3f, 0f);
        private static readonly Vector3 SongExButtonPos = new Vector3(1f, 3f, 0f);
        private static readonly Vector3 SongButtonScale = new Vector3(1f, 1f, 1f);
        // Song page indicator, relative to the cloned toggle (same values as Take Requests / Favorite).
        private static readonly Vector3 SongIndicatorLocalPosition = new Vector3(0f, 0f, -0.005f);
        private static readonly Vector3 SongIndicatorLocalScale = new Vector3(0.675f, 0.75f, 1f);

        private static GameObject audicaButton;
        private static GameObject exButton;
        private static GameObject audicaIndicator;
        private static GameObject exIndicator;

        private static GameObject songAudicaButton;
        private static GameObject songExButton;
        private static GameObject songAudicaIndicator;
        private static GameObject songExIndicator;
        private static LeaderboardDisplay songPageDisplay;
        private static int songPageDisplayId;

        // Scoring mode the per-song leaderboard last loaded in (null until its first load). When it
        // differs from Config.ExType the panel still holds the other mode's rows - e.g. the mode was
        // switched from the Main page or Options while the song page was hidden.
        private static bool? lastSongLeaderboardEx;
        // Bumped on every per-song UpdateLeaderboard, so RefreshSongLeaderboard can tell whether
        // native's ViewTop() actually reached it or just re-showed what the panel already had.
        private static int songLeaderboardUpdates;

        /// <summary>
        /// Creates both Main page buttons if they don't already exist, then syncs the indicators.
        /// Idempotent - safe to call every time the Main page is entered.
        /// </summary>
        public static void Setup()
        {
            if (audicaButton == null || exButton == null) // Unity-null: recreated after a scene change
            {
                GameObject center = GameObject.Find(CenterPanelPath);
                if (center == null)
                {
                    DebugLog.Log("ModeButtons: ShellPanel_Center not found");
                    return;
                }

                // transform.Find also traverses inactive children, unlike GameObject.Find.
                Transform template = center.transform.Find(TemplateName);
                if (template == null)
                {
                    DebugLog.Log("ModeButtons: " + TemplateName + " button template not found");
                    return;
                }

                if (audicaButton == null)
                {
                    audicaButton = CreateButton(template, center.transform, AudicaButtonName, "Audica Mode",
                        new Action(OnAudicaButtonShot), AudicaButtonPos, Quaternion.Euler(AudicaButtonRot), ButtonScale);
                    audicaIndicator = FindIndicator(audicaButton);
                }

                if (exButton == null)
                {
                    exButton = CreateButton(template, center.transform, ExButtonName, "EX Mode",
                        new Action(OnExButtonShot), ExButtonPos, Quaternion.Euler(ExButtonRot), ButtonScale);
                    exIndicator = FindIndicator(exButton);
                }
            }

            Refresh();
        }

        /// <summary>
        /// Creates the song page pair on this per-song leaderboard panel if it doesn't have them yet
        /// (recreated if the panel instance changed, e.g. after a scene change). Ignores the Main
        /// page Total leaderboard and any panel outside the launch page (post-song results).
        /// Idempotent - called on every leaderboard refresh.
        /// </summary>
        public static void SetupSongPage(LeaderboardDisplay display)
        {
            if (display == null || display.totalLeaderboards) return;
            if (!IsOnLaunchPage(display.transform)) return;

            int displayId = display.GetInstanceID();
            if (songAudicaButton != null && songExButton != null && songPageDisplayId == displayId)
            {
                Refresh();
                return;
            }

            Component anchor = display.friendsButton != null ? (Component)display.friendsButton : display.selfButton;
            if (anchor == null)
            {
                DebugLog.Log("ModeButtons: song page leaderboard has no Friends/Self button to place the mode buttons by.");
                return;
            }

            Transform anchorT = anchor.transform;
            Transform parent = anchorT.parent;
            if (parent == null) return;

            // The PracticeToggle may be inactive (launch panel blanked), so go through its parent
            // with transform.Find, like SongRequestQueueToggle does.
            GameObject launchCenter = GameObject.Find(LaunchCenterPath);
            Transform template = launchCenter != null ? launchCenter.transform.Find(PracticeTogglePath) : null;
            if (template == null)
            {
                DebugLog.Log("ModeButtons: PracticeToggle not found, will retry on the next leaderboard refresh.");
                return;
            }

            // Leftovers from a previous creation whose static references were lost, or an old panel.
            DestroySongPageButtons();
            Transform stale = parent.Find(SongAudicaButtonName);
            if (stale != null) GameObject.Destroy(stale.gameObject);
            stale = parent.Find(SongExButtonName);
            if (stale != null) GameObject.Destroy(stale.gameObject);

            Quaternion rot = anchorT.localRotation;

            songAudicaButton = CreateButton(template, parent, SongAudicaButtonName, "Audica Mode",
                new Action(OnAudicaButtonShot), SongAudicaButtonPos, rot, SongButtonScale);
            songExButton = CreateButton(template, parent, SongExButtonName, "EX Mode",
                new Action(OnExButtonShot), SongExButtonPos, rot, SongButtonScale);

            songAudicaIndicator = ReplaceIndicator(songAudicaButton);
            songExIndicator = ReplaceIndicator(songExButton);

            songPageDisplay = display;
            songPageDisplayId = displayId;

            DebugLog.Log("ModeButtons: song page buttons cloned from '" + template.name + "' under '" + parent.name +
                         "', indicator source " + (ExScoring.difficultyIndicatorSource != null ? "found" : "MISSING"));

            Refresh();
        }

        /// <summary>
        /// Lights the SelectedIndicator on the active mode's buttons and turns it off on the others.
        /// No-op for any button not yet created. Call whenever the scoring type changes.
        /// </summary>
        public static void Refresh()
        {
            bool ex = Config.ExType;
            if (audicaIndicator != null) audicaIndicator.SetActive(!ex);
            if (exIndicator != null) exIndicator.SetActive(ex);
            if (songAudicaIndicator != null) songAudicaIndicator.SetActive(!ex);
            if (songExIndicator != null) songExIndicator.SetActive(ex);
        }

        private static GameObject CreateButton(Transform template, Transform parent, string name, string label,
                                               Action listener, Vector3 localPosition, Quaternion localRotation,
                                               Vector3 localScale)
        {
            GameObject button = GameObject.Instantiate(template.gameObject, parent);
            button.name = name;
            // Active before configuring (the PracticeToggle is inactive while the launch panel is
            // blank), so Awake/OnEnable run first and can't undo the setup below.
            button.SetActive(true);

            Localizer localizer = button.GetComponentInChildren<Localizer>(true);
            if (localizer != null) GameObject.Destroy(localizer);

            TextMeshPro text = button.GetComponentInChildren<TextMeshPro>(true);
            if (text != null)
            {
                text.text = label;
                text.alpha = 1f; // Campaign's label is dimmed while in an online lobby (OnlinePlayButton.cs)
            }

            GunButton gb = button.GetComponentInChildren<GunButton>(true);
            if (gb != null)
            {
                gb.destroyOnShot = false;
                gb.disableOnShot = false;
                gb.doMeshExplosion = false;
                gb.doParticles = false;
                gb.onHitEvent = new UnityEvent();
                gb.onHitEvent.AddListener(listener);
                gb.SetInteractable(true); // Campaign isn't shootable while in an online lobby
            }
            else
            {
                DebugLog.Log("ModeButtons: no GunButton found on " + name);
            }

            // Set absolutely, since the template's own transform is copied.
            button.transform.localPosition = localPosition;
            button.transform.localRotation = localRotation;
            button.transform.localScale = localScale;

            return button;
        }

        private static GameObject FindIndicator(GameObject button)
        {
            Transform indicator = button.transform.Find(IndicatorName);
            if (indicator == null)
            {
                DebugLog.Log("ModeButtons: " + IndicatorName + " not found on " + button.name);
                return null;
            }

            return indicator.gameObject;
        }

        /// <summary>
        /// Removes the clone's own SelectedIndicator (if any) and adds the Favorite toggle's purple
        /// indicator in its place. Returns it inactive; Refresh() lights it.
        /// </summary>
        private static GameObject ReplaceIndicator(GameObject button)
        {
            Transform existing = button.transform.Find(IndicatorName);
            if (existing != null)
            {
                existing.gameObject.SetActive(false);
                GameObject.Destroy(existing.gameObject);
            }

            GameObject source = ExScoring.difficultyIndicatorSource;
            if (source == null) return null;

            GameObject indicator = GameObject.Instantiate(source, button.transform);
            indicator.name = IndicatorName;
            indicator.transform.localPosition = SongIndicatorLocalPosition;
            indicator.transform.localRotation = Quaternion.identity;
            indicator.transform.localScale = SongIndicatorLocalScale;

            MeshRenderer renderer = indicator.GetComponent<MeshRenderer>();
            if (renderer != null) renderer.material.color = ExScoring.IndicatorPurple;

            indicator.SetActive(false);
            return indicator;
        }

        private static bool IsOnLaunchPage(Transform t)
        {
            for (Transform p = t; p != null; p = p.parent)
                if (p.name == LaunchPageName) return true;
            return false;
        }

        private static void DestroySongPageButtons()
        {
            if (songAudicaButton != null) GameObject.Destroy(songAudicaButton);
            if (songExButton != null) GameObject.Destroy(songExButton);
            songAudicaButton = null;
            songExButton = null;
            songAudicaIndicator = null;
            songExIndicator = null;
            songPageDisplay = null;
            songPageDisplayId = 0;
        }

        private static void OnAudicaButtonShot()
        {
            SwitchMode(false);
        }

        private static void OnExButtonShot()
        {
            SwitchMode(true);
        }

        private static void SwitchMode(bool ex)
        {
            if (Config.ExType == ex)
            {
                // Already in this mode - just make sure the indicators are right.
                Refresh();
                return;
            }

            Config.SetScoringType(ex); // also calls Refresh()
            RefreshTotalLeaderboard(ex);
            RefreshSongPage(ex);
        }

        /// <summary>
        /// Reloads the Main page's Total leaderboard so it shows the newly selected mode's data.
        /// To Audica: native ViewTop(), which goes through OnlineLeaderboardUpdateLeaderboardPatch
        /// (ExLeaderboardDisplay.cs) - that restores the rows/buttons and lets native load.
        /// To EX: the AudicaEX Total fetch is started directly, because ViewTop() in that direction
        /// just re-shows the native results the panel already holds and never reaches the patch.
        /// </summary>
        private static void RefreshTotalLeaderboard(bool ex)
        {
            var displays = UnityEngine.Object.FindObjectsOfType<LeaderboardDisplay>();
            if (displays == null || displays.Length == 0)
            {
                DebugLog.Log("[ExScoring] ModeButtons: no LeaderboardDisplay found, skipping leaderboard refresh.");
                return;
            }

            for (int i = 0; i < displays.Length; i++)
            {
                LeaderboardDisplay display = displays[i];
                if (display == null || !display.totalLeaderboards) continue;

                if (ex)
                {
                    DebugLog.Log("[ExScoring] ModeButtons: refreshing Total leaderboard via direct EX fetch.");
                    ExScoring.RefreshExTotalLeaderboard(display);
                }
                else
                {
                    DebugLog.Log("[ExScoring] ModeButtons: refreshing Total leaderboard via ViewTop().");
                    display.ViewTop();
                }
                return;
            }

            DebugLog.Log("[ExScoring] ModeButtons: no Total LeaderboardDisplay among " + displays.Length + " found, skipping leaderboard refresh.");
        }

        /// <summary>
        /// Reloads what the song page shows for the selected song in the newly selected mode. No-op
        /// when the song page leaderboard isn't on screen.
        /// - Leaderboard: to Audica, native ViewTop() (same as the difficulty buttons). To EX, the
        ///   UpdateLeaderboard patch is run directly on the panel's current tab, for the same reason
        ///   as the Total leaderboard above (ViewTop() can re-show native's cached rows without
        ///   reaching the patch).
        /// - Top scores and play history: the SongInfoPanel is switched off and on, so its OnEnable
        ///   reruns. Native rebuilds Audica history and top scores, and the PlayHistoryUI /
        ///   TopScoreUI patches fill in or tear down the EX versions.
        /// Song rows, leaderboard buttons and the EX Rank sort are already handled by
        /// Config.SetScoringType and FolderRowManager.
        /// </summary>
        private static void RefreshSongPage(bool ex)
        {
            LeaderboardDisplay display = songPageDisplay;
            if (display == null || !display.gameObject.activeInHierarchy)
            {
                // Not on screen: the next song page refresh (Hooks.cs, RefreshSongLeaderboard) sees
                // lastSongLeaderboardEx != Config.ExType and forces a reload then.
                DebugLog.Log("[ExScoring] ModeButtons: song page leaderboard not on screen, it will reload on the next song page visit.");
                return;
            }

            if (ex)
            {
                DebugLog.Log("[ExScoring] ModeButtons: refreshing song page leaderboard via the EX UpdateLeaderboard path.");
                ForceSongLeaderboardUpdate(display, display.mode);
            }
            else
            {
                DebugLog.Log("[ExScoring] ModeButtons: refreshing song page leaderboard via ViewTop().");
                RefreshSongLeaderboard(display);
            }

            SongInfoPanel songInfoPanel = UnityEngine.Object.FindObjectOfType<SongInfoPanel>();
            if (songInfoPanel != null && songInfoPanel.gameObject.activeInHierarchy)
            {
                DebugLog.Log("[ExScoring] ModeButtons: re-enabling SongInfoPanel to rebuild top scores and history.");
                songInfoPanel.gameObject.SetActive(false);
                songInfoPanel.gameObject.SetActive(true);
            }
        }

        // ── Song leaderboard refresh (used by Hooks.cs for every song page leaderboard reload) ──

        /// <summary>
        /// The active per-song leaderboard panel (not the Main page Total one), or null. Use this
        /// instead of FindObjectOfType&lt;LeaderboardDisplay&gt;(), which can return the Total panel.
        /// </summary>
        public static LeaderboardDisplay FindSongLeaderboard()
        {
            var displays = UnityEngine.Object.FindObjectsOfType<LeaderboardDisplay>();
            if (displays == null) return null;
            for (int i = 0; i < displays.Length; i++)
            {
                LeaderboardDisplay d = displays[i];
                if (d != null && !d.totalLeaderboards) return d;
            }
            return null;
        }

        /// <summary>
        /// Shows Top for the selected song in the current scoring mode. Calls native ViewTop() as
        /// before; if that didn't reach UpdateLeaderboard (native re-shows what the panel already
        /// holds when the song is unchanged), the reload is forced when:
        /// - the panel last loaded in the other mode (mode switched while the song page was hidden), or
        /// - EX is on (native's held rows are never EX rows, so they must not stay up).
        /// In Audica mode with nothing changed, native's held rows are already right and are kept.
        /// </summary>
        public static void RefreshSongLeaderboard(LeaderboardDisplay display)
        {
            if (display == null) return;

            bool stale = lastSongLeaderboardEx.HasValue && lastSongLeaderboardEx.Value != Config.ExType;
            int before = songLeaderboardUpdates;

            display.ViewTop();

            if (songLeaderboardUpdates != before) return; // reached UpdateLeaderboard, handled there
            if (!stale && !Config.ExType) return;

            DebugLog.Log($"[ExScoring] ModeButtons: ViewTop() didn't reach UpdateLeaderboard (stale={stale}, ExType={Config.ExType}), forcing a reload.");
            ForceSongLeaderboardUpdate(display, OnlineLeaderboard.LeaderboardMode.Top);
        }

        /// <summary>
        /// Reloads the per-song leaderboard in the current scoring mode without going through
        /// ViewTop(). EX: runs the EX UpdateLeaderboard patch directly. Audica: calls native
        /// OnlineLeaderboard.UpdateLeaderboard (through reflection, which also runs the patch, so the
        /// EX rows/buttons are restored first); if that can't be called, falls back to the patch's
        /// restore step plus ViewTop().
        /// </summary>
        private static void ForceSongLeaderboardUpdate(LeaderboardDisplay display, OnlineLeaderboard.LeaderboardMode mode)
        {
            if (display == null) return;

            string leaderboardID = OnlineLeaderboard.GetCurrentSongLeaderboardID();

            if (Config.ExType)
            {
                try
                {
                    ExScoring.OnlineLeaderboardUpdateLeaderboardPatch.Prefix(null, display, leaderboardID, mode);
                    NoteSongLeaderboardUpdate(display);
                }
                catch (Exception e)
                {
                    DebugLog.Log("[ExScoring] ModeButtons: EX song leaderboard refresh failed: " + e);
                }
                return;
            }

            if (TryInvokeNativeUpdateLeaderboard(display, leaderboardID, mode))
            {
                DebugLog.Log("[ExScoring] ModeButtons: Audica song leaderboard reloaded via native UpdateLeaderboard.");
                return;
            }

            DebugLog.Log("[ExScoring] ModeButtons: native UpdateLeaderboard not callable, falling back to row restore + ViewTop().");
            try
            {
                // With ExType off the patch only restores the native rows/buttons and returns true.
                ExScoring.OnlineLeaderboardUpdateLeaderboardPatch.Prefix(null, display, leaderboardID, mode);
                NoteSongLeaderboardUpdate(display);
            }
            catch (Exception e)
            {
                DebugLog.Log("[ExScoring] ModeButtons: Audica row restore failed: " + e);
            }
            display.ViewTop();
        }

        /// <summary>
        /// Calls OnlineLeaderboard.UpdateLeaderboard(display, id, mode) for real (Harmony patches
        /// included). Static method: called directly. Instance method: the instance is taken from a
        /// static property/field of type OnlineLeaderboard (the game's singleton). Returns false if
        /// neither is found or the call throws.
        /// </summary>
        private static bool TryInvokeNativeUpdateLeaderboard(LeaderboardDisplay display, string leaderboardID, OnlineLeaderboard.LeaderboardMode mode)
        {
            try
            {
                Type type = typeof(OnlineLeaderboard);
                const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

                MethodInfo method = null;
                foreach (MethodInfo m in type.GetMethods(any))
                {
                    if (m.Name != "UpdateLeaderboard") continue;
                    if (m.GetParameters().Length != 3) continue;
                    method = m;
                    break;
                }
                if (method == null)
                {
                    DebugLog.Log("[ExScoring] ModeButtons: OnlineLeaderboard.UpdateLeaderboard(3 params) not found.");
                    return false;
                }

                object target = null;
                if (!method.IsStatic)
                {
                    target = FindOnlineLeaderboardInstance(type);
                    if (target == null)
                    {
                        DebugLog.Log("[ExScoring] ModeButtons: no OnlineLeaderboard instance found (no static singleton property/field).");
                        return false;
                    }
                }

                method.Invoke(target, new object[] { display, leaderboardID, mode });
                return true;
            }
            catch (Exception e)
            {
                DebugLog.Log("[ExScoring] ModeButtons: native UpdateLeaderboard call failed: " + e);
                return false;
            }
        }

        private static object FindOnlineLeaderboardInstance(Type type)
        {
            const BindingFlags statics = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            foreach (PropertyInfo p in type.GetProperties(statics))
            {
                if (p.PropertyType != type || p.GetIndexParameters().Length != 0 || !p.CanRead) continue;
                object value = p.GetValue(null, null);
                if (value != null) return value;
            }

            foreach (FieldInfo f in type.GetFields(statics))
            {
                if (f.FieldType != type) continue;
                object value = f.GetValue(null);
                if (value != null) return value;
            }

            return null;
        }

        /// <summary>Records a per-song leaderboard load: which mode it was in, and that it happened.</summary>
        private static void NoteSongLeaderboardUpdate(LeaderboardDisplay display)
        {
            if (display == null || display.totalLeaderboards) return;
            lastSongLeaderboardEx = Config.ExType;
            songLeaderboardUpdates++;
        }

        /// <summary>
        /// Every leaderboard refresh: records the per-song load (see RefreshSongLeaderboard) and makes
        /// sure the per-song panel on the launch page has its mode buttons. A Postfix runs even when
        /// the EX Prefix in ExLeaderboardDisplay.cs skips native.
        /// </summary>
        [HarmonyPatch(typeof(OnlineLeaderboard), "UpdateLeaderboard")]
        private static class SongPageModeButtonsPatch
        {
            private static void Postfix(LeaderboardDisplay display)
            {
                NoteSongLeaderboardUpdate(display);

                try
                {
                    SetupSongPage(display);
                }
                catch (Exception e)
                {
                    DebugLog.Log("ModeButtons: SetupSongPage failed: " + e);
                }
            }
        }
    }
}