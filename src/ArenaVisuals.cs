using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Harmony;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// Arena Loader 0.2.6's visual side, for custom arenas (Arenas.cs): shader swap ("_swap"
    /// shaders exported from the Unity project → the game's real shader), reactive lights (lights
    /// named "ReactiveLight" pulse with the music), bloom, and the skybox controls of Options >
    /// Arena (rotation, brightness, reflection, custom 6-sided skyboxes from Mods/Arenas/Skyboxes).
    /// Fixed from the original: UpdateSkybox now uses the reflection probe it creates, TweakBloom
    /// and the skybox calls don't throw without a PostprocController / skybox, and destroyed
    /// reactive lights are dropped instead of throwing.
    /// </summary>
    internal static class ArenaVisuals
    {
        private const string Tag = "[Arenas] ";
        private const string SkyboxShader = "Kata/Skybox/6 Sided";

        // ── Arena load ────────────────────────────────────────────────────────

        public static void OnCustomArenaLoaded()
        {
            ResetSkyboxState();
            MelonCoroutines.Start(AfterCustomArenaLoad());
        }

        public static void OnBuiltInArenaLoaded()
        {
            ResetSkyboxState();
            reactiveLights.Clear();
        }

        private static IEnumerator AfterCustomArenaLoad()
        {
            yield return null; // one frame, so every object of the scene is awake
            try { SwapShaders(); } catch (Exception e) { DebugLog.Log(Tag + "shader swap failed: " + e.Message); }
            try { FindReactiveLights(); } catch (Exception e) { DebugLog.Log(Tag + "reactive lights failed: " + e.Message); }
            TweakBloom(Arenas.BloomAmount);
        }

        private static void SwapShaders()
        {
            int swapped = 0;
            Renderer[] renderers = UnityEngine.Object.FindObjectsOfType<Renderer>();
            foreach (Renderer r in renderers)
            {
                if (r == null) continue;
                Material[] materials = r.materials;
                if (materials == null) continue;
                foreach (Material m in materials)
                {
                    if (m == null || m.shader == null) continue;
                    string name = m.shader.name;
                    if (name == null || !name.Contains("_swap")) continue;
                    Shader real = Shader.Find(name.Replace("_swap", ""));
                    if (real == null) continue;
                    m.shader = real;
                    swapped++;
                }
            }
            DebugLog.Log(Tag + "swapped " + swapped + " shader(s)");
        }

        public static void TweakBloom(float amount)
        {
            try
            {
                PostprocController postproc = UnityEngine.Object.FindObjectOfType<PostprocController>();
                if (postproc != null) postproc.mOriginalBloomIntensity = amount;
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "setting bloom failed: " + e.Message);
            }
        }

        // ── Reactive lights ───────────────────────────────────────────────────

        private struct ReactiveLight
        {
            public Light light;
            public float originalIntensity;
        }

        private static readonly List<ReactiveLight> reactiveLights = new List<ReactiveLight>();

        private static void FindReactiveLights()
        {
            reactiveLights.Clear();
            foreach (Light l in UnityEngine.Object.FindObjectsOfType<Light>())
            {
                if (l != null && l.gameObject.name.Contains("ReactiveLight"))
                    reactiveLights.Add(new ReactiveLight { light = l, originalIntensity = l.intensity });
            }
            if (reactiveLights.Count > 0) DebugLog.Log(Tag + reactiveLights.Count + " reactive light(s)");
        }

        [HarmonyPatch(typeof(ShaderGlobals), "SetBandPower", new Type[] { typeof(int), typeof(float) })]
        private static class SetBandPowerPatch
        {
            private static void Postfix(int band, float power)
            {
                if (band != 1 || reactiveLights.Count == 0) return;
                for (int i = reactiveLights.Count - 1; i >= 0; i--)
                {
                    ReactiveLight rl = reactiveLights[i];
                    if (rl.light == null) { reactiveLights.RemoveAt(i); continue; }
                    rl.light.intensity = Mathf.Lerp(0f, rl.originalIntensity, power * 2f);
                }
            }
        }

        // ── Skybox controls ───────────────────────────────────────────────────

        public static float SkyboxRotation { get; private set; }
        public static float SkyboxExposure { get; private set; } = 1f;
        public static float SkyboxReflection { get; private set; } = 1f;

        private static ReflectionProbe sceneReflection;

        private static void ResetSkyboxState()
        {
            SkyboxRotation = 0f;
            SkyboxExposure = 1f;
            SkyboxReflection = 1f;
            sceneReflection = null;
        }

        private static ReflectionProbe SceneReflection
        {
            get
            {
                if (sceneReflection == null) sceneReflection = UnityEngine.Object.FindObjectOfType<ReflectionProbe>();
                return sceneReflection;
            }
        }

        public static void SetSkyboxRotation(float value)
        {
            SkyboxRotation = Mathf.Repeat(value, 360f);
            Material sky = RenderSettings.skybox;
            if (sky != null) sky.SetFloat("_Rotation", SkyboxRotation);
        }

        public static void SetSkyboxExposure(float value)
        {
            SkyboxExposure = Mathf.Clamp01(value);
            Material sky = RenderSettings.skybox;
            if (sky != null) sky.SetFloat("_Exposure", SkyboxExposure);
        }

        public static void SetSkyboxReflection(float value)
        {
            SkyboxReflection = Mathf.Clamp01(value);
            RenderSettings.reflectionIntensity = SkyboxReflection;
            ReflectionProbe probe = SceneReflection;
            if (probe != null) probe.intensity = SkyboxReflection;
        }

        // ── Custom skyboxes ───────────────────────────────────────────────────

        private static List<Material> skyboxes;
        private static readonly List<Texture2D> skyboxTextures = new List<Texture2D>();
        private static int skyboxIndex;

        public static int SkyboxIndex
        {
            get => skyboxIndex;
            set
            {
                int n = skyboxes != null ? skyboxes.Count : 0;
                skyboxIndex = n == 0 ? 0 : ((value % n) + n) % n;
            }
        }

        public static void EnsureSkyboxes()
        {
            if (skyboxes == null) LoadSkyboxes();
        }

        public static string[] SkyboxNames() =>
            skyboxes == null ? new string[0] : skyboxes.Select(m => m != null ? m.name : "?").ToArray();

        /// <summary>Each folder in Mods/Arenas/Skyboxes is a skybox of up to 6 images named *_Top, *_Bottom, *_Front, *_Back, *_Left, *_Right.</summary>
        public static void LoadSkyboxes()
        {
            if (skyboxes != null)
            {
                foreach (Material m in skyboxes)
                {
                    if (m == null) continue;
                    m.hideFlags = HideFlags.None;
                    UnityEngine.Object.Destroy(m);
                }
            }
            foreach (Texture2D t in skyboxTextures)
            {
                if (t == null) continue;
                t.hideFlags = HideFlags.None;
                UnityEngine.Object.Destroy(t);
            }
            skyboxTextures.Clear();
            skyboxes = new List<Material>();
            skyboxIndex = 0;

            try
            {
                string dir = Arenas.SkyboxDirectory;
                if (!Directory.Exists(dir)) return;
                Shader shader = Shader.Find(SkyboxShader);
                if (shader == null)
                {
                    DebugLog.Log(Tag + "skybox shader " + SkyboxShader + " not found");
                    return;
                }
                foreach (string folder in Directory.GetDirectories(dir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    var mat = new Material(shader);
                    mat.hideFlags |= HideFlags.DontUnloadUnusedAsset;
                    foreach (string file in Directory.GetFiles(folder))
                    {
                        string prop = null;
                        if (file.Contains("_Top")) prop = "_UpTex";
                        else if (file.Contains("_Bottom")) prop = "_DownTex";
                        else if (file.Contains("_Back")) prop = "_BackTex";
                        else if (file.Contains("_Front")) prop = "_FrontTex";
                        else if (file.Contains("_Left")) prop = "_RightTex";   // swapped on purpose, as in Arena Loader
                        else if (file.Contains("_Right")) prop = "_LeftTex";
                        if (prop == null) continue;
                        Texture2D tex = LoadTexture(file);
                        if (tex != null) mat.SetTexture(prop, tex);
                    }
                    mat.name = Path.GetFileName(folder);
                    skyboxes.Add(mat);
                }
                DebugLog.Log(Tag + skyboxes.Count + " custom skybox(es)");
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "loading skyboxes failed: " + e.Message);
            }
        }

        private static Texture2D LoadTexture(string path)
        {
            try
            {
                var tex = new Texture2D(2, 2);
                if (!ImageConversion.LoadImage(tex, File.ReadAllBytes(path)))
                {
                    UnityEngine.Object.Destroy(tex);
                    return null;
                }
                tex.hideFlags |= HideFlags.DontUnloadUnusedAsset;
                skyboxTextures.Add(tex);
                return tex;
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "couldn't read " + path + ": " + e.Message);
                return null;
            }
        }

        public static void ApplySelectedSkybox()
        {
            EnsureSkyboxes();
            if (skyboxes.Count == 0) return;
            Material src = skyboxes[SkyboxIndex];
            Material sky = RenderSettings.skybox;
            if (src == null || sky == null) return;
            try
            {
                foreach (string prop in new[] { "_UpTex", "_DownTex", "_BackTex", "_FrontTex", "_RightTex", "_LeftTex" })
                    sky.SetTexture(prop, src.GetTexture(prop));

                ReflectionProbe probe = SceneReflection;
                if (probe == null)
                {
                    probe = new GameObject("ExScoring_SkyboxReflection").AddComponent<ReflectionProbe>();
                    sceneReflection = probe;
                }
                probe.size = new Vector3(5000f, 5000f, 5000f);
                probe.farClipPlane = 0.02f;
                probe.nearClipPlane = 0.01f;
                probe.mode = UnityEngine.Rendering.ReflectionProbeMode.Realtime;
                probe.refreshMode = UnityEngine.Rendering.ReflectionProbeRefreshMode.ViaScripting;
                probe.RenderProbe();
                DebugLog.Log(Tag + "applied skybox " + src.name);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "applying the skybox failed: " + e.Message);
            }
        }
    }
}