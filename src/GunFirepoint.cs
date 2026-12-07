using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Harmony;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// Custom gun firepoint (ported from MeepsKitten's Gun Extras 1.0.2).
    ///
    /// A custom gun's config JSON (CustomModelLoader.GetConfigFilename: the file next to the .obj,
    /// with scaleFactor / orientationOffset / positionOffset / shading / reflection /
    /// recalculateNormals) may carry an extra field the game ignores:
    ///     "firepoint": { "x": 0, "y": -1, "z": 4 }
    /// It becomes Gun.firepoint.localPosition, so shots (beams, aim, muzzle flash) leave from there.
    /// Everything that reads gun.firepoint follows it: aim, the spectator camera / window rays, and
    /// MpPresence's shots and native-gun firepoint markers. Local only: remote players' custom guns
    /// are built from MpModelConfig, which has no firepoint, so others still see the default spot.
    ///
    /// When it is applied:
    ///  - CustomModelLoader.UpdateCustomGun(type, gun) postfix: the config is read (cached per hand)
    ///    and applied.
    ///  - Gun.UpdateGunModel postfix: per MpPresence's notes (Ghidra 2026-11-03) it only moves the
    ///    firepoint's position, to the model's firepointPosition, which for the custom model is
    ///    firepointDefaultPosition. So a model switch would undo the offset; it is applied again.
    ///
    /// Only while the custom model is the gun's model: the offset is applied when the firepoint sits
    /// on firepointDefaultPosition (where UpdateGunModel puts it for the custom model) or on the
    /// offset we applied last. Anywhere else (a native model's firepointPosition) it is left alone,
    /// so a custom gun loaded in the background doesn't move the shots of a native gun.
    ///
    /// Differences from Gun Extras:
    ///  - With no firepoint in the config, the original did gun.firepoint = firepointDefaultPosition,
    ///    replacing the gun's firepoint Transform with another object. Here the firepoint keeps its
    ///    Transform and is moved back to firepointDefaultPosition, as the game does.
    ///  - Only the hand being updated is reloaded (the original reloaded both on every call).
    ///  - Reapplied after Gun.UpdateGunModel.
    /// </summary>
    internal static class GunFirepoint
    {
        private const string Tag = "[GunFirepoint] ";

        /// <summary>World distance (m) under which the firepoint counts as sitting on firepointDefaultPosition.</summary>
        private const float SamePlaceDistance = 0.001f;

        /// <summary>Local-space distance under which the firepoint still holds the offset we applied.</summary>
        private const float SameOffsetDistance = 0.0001f;

        private class HandState
        {
            /// <summary>The current custom gun's config has a firepoint.</summary>
            public bool HasOffset;
            /// <summary>Its firepoint, as Gun.firepoint.localPosition.</summary>
            public Vector3 Offset;
            /// <summary>The firepoint holds an offset we applied (AppliedOffset).</summary>
            public bool Applied;
            public Vector3 AppliedOffset;
        }

        private static readonly HandState[] hands = { new HandState(), new HandState() };

        private static int HandIndex(CustomModelLoader.CustomModelType type)
        {
            if (type == CustomModelLoader.CustomModelType.GunLeft) return 0;
            if (type == CustomModelLoader.CustomModelType.GunRight) return 1;
            return -1;
        }

        private static int HandIndex(Gun gun)
        {
            if (gun == null) return -1;
            KataConfig config = KataConfig.I;
            if (config == null) return -1;
            Gun left = config.GetGun(Target.TargetHandType.Left);
            if (left != null && left.Pointer == gun.Pointer) return 0;
            Gun right = config.GetGun(Target.TargetHandType.Right);
            if (right != null && right.Pointer == gun.Pointer) return 1;
            return -1;
        }

        /// <summary>Reads "firepoint": {x, y, z} from a custom gun config. Missing axes are 0.</summary>
        private static bool ReadOffset(string path, out Vector3 offset)
        {
            offset = Vector3.zero;
            if (string.IsNullOrEmpty(path)) return false;
            if (!File.Exists(path))
            {
                DebugLog.Log(Tag + "no gun config at " + path);
                return false;
            }

            try
            {
                JObject root = JObject.Parse(File.ReadAllText(path));
                JObject firepoint = root["firepoint"] as JObject;
                if (firepoint == null) return false;
                offset = new Vector3(
                    (float?)firepoint["x"] ?? 0f,
                    (float?)firepoint["y"] ?? 0f,
                    (float?)firepoint["z"] ?? 0f);
                return true;
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "could not read firepoint from " + path + ": " + e.Message);
                return false;
            }
        }

        /// <summary>Puts this hand's offset on the gun's firepoint, if the custom model is the gun's model.</summary>
        private static void Apply(Gun gun, int hand, string reason)
        {
            if (gun == null || hand < 0) return;
            HandState state = hands[hand];

            Transform firepoint = gun.firepoint;
            Transform defaultPosition = gun.firepointDefaultPosition;
            if (firepoint == null || defaultPosition == null) return;

            bool onDefault = (firepoint.position - defaultPosition.position).sqrMagnitude
                             <= SamePlaceDistance * SamePlaceDistance;
            bool onOurs = state.Applied
                          && (firepoint.localPosition - state.AppliedOffset).sqrMagnitude
                             <= SameOffsetDistance * SameOffsetDistance;

            if (!onDefault && !onOurs)
            {
                // Another model placed it: the custom model isn't the gun's model.
                state.Applied = false;
                DebugLog.Log(Tag + $"hand {hand} ({reason}): custom model not in use, firepoint left at {firepoint.localPosition}");
                return;
            }

            if (state.HasOffset)
            {
                firepoint.localPosition = state.Offset;
                state.Applied = true;
                state.AppliedOffset = state.Offset;
                DebugLog.Log(Tag + $"hand {hand} ({reason}): firepoint set to {state.Offset}");
            }
            else if (state.Applied)
            {
                // The new custom gun has no firepoint: back to where the game puts it.
                firepoint.position = defaultPosition.position;
                state.Applied = false;
                DebugLog.Log(Tag + $"hand {hand} ({reason}): no firepoint in config, back to default");
            }
        }

        [HarmonyPatch(typeof(CustomModelLoader), "UpdateCustomGun",
            new Type[] { typeof(CustomModelLoader.CustomModelType), typeof(Gun) })]
        public static class UpdateCustomGunPatch
        {
            public static void Postfix(CustomModelLoader __instance, CustomModelLoader.CustomModelType type, Gun gun)
            {
                try
                {
                    int hand = HandIndex(type);
                    if (hand < 0 || __instance == null) return;

                    HandState state = hands[hand];
                    state.HasOffset = ReadOffset(__instance.GetConfigFilename(type), out state.Offset);

                    Apply(gun, hand, "UpdateCustomGun");
                }
                catch (Exception e)
                {
                    DebugLog.Log(Tag + "UpdateCustomGun postfix failed: " + e);
                }
            }
        }

        /// <summary>
        /// Gun.UpdateGunModel moves the firepoint back to the model's firepointPosition; apply the
        /// offset again after it. Found by name (first declared), skipped if the game has none.
        /// </summary>
        [HarmonyPatch]
        public static class UpdateGunModelPatch
        {
            private static MethodBase FindTarget()
            {
                return typeof(Gun).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .FirstOrDefault(m => m.Name == "UpdateGunModel");
            }

            private static bool Prepare()
            {
                bool found = FindTarget() != null;
                if (!found) DebugLog.Log(Tag + "Gun.UpdateGunModel not found, firepoint only applied on custom gun load");
                return found;
            }

            private static MethodBase TargetMethod() => FindTarget();

            public static void Postfix(Gun __instance)
            {
                try
                {
                    Apply(__instance, HandIndex(__instance), "UpdateGunModel");
                }
                catch (Exception e)
                {
                    DebugLog.Log(Tag + "UpdateGunModel postfix failed: " + e);
                }
            }
        }
    }
}