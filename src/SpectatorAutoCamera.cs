using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// Options > Spectator Camera > Camera Override: Auto. A 3rd person desktop camera that moves by
    /// itself to keep this player and the targets coming up in view. Plan and findings behind it:
    /// claude/Auto-Spectator-Camera-Plan.md (2026-12-06). Driven from SpectatorCamera.LateTick
    /// (Apply, after the native SpectatorCam.Update), like Follow: the game is in 3rd person static
    /// and the pose written here replaces the native one every frame.
    ///
    /// Silent failures are logged once per song: no headset camera (Camera.main), or no chart
    /// 5 s into the song, with what it is still waiting on (WaitingOn).
    ///
    /// What is framed:
    ///  - The player: headset, the point on the floor under it, both guns. Always.
    ///  - The targets: where each cue will be hit (its holder, TargetSpawner.SpawnCue's placement,
    ///    the same formulas as SpectatorTargets), from a little before it shows up (Anticipation)
    ///    until it is gone (a sustain until its end). A cue fading in or out is pulled toward the
    ///    player instead of popping in, so the framing changes smoothly. In-flight positions are
    ///    not used: targets fly in from ~20 m away, which would keep the camera far back.
    ///  - Positions are in the in-song `spawners` root's space (found by name once per song; the
    ///    world origin if it isn't found).
    ///
    /// How the pose is chosen: a shot gives the view direction (Side Angle around the player from
    /// behind, Height Angle down), relative to the play space's forward. For that direction the
    /// camera is centred on the points' bounding box and backed off just enough for every point
    /// (plus a margin) to fit both the vertical field of view and the window's width, between Min
    /// and Max Distance.
    ///
    /// When it moves: the computed pose is a goal, followed with a critically damped spring
    /// (Smoothness seconds). The goal is renewed
    ///  - on every bar line (Move On Bars), or when the goal is more than a dead zone away from
    ///    what is wanted (Move On Bars off, or outside songs);
    ///  - at once when anything would be out of the goal's frame;
    ///  - when the shot changes. Shot Changes cycles three shots (right shoulder, left shoulder,
    ///    high) every 4 / 8 / 16 bars, counted from the song's first bar.
    ///
    /// Bar lines come from the song's own MIDI: the game keeps no time signature (TempoChange has
    /// tempo and tick only, MidiParser drops meta events, AudioDriver.TickToMBT takes no song), so
    /// the .mid is read here once per song, from the .audica (or the selected community map's
    /// .mid), and every time signature event (FF 58) is taken, changes included. Ticks are scaled
    /// to Audica's 480 per quarter note. No event, or an unreadable file: 4/4 from tick 0.
    ///
    /// Not handled: mirror mode (the cues are read as SongCues has them), practice speed other
    /// than 1 (the anticipation is in song time), the camera going below the floor with a negative
    /// Height Angle.
    ///
    /// From the UnityExplorer console: ExScoringMod.SpectatorAutoCamera.DebugDump();
    /// </summary>
    internal static class SpectatorAutoCamera
    {
        // ── Native numbers (claude/Spectator-Window-Target-Findings.md, as in SpectatorTargets) ──
        private static readonly Vector3 DomePosition = new Vector3(0f, -1.5f, 6f);
        private const float DomeRadius = 15f;
        private const float RowBaseDegrees = -16.5f, RowStepDegrees = 11f;
        private const float ColBaseDegrees = 86.5f, ColStepDegrees = 17f;
        private const float MeleeLookaheadSeconds = 2.18f;
        private const float MeleeX = 0.35f, MeleeLowY = 0.371f, MeleeHighY = 0.871f, MeleeZ = 0.75f;
        private const float MeleeLeftYaw = 141.38f, MeleeRightYaw = 218.62f;
        private const float MeleeSpawnerScale = 0.5f;
        private const float DodgeHolderZ = -0.65f;
        private const float DefaultHeightInches = 69f;
        private const float MetresPerInch = 0.0254f;
        private const int ChainSustainBehavior = 8;   // the mod's own TargetBehavior

        private const int TicksPerQuarter = 480;
        private const string SpawnersName = "spawners";

        // ── Framing constants ──
        private const float PlayerPad = 0.35f;        // m around head, feet and guns
        private const float TargetPad = 0.6f;         // m around a target's hit spot (holder scale 2)
        private const float NearZ = 0.5f;             // every point at least this far in front of the camera
        private const double FadeOutMs = 400;         // a cue fades out of the framing this long after it ends
        private const float DeadZoneDistance = 0.2f;  // goal renewed when the wanted distance differs by this fraction
        private const float DeadZoneCenter = 0.15f;   // or the centre moved by this fraction of the distance
        private const float FitTolerance = 0.5f;      // a point is "out" past this much of the margin
        private const float ChartCheckSeconds = 1f;

        // ── Prefs ────────────────────────────────────────────────────────────
        private const string P = "SpectatorCamAuto"; // key prefix (hidden: empty description)

        public static readonly string[] ShotChangeOptions = { "Off", "4 Bars", "8 Bars", "16 Bars" };
        private static readonly int[] ShotChangeBars = { 0, 4, 8, 16 };

        public static float SideAngle;     // degrees around the player from straight behind, + = right shoulder
        public static float HeightAngle;   // degrees the camera looks down
        public static float Margin;        // fraction of the frame kept free at the edges
        public static float MinDistance;   // m from the framed centre
        public static float MaxDistance;
        public static float Smoothness;    // s, spring time
        public static float Anticipation;  // s before a target shows that it starts to be framed
        public static int ShotChange;      // index into ShotChangeOptions
        public static bool MoveOnBars;
        public static bool HideCameraModel;

        public const float DefaultSideAngle = 30f;
        public const float DefaultHeightAngle = 15f;
        public const float DefaultMargin = 0.12f;
        public const float DefaultMinDistance = 2.5f;
        public const float DefaultMaxDistance = 25f;
        public const float DefaultSmoothness = 0.8f;
        public const float DefaultAnticipation = 0.5f;
        public const int DefaultShotChange = 2;          // 8 bars
        public const bool DefaultMoveOnBars = true;
        public const bool DefaultHideCameraModel = true;

        /// <summary>Called from SpectatorCamera.Register.</summary>
        public static void Register()
        {
            string c = Config.Category;
            MelonPrefs.RegisterFloat(c, P + "SideAngle", DefaultSideAngle, "");
            MelonPrefs.RegisterFloat(c, P + "HeightAngle", DefaultHeightAngle, "");
            MelonPrefs.RegisterFloat(c, P + "Margin", DefaultMargin, "");
            MelonPrefs.RegisterFloat(c, P + "MinDistance", DefaultMinDistance, "");
            MelonPrefs.RegisterFloat(c, P + "MaxDistance", DefaultMaxDistance, "");
            MelonPrefs.RegisterFloat(c, P + "Smoothness", DefaultSmoothness, "");
            MelonPrefs.RegisterFloat(c, P + "Anticipation", DefaultAnticipation, "");
            MelonPrefs.RegisterInt(c, P + "ShotChange", DefaultShotChange, "");
            MelonPrefs.RegisterBool(c, P + "MoveOnBars", DefaultMoveOnBars, "");
            MelonPrefs.RegisterBool(c, P + "HideCameraModel", DefaultHideCameraModel, "");
        }

        /// <summary>Called from SpectatorCamera.Load.</summary>
        public static void Load()
        {
            string c = Config.Category;
            SideAngle = Mathf.Clamp(MelonPrefs.GetFloat(c, P + "SideAngle"), -90f, 90f);
            HeightAngle = Mathf.Clamp(MelonPrefs.GetFloat(c, P + "HeightAngle"), -10f, 60f);
            Margin = Mathf.Clamp(MelonPrefs.GetFloat(c, P + "Margin"), 0f, 0.4f);
            MinDistance = Mathf.Clamp(MelonPrefs.GetFloat(c, P + "MinDistance"), 1f, 10f);
            MaxDistance = Mathf.Clamp(MelonPrefs.GetFloat(c, P + "MaxDistance"), 3f, 60f);
            Smoothness = Mathf.Clamp(MelonPrefs.GetFloat(c, P + "Smoothness"), 0.05f, 3f);
            Anticipation = Mathf.Clamp(MelonPrefs.GetFloat(c, P + "Anticipation"), 0f, 2f);
            ShotChange = Mathf.Clamp(MelonPrefs.GetInt(c, P + "ShotChange"), 0, ShotChangeOptions.Length - 1);
            MoveOnBars = MelonPrefs.GetBool(c, P + "MoveOnBars");
            HideCameraModel = MelonPrefs.GetBool(c, P + "HideCameraModel");
        }

        private static void Save()
        {
            string c = Config.Category;
            MelonPrefs.SetFloat(c, P + "SideAngle", SideAngle);
            MelonPrefs.SetFloat(c, P + "HeightAngle", HeightAngle);
            MelonPrefs.SetFloat(c, P + "Margin", Margin);
            MelonPrefs.SetFloat(c, P + "MinDistance", MinDistance);
            MelonPrefs.SetFloat(c, P + "MaxDistance", MaxDistance);
            MelonPrefs.SetFloat(c, P + "Smoothness", Smoothness);
            MelonPrefs.SetFloat(c, P + "Anticipation", Anticipation);
            MelonPrefs.SetInt(c, P + "ShotChange", ShotChange);
            MelonPrefs.SetBool(c, P + "MoveOnBars", MoveOnBars);
            MelonPrefs.SetBool(c, P + "HideCameraModel", HideCameraModel);
            MelonPrefs.SaveConfig();
        }

        private static void ResetSettings()
        {
            SideAngle = DefaultSideAngle;
            HeightAngle = DefaultHeightAngle;
            Margin = DefaultMargin;
            MinDistance = DefaultMinDistance;
            MaxDistance = DefaultMaxDistance;
            Smoothness = DefaultSmoothness;
            Anticipation = DefaultAnticipation;
            ShotChange = DefaultShotChange;
            MoveOnBars = DefaultMoveOnBars;
            HideCameraModel = DefaultHideCameraModel;
            Save();
            Reset();
        }

        // ── Chart ────────────────────────────────────────────────────────────

        private struct CuePoint
        {
            public double CueMs;   // the cue's time
            public double EndMs;   // a sustain's end, else CueMs
            public double LookMs;  // how long before CueMs it shows up
            public Vector3 Position; // world hit spot
        }

        private struct BarSegment
        {
            public int Tick;        // where this time signature starts (480 per quarter)
            public int Numerator;
            public int Denominator;
            public int TicksPerBar;
            public int FirstBar;    // bar number at Tick
        }

        private static readonly List<CuePoint> chart = new List<CuePoint>();
        private static readonly List<BarSegment> bars = new List<BarSegment>();
        private static string chartKey;
        private static string barsSource = "none";
        private static double maxSpanMs;      // longest EndMs - CueMs
        private static double maxLookMs;      // longest LookMs
        private static float nextChartCheck;
        private const float ChartWaitLogSeconds = 5f;
        private static float chartWaitStart = -1f;   // when this song started waiting for a chart
        private static bool chartWaitLogged;
        private static bool noHeadLogged;
        private static SongList.SongData chartSong;
        private static Transform arenaRoot;
        private static float arenaYaw;
        private static int firstCue;          // first chart entry that can still be framed
        private static double lastNowMs = double.NegativeInfinity;

        // ── Camera state ─────────────────────────────────────────────────────

        private static bool initialized;
        private static bool hasGoal;
        private static Vector3 center, centerVelocity, goalCenter;
        private static float distance, distanceVelocity, goalDistance;
        private static float yaw, yawVelocity, goalYaw;
        private static float pitch, pitchVelocity, goalPitch;
        private static int lastBar = int.MinValue;
        private static int lastShot = -1;
        private static string lastRetargetReason = "";
        private static int retargets;

        private static Gun gunL, gunR;
        private static float nextGunLookup;

        // Points framed this frame (reused).
        private static readonly List<Vector3> points = new List<Vector3>();
        private static readonly List<float> pads = new List<float>();
        private static int framedTargets;

        /// <summary>Starts over: the next frame snaps to its goal. Called when the mode changes.</summary>
        public static void Reset()
        {
            initialized = false;
            hasGoal = false;
            lastBar = int.MinValue;
            lastShot = -1;
            centerVelocity = Vector3.zero;
            distanceVelocity = yawVelocity = pitchVelocity = 0f;
        }

        private static void Log(string message) => DebugLog.Log("[SpectatorAutoCamera] " + message);

        // ── Every frame (SpectatorCam.Update Postfix) ────────────────────────

        public static void Apply(SpectatorCam cam, Transform t)
        {
            if (HideCameraModel)
            {
                GameObject model = cam.thirdPersonCameraVisualization;
                if (model != null && model.activeSelf) model.SetActive(false);
            }

            bool inSong = ExScoring.menuState == MenuState.State.Launched;

            Camera main = Camera.main;
            Transform head = main != null ? main.transform : null;
            if (head == null)
            {
                if (!noHeadLogged)
                {
                    noHeadLogged = true;
                    MelonLogger.Log("[SpectatorAutoCamera] " + $"no headset camera (Camera.main is {(main == null ? "missing" : "there, no transform")}) in {ExScoring.menuState}: Auto can't frame the player");
                }
                if (!inSong) UpdateChart(false); // still let the chart clear after a song
                return;
            }
            noHeadLogged = false;

            UpdateChart(inSong);
            FindGuns();

            // Song position.
            bool haveTime = false;
            float nowTick = 0f;
            double nowMs = 0;
            if (inSong && chart.Count > 0 && chartSong != null)
            {
                AudioDriver driver = AudioDriver.I;
                if (driver != null)
                {
                    nowTick = driver.GetTick(AudioDriver.TickContext.Visual);
                    nowMs = TickToMs(nowTick);
                    haveTime = true;
                }
            }

            // Points.
            points.Clear();
            pads.Clear();
            float floorY = arenaRoot != null ? arenaRoot.position.y : 0f;
            Vector3 headPos = head.position;
            AddPoint(headPos, PlayerPad);
            AddPoint(new Vector3(headPos.x, floorY, headPos.z), PlayerPad);
            if (gunL != null) AddPoint(gunL.transform.position, PlayerPad);
            if (gunR != null) AddPoint(gunR.transform.position, PlayerPad);
            Vector3 anchor = (headPos + new Vector3(headPos.x, floorY, headPos.z)) * 0.5f;
            framedTargets = haveTime ? AddTargets(nowMs, anchor) : 0;

            // Shot.
            int bar = haveTime ? BarIndexAt(nowTick) : int.MinValue;
            int every = ShotChangeBars[Mathf.Clamp(ShotChange, 0, ShotChangeBars.Length - 1)];
            int shot = every > 0 && bar >= 0 ? (bar / every) % 3 : 0;
            ShotAngles(shot, out float wantYaw, out float wantPitch);

            // Field of view of what the desktop shows.
            float fov = cam.cam != null ? cam.cam.fieldOfView : 60f;
            if (fov < 1f || fov > 179f) fov = 60f;
            float aspect = Screen.width > 0 && Screen.height > 0 ? (float)Screen.width / Screen.height
                : (cam.cam != null ? cam.cam.aspect : 16f / 9f);

            Frame(anchor, wantYaw, wantPitch, fov, aspect, out Vector3 wantCenter, out float wantDistance);

            // Goal.
            bool barCrossed = bar != int.MinValue && lastBar != int.MinValue && bar != lastBar;
            bool shotChanged = lastShot >= 0 && shot != lastShot;
            string reason = null;
            if (!hasGoal) reason = "first";
            else if (shotChanged) reason = "shot";
            else if (!Fits(goalCenter, goalDistance, goalYaw, goalPitch, fov, aspect)) reason = "out of frame";
            else if (MoveOnBars && haveTime) { if (barCrossed) reason = "bar"; }
            else if (Drifted(wantCenter, wantDistance)) reason = "dead zone";

            if (reason != null)
            {
                goalCenter = wantCenter;
                goalDistance = wantDistance;
                goalYaw = wantYaw;
                goalPitch = wantPitch;
                hasGoal = true;
                lastRetargetReason = reason;
                retargets++;
            }
            if (bar != int.MinValue) lastBar = bar;
            lastShot = shot;

            // Follow the goal.
            if (!initialized)
            {
                center = goalCenter;
                distance = goalDistance;
                yaw = goalYaw;
                pitch = goalPitch;
                centerVelocity = Vector3.zero;
                distanceVelocity = yawVelocity = pitchVelocity = 0f;
                initialized = true;
            }
            else
            {
                float dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);
                if (dt > 0f)
                {
                    center.x = Spring(center.x, goalCenter.x, ref centerVelocity.x, Smoothness, dt);
                    center.y = Spring(center.y, goalCenter.y, ref centerVelocity.y, Smoothness, dt);
                    center.z = Spring(center.z, goalCenter.z, ref centerVelocity.z, Smoothness, dt);
                    distance = Spring(distance, goalDistance, ref distanceVelocity, Smoothness, dt);
                    yaw = Spring(yaw, yaw + Mathf.DeltaAngle(yaw, goalYaw), ref yawVelocity, Smoothness, dt);
                    pitch = Spring(pitch, pitch + Mathf.DeltaAngle(pitch, goalPitch), ref pitchVelocity, Smoothness, dt);
                }
            }

            Quaternion rotation = Quaternion.Euler(pitch, yaw, 0f);
            t.position = center - rotation * Vector3.forward * distance;
            t.rotation = rotation;
        }

        /// <summary>
        /// Critically damped spring toward target (Unity's SmoothDamp formula, written out: Mathf /
        /// Vector3.SmoothDamp aren't used by the game and may be stripped from its Il2Cpp build).
        /// </summary>
        private static float Spring(float current, float target, ref float velocity, float smoothTime, float dt)
        {
            smoothTime = Mathf.Max(0.0001f, smoothTime);
            float omega = 2f / smoothTime;
            float x = omega * dt;
            float exp = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
            float change = current - target;
            float temp = (velocity + omega * change) * dt;
            velocity = (velocity - omega * temp) * exp;
            float output = target + (change + temp) * exp;
            if ((target - current > 0f) == (output > target)) // no overshoot
            {
                output = target;
                velocity = 0f;
            }
            return output;
        }

        private static Vector3 Min(Vector3 a, Vector3 b) => new Vector3(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Min(a.z, b.z));
        private static Vector3 Max(Vector3 a, Vector3 b) => new Vector3(Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y), Mathf.Max(a.z, b.z));

        private static void AddPoint(Vector3 p, float pad)
        {
            points.Add(p);
            pads.Add(pad);
        }

        /// <summary>Hit spots of the cues that matter now, pulled toward the anchor while fading in or out.</summary>
        private static int AddTargets(double nowMs, Vector3 anchor)
        {
            if (nowMs < lastNowMs - 250) firstCue = 0; // went back (restart, rewind)
            lastNowMs = nowMs;

            double anticipationMs = Anticipation * 1000.0;
            while (firstCue < chart.Count && chart[firstCue].CueMs + maxSpanMs + FadeOutMs < nowMs) firstCue++;

            int count = 0;
            for (int i = firstCue; i < chart.Count; i++)
            {
                CuePoint cue = chart[i];
                if (cue.CueMs - maxLookMs - anticipationMs > nowMs) break; // sorted by CueMs: nothing later can show yet

                double fadeInStart = cue.CueMs - cue.LookMs - anticipationMs;
                double fadeInLength = Math.Max(1.0, anticipationMs + 0.25 * cue.LookMs);
                float wIn = Smooth01((float)((nowMs - fadeInStart) / fadeInLength));
                float wOut = 1f - Smooth01((float)((nowMs - cue.EndMs) / FadeOutMs));
                float w = Mathf.Min(wIn, wOut);
                if (w <= 0.001f) continue;

                AddPoint(anchor + (cue.Position - anchor) * w, TargetPad * w);
                count++;
            }
            return count;
        }

        private static float Smooth01(float x)
        {
            x = Mathf.Clamp01(x);
            return x * x * (3f - 2f * x);
        }

        /// <summary>Right shoulder, left shoulder, high.</summary>
        private static void ShotAngles(int shot, out float shotYaw, out float shotPitch)
        {
            float side = SideAngle, height = HeightAngle;
            switch (shot)
            {
                case 1: side = -SideAngle; break;
                case 2: side = SideAngle * 0.35f; height = Mathf.Min(HeightAngle + 20f, 70f); break;
            }
            // Looking along the play space's forward, turned away from the side the camera is on.
            shotYaw = arenaYaw - side;
            shotPitch = height;
        }

        /// <summary>
        /// For this view direction: the centre of the points' box across the view, and the distance
        /// back from it that fits every point (with its pad) in the frame, less the margin.
        /// </summary>
        private static void Frame(Vector3 anchor, float viewYaw, float viewPitch, float fov, float aspect,
            out Vector3 frameCenter, out float frameDistance)
        {
            Quaternion rot = Quaternion.Euler(viewPitch, viewYaw, 0f);
            Vector3 f = rot * Vector3.forward, r = rot * Vector3.right, u = rot * Vector3.up;
            float tanV = (float)Math.Tan(fov * 0.5 * Math.PI / 180.0);
            float tanH = tanV * aspect;
            float keep = 1f - Margin;
            tanV *= keep;
            tanH *= keep;

            float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
            for (int i = 0; i < points.Count; i++)
            {
                Vector3 rel = points[i] - anchor;
                float x = Vector3.Dot(rel, r), y = Vector3.Dot(rel, u), pad = pads[i];
                if (x - pad < minX) minX = x - pad;
                if (x + pad > maxX) maxX = x + pad;
                if (y - pad < minY) minY = y - pad;
                if (y + pad > maxY) maxY = y + pad;
            }
            frameCenter = points.Count > 0 ? anchor + r * ((minX + maxX) * 0.5f) + u * ((minY + maxY) * 0.5f) : anchor;

            float d = MinDistance;
            for (int i = 0; i < points.Count; i++)
            {
                Vector3 rel = points[i] - frameCenter;
                float x = Mathf.Abs(Vector3.Dot(rel, r)) + pads[i];
                float y = Mathf.Abs(Vector3.Dot(rel, u)) + pads[i];
                float z = Vector3.Dot(rel, f);
                float need = Mathf.Max(Mathf.Max(x / tanH - z, y / tanV - z), NearZ - z); // no params overload in this Unity build
                if (need > d) d = need;
            }
            frameDistance = Mathf.Min(d, Mathf.Max(MaxDistance, MinDistance));
        }

        /// <summary>Every point inside the frame of this pose, allowing part of the margin.</summary>
        private static bool Fits(Vector3 c, float d, float viewYaw, float viewPitch, float fov, float aspect)
        {
            Quaternion rot = Quaternion.Euler(viewPitch, viewYaw, 0f);
            Vector3 f = rot * Vector3.forward, r = rot * Vector3.right, u = rot * Vector3.up;
            Vector3 eye = c - f * d;
            float keep = 1f - Margin * FitTolerance;
            float tanV = (float)Math.Tan(fov * 0.5 * Math.PI / 180.0) * keep;
            float tanH = (float)Math.Tan(fov * 0.5 * Math.PI / 180.0) * aspect * keep;
            for (int i = 0; i < points.Count; i++)
            {
                Vector3 rel = points[i] - eye;
                float z = Vector3.Dot(rel, f);
                if (z < NearZ * 0.5f) return false;
                if (Mathf.Abs(Vector3.Dot(rel, r)) + pads[i] > z * tanH) return false;
                if (Mathf.Abs(Vector3.Dot(rel, u)) + pads[i] > z * tanV) return false;
            }
            return true;
        }

        private static bool Drifted(Vector3 wantCenter, float wantDistance)
        {
            float scale = Mathf.Max(goalDistance, 0.01f);
            if (Mathf.Abs(wantDistance - goalDistance) > DeadZoneDistance * scale) return true;
            return (wantCenter - goalCenter).magnitude > DeadZoneCenter * scale;
        }

        private static void FindGuns()
        {
            if (gunL != null && gunR != null) return;
            if (Time.unscaledTime < nextGunLookup) return;
            nextGunLookup = Time.unscaledTime + 1f;
            try
            {
                var guns = UnityEngine.Object.FindObjectsOfType<Gun>();
                for (int i = 0; i < guns.Length; i++)
                {
                    Gun gun = guns[i];
                    if (gun == null) continue;
                    if (gun.name == "GunLeft") gunL = gun;
                    else if (gun.name == "GunRight") gunR = gun;
                }
            }
            catch (Exception ex)
            {
                Log("gun lookup failed: " + ex.Message);
            }
        }

        // ── Chart set-up ─────────────────────────────────────────────────────

        private static void ClearChart()
        {
            chart.Clear();
            bars.Clear();
            chartKey = null;
            chartSong = null;
            arenaRoot = null;
            arenaYaw = 0f;
            firstCue = 0;
            lastNowMs = double.NegativeInfinity;
            maxSpanMs = maxLookMs = 0;
            barsSource = "none";
        }

        private static void UpdateChart(bool inSong)
        {
            if (!inSong)
            {
                if (chartKey != null) ClearChart();
                chartWaitStart = -1f;
                chartWaitLogged = false;
                return;
            }
            if (chartKey == null)
            {
                if (chartWaitStart < 0f) chartWaitStart = Time.unscaledTime;
                else if (!chartWaitLogged && Time.unscaledTime - chartWaitStart > ChartWaitLogSeconds)
                {
                    chartWaitLogged = true;
                    MelonLogger.Log("[SpectatorAutoCamera] " + $"no chart {ChartWaitLogSeconds:0} s into the song, waiting on: {WaitingOn()}. Auto frames the player only.");
                }
            }
            if (Time.unscaledTime < nextChartCheck) return;
            nextChartCheck = Time.unscaledTime + ChartCheckSeconds;

            try
            {
                SongCues songCues = SongCues.I;
                SongDataHolder holder = SongDataHolder.I;
                KataConfig config = KataConfig.I;
                if (songCues == null || holder == null || config == null || holder.songData == null) return;
                SongCues.Cue[] cues = songCues.GetCues();
                if (cues == null || cues.Length == 0) return;

                SongList.SongData data = holder.songData;
                SongList.SongData song = (SongList.I != null ? SongList.I.GetSong(data.songID) : null) ?? data;
                KataConfig.Difficulty difficulty = config.GetDifficulty();

                if (arenaRoot == null)
                {
                    GameObject root = GameObject.Find(SpawnersName);
                    arenaRoot = root != null ? root.transform : null;
                }

                string mapPath = CommunityMapPath(song);
                string key = data.songID + "|" + difficulty + "|" + cues.Length + "|" + cues[0].tick + "|" + cues[cues.Length - 1].tick
                    + "|" + (mapPath ?? "") + "|" + (arenaRoot != null ? "root" : "origin");
                if (key == chartKey) return;

                BuildChart(song, difficulty, cues);
                BuildBars(song, mapPath);
                chartKey = key;
            }
            catch (Exception ex)
            {
                Log("chart set-up failed: " + ex.Message);
                nextChartCheck = Time.unscaledTime + 5f;
            }
        }

        /// <summary>Which of the chart's sources is missing (UpdateChart's early returns, in order).</summary>
        private static string WaitingOn()
        {
            try
            {
                var missing = new List<string>();
                if (SongCues.I == null) missing.Add("SongCues.I");
                SongDataHolder holder = SongDataHolder.I;
                if (holder == null) missing.Add("SongDataHolder.I");
                else if (holder.songData == null) missing.Add("SongDataHolder.I.songData");
                if (KataConfig.I == null) missing.Add("KataConfig.I");
                if (SongCues.I != null)
                {
                    SongCues.Cue[] cues = SongCues.I.GetCues();
                    if (cues == null) missing.Add("cues (GetCues returned null)");
                    else if (cues.Length == 0) missing.Add("cues (none)");
                }
                return missing.Count > 0 ? string.Join(", ", missing.ToArray())
                    : "nothing missing (the chart set-up must have thrown, see 'chart set-up failed' above)";
            }
            catch (Exception ex)
            {
                return "(check failed: " + ex.Message + ")";
            }
        }

        private static void BuildChart(SongList.SongData song, KataConfig.Difficulty difficulty, SongCues.Cue[] cues)
        {
            chart.Clear();
            chartSong = song;
            firstCue = 0;
            lastNowMs = double.NegativeInfinity;
            maxSpanMs = maxLookMs = 0;

            ReadSettings(out float targetSpeed, out float meleeSpeed, out float heightInches);
            double domeLookMs = LookaheadSeconds(difficulty) / targetSpeed * 1000.0;
            double meleeLookMs = MeleeLookaheadSeconds / (targetSpeed * meleeSpeed * meleeSpeed) * 1000.0;
            float heightM = heightInches * MetresPerInch;

            Vector3 rootPos = arenaRoot != null ? arenaRoot.position : Vector3.zero;
            Quaternion rootRot = arenaRoot != null ? arenaRoot.rotation : Quaternion.identity;
            Vector3 rootScale = arenaRoot != null ? arenaRoot.lossyScale : Vector3.one;
            arenaYaw = arenaRoot != null ? arenaRoot.eulerAngles.y : 0f;

            Vector3 minP = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 maxP = new Vector3(float.MinValue, float.MinValue, float.MinValue);

            for (int i = 0; i < cues.Length; i++)
            {
                SongCues.Cue cue = cues[i];
                if (cue == null) continue;
                Target.TargetBehavior behavior = cue.behavior;
                bool dodge = behavior == Target.TargetBehavior.Dodge;
                bool melee = behavior == Target.TargetBehavior.Melee || dodge;
                bool sustain = behavior == Target.TargetBehavior.Hold || (int)behavior == ChainSustainBehavior;

                Vector3 local = HitSpot(cue, melee, dodge, heightM);
                Vector3 world = rootPos + rootRot * new Vector3(local.x * rootScale.x, local.y * rootScale.y, local.z * rootScale.z);

                double cueMs = TickToMs(cue.tick);
                double endMs = sustain && cue.tickLength > 0 ? TickToMs(cue.tick + cue.tickLength) : cueMs;
                double lookMs = melee && !dodge ? meleeLookMs : domeLookMs;

                chart.Add(new CuePoint { CueMs = cueMs, EndMs = endMs, LookMs = lookMs, Position = world });
                if (endMs - cueMs > maxSpanMs) maxSpanMs = endMs - cueMs;
                if (lookMs > maxLookMs) maxLookMs = lookMs;
                minP = Min(minP, world);
                maxP = Max(maxP, world);
            }

            chart.Sort((a, b) => a.CueMs.CompareTo(b.CueMs));
            Log($"chart: {song.songID} [{difficulty}] {chart.Count} cues, lookahead {domeLookMs:0} ms (melee {meleeLookMs:0}), " +
                $"spawners {(arenaRoot != null ? "found" : "not found, using the origin")} yaw {arenaYaw:0.#}, " +
                $"hit spots {V(minP)} .. {V(maxP)}");
        }

        /// <summary>The cue's holder in the spawners root's space (TargetSpawner.SpawnCue).</summary>
        private static Vector3 HitSpot(SongCues.Cue cue, bool melee, bool dodge, float heightM)
        {
            if (melee)
            {
                // 98 low left, 99 low right, 100 high left, 101 high right; melee root at player height.
                bool left = cue.pitch % 2 == 0;
                bool high = cue.pitch >= 100;
                Vector3 spawner = new Vector3(left ? -MeleeX : MeleeX, (high ? MeleeHighY : MeleeLowY) + heightM, MeleeZ);
                Quaternion yawRot = Quaternion.Euler(0f, left ? MeleeLeftYaw : MeleeRightYaw, 0f);
                if (dodge)
                    return spawner + new Vector3(2f * cue.gridOffset.x, 2f * cue.gridOffset.y, cue.zOffset + DodgeHolderZ);
                return spawner + yawRot * (new Vector3(2f * cue.gridOffset.x, 2f * cue.gridOffset.y, cue.zOffset) * MeleeSpawnerScale);
            }

            float col = cue.pitch % 12 + cue.gridOffset.x;
            float row = cue.pitch / 12 + cue.gridOffset.y;
            Quaternion rotation = Quaternion.Euler(RowBaseDegrees + RowStepDegrees * row, ColBaseDegrees + ColStepDegrees * col, 0f);
            return DomePosition + rotation * Vector3.back * DomeRadius * (1f + cue.zOffset);
        }

        private static void ReadSettings(out float targetSpeed, out float meleeSpeed, out float heightInches)
        {
            targetSpeed = 1f;
            meleeSpeed = 1f;
            heightInches = DefaultHeightInches;
            try
            {
                PlayerPreferences prefs = PlayerPreferences.I;
                if (prefs != null)
                {
                    targetSpeed = prefs.TargetSpeedMultiplier.mVal;
                    meleeSpeed = prefs.MeleeSpeedMultiplier.mVal;
                    heightInches = prefs.PlayerHeightInches.mVal;
                }
            }
            catch
            {
                // keep the defaults
            }
            if (targetSpeed < 0.05f) targetSpeed = 1f;
            if (meleeSpeed < 0.05f) meleeSpeed = 1f;
            if (heightInches < 20f || heightInches > 120f) heightInches = DefaultHeightInches;
        }

        private static float LookaheadSeconds(KataConfig.Difficulty difficulty)
        {
            switch (difficulty)
            {
                case KataConfig.Difficulty.Easy: return 3.1f;
                case KataConfig.Difficulty.Normal: return 2.5f;
                case KataConfig.Difficulty.Hard: return 2.18f;
                default: return 1.9f;
            }
        }

        /// <summary>Song ms at a tick, as the rest of the mod does (TickSpanToMs from 0); before 0 at the first tempo.</summary>
        private static double TickToMs(float tick)
        {
            if (chartSong == null) return 0;
            if (tick >= 0f) return AudioDriver.TickSpanToMs(chartSong, 0f, tick);
            float bpm = 120f;
            try
            {
                var tempos = chartSong.tempos;
                if (tempos != null && tempos.Length > 0 && tempos[0].tempo > 0f) bpm = tempos[0].tempo;
            }
            catch
            {
                // 120
            }
            return tick * 60000.0 / (bpm * TicksPerQuarter);
        }

        private static string V(Vector3 v) =>
            "(" + v.x.ToString("0.0", CultureInfo.InvariantCulture) + ", " + v.y.ToString("0.0", CultureInfo.InvariantCulture)
            + ", " + v.z.ToString("0.0", CultureInfo.InvariantCulture) + ")";

        // ── Bar lines from the MIDI's time signatures ────────────────────────

        private struct TimeSignature
        {
            public int Tick;
            public int Numerator;
            public int Denominator;
        }

        /// <summary>The selected community map's file for this song, when it is a .mid.</summary>
        private static string CommunityMapPath(SongList.SongData song)
        {
            try
            {
                CommunityMapManager.Entry e = CommunityMapManager.Selected;
                if (e == null || song == null || e.parentSongID != song.songID) return null;
                if (string.IsNullOrEmpty(e.path) || !e.path.EndsWith(".mid", StringComparison.OrdinalIgnoreCase)) return null;
                return File.Exists(e.path) ? e.path : null;
            }
            catch
            {
                return null;
            }
        }

        private static void BuildBars(SongList.SongData song, string mapPath)
        {
            bars.Clear();
            var signatures = new List<TimeSignature>();
            barsSource = "default 4/4";

            try
            {
                if (mapPath != null && ParseMidi(File.ReadAllBytes(mapPath), signatures) && signatures.Count > 0)
                {
                    barsSource = "community map " + Path.GetFileName(mapPath);
                }
                else
                {
                    signatures.Clear();
                    byte[] midi = ReadSongMidi(song, out string where);
                    if (midi != null && ParseMidi(midi, signatures) && signatures.Count > 0) barsSource = where;
                    else signatures.Clear();
                }
            }
            catch (Exception ex)
            {
                Log("reading the time signatures failed: " + ex.Message);
                signatures.Clear();
            }

            // In tick order; several at one tick: the last one counts.
            signatures.Sort((a, b) => a.Tick.CompareTo(b.Tick));
            bars.Add(Segment(0, 4, 4, 0));
            for (int i = 0; i < signatures.Count; i++)
            {
                TimeSignature s = signatures[i];
                int tick = Math.Max(0, s.Tick);
                BarSegment last = bars[bars.Count - 1];
                if (tick <= last.Tick)
                {
                    bars[bars.Count - 1] = Segment(last.Tick, s.Numerator, s.Denominator, last.FirstBar);
                    continue;
                }
                int barsBefore = (tick - last.Tick + last.TicksPerBar - 1) / last.TicksPerBar; // a change mid-bar starts a new bar
                bars.Add(Segment(tick, s.Numerator, s.Denominator, last.FirstBar + barsBefore));
            }

            var sb = new StringBuilder();
            for (int i = 0; i < bars.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(bars[i].Numerator).Append('/').Append(bars[i].Denominator).Append(" @").Append(bars[i].Tick)
                  .Append(" (bar ").Append(bars[i].FirstBar + 1).Append(')');
            }
            Log($"time signatures ({barsSource}): {sb}");
        }

        private static BarSegment Segment(int tick, int numerator, int denominator, int firstBar)
        {
            numerator = Mathf.Clamp(numerator, 1, 64);
            if (denominator < 1 || denominator > 64) denominator = 4;
            int ticksPerBar = Math.Max(1, numerator * (TicksPerQuarter * 4 / denominator));
            return new BarSegment { Tick = tick, Numerator = numerator, Denominator = denominator, TicksPerBar = ticksPerBar, FirstBar = firstBar };
        }

        /// <summary>The bar the tick is in, counted from 0 at tick 0; -1 before the song's start.</summary>
        private static int BarIndexAt(float tick)
        {
            if (bars.Count == 0) return int.MinValue;
            if (tick < 0f) return -1;
            int s = 0;
            for (int i = 1; i < bars.Count; i++)
            {
                if (bars[i].Tick <= tick) s = i;
                else break;
            }
            BarSegment seg = bars[s];
            return seg.FirstBar + (int)((tick - seg.Tick) / seg.TicksPerBar);
        }

        /// <summary>The song's .mid out of its .audica.</summary>
        private static byte[] ReadSongMidi(SongList.SongData song, out string where)
        {
            where = null;
            if (song == null) return null;
            string zipPath = ResolveZip(song);
            if (zipPath == null)
            {
                Log($"{song.songID}: no .audica found (foundPath '{song.foundPath}', zipPath '{song.zipPath}')");
                return null;
            }

            string entryName = song.midiFile;
            if (!string.IsNullOrEmpty(entryName))
            {
                int pct = entryName.IndexOf('%');
                if (pct >= 0) entryName = entryName.Substring(pct + 1);
            }

            using (FileStream fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
            {
                ZipReader zip = new ZipReader(fs);
                ZipReader.Entry entry = !string.IsNullOrEmpty(entryName) ? zip.Find(entryName) : null;
                if (entry == null) entry = zip.FindByExtension(".mid");
                if (entry == null)
                {
                    Log($"{song.songID}: no .mid in {Path.GetFileName(zipPath)} (midiFile '{song.midiFile}')");
                    return null;
                }
                using (Stream s = zip.Open(entry))
                using (var ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    where = Path.GetFileName(zipPath) + " / " + entry.Name;
                    return ms.ToArray();
                }
            }
        }

        /// <summary>The .audica holding the song (same lookup as SongLoudness: moggSong's zip part, foundPath, zipPath).</summary>
        private static string ResolveZip(SongList.SongData s)
        {
            var candidates = new List<string>();
            string mogg = s.moggSong;
            int pct = string.IsNullOrEmpty(mogg) ? -1 : mogg.IndexOf('%');
            if (pct > 0)
            {
                string relZip = mogg.Substring(0, pct);
                candidates.Add(relZip);
                candidates.Add(Path.Combine(Application.dataPath, relZip));
            }
            candidates.Add(s.foundPath);
            candidates.Add(s.zipPath);
            for (int i = 0; i < candidates.Count; i++)
            {
                string c = candidates[i];
                if (!string.IsNullOrEmpty(c) && c.EndsWith(".audica", StringComparison.OrdinalIgnoreCase) && File.Exists(c))
                    return c;
            }
            return null;
        }

        /// <summary>
        /// Every time signature meta event (FF 58 nn dd cc bb) in every track, ticks scaled to 480
        /// per quarter note. False when the data isn't a MIDI file this can read.
        /// </summary>
        private static bool ParseMidi(byte[] data, List<TimeSignature> into)
        {
            if (data == null || data.Length < 14) return false;
            if (data[0] != 'M' || data[1] != 'T' || data[2] != 'h' || data[3] != 'd') return false;
            int headerLength = BE32(data, 4);
            int division = (data[12] << 8) | data[13];
            if ((division & 0x8000) != 0 || division == 0) return false; // SMPTE time: not used by Audica
            double scale = (double)TicksPerQuarter / division;

            int p = 8 + headerLength;
            while (p + 8 <= data.Length)
            {
                int length = BE32(data, p + 4);
                int start = p + 8;
                int end = (int)Math.Min((long)start + Math.Max(0, length), data.Length);
                if (data[p] == 'M' && data[p + 1] == 'T' && data[p + 2] == 'r' && data[p + 3] == 'k')
                    ParseTrack(data, start, end, scale, into);
                if (length < 0) break;
                p = start + length;
            }
            return true;
        }

        private static void ParseTrack(byte[] data, int q, int end, double scale, List<TimeSignature> into)
        {
            long tick = 0;
            int running = 0;
            while (q < end)
            {
                if (!ReadVarLen(data, ref q, end, out int delta)) return;
                tick += delta;
                if (q >= end) return;
                int b = data[q];

                if (b == 0xFF)
                {
                    if (q + 2 > end) return;
                    int type = data[q + 1];
                    q += 2;
                    if (!ReadVarLen(data, ref q, end, out int len) || q + len > end) return;
                    if (type == 0x58 && len >= 2)
                    {
                        into.Add(new TimeSignature
                        {
                            Tick = (int)Math.Round(tick * scale),
                            Numerator = data[q],
                            Denominator = 1 << Math.Min((int)data[q + 1], 6)
                        });
                    }
                    q += len;
                    running = 0;
                    if (type == 0x2F) return; // end of track
                }
                else if (b == 0xF0 || b == 0xF7)
                {
                    q++;
                    if (!ReadVarLen(data, ref q, end, out int len)) return;
                    q += len;
                    running = 0;
                }
                else
                {
                    if (b >= 0x80)
                    {
                        running = b;
                        q++;
                    }
                    else if (running == 0)
                    {
                        return; // data byte with no status: can't go on in this track
                    }
                    int kind = running & 0xF0;
                    q += kind == 0xC0 || kind == 0xD0 ? 1 : 2;
                }
            }
        }

        private static bool ReadVarLen(byte[] data, ref int q, int end, out int value)
        {
            value = 0;
            for (int i = 0; i < 4; i++)
            {
                if (q >= end) return false;
                int b = data[q++];
                value = (value << 7) | (b & 0x7F);
                if ((b & 0x80) == 0) return true;
            }
            return false;
        }

        private static int BE32(byte[] d, int p) => (d[p] << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3];

        // ── Minimal zip reader (central directory, stored / deflate, no zip64), as in SongLoudness ──

        private sealed class ZipReader
        {
            public sealed class Entry
            {
                public string Name;
                public int Method;
                public long CompressedSize;
                public long LocalHeaderOffset;
            }

            private readonly Stream stream;
            private readonly List<Entry> entries = new List<Entry>();

            public ZipReader(Stream s)
            {
                stream = s;
                long length = s.Length;
                int tail = (int)Math.Min(length, 65536 + 22);
                byte[] buf = new byte[tail];
                s.Seek(length - tail, SeekOrigin.Begin);
                ReadFully(s, buf, tail);

                int eocd = -1;
                for (int i = tail - 22; i >= 0; i--)
                {
                    if (buf[i] == 0x50 && buf[i + 1] == 0x4b && buf[i + 2] == 0x05 && buf[i + 3] == 0x06)
                    {
                        eocd = i;
                        break;
                    }
                }
                if (eocd < 0) throw new Exception("not a zip (no end of central directory)");

                int count = BitConverter.ToUInt16(buf, eocd + 10);
                long cdSize = BitConverter.ToUInt32(buf, eocd + 12);
                long cdOffset = BitConverter.ToUInt32(buf, eocd + 16);
                if (cdOffset == 0xFFFFFFFF) throw new Exception("zip64 not supported");

                byte[] cd = new byte[cdSize];
                s.Seek(cdOffset, SeekOrigin.Begin);
                ReadFully(s, cd, (int)cdSize);

                int p = 0;
                for (int i = 0; i < count && p + 46 <= cd.Length; i++)
                {
                    if (BitConverter.ToUInt32(cd, p) != 0x02014b50) throw new Exception("bad central directory");
                    int method = BitConverter.ToUInt16(cd, p + 10);
                    long compSize = BitConverter.ToUInt32(cd, p + 20);
                    int nameLen = BitConverter.ToUInt16(cd, p + 28);
                    int extraLen = BitConverter.ToUInt16(cd, p + 30);
                    int commentLen = BitConverter.ToUInt16(cd, p + 32);
                    long localOffset = BitConverter.ToUInt32(cd, p + 42);
                    string name = Encoding.UTF8.GetString(cd, p + 46, nameLen);
                    entries.Add(new Entry { Name = name, Method = method, CompressedSize = compSize, LocalHeaderOffset = localOffset });
                    p += 46 + nameLen + extraLen + commentLen;
                }
            }

            /// <summary>Exact name first, then a match on the file name alone (any folder).</summary>
            public Entry Find(string name)
            {
                name = name.Replace('\\', '/');
                for (int i = 0; i < entries.Count; i++)
                    if (string.Equals(entries[i].Name, name, StringComparison.OrdinalIgnoreCase)) return entries[i];
                string file = Path.GetFileName(name);
                for (int i = 0; i < entries.Count; i++)
                    if (string.Equals(Path.GetFileName(entries[i].Name), file, StringComparison.OrdinalIgnoreCase)) return entries[i];
                return null;
            }

            public Entry FindByExtension(string extension)
            {
                for (int i = 0; i < entries.Count; i++)
                    if (entries[i].Name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) return entries[i];
                return null;
            }

            public Stream Open(Entry e)
            {
                byte[] local = new byte[30];
                stream.Seek(e.LocalHeaderOffset, SeekOrigin.Begin);
                ReadFully(stream, local, 30);
                if (BitConverter.ToUInt32(local, 0) != 0x04034b50) throw new Exception($"bad local header for '{e.Name}'");
                int nameLen = BitConverter.ToUInt16(local, 26);
                int extraLen = BitConverter.ToUInt16(local, 28);
                long dataStart = e.LocalHeaderOffset + 30 + nameLen + extraLen;

                // Entries are small (.mid): read the compressed bytes whole, no seeking stream needed.
                byte[] raw = new byte[e.CompressedSize];
                stream.Seek(dataStart, SeekOrigin.Begin);
                ReadFully(stream, raw, raw.Length);
                var rawStream = new MemoryStream(raw, false);
                if (e.Method == 0) return rawStream;
                if (e.Method == 8) return new DeflateStream(rawStream, CompressionMode.Decompress);
                throw new Exception($"zip method {e.Method} not supported for '{e.Name}'");
            }

            private static void ReadFully(Stream s, byte[] buf, int count)
            {
                int done = 0;
                while (done < count)
                {
                    int n = s.Read(buf, done, count - done);
                    if (n <= 0) throw new EndOfStreamException();
                    done += n;
                }
            }
        }

        // ── Options page rows (SpectatorCamera.BuildPage, mode Auto) ─────────

        private static GameObject Slider(int col, string label, Func<float> get, Action<float> set,
            float min, float max, float step, float def, Func<float, string> show, string hover)
        {
            return OptionsMenuClone.CreateSlider(col, label, get,
                v => { set(v); Save(); },
                min, max, step, def, show, hover);
        }

        private static string Fmt(float v, string format, string unit) => v.ToString(format, CultureInfo.InvariantCulture) + unit;

        public static void BuildRows()
        {
            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Auto Camera <size=60%>keeps you and the coming targets in view</size>"));

            OptionsMenuClone.AddRow(
                Slider(0, "Side Angle", () => SideAngle, v => SideAngle = v, -90f, 90f, 5f, DefaultSideAngle,
                    v => Fmt(v, "0", ""), "How far around you the camera sits, from straight behind. Positive is over your right shoulder"),
                Slider(1, "Height Angle", () => HeightAngle, v => HeightAngle = v, -10f, 60f, 1f, DefaultHeightAngle,
                    v => Fmt(v, "0", ""), "How much the camera looks down on you"));

            OptionsMenuClone.AddRow(
                Slider(0, "Margin", () => Margin, v => Margin = v, 0f, 0.4f, 0.01f, DefaultMargin,
                    v => Fmt(v * 100f, "0", "%"), "Room kept free at the edges of the picture"),
                Slider(1, "Smoothness", () => Smoothness, v => Smoothness = v, 0.05f, 3f, 0.05f, DefaultSmoothness,
                    v => Fmt(v, "0.00", " s"), "How long the camera takes to glide to a new spot. Higher is calmer"));

            OptionsMenuClone.AddRow(
                Slider(0, "Min Distance", () => MinDistance, v => MinDistance = Mathf.Min(v, MaxDistance), 1f, 10f, 0.1f, DefaultMinDistance,
                    v => Fmt(v, "0.0", " m"), "The closest the camera gets"),
                Slider(1, "Max Distance", () => MaxDistance, v => MaxDistance = Mathf.Max(v, MinDistance), 3f, 60f, 0.5f, DefaultMaxDistance,
                    v => Fmt(v, "0.0", " m"), "The farthest the camera backs off. Targets farther out than this fit may be cut off"));

            OptionsMenuClone.AddRow(
                Slider(0, "Anticipation", () => Anticipation, v => Anticipation = v, 0f, 2f, 0.05f, DefaultAnticipation,
                    v => Fmt(v, "0.00", " s"), "How long before a target appears that the camera starts making room for it"),
                OptionsMenuClone.CreateCycle(1, "Shot Changes", ShotChangeOptions,
                    () => ShotChange,
                    v => { ShotChange = v; Save(); },
                    DefaultShotChange,
                    "Switches between right shoulder, left shoulder and high shots every few bars of the song. Off keeps the one shot"));

            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateToggle(0, "Move On Bars", () => MoveOnBars, v => { MoveOnBars = v; Save(); },
                    "In songs the camera only re-frames on bar lines (or at once if something would leave the picture). Off: it re-frames whenever the framing has changed enough"),
                OptionsMenuClone.CreateToggle(1, "Hide Camera Model", () => HideCameraModel, v => { HideCameraModel = v; Save(); },
                    "Hides the floating camera model you see in the headset while Auto moves it around"));

            OptionsMenuClone.AddRow(OptionsMenuClone.CreateButton(0, "Reset Auto", () =>
            {
                ResetSettings();
                GlobalOptions.RedrawIfShowing(SpectatorCamera.CategoryId);
            }, "Restores the auto camera's default settings"));
        }

        // ── Console ──────────────────────────────────────────────────────────

        public static void DebugDump()
        {
            var sb = new StringBuilder();
            sb.AppendLine("[SpectatorAutoCamera] dump");
            sb.AppendLine($"  settings: side {SideAngle:0} height {HeightAngle:0} margin {Margin:0.00} distance {MinDistance:0.0}..{MaxDistance:0.0} " +
                          $"smooth {Smoothness:0.00} anticipation {Anticipation:0.00} shots {ShotChangeOptions[ShotChange]} onBars {MoveOnBars} hideModel {HideCameraModel}");
            sb.AppendLine($"  chart: {(chartKey ?? "none")} cues {chart.Count} firstCue {firstCue} maxLook {maxLookMs:0} ms maxSpan {maxSpanMs:0} ms " +
                          $"spawners {(arenaRoot != null ? V(arenaRoot.position) + " yaw " + arenaYaw.ToString("0.#", CultureInfo.InvariantCulture) : "none")}");
            if (chart.Count > 0)
            {
                Vector3 minP = chart[0].Position, maxP = chart[0].Position;
                for (int i = 1; i < chart.Count; i++)
                {
                    minP = Min(minP, chart[i].Position);
                    maxP = Max(maxP, chart[i].Position);
                }
                sb.AppendLine($"  hit spots: {V(minP)} .. {V(maxP)}");
            }
            sb.Append($"  bars ({barsSource}):");
            for (int i = 0; i < bars.Count; i++)
                sb.Append($" {bars[i].Numerator}/{bars[i].Denominator}@{bars[i].Tick}(bar {bars[i].FirstBar + 1}, {bars[i].TicksPerBar} ticks)");
            sb.AppendLine();
            sb.AppendLine($"  now: bar {(lastBar == int.MinValue ? "-" : (lastBar + 1).ToString())} shot {lastShot} framing {points.Count} points ({framedTargets} targets)");
            sb.AppendLine($"  pose: centre {V(center)} distance {distance:0.00} yaw {yaw:0.0} pitch {pitch:0.0}");
            sb.AppendLine($"  goal: centre {V(goalCenter)} distance {goalDistance:0.00} yaw {goalYaw:0.0} pitch {goalPitch:0.0} " +
                          $"(last reason '{lastRetargetReason}', {retargets} retargets)");
            MelonLogger.Log(sb.ToString());
        }
    }
}