using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using Harmony;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// The "Mod Settings" mod (octoberU/ModSettings), built into ExScoring. Every other mod's
    /// MelonPreferences category gets a button under a "Mod Settings" header on the game's own
    /// Settings menu, just below the ExScoring header and its buttons (GlobalOptions adds them in
    /// AppendSettingsButtons). Shooting one draws that mod's settings on the Settings menu in place,
    /// the same way the ExScoring categories open, so Back, scroll restore and the native-page
    /// fallback are GlobalOptions' own.
    ///
    /// Categories whose identifier starts with "ExScoring" (ExScoring, ExScoringPlaylists,
    /// ExScoringArena, ExScoringSpectatorWindow, ...) are never listed: EX has its own pages. A
    /// category with nothing that can be shown gets no button.
    ///
    /// Same rules as the Mod Settings mod:
    ///  - bool: toggle. Label = identifier with spaces added, hover = display name.
    ///  - int / float: slider, only when the display name holds [min,max,step,default]. A float's
    ///    display name can also hold a format specifier, {N3}; the default is N2.
    ///  - string: only a display name containing [Header] is used, as a divider.
    ///  - anything else, and entries marked hidden, are not shown.
    ///
    /// Changes are saved and applied when the mod's page is left (Back, a native page replacing it,
    /// or leaving the Settings menu): MelonPreferences.Save(), then OnModSettingsApplied() on every
    /// mod but ExScoring, like the Mod Settings mod did when its menu was closed.
    /// </summary>
    internal static class ModSettingsPage
    {
        public const string HeaderTitle = "Mod Settings";

        // OptionsCategory ids for mod pages: kept apart from ExScoring's own category ids.
        private const string IdPrefix = "ModSettings:";
        private const string ExCategoryPrefix = "ExScoring";
        private const string DefaultFloatFormat = "N2";

        private static bool dirty;

        /// <summary>Settings-menu categories for every other mod with at least one row to show, in MelonPreferences order.</summary>
        public static List<OptionsCategory> GetCategories()
        {
            var result = new List<OptionsCategory>();
            List<MelonPreferences_Category> prefs = MelonPreferences.Categories;
            if (prefs == null) return result;

            foreach (MelonPreferences_Category category in prefs)
            {
                if (category == null || string.IsNullOrEmpty(category.Identifier)) continue;
                if (category.Identifier.StartsWith(ExCategoryPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                // The old AuthorableModifiers.dll is switched off (built into EX: Options > Authorable Modifiers).
                if (Authorable.AuthorableModifiersBlocker.Blocked && category.Identifier == "AuthorableModifiers") continue;
                if (!HasRows(category)) continue;

                MelonPreferences_Category captured = category;
                string title = AddWhitespace(string.IsNullOrEmpty(category.DisplayName) ? category.Identifier : category.DisplayName);
                result.Add(new OptionsCategory(IdPrefix + category.Identifier, title, () => Build(captured)));
            }
            return result;
        }

        /// <summary>
        /// Saves and applies if anything changed since the last apply. Called whenever a mod page is
        /// left (GlobalOptions) and when the menu leaves the Settings page (patch below). Does nothing
        /// when nothing changed, so extra calls are harmless.
        /// </summary>
        public static void ApplyIfDirty()
        {
            if (!dirty) return;
            dirty = false;

            try
            {
                MelonPreferences.Save();
            }
            catch (Exception e)
            {
                DebugLog.Log("[ModSettings] Save failed: " + e.Message);
            }

            foreach (MelonMod mod in MelonHandler.Mods)
            {
                if (mod == null || mod is ExScoring) continue; // EX's own settings don't change here
                try
                {
                    mod.OnModSettingsApplied();
                }
                catch (Exception e)
                {
                    DebugLog.Log($"[ModSettings] {mod.Info?.Name}: OnModSettingsApplied failed: {e.Message}");
                }
            }
            DebugLog.Log("[ModSettings] settings saved and applied");
        }

        // ── Page ──────────────────────────────────────────────────────────────

        private static bool HasRows(MelonPreferences_Category category)
        {
            if (category.Entries == null) return false;
            foreach (MelonPreferences_Entry entry in category.Entries)
            {
                RowKind kind = KindOf(entry);
                if (kind != RowKind.None && kind != RowKind.Header) return true;
            }
            return false;
        }

        private enum RowKind { None, Bool, Int, Float, Header }

        private static RowKind KindOf(MelonPreferences_Entry entry)
        {
            if (entry == null || entry.IsHidden) return RowKind.None;
            switch (entry.BoxedValue)
            {
                case bool _:
                    return RowKind.Bool;
                case int _:
                    return ParseMinMaxStepInt(entry.DisplayName).HasValue ? RowKind.Int : RowKind.None;
                case float _:
                    return ParseMinMaxStep(entry.DisplayName).HasValue ? RowKind.Float : RowKind.None;
                case string _:
                    return entry.DisplayName != null && entry.DisplayName.IndexOf("[header]", StringComparison.OrdinalIgnoreCase) >= 0
                        ? RowKind.Header : RowKind.None;
                default:
                    return RowKind.None;
            }
        }

        /// <summary>The category's rows, two controls per row; a header starts a new row of its own.</summary>
        private static void Build(MelonPreferences_Category category)
        {
            string catId = category.Identifier;
            GameObject pending = null; // left control waiting for a right one

            foreach (MelonPreferences_Entry entry in category.Entries)
            {
                RowKind kind = KindOf(entry);
                if (kind == RowKind.None) continue;

                if (kind == RowKind.Header)
                {
                    if (pending != null) { OptionsMenuClone.AddRow(pending); pending = null; }
                    OptionsMenuClone.AddHeader(0, RemoveTags(entry.DisplayName));
                    continue;
                }

                int col = pending == null ? 0 : 1;
                GameObject control = CreateControl(col, catId, entry, kind);
                if (control == null) continue;

                if (pending == null) pending = control;
                else { OptionsMenuClone.AddRow(pending, control); pending = null; }
            }

            if (pending != null) OptionsMenuClone.AddRow(pending);
        }

        private static GameObject CreateControl(int col, string catId, MelonPreferences_Entry entry, RowKind kind)
        {
            string id = entry.Identifier;
            string label = AddWhitespace(id);
            string hover = RemoveTags(entry.DisplayName).Trim();
            if (hover.Length == 0) hover = label;

            switch (kind)
            {
                case RowKind.Bool:
                    return OptionsMenuClone.CreateToggle(col, label,
                        () => MelonPreferences.GetEntryValue<bool>(catId, id),
                        (v) => { MelonPreferences.SetEntryValue(catId, id, v); dirty = true; },
                        hover);

                case RowKind.Int:
                    {
                        MinMaxStepDefault r = ParseMinMaxStepInt(entry.DisplayName).Value;
                        return OptionsMenuClone.CreateSlider(col, label,
                            () => MelonPreferences.GetEntryValue<int>(catId, id),
                            (v) => { MelonPreferences.SetEntryValue(catId, id, Mathf.RoundToInt(v)); dirty = true; },
                            r.Min, r.Max, r.Step, r.Default,
                            (v) => Mathf.RoundToInt(v).ToString(CultureInfo.InvariantCulture),
                            hover);
                    }

                case RowKind.Float:
                    {
                        MinMaxStepDefault r = ParseMinMaxStep(entry.DisplayName).Value;
                        string format = GetFormatSpecifier(entry.DisplayName);
                        if (format.Length == 0) format = DefaultFloatFormat;
                        return OptionsMenuClone.CreateSlider(col, label,
                            () => MelonPreferences.GetEntryValue<float>(catId, id),
                            (v) => { MelonPreferences.SetEntryValue(catId, id, v); dirty = true; },
                            r.Min, r.Max, r.Step, r.Default,
                            (v) => FormatFloat(v, format),
                            hover);
                    }
            }
            return null;
        }

        private static string FormatFloat(float v, string format)
        {
            try { return v.ToString(format); }
            catch (FormatException) { return v.ToString(DefaultFloatFormat); }
        }

        // ── Display-string tags (same formats as the Mod Settings mod) ────────

        private struct MinMaxStepDefault
        {
            public float Min, Max, Step, Default;
        }

        /// <summary>[min,max,step,default] from a display string, or null when it has none (or a malformed one).</summary>
        private static MinMaxStepDefault? ParseMinMaxStep(string input)
        {
            if (input == null || !input.Contains("[") || !input.Contains("]")) return null;
            string[] split = input.Split(new char[] { '[', ',', ']' });
            if (split.Length < 5) return null;

            var r = new MinMaxStepDefault();
            if (!float.TryParse(split[1], NumberStyles.Any, CultureInfo.InvariantCulture, out r.Min)) return null;
            if (!float.TryParse(split[2], NumberStyles.Any, CultureInfo.InvariantCulture, out r.Max)) return null;
            if (!float.TryParse(split[3], NumberStyles.Any, CultureInfo.InvariantCulture, out r.Step)) return null;
            if (!float.TryParse(split[4], NumberStyles.Any, CultureInfo.InvariantCulture, out r.Default)) return null;
            return r;
        }

        /// <summary>Same as ParseMinMaxStep, but every value must be a whole number.</summary>
        private static MinMaxStepDefault? ParseMinMaxStepInt(string input)
        {
            if (input == null || !input.Contains("[") || !input.Contains("]")) return null;
            string[] split = input.Split(new char[] { '[', ',', ']' });
            if (split.Length < 5) return null;

            int min, max, step, def;
            if (!int.TryParse(split[1], NumberStyles.Any, CultureInfo.InvariantCulture, out min)) return null;
            if (!int.TryParse(split[2], NumberStyles.Any, CultureInfo.InvariantCulture, out max)) return null;
            if (!int.TryParse(split[3], NumberStyles.Any, CultureInfo.InvariantCulture, out step)) return null;
            if (!int.TryParse(split[4], NumberStyles.Any, CultureInfo.InvariantCulture, out def)) return null;
            return new MinMaxStepDefault { Min = min, Max = max, Step = step, Default = def };
        }

        private static readonly Regex TagRegex = new Regex(@"[\[{][^\[]*[\]}]");
        private static readonly Regex CamelCaseRegex = new Regex(@"(?<!^)(?=[A-Z](?![A-Z]|$))");

        /// <summary>The display string without its [..] and {..} tags.</summary>
        private static string RemoveTags(string input)
        {
            if (input == null) return "";
            return TagRegex.Replace(input, "");
        }

        /// <summary>"OverlayScale" → "Overlay Scale".</summary>
        private static string AddWhitespace(string input)
        {
            if (input == null) return "";
            return string.Join(" ", CamelCaseRegex.Split(input));
        }

        /// <summary>The format specifier in {..}, or "" when there is none.</summary>
        private static string GetFormatSpecifier(string input)
        {
            if (input == null || !input.Contains("{") || !input.Contains("}")) return "";
            string[] split = input.Split(new char[] { '{', '}' });
            return split.Length > 1 ? split[1].Trim() : "";
        }

        // ── Leaving the Settings menu while a mod page is up ─────────────────

        [HarmonyPatch(typeof(MenuState), "SetState", new Type[] { typeof(MenuState.State) })]
        private static class ModSettingsSetStatePatch
        {
            private static void Postfix(MenuState.State state)
            {
                if (state == MenuState.State.SettingsPage) return;
                try
                {
                    ApplyIfDirty();
                }
                catch (Exception e)
                {
                    DebugLog.Log("[ModSettings] apply on menu change failed: " + e.Message);
                }
            }
        }
    }
}