using System;
using System.Collections.Generic;
using System.Text;
using Harmony;
using MelonLoader;
using Newtonsoft.Json.Linq;
using TMPro;
using UnhollowerBaseLib;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// Player presence (ApiContract.md v2.39): the other lobby members drawn as the game's own
    /// default avatar (head, body, hands, guns), and this player's pose sent so they can draw us.
    /// Nothing runs during songs: the server neither sends nor accepts poses there. A match's end
    /// screen doesn't count as in the song (MpGameplay.OnResultsScreen, location "ResultsPage"), so
    /// presence resumes there; gun colours still wait until the menus.
    ///
    /// Sending (in a lobby, presence on, not in a song): MpSession.PoseRateHz poses a second (the
    /// server's poseRateHz since v2.40, 15 without it), on a fixed schedule so the average rate
    /// holds even when frames don't line up with it. Every part as its world pose [px,py,pz, qx,qy,qz,qw]:
    ///  - head  = OVRCameraRig.centerEyeAnchor
    ///  - hands = the KataHand objects (HandLeft / HandRight)
    ///  - guns  = GunLeft/GunRight's tricks/mesh, falling back to the Gun object itself. Gun tricks
    ///            spin "tricks" (a pivot under the Gun); "mesh" puts the model back on the Gun's
    ///            origin, so at rest this pose equals the Gun's (what older builds send) and during
    ///            a trick it follows the spin. A throw takes "tricks" out from under the Gun, so the
    ///            last mesh found is kept and sent wherever it is until it is back under the Gun
    ///  - triggers = Gun.GetTriggerPullAmount() >= Gun.GetTriggerThreshold()
    ///  - pulls    = Gun.GetTriggerPullAmount(), clamped 0..1, 2 decimals (v2.40)
    ///  - shots    = running count per hand of registered presses (Gun.UpdateTrigger returning
    ///               true, the same moment the gun fires), reset on every welcome since the
    ///               contract counts "since the connection opened" (v2.40)
    ///  - handAnim = [point, thumbsUp, spin] per hand (v2.42, 19.15): KataHand's own blends on
    ///               Oculus-style controllers; on Knuckles (VRHardwareSetup hardware 4) worked out
    ///               from the curls (1 - index, 1 - thumb, trick eased at HandBlendRate)
    ///  - fingers  = [thumb, index, middle, ring, pinky] SteamVR curls, Knuckles only (v2.42)
    /// plus the gun colours (read from the prefs twice a second, sent by MpSession only on change).
    ///
    /// Shots from others (v2.40, 19.13.4): each hand's count is read as render time passes each
    /// sample. The first sample (or the first after the player was hidden) only sets the baseline;
    /// a count that goes down (they reconnected) resets it; a rise fires that many shots, at most
    /// MaxShotsPerJump. Without counts (a v2.39 sender or server) a false -> true trigger change
    /// is one shot. Trigger pull is interpolated like the parts (bool 0/1 without a pull) and
    /// feeds the hand animation.
    ///
    /// Hands from others (v2.42): each remote hand copy holds two models, the normal hand (with its
    /// Animator) and a stripped copy of that side's Knuckles glove (KataHand.knucklesHand). With
    /// finger curls (a Knuckles sender) the glove shows, its fingers posed from the curls and the
    /// gun's state between poses captured in game from the glove itself (GlovePoses: open, closed
    /// on the gun, closed with the gun thrown, fist with the gun thrown, and the index finger while
    /// spinning). Otherwise the normal hand shows and its Animator gets KataHand.UpdateAnimStates'
    /// values from HandAnim and the pull. Neither: the rest pose. After each remote shot a native gun
    /// copy replays what the game's gun_fire clip moves on that model (the slide on Gun1; sampled per
    /// template from the local gun, v2.49), and its trigger follows the pull (UpdateGun).
    ///
    /// Each shot is shown the way the game shows its own (Gun.Fire, PlayShot): the success beam
    /// from the gun copy's firepoint (a marker placed from the local gun's firepoint), the muzzle
    /// flash and the beam dust. Per remote hand, 5 beams and a muzzle flash are built on the first
    /// shot from the local gun of the same hand (as Gun.SetUp / CreateMuzzleFlash do), living
    /// under KataConfig like the game's own, destroyed with the avatar. The beam carries that
    /// player's gun colour: a copy of the native beam texture repainted with TargetColorSetter's
    /// CreateTexturesBeam + ShiftTextureColors, on copies of the beam quads' materials. The muzzle
    /// flash and dust use the game's per-hand colour slot, so they show this player's own colour
    /// for that hand.
    ///
    /// What a remote shot meets (Gun.Fire's miss branch and Gun.OnThrownShootableHit, Ghidra 2026-11-07):
    ///  - This player's thrown guns (Gun.GetCurrentTrick() == Throw): the shot's line is tested against
    ///    the colliders of the gun's thrownShootable (or the solid box on GunX/tricks), for the bounce.
    ///    The push itself comes from the shooter's gunHit (below). Only on a server without "gunHit"
    ///    does the shot as drawn here push the gun (rigidBody.AddForceAtPosition(forward x 100, hit,
    ///    Force), once per shot), judged ~RenderDelayMs plus latency after it was fired.
    ///  - Other players' thrown gun copies (pose more than GunThrownDistance from that hand) bounce it
    ///    too, visual only: their owner is told by the shooter.
    ///  - Rebounds: the nearest of a thrown gun with shouldRicochet, a platform (this player's own and
    ///    every shown disc copy, through KataConfig.groundDisc's own test with the line shifted into
    ///    the copy's place; ghosted discs skipped). Menu glass (KataConfig.mRicochetRects) does NOT
    ///    bounce another player's beam here: it goes straight through (only this player's own shots,
    ///    natively, bounce off glass).
    ///    As in Gun.Fire: the beam is cut to end there, a rebound beam from the miss prefab (its own
    ///    pool per remote hand, in that player's colour) leaves along the reflection plus 0.15 scatter,
    ///    and KataConfig.ricochetParticlePrefab and the rebound sound (emitterPool.PlayEvent(
    ///    "event:/gameplay/ricochet", the shooter's gun position)) play.
    ///
    /// This player's own shots on the others (v2.45). Gun.Fire can't be patched, so the Gun.UpdateTrigger
    /// postfix queues the shot and LateTick (Main.OnLateUpdate, after every Gun.Update) looks at it once
    /// native has drawn it (HandleLocalShot):
    ///  - Rebounds off the other players' discs and thrown gun copies, which native doesn't know: when
    ///    one is nearer than native's own bounce (if any), native's beam is cut there, native's farther
    ///    rebound beam is switched off, and a rebound beam leaves from the gun's own miss pool as in
    ///    Gun.Fire, with the ricochet particle and sound (the sound only when native didn't bounce
    ///    the shot itself, as it already played it then).
    ///  - gunHit: a shot on another player's thrown gun copy (in front of whatever stops the beam) sends
    ///    gunHit { target, hand, point in that gun's local space, dir } (MpSession.SendGunHit, only with
    ///    "gunHit" on the connection, at most every GunHitSendCooldown per gun). The server relays it to
    ///    the owner only, who pushes their own gun as a native shot would (HandleGunHit), with the
    ///    point put back on their gun pose; everyone sees the push through the owner's poses.
    ///
    /// Thrown-gun hit tests (v2.51), wherever a beam is tested against a thrown gun:
    ///  - The gun's solid box, fattened by ShotHitRadius (3.5 cm): a beam that close counts. The hit
    ///    point is always on the beam's own line (the entry point on a real hit, else the beam's
    ///    closest approach to the box), so a bounce is drawn as a graze, never in thin air; the push
    ///    point is that spot of the gun (PushPoint).
    ///  - Remote gun copies (this player's own shots, and others' beams bouncing off third players'
    ///    guns): also tested at SweepSteps poses back toward last frame's (RememberRemoteGunPoses),
    ///    because at 30 Hz a spinning copy jumps between frames.
    ///  - This player's own guns under another player's shot (PlayShot): judged where the shooter
    ///    saw them, not where they are now. Every pose this player sends is also kept (RecordOwnGunPoses,
    ///    same time stamp, OwnGunHistoryKeepMs); the shot's sample time minus RenderDelayMs is when
    ///    the shooter was drawing this player, give or take one pose interval, so the gun is put back
    ///    at several times across that interval (latest first). This decides the bounce drawn here
    ///    and, on a server without "gunHit", the push. With "gunHit" the shooter still decides the push.
    ///  - Solo test (SoloGunHitTest, from UnityExplorer): this player's own shots on their own thrown
    ///    gun judged both ways after a fake delay, results logged and counted in DebugDump.
    ///
    /// Drawing: each remote player's samples are buffered and drawn RenderDelayMs behind server
    /// time, interpolating on each sample's t (lerp / slerp, holding the last pose if nothing newer
    /// came). Players missing from the latest poses message are hidden; every avatar is hidden on
    /// entering a song (the server just stops sending, it never sends an empty list there).
    ///
    /// Spectator smoothing (2026-11-23): a watched in-song player (spectator window only) is drawn
    /// with an adaptive delay instead of RenderDelayMs, because a sample's t is the SENDER's server
    /// time, so the delay has to cover both players' latency, the server's broadcast wait and
    /// clock error; a fixed 100 ms ran out on slower links and the avatar froze, then jumped.
    ///  - Need: each arrival records how far behind it the previous newest sample was
    ///    (serverNow - previous sample's t), the delay that would just have avoided running out.
    ///  - Target: the SongDelayPercentile of the last LatenessWindowMs of needs, plus
    ///    SongDelayMarginMs, within SongDelayMinMs..SongDelayMaxMs.
    ///  - The delay in use reaches the target gradually (render time runs up to SongDelayGrowRate
    ///    slower, SongDelayShrinkRate faster), so the window's audio (SetSpeed, +-3%) keeps up and
    ///    nothing jumps; taken at once only during the first SongDelayWarmupMs.
    ///  - Running out anyway: the parts carry on along their last motion for up to
    ///    MaxExtrapolateMs, then hold; when real samples are back, the gap between what was shown
    ///    and the real path fades out over SnapBackSeconds instead of snapping.
    /// TryGetSongTick uses the same render time, so audio and targets stay with the avatar. Lobby
    /// avatars keep the fixed RenderDelayMs: the headshot and thrown-gun rewinds assume it.
    ///
    /// Cosmetics (v2.44): each player's head, body and guns follow their PlayerState.cosmetics
    /// (MpCosmetics sends this player's own). Each slot resolves to a model key: "d" the default
    /// templates below, "bN" a built-in (avatars[N] head/body, gunModels[N] or gunModelsExtras[N-32]
    /// copied from the local rig, built on first use like the defaults), or "c" + package + config
    /// for a custom model (MpAssets downloads the package; MpCustomModels loads it, one per frame,
    /// outside songs). Until a model is ready, or when it fails, or with Show Custom Avatars off for
    /// a custom one, that slot shows the default. When a player's keys change, their avatar is rebuilt
    /// from the new templates (colliders, colours and the headshot renderers come with it). Custom
    /// templates nobody wears are destroyed after CustomTemplateKeepSeconds.
    ///
    /// Avatars are copies of templates built from the local rig. The defaults are built once
    /// (avatars[0] head/body, gun model "Gun1"):
    ///  - head  = 3rdPersonHead with only the default mask kept      (under CenterEyeAnchor)
    ///  - body  = the default torso, 0.39 m under the body point       (under 3rdPersonBody)
    ///  - hands = KataHand.normalHand (*_hand_skeletal_lowres), Animator kept (under HandLeft/Right)
    ///  - guns  = tricks/mesh/Gun1 with its offset and 0.021 scale     (under tricks/mesh)
    /// The copies are made under an inactive holder (so no Awake runs and the game's singletons
    /// stay untouched) and stripped of every component but Transform / MeshFilter / MeshRenderer /
    /// SkinnedMeshRenderer (plus the hands' Animator); muzzle, form indicator and multiplier display objects are removed.
    /// v2.49: native gun models (Gun1 and the built-ins) are built by MakeGunTemplate instead, which also
    /// keeps the model's muzzle (at rest), form indicator (static), Animators, particles, sprites,
    /// trails and lines, and records its colour lists, trigger and fire-clip transforms (GunParts).
    /// Head and body go to layer 0 (the local ones sit on ThirdPersonAvatar, which the headset
    /// never renders); hands and guns keep their layers. All are visible to the spectator camera.
    ///
    /// Gun colours: the remote gun copies get their own materials; the ones the game tints
    /// (GunRight/GunLeft metal, GunGlowRight/GunGlowLeft glow) get _Color = that player's colour.
    /// v2.49: on native models, GunModel.UpdateColor's lists on top, through a property block on _Color:
    /// own colour (metal, glow, tinted particles), the other hand's colour (otherGun*), and the muzzle
    /// at rest (colour x 0.5).
    /// v2.61: the form indicator (form_indicator and its FakeBloom glows) gets the own colour as well,
    /// and the muzzle and form colours are re-applied every frame in LateTick (ReapplySightColors).
    /// Before, the form indicator kept its materials' asset colour, orange, on every remote gun.
    ///
    /// Body: TorsoTrack.Update's math on the remote head and hands (Ghidra):
    ///   dir = (lHand - head) + (rHand - head) + head.forward, flattened, normalised
    ///   pos = Lerp(pos, head, clamp01(dt * 10)); rot = Slerp(rot, LookRotation(dir), dt * 10)
    /// A missing hand is left out of the sum.
    ///
    /// Layout: a fixed grid of spots, the same for every client, numbered seat + 1, front row toward
    /// the targets (+Z), left = -X:
    ///      1   2   3
    ///      5   4   6
    ///        7   8          (7 between 5 and 4, 8 between 4 and 6)
    /// Spots are SpotSpacing apart. Each client shifts the grid so its own spot is where it stands:
    /// a remote player is drawn at spot(theirSeat) - spot(mySeat), plus their own pose. So seat 3
    /// (spot 4) is in the middle for everyone, seat 0 (spot 1) front-left for everyone. Everyone
    /// faces forward (no rotation).
    ///
    /// Discs: every remote player also gets a copy of the environment's platform (Static/Ground:
    /// the platform mesh, PlatformTops, PlatformEdges, platform_lower, terrain_shard), at the local
    /// platform's world pose plus the same grid offset, so it stays under their spot rather than
    /// following their head. The copies share the scene's materials, so the music-reactive shaders
    /// keep reacting. The source is looked up again every DiscCheckSeconds outside songs; when the
    /// environment swaps it for another object, the template and every copy are rebuilt from the new
    /// one, and when there is none, nobody gets a disc.
    ///
    /// Fading discs (Config.FadeBlockingPlatforms): a disc that hides a menu button from this player
    /// turns see-through, so the button can be seen and shot. The disc shaders (DefaultMeshLit,
    /// Kata/PlatformReactive, Kata/BassReactive) are all opaque with no colour or alpha property
    /// (shader dump 2026-11-02), so a faded disc swaps its renderers to its own ghost material
    /// (Sprites/Default, GhostColor) and fades that over DiscFadeSeconds; once fully back it gets the
    /// scene's shared materials again and reacts to the music as before. Only the copies are touched.
    ///  - Buttons: every GunButton found with FindObjectsOfType each ButtonRefreshSeconds (our own
    ///    hit-box quads included), counted while active, with an enabled collider, and in front of
    ///    the headset. The target point is that collider's bounds centre.
    ///  - Blocking: every BlockCheckSeconds, a line from the headset (CenterEyeAnchor) to each target
    ///    is tested against each of the disc's renderer bounds (all six fit the 2.26 m platform and go
    ///    at most 1.4 m deep, bounds dump 2026-11-02); entering one before the button blocks it. A disc
    ///    stays faded BlockHoldSeconds after its last block so its edges don't flicker.
    ///  - Shooting through: the disc's collider is on Default (layer 0), which shots would hit, so it
    ///    is turned off for as long as the disc is faded at all. Thrown guns don't bounce off it then.
    ///  - Undone at once when the setting or Show Other Players goes off, or a song starts; the
    ///    ghost material is destroyed with the disc copy.
    ///
    /// Dimming unready platforms (Config.DimUnreadyPlatforms): in the lobby phase, a player who isn't
    /// ready (host included: everyone has the Ready toggle) or is reconnecting gets a darker disc.
    /// The disc shaders have no colour property (see above), so each of the disc copy's renderers
    /// gets a ShadeObjectName child drawing the same mesh with the disc's own shade material
    /// (Sprites/Default, black; it blends One OneMinusSrcAlpha, so alpha a keeps 1 - a of what's
    /// under it). The platform underneath keeps its shared materials and still reacts to the music,
    /// only dimmer. The shade's alpha follows the state over ShadeSeconds, up to ShadeAlpha; at 0
    /// the overlay renderers are switched off. The overlays are built when the disc is first shown
    /// with the setting on, starting at the player's state without fading in. While the disc is ghosted (Fading discs) the overlays are off and
    /// the ghost's colour is darkened by the same amount instead. Overlays have no collider; the
    /// fade ignores them. Rebuilt with the disc copy, the material destroyed with the avatar.
    ///
    /// Name labels (Config.ShowPlayerNames, only while ShowOtherPlayers is on): the player's
    /// nickname (no guest/bot suffix) NameHeight above their interpolated head point, in world up,
    /// under the avatar root (so it hides and is destroyed with the avatar), hidden while the head
    /// part is missing. Each label is turned every frame to face one camera, upright, no roll.
    /// Every player gets two labels, one per camera, kept apart by layers (camera dump 2026-10-26):
    ///  - CenterEyeAnchor (headset) renders 20 HeadsetOnly and never 15 ThirdPersonAvatar
    ///  - SpectatorCam (and its PreviewCam child) never renders 20; it renders 15 in both
    ///    third-person modes (fixed and spinning) but not in first person
    /// So while the spectator camera is on and renders 15 (third person), the headset label is on
    /// 20 facing the headset and the spectator label on 15 facing SpectatorCam. Otherwise (first
    /// person, which sits at the headset anyway, or no spectator camera) only the headset label is
    /// shown, on layer 0, which both cameras render. The mode is checked every SpectatorCheckSeconds,
    /// so switching spectator modes follows. No camera's culling mask is ever changed. The font and
    /// material are copied from a native Main page label like LobbyPanel's; each label's material
    /// instance is destroyed with the avatar.
    ///
    /// Collisions: this player's thrown guns bounce off the other players' discs, guns, heads and
    /// bodies, as they do off the local platform and each other. Discs and guns carry a copy of the
    /// game's own collider:
    ///  - gun  = the solid BoxCollider on GunX/tricks (Player layer), placed relative to tricks/mesh
    ///           as on the local gun, on a kinematic Rigidbody at the gun copy's root. A gun in hand
    ///           is kinematic too and kinematic bodies never touch, so, as with the local guns, only a
    ///           thrown gun hits anything
    ///  - disc = the BoxCollider on Static/GroundCollider (a sibling of Static/Ground), static
    /// Head and body have no game collider to copy (the local ShootableHead is on the shootable-toy
    /// layer, so shots would hit it). AddMeshColliders builds them from whatever is drawn, which
    /// works for any shape (custom parts later): every enabled renderer that is switched on in the
    /// template gets a "Collider" child on the Player layer, a convex MeshCollider of its mesh when
    /// the mesh is readable, otherwise a BoxCollider of that mesh's own bounds. Disabled renderers
    /// (3rdPersonHead's own hidden Cylinder) are skipped. The part's root gets a kinematic Rigidbody
    /// like the guns, so all its colliders move as one. Hands get none.
    /// Each client only simulates its own guns, so a bounce seen here is what this player sees, and
    /// the others see it through this player's poses.
    ///
    /// Headshots (v2.41, 19.14; Config.HeadshotEffects / HeadshotSounds):
    ///  - Detection: on each local shot (the Gun.UpdateTrigger postfix), a ray from that gun's
    ///    firepoint along its forward (the same line a remote beam is drawn on) against the Player
    ///    layer. The nearest collider belonging to a shown remote avatar decides: that player's head
    ///    is a headshot, their body or gun in front blocks it. The local guns' colliders are skipped.
    ///    Only in a lobby, outside songs, with "headshot" on the connection and Show Other Players on,
    ///    at most once per HeadshotSendCooldown per target. Sent whatever HeadshotEffects says, so the
    ///    others still see this player's hits.
    ///  - Own head (v2.43): shooting your own head is native (the head toy calls
    ///    PostprocController.OnShotHead with the gun that fired; the mod's own calls pass null). A
    ///    postfix on it sends headshot { target: me }, so the others play the remote effect and sound
    ///    on this player's avatar. Same guards as above except Show Other Players (it only decides
    ///    what this player sees), at most once per HeadshotSendCooldown. This player's own effect stays
    ///    the native one; the server never echoes it back. A v2.42 or older server drops it silently.
    ///  - Thrown guns (v2.48): one of this player's guns touching a shown remote avatar's head while
    ///    thrown is a headshot on that player too. Since v2.67 this includes the gun flying back to the
    ///    hand after the throw is released (still on physics, reeling in), not only while it's held. Checked in LateTick: the gun's solid tricks box,
    ///    grown by ThrownHeadMargin (the head collider bounces the gun, so they never really overlap),
    ///    overlapped against the Player layer, plus a box sweep from last frame's position so a fast
    ///    gun can't pass through a head between frames. Only this player's guns against other players'
    ///    heads: the own head has no collider there, so a thrown gun never headshots its owner, and a
    ///    remote player's thrown gun hitting this player is reported by that player's client. Same
    ///    guards and per-target cooldown as a shot; each gun then waits ThrownHeadshotCooldown (0.5 s) before
    ///    it can headshot anyone again, so a gun floating around a head doesn't keep firing.
    ///  - This player hit: PostprocController.OnShotHead(position, null), exactly what shooting your
    ///    own head does (Ghidra: mShotHeadCountdown = 1 and one FMOD event; gun is unused).
    ///  - Another player hit (seen by the shooter and by everyone else): the native timing and curve
    ///    (Ghidra, BlendPostproc), but on that avatar's head, body and hands only, through a
    ///    per-renderer MaterialPropertyBlock on _Color (all four share the white ShinyHands material,
    ///    so nothing shared is touched). c = 1 - 0.5 x seconds (about 2 s); hue c^2 x 360 deg,
    ///    saturation c (a hue turn on white needs it to show), brightness 2^(4 c^2) capped at
    ///    HeadshotMaxBoost. HeadshotSounds plays the native sound too: OnShotHead, then the countdown
    ///    is put straight back so this player's screen doesn't flash.
    ///
    /// Watching during a song (v2.53, "spectate"):
    ///  - Being watched: in a song, while MpSession.WatcherCount > 0 and Config.AllowSpectators is on,
    ///    this player's pose keeps going out on the normal schedule, with songTick (AudioDriver's
    ///    Audio tick). Nothing else runs in a song, as before. With nobody watching, nothing is sent.
    ///  - Watching: the server lists the player this client watches (MpSession.SetWatch, from
    ///    SpectatorWindow) in poses with inSong while they play. Such a player is drawn for the
    ///    spectator window only: when a remote's inSong flips, their avatar is rebuilt, and an
    ///    in-song avatar gets the song look (ApplySongLook): everything on SongOnlyLayer (31, which
    ///    only SpectatorWindow's camera renders), head and body renderers off (the window's camera
    ///    sits in the head), every collider off, no name labels, no disc fade or shade. Their shots
    ///    show the beam, the muzzle flash and the gun's fire animation on that layer too (PlayShot's
    ///    in-song branch), straight along the gun's aim: no rebounds, no beam dust, no sounds. They
    ///    are left out of every hit test (rebounds, thrown guns, headshots).
    ///  - Diorama (2026-11-21): while SpectatorDiorama shows the avatar (no window camera in the
    ///    head), its head and body are shown again (SetSongHeadBodyShown, called by Show and Hide):
    ///    the renderers the song look turned off, and only those, so parts hidden in the model stay
    ///    hidden. They are the watched player's own (MpCosmetics) head and body, built as usual.
    ///
    /// From the UnityExplorer console: ExScoringMod.MpPresence.DebugDump();
    /// </summary>
    public static class MpPresence
    {
        // Send rate: MpSession.PoseRateHz (19.13.3). The server allows 1.5x that per second.
        private const long RenderDelayMs = 100;          // contract: buffer ~100 ms behind serverTime (3 samples at 30 Hz)

        // Spectator smoothing (2026-11-23): an in-song (watched) player's adaptive delay, see the class notes.
        private const long SongDelayMinMs = 100;
        private const long SongDelayMaxMs = 400;
        private const long SongDelayStartMs = 150;       // until the first needs are measured
        private const long SongDelayMarginMs = 15;
        private const long LatenessWindowMs = 5000;
        private const double SongDelayPercentile = 0.98;
        private const double SongDelayGrowRate = 0.05;   // ms of delay per ms of time
        private const double SongDelayShrinkRate = 0.02;
        private const long SongDelayWarmupMs = 1000;     // after appearing, the target is taken at once
        private const long MaxExtrapolateMs = 60;
        private const float SnapBackSeconds = 0.08f;     // time constant of the fade back onto the real path
        private const float SnapBackMaxDistance = 1f;    // m; a bigger gap is a real jump, shown as is
        private const int MaxShotsPerJump = 5;           // 19.13.4: a burst after a stall stays readable

        // Shot effects, the game's own numbers (Ghidra, 2026-10-29).
        private const int BeamPoolSize = 5;              // Gun.SetUp: 5 beams per pool
        private const int BeamDustBurst = 3500;          // Gun.DoBeamDust: burstNum += 0xdac
        private const int BeamDustEmitterShape = 6;      // Gun.DoBeamDust: SetBeamEmitterShape(6)
        private const string FirepointName = "Firepoint";

        // Rebounds and thrown guns, the game's own numbers (Gun.Fire / Gun.OnThrownShootableHit, Ghidra 2026-11-07).
        private const float RicochetScatter = 0.15f;     // Reflect(...) + Random.onUnitSphere * 0.15
        private const string RicochetSoundEvent = "event:/gameplay/ricochet"; // _StringLiteral_9242 (UnityExplorer probe 2026-11-08)
        private const int RicochetParticleMode = 3;      // ParticleInstantiator.CreateAndPlay(..., 3, false, 1.0)
        private const float ThrownShotForce = 100f;      // AddForceAtPosition(forward * 100, position, ForceMode.Force)
        private const float ShotRayLength = 100f;        // how far a shot can reach a thrown gun
        private const float NativeBeamMatchDistance = 0.3f; // native's beam starts this close to the firepoint
        private const float GunHitSendCooldown = 0.04f;  // per gun; the game fires at most every 0.05 s per hand

        // v2.51 thrown-gun hits: a fattened, swept box test, and lag compensation for the owner's own judging.
        private const float ShotHitRadius = 0.035f;      // a beam this close to a thrown gun's box counts (about the gun's thickness)
        private const int SweepSteps = 3;                // a remote gun copy is also tested at 3 poses back toward last frame's
        private const float SweepMaxTravel = 1f;         // m; a bigger jump (a teleport, a rebuilt avatar) isn't swept
        private const int RewindSteps = 4;               // own gun tested at 5 times across one pose interval when rewound
        private const long OwnGunHistoryKeepMs = 1000;   // own gun poses kept for rewinding

        // Hand animation (v2.42) and the gun's fire animation, the game's own numbers (Ghidra / in-game dumps, 2026-10-30).
        private const float HandBlendRate = 20f;         // KataHand.INPUT_RATE_CHANGE: a blend moves 20 per second
        private const int KnucklesHardware = 4;          // VRHardwareSetup hardware 4 = Knuckles
        private const string GunFireClipName = "gun_fire";
        private const int FireSamplesPerSecond = 90;

        // v2.49 native gun models (Gun1 and the built-ins), Ghidra 2026-11-10.
        private const float TriggerTravel = -0.7f;       // Gun.Update: fingerTrigger.localPosition = (0, 0, -0.7 x pull)
        private const float MuzzleOffFactor = 0.5f;      // GunModel.UpdateColor: muzzle.offColor = colour x 0.5 (alpha kept)
        private const float FireMoveEpsilon = 0.00001f;  // a transform the fire clip moves less than this (local units) is left alone
        private const float FireTurnEpsilon = 0.01f;     // degrees

        // Knuckles glove on remote hands (v2.42): the gun counts as thrown once its pose is this far
        // from the hand (at rest it sits a few cm away, spins included), eased at this rate per second.
        private const float GunThrownDistance = 0.25f;
        private const float GunThrownBlendRate = 10f;
        private const string GloveChildName = "MpGlove";
        private const long SampleKeepMs = 1000;
        private const float GunColorPollSeconds = 0.5f;
        private const float RigLookupRetrySeconds = 2f;
        private const float TemplateRetrySeconds = 2f;
        private const float SpotSpacing = 2.5f;          // the platform is 2.26 m wide
        private const float DiscCheckSeconds = 2f;
        private const float TorsoFollowRate = 10f;       // TorsoTrack: deltaTime * 10
        private const int AvatarLayer = 0;               // Default: headset + spectator camera
        private const string DefaultGunModelName = "Gun1";
        private const string GunPosePath = "tricks/mesh";
        private const string DiscPath = "Static/Ground";
        private const string DiscColliderPath = "Static/GroundCollider";
        private const string GunColliderPath = "tricks";
        private const int PartColliderLayer = 11;        // Player: what the local guns are on
        /// <summary>v2.53: the layer of an in-song (watched) avatar. Unnamed and unused by the game; neither the headset nor SpectatorCam renders it (layer dump 2026-11-13).</summary>
        internal const int SongOnlyLayer = 31;

        // Cosmetics (v2.44).
        private const string DefaultModelKey = "d";
        private const float CustomTemplateKeepSeconds = 30f; // an unworn custom template survives this long
        private const float TemplateSweepSeconds = 5f;

        // Fading discs that hide a menu button (Config.FadeBlockingPlatforms).
        private const float ButtonRefreshSeconds = 1f;   // FindObjectsOfType<GunButton> isn't cheap
        private const float BlockCheckSeconds = 0.1f;
        private const float BlockHoldSeconds = 0.5f;     // stays faded this long after the last block, so edges don't flicker
        private const float DiscFadeSeconds = 0.2f;
        private const float GhostStartAlpha = 0.85f;     // right after the swap from the opaque materials
        private const float GhostAlpha = 0.2f;           // fully faded
        private const string GhostShaderName = "Sprites/Default";
        private static readonly Color GhostColor = new Color(0.6f, 0.65f, 0.75f, 1f);

        // Dimming unready platforms (Config.DimUnreadyPlatforms).
        private const float ShadeSeconds = 0.25f;        // full dark <-> full lit
        private const float ShadeAlpha = 0.6f;           // fully dark keeps 40% of the platform's light
        private const string ShadeShaderName = "Sprites/Default";
        private const string ShadeObjectName = "MpShade";

        // Headshots (v2.41). The drain is PostprocController.Update's (mShotHeadCountdown -= dt * 0.5).
        private const float HeadshotDrainPerSecond = 0.5f;
        private const float HeadshotMaxBoost = 4f;       // native exposure is 2^(4 c^2) = 16x at the start; capped so the avatar isn't pure white
        private const float HeadshotRayLength = 100f;
        private const float HeadshotSendCooldown = 0.15f; // per target; the server keeps 10/s anyway
        private const float ThrownHeadshotCooldown = 0.5f; // v2.48: per gun, after a thrown gun headshots someone (1 s before v2.67)
        private const float ThrownHeadMargin = 0.02f;     // v2.48: grows the gun's box so touching counts
        private const string ColorProperty = "_Color";

        // Name labels.
        private const float NameHeight = 0.35f;          // above the head point (eyes), world up (m)
        private const float NameFontSize = 1.0f;         // TextMeshPro world size: ~0.12 m per line
        private const float NameOutlineWidth = 0.2f;
        private const int HeadsetNameLayer = 20;         // HeadsetOnly: the headset, never the spectator
        private const int SpectatorNameLayer = 15;       // ThirdPersonAvatar: the spectator in 3rd person, never the headset
        private const int SharedNameLayer = 0;           // Default: both, when only one label is shown
        private const string SpectatorCamName = "SpectatorCam";
        private const float SpectatorCheckSeconds = 0.5f;
        // The name labels' font comes from LobbyPanel.TryGetGameFont (the Main page's ShellPanel_Left label).

        // Grid spot of each seat (index = seat, spot number = seat + 1), in units of SpotSpacing:
        // x = right, y = forward.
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

        // Fallback when a player hasn't sent colours yet.
        internal static readonly Color DefaultLeftColor = new Color(0f, 0.665f, 1f, 1f);
        internal static readonly Color DefaultRightColor = new Color(1f, 0.467f, 0f, 1f);

        // Material names the game tints with the gun colour (MpColorDump, 2026-10-23). Copies get
        // " (Instance)" appended, hence StartsWith.
        // MpTint*: the coloured parts of custom guns (MpCustomModels).
        private static readonly string[] TintedMaterialPrefixes = { "GunGlowRight", "GunGlowLeft", "GunRight", "GunLeft", "MpTint" };

        // Object-name prefixes the game colours on heads and bodies (AvatarSelector.SetCustomMaterials).
        private static readonly string[] LeftTintObjects = { "colorleft", "glowleft" };
        private static readonly string[] RightTintObjects = { "colorright", "glowright" };

        // An object carrying any of these is removed from a template entirely (gameplay visuals
        // that would show stale state once their script is gone).
        private static readonly HashSet<string> RemoveObjectTypes = new HashSet<string>
        {
            "TextMeshPro", "TextMeshProUGUI", "MultiplierDisplay", "Muzzle", "FormIndicator",
            "SpriteRenderer", "LineRenderer", "TrailRenderer", "ParticleSystem", "ParticleSystemRenderer",
            "Canvas", "Camera", "AudioSource"
        };

        // The only components a template keeps.
        private static readonly HashSet<string> KeepComponentTypes = new HashSet<string>
        {
            "Transform", "RectTransform", "MeshFilter", "MeshRenderer", "SkinnedMeshRenderer"
        };

        // v2.49: what a native gun model's copy also keeps (its own animation and effects, which run on
        // their own natively). Objects carrying these are no longer removed whole there; the muzzle
        // and form indicator objects are kept too (StripRules.KeepObjects), only their scripts go.
        private static readonly HashSet<string> GunModelKeepTypes = new HashSet<string>
        {
            "Animator", "Animation", "ParticleSystem", "ParticleSystemRenderer", "SpriteRenderer", "TrailRenderer", "LineRenderer"
        };

        private const int PartHead = 0, PartLHand = 1, PartRHand = 2, PartLGun = 3, PartRGun = 4, PartCount = 5;

        private class Sample
        {
            public long T;
            public readonly Vector3[] Pos = new Vector3[PartCount];
            public readonly Quaternion[] Rot = new Quaternion[PartCount];
            public readonly bool[] Has = new bool[PartCount];
            public bool LTrigger;
            public bool RTrigger;

            // v2.40, index 0 = left, 1 = right. Has* false when the sender sent null (v2.39 mod or server).
            public readonly float[] Pull = new float[2];
            public readonly bool[] HasPull = new bool[2];
            public readonly long[] Shots = new long[2];
            public readonly bool[] HasShots = new bool[2];

            // v2.42 (19.15): [point, thumbsUp, spin] and [thumb, index, middle, ring, pinky] curls.
            public readonly float[][] HandAnim = { new float[3], new float[3] };
            public readonly bool[] HasHandAnim = new bool[2];
            public readonly float[][] Fingers = { new float[5], new float[5] };
            public readonly bool[] HasFingers = new bool[2];

            // v2.53: the sender's song position in ticks when the pose was sampled in a song.
            public double SongTick;
            public bool HasSongTick;

            public bool Trigger(int hand) => hand == 0 ? LTrigger : RTrigger;
        }

        /// <summary>
        /// One remote hand copy's animation (v2.42): the normal hand with its own Animator (driven
        /// like KataHand.UpdateAnimStates), and the Knuckles glove whose finger bones are posed from
        /// the sender's curls when they have finger tracking. Only one of the two shows.
        /// </summary>
        private class HandRig
        {
            public GameObject Normal;
            public Animator Animator;
            /// <summary>-2 = not looked up yet (needs the Animator active), -1 = the controller has no such layer.</summary>
            public int PointLayer = -2, ThumbLayer = -2;
            /// <summary>The glove copy, or null when the template has none (or a bone is missing).</summary>
            public GameObject Glove;
            /// <summary>The glove's finger bones, in GloveBoneNames order.</summary>
            public Transform[] GloveBones;
            /// <summary>Eased 0..1: how far the glove is posed as "gun thrown".</summary>
            public float Thrown;
            public bool ThrownInit;
            /// <summary>For the debug dump: "anim", "glove" or "-".</summary>
            public string Mode = "-";
            public float LastSpin;
        }

        /// <summary>
        /// v2.49: the parts of a native gun model's template (Gun1 or a built-in), read from its
        /// GunModel before stripping, as sibling-index paths from the template root (Instantiate keeps
        /// the order, so they resolve on every avatar copy). Built once per template (MakeGunTemplate).
        /// </summary>
        private class GunParts
        {
            public string Name;
            /// <summary>Coloured with this gun's colour: gunMetalMeshes, gunGlowMeshes and tintedParticles' renderers.</summary>
            public readonly List<int[]> Own = new List<int[]>();
            /// <summary>Coloured with the other hand's colour: otherGunMetalMeshes, otherGunGlowMeshes.</summary>
            public readonly List<int[]> Other = new List<int[]>();
            public int[] Muzzle, Trigger, Form;
            /// <summary>
            /// The trigger's travel in its parent's units per unit of Gun.Update's -0.7: 1 on native
            /// models (exact copies); a custom model's parts hang under a frame at world scale 1 here,
            /// not under the gun's customModel, so the travel is scaled by that transform's scale (v2.50).
            /// </summary>
            public float TriggerScale = 1f;
            /// <summary>Transforms the gun's fire clip moves, with their sampled local poses.</summary>
            public readonly List<int[]> Fire = new List<int[]>();
            public readonly List<Vector3[]> FirePos = new List<Vector3[]>();
            public readonly List<Quaternion[]> FireRot = new List<Quaternion[]>();
            public float FireLength;
            public string FireNote = "-";
            /// <summary>For the dump: what the copy kept beyond meshes, and what Strip removed.</summary>
            public int Animators, Particles, Sprites, Trails, Lines;
            public string Removed = "";
            /// <summary>v2.50, custom guns: how MpCustomModels sorted the parts.</summary>
            public string Sorted = "";
        }

        /// <summary>v2.49: one remote gun copy's native model parts, resolved from its template's GunParts.</summary>
        private class GunRig
        {
            public GunParts Parts;
            public readonly List<Renderer> Own = new List<Renderer>();
            public readonly List<Renderer> Other = new List<Renderer>();
            public readonly List<Renderer> Muzzle = new List<Renderer>();
            /// <summary>v2.61: every renderer under the form indicator (FakeBloom children included).</summary>
            public readonly List<Renderer> Form = new List<Renderer>();
            /// <summary>v2.61: the colours last given by ApplyGunRigColors, re-applied each frame (ReapplySightColors).</summary>
            public Color OwnColor, MuzzleColor;
            public bool HasColor;
            public Transform Trigger;
            public Transform[] Fire;
            public Vector3[] FireRestPos;
            public Quaternion[] FireRestRot;
            /// <summary>Time.time of the last shot, or -1 while the fire animation is at rest.</summary>
            public float FireStart = -1f;
        }

        /// <summary>Extra keeps for Strip: objects never removed whole, and component types kept anywhere. Counts what it removes.</summary>
        private class StripRules
        {
            public readonly HashSet<IntPtr> KeepObjects = new HashSet<IntPtr>();
            public HashSet<string> KeepTypes;
            public readonly Dictionary<string, int> Removed = new Dictionary<string, int>();
        }

        /// <summary>A transform the fire clip moves, while sampling (on the local gun).</summary>
        private class FireSample
        {
            public Transform Source;
            public Vector3[] Pos;
            public Quaternion[] Rot;
        }

        // ── Knuckles glove poses (v2.42) ──
        // Captured in game 2026-11-06 from the right glove (vr_glove_model_audicahand), as each
        // bone's localRotation. The left glove has the same bones, names and local rotations (it is
        // mirrored above the skeleton), so one table serves both sides. The wrist and *_aux bones
        // are left as the template has them.

        private static readonly string[] GloveBoneNames =
        {
            "finger_thumb_0_r", "finger_thumb_1_r", "finger_thumb_2_r",
            "finger_index_meta_r", "finger_index_0_r", "finger_index_1_r", "finger_index_2_r",
            "finger_middle_meta_r", "finger_middle_0_r", "finger_middle_1_r", "finger_middle_2_r",
            "finger_ring_meta_r", "finger_ring_0_r", "finger_ring_1_r", "finger_ring_2_r",
            "finger_pinky_meta_r", "finger_pinky_0_r", "finger_pinky_1_r", "finger_pinky_2_r"
        };

        /// <summary>Which finger each GloveBoneNames entry belongs to: 0 thumb, 1 index, 2 middle, 3 ring, 4 pinky.</summary>
        private static readonly int[] GloveBoneFinger = { 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4 };

        private const int FingerThumb = 0, FingerIndex = 1, FingerMiddle = 2;

        // The captured poses. Open and Closed are with the gun in hand (the poser keeps the hand
        // from closing further, grip and trigger change nothing); ClosedNoGun is the same hand with
        // the gun thrown, and Fist is that plus grip and trigger. Spin: the index while the gun spins.
        private static readonly Quaternion[] GloveOpen =
        {
            new Quaternion(-0.1260f, -0.7676f, 0.4510f, 0.4375f), new Quaternion(0.1281f, 0.0306f, -0.3870f, 0.9126f), new Quaternion(0.1304f, 0.0017f, -0.1398f, 0.9816f),
            new Quaternion(-0.6435f, -0.4230f, -0.4792f, 0.4212f), new Quaternion(0.0318f, 0.0403f, -0.0939f, 0.9943f), new Quaternion(0.0191f, 0.0021f, -0.0208f, 0.9996f), new Quaternion(0.0005f, 0.0105f, -0.0504f, 0.9987f),
            new Quaternion(-0.5458f, -0.4626f, -0.4436f, 0.5397f), new Quaternion(-0.1482f, 0.0178f, -0.1371f, 0.9792f), new Quaternion(0.0128f, 0.0065f, -0.1549f, 0.9878f), new Quaternion(-0.0040f, 0.0133f, -0.1386f, 0.9903f),
            new Quaternion(-0.5165f, -0.4307f, -0.4979f, 0.5476f), new Quaternion(-0.0886f, 0.0162f, -0.1998f, 0.9757f), new Quaternion(-0.0051f, -0.0031f, -0.1519f, 0.9884f), new Quaternion(-0.0027f, 0.0034f, -0.1827f, 0.9832f),
            new Quaternion(-0.5059f, -0.3514f, -0.6123f, 0.4956f), new Quaternion(-0.0599f, 0.0160f, -0.1332f, 0.9891f), new Quaternion(-0.0026f, 0.0180f, -0.2469f, 0.9689f), new Quaternion(0.0129f, 0.0582f, -0.1670f, 0.9842f)
        };
        private static readonly Quaternion[] GloveClosed =
        {
            new Quaternion(-0.1260f, -0.7676f, 0.4510f, 0.4375f), new Quaternion(0.1281f, 0.0306f, -0.3870f, 0.9126f), new Quaternion(0.1304f, 0.0017f, -0.1398f, 0.9816f),
            new Quaternion(-0.6327f, -0.4357f, -0.4933f, 0.4080f), new Quaternion(-0.0050f, 0.0722f, -0.2445f, 0.9669f), new Quaternion(0.0174f, -0.0014f, -0.4548f, 0.8904f), new Quaternion(-0.0039f, 0.0110f, -0.4160f, 0.9093f),
            new Quaternion(-0.5351f, -0.4779f, -0.4527f, 0.5295f), new Quaternion(-0.1484f, -0.0108f, -0.3338f, 0.9308f), new Quaternion(-0.0215f, 0.0310f, -0.6389f, 0.7684f), new Quaternion(-0.0175f, 0.0397f, -0.4343f, 0.8997f),
            new Quaternion(-0.5042f, -0.4498f, -0.5086f, 0.5337f), new Quaternion(-0.0390f, -0.0923f, -0.3550f, 0.9295f), new Quaternion(-0.0290f, -0.0273f, -0.6369f, 0.7699f), new Quaternion(-0.0104f, -0.0056f, -0.5093f, 0.8605f),
            new Quaternion(-0.5087f, -0.3493f, -0.6019f, 0.5069f), new Quaternion(-0.0234f, -0.0653f, -0.2708f, 0.9601f), new Quaternion(-0.0109f, 0.0812f, -0.6170f, 0.7827f), new Quaternion(0.0083f, 0.0888f, -0.3461f, 0.9340f)
        };
        private static readonly Quaternion[] GloveClosedNoGun =
        {
            new Quaternion(-0.5258f, -0.5776f, 0.2081f, 0.5888f), new Quaternion(-0.0166f, 0.1175f, -0.3664f, 0.9229f), new Quaternion(0.0004f, -0.0013f, -0.3677f, 0.9299f),
            new Quaternion(-0.6344f, -0.4326f, -0.4905f, 0.4121f), new Quaternion(-0.0172f, 0.0685f, -0.3229f, 0.9438f), new Quaternion(0.0313f, -0.0081f, -0.5102f, 0.8595f), new Quaternion(0.0029f, 0.0139f, -0.5039f, 0.8636f),
            new Quaternion(-0.5341f, -0.4747f, -0.4472f, 0.5379f), new Quaternion(-0.1156f, 0.0239f, -0.3354f, 0.9346f), new Quaternion(0.0084f, -0.0047f, -0.5591f, 0.8291f), new Quaternion(0.0054f, 0.0091f, -0.5489f, 0.8358f),
            new Quaternion(-0.4896f, -0.4640f, -0.5206f, 0.5234f), new Quaternion(-0.0556f, -0.0116f, -0.6475f, 0.7600f), new Quaternion(0.0016f, -0.0020f, -0.7474f, 0.6643f), new Quaternion(-0.0028f, 0.0032f, -0.7790f, 0.6270f),
            new Quaternion(-0.4798f, -0.3799f, -0.6302f, 0.4778f), new Quaternion(0.0343f, -0.0034f, -0.5611f, 0.8270f), new Quaternion(-0.0067f, 0.0093f, -0.7119f, 0.7022f), new Quaternion(0.0080f, -0.0099f, -0.7360f, 0.6769f)
        };
        private static readonly Quaternion[] GloveFist =
        {
            new Quaternion(-0.5335f, -0.5522f, 0.1825f, 0.6141f), new Quaternion(-0.0295f, 0.1182f, -0.3588f, 0.9254f), new Quaternion(0.0003f, -0.0014f, -0.3069f, 0.9517f),
            new Quaternion(-0.6173f, -0.4492f, -0.5109f, 0.3952f), new Quaternion(-0.0395f, 0.1127f, -0.7120f, 0.6920f), new Quaternion(0.0035f, -0.0036f, -0.8267f, 0.5627f), new Quaternion(-0.0007f, 0.0009f, -0.6666f, 0.7454f),
            new Quaternion(-0.5142f, -0.4837f, -0.4783f, 0.5223f), new Quaternion(-0.0945f, -0.0574f, -0.7431f, 0.6599f), new Quaternion(-0.0023f, 0.0029f, -0.7519f, 0.6593f), new Quaternion(0.0026f, -0.0032f, -0.7530f, 0.6580f),
            new Quaternion(-0.4787f, -0.4752f, -0.5326f, 0.5112f), new Quaternion(-0.0828f, 0.0053f, -0.7343f, 0.6737f), new Quaternion(0.0016f, -0.0020f, -0.7474f, 0.6643f), new Quaternion(-0.0028f, 0.0032f, -0.7790f, 0.6270f),
            new Quaternion(-0.4542f, -0.4133f, -0.6302f, 0.4751f), new Quaternion(-0.0429f, 0.0326f, -0.7335f, 0.6776f), new Quaternion(-0.0067f, 0.0093f, -0.7119f, 0.7022f), new Quaternion(0.0088f, -0.0092f, -0.7903f, 0.6126f)
        };
        private static readonly Quaternion[] GloveSpin =
        {
            new Quaternion(-0.4643f, -0.6642f, 0.2331f, 0.5375f), new Quaternion(0.0075f, 0.1213f, -0.3924f, 0.9117f), new Quaternion(0.0003f, -0.0014f, -0.3282f, 0.9446f),
            new Quaternion(-0.6314f, -0.4380f, -0.4953f, 0.4051f), new Quaternion(0.0034f, 0.0746f, -0.1870f, 0.9795f), new Quaternion(0.0077f, 0.0034f, -0.4133f, 0.9106f), new Quaternion(-0.0087f, 0.0089f, -0.3497f, 0.9368f),
            new Quaternion(-0.5342f, -0.4747f, -0.4472f, 0.5380f), new Quaternion(-0.1186f, 0.0309f, -0.3313f, 0.9355f), new Quaternion(0.0083f, -0.0066f, -0.5587f, 0.8293f), new Quaternion(0.0051f, 0.0118f, -0.5322f, 0.8465f),
            new Quaternion(-0.4896f, -0.4640f, -0.5206f, 0.5234f), new Quaternion(-0.0556f, -0.0116f, -0.6475f, 0.7600f), new Quaternion(0.0016f, -0.0020f, -0.7474f, 0.6643f), new Quaternion(-0.0028f, 0.0032f, -0.7790f, 0.6270f),
            new Quaternion(-0.4798f, -0.3799f, -0.6302f, 0.4778f), new Quaternion(0.0343f, -0.0034f, -0.5611f, 0.8270f), new Quaternion(-0.0067f, 0.0093f, -0.7119f, 0.7022f), new Quaternion(0.0080f, -0.0099f, -0.7360f, 0.6769f)
        };

        // The curls each pose was captured at, per finger [thumb, index, middle, ring, pinky].
        // Fist is taken as fully curled (1).
        private static readonly float[] GloveOpenCurls = { 0.15f, 0.04f, 0.10f, 0.12f, 0.16f };
        private static readonly float[] GloveClosedCurls = { 0.11f, 0.58f, 0.59f, 1.00f, 0.74f };
        private static readonly float[] GloveNoGunCurls = { 0.80f, 0.58f, 0.60f, 1.00f, 1.00f };

        /// <summary>
        /// One remote hand's shot effects, built like the game builds a gun's own (Gun.SetUp,
        /// Gun.CreateMuzzleFlash) from the local gun of the same hand. The beams and muzzle flash
        /// live where the game keeps its own (under KataConfig and its instantiateParent), not
        /// under the avatar, so they are destroyed with the avatar by hand (DestroyShotFx).
        /// </summary>
        private class ShotFx
        {
            /// <summary>The local same-hand gun's successBeamPrefab: scale and speed are copied from it on every shot, as Gun.Fire does.</summary>
            public GunBeam Prefab;
            public GunBeam[] Beams;
            public int Cycle;
            /// <summary>The local same-hand gun's missBeamPrefab and its pool: the rebound beams (Gun.Fire takes them from mMissBeams). Null when the gun has none.</summary>
            public GunBeam MissPrefab;
            public GunBeam[] MissBeams;
            public int MissCycle;
            public MuzzleFlash Muzzle;
            /// <summary>This player's beam texture: a copy of the native one, repainted in their gun colour.</summary>
            public RenderTexture Texture;
            public string TextureColorKey;
            /// <summary>The beam quads' material copies, one per prefab material, each using Texture.</summary>
            public readonly Dictionary<IntPtr, Material> Materials = new Dictionary<IntPtr, Material>();
        }

        /// <summary>Per hand of a remote player: what the shot detection has seen so far.</summary>
        private class ShotState
        {
            /// <summary>The last count read. Only meaningful while HasBaseline.</summary>
            public long Baseline;
            public bool HasBaseline;
            /// <summary>Trigger fallback (no counts): the last trigger value read.</summary>
            public bool LastTrigger;
            public bool HasLastTrigger;
            /// <summary>Shots fired for this hand since the avatar was created (debug dump).</summary>
            public long Fired;

            public void Reset()
            {
                HasBaseline = false;
                HasLastTrigger = false;
            }
        }

        /// <summary>One of a remote avatar's head, body or hand renderers, with its material's own colour.</summary>
        private class HeadshotRenderer
        {
            public Renderer Renderer;
            public Color Base;
        }

        /// <summary>
        /// One disc copy's fade: its renderers with the scene's shared materials they normally use,
        /// its own ghost material, and its collider (off while faded).
        /// </summary>
        private class DiscFade
        {
            /// <summary>The copy this state was built for (rebuilt when the disc is replaced).</summary>
            public Transform Disc;
            public MeshRenderer[] Renderers;
            /// <summary>Per renderer, its sharedMaterials as copied (the scene's own), ready to assign back.</summary>
            public Il2CppReferenceArray<Material>[] Originals;
            /// <summary>Per renderer, the same length with every slot the ghost.</summary>
            public Il2CppReferenceArray<Material>[] GhostSets;
            public Collider[] Colliders;
            /// <summary>This disc's own, destroyed with the state.</summary>
            public Material Ghost;
            /// <summary>The renderers use the ghost and the colliders are off.</summary>
            public bool Swapped;
            /// <summary>0 = normal, 1 = fully faded.</summary>
            public float Amount;
            /// <summary>Time.unscaledTime until which it stays faded.</summary>
            public float BlockedUntil = -1f;
            /// <summary>The last check found a button behind it (debug dump).</summary>
            public bool Blocking;
        }

        /// <summary>
        /// One disc copy's dimming: a dark overlay per renderer and the material they share (this
        /// disc's own, so each player fades on their own).
        /// </summary>
        private class DiscShade
        {
            /// <summary>The copy this state was built for (rebuilt when the disc is replaced).</summary>
            public Transform Disc;
            public MeshRenderer[] Overlays;
            /// <summary>This disc's own, destroyed with the state.</summary>
            public Material Material;
            /// <summary>0 = lit, 1 = fully dark.</summary>
            public float Amount;
            /// <summary>The overlays are switched on.</summary>
            public bool Shown;
            /// <summary>The last frame wanted it dark (debug dump).</summary>
            public bool Dark;
        }

        /// <summary>A menu button and the collider whose centre the blocking test aims at.</summary>
        private struct MenuButton
        {
            public GunButton Button;
            public Collider Collider;
        }

        private class Remote
        {
            public string UserId;
            public readonly List<Sample> Samples = new List<Sample>();
            /// <summary>In the latest poses message.</summary>
            public bool Present;
            /// <summary>v2.53: listed with inSong (this client is watching them while they play): drawn for the spectator window only.</summary>
            public bool InSong;
            /// <summary>v2.53: the current avatar already got the song look (ApplySongLook).</summary>
            public bool SongLook;
            /// <summary>
            /// The head's and body's renderers the song look turned off (the ones that were on), so the
            /// diorama can show them again (SetSongHeadBodyShown). Emptied when the root is destroyed.
            /// </summary>
            public readonly List<Renderer> SongHiddenRenderers = new List<Renderer>();

            // Built lazily, once templates exist.
            public GameObject Root;
            public Transform Head, Body, LHand, RHand, LGun, RGun;
            /// <summary>Firepoint markers on the gun copies (FirepointName), where shots leave from.</summary>
            public Transform LFire, RFire;
            /// <summary>Beams, muzzle flash and beam texture per hand (0 = left, 1 = right), made on the first shot.</summary>
            public readonly ShotFx[] Fx = new ShotFx[2];
            /// <summary>Platform copy, or null when the environment has none.</summary>
            public Transform Disc;
            /// <summary>Its fade state, built on the first check (null while the setting is off).</summary>
            public DiscFade Fade;
            /// <summary>Its dimming, built once the disc is shown with the setting on.</summary>
            public DiscShade Shade;
            public readonly List<Material> TintLeft = new List<Material>();
            public readonly List<Material> TintRight = new List<Material>();
            public readonly List<Material> OwnedMaterials = new List<Material>();
            public string AppliedColorKey;
            /// <summary>Faces the headset; on layer 20, or 0 when it is the only label.</summary>
            public TextMeshPro NameHeadset;
            /// <summary>Faces SpectatorCam, layer 15; only shown in its third-person modes.</summary>
            public TextMeshPro NameSpectator;
            public string AppliedName;
            /// <summary>Whether the name labels have the game's font (false: retried in UpdateNames).</summary>
            public bool NameFontApplied;

            // TorsoTrack state, in the sender's space.
            public bool BodyInit;
            public Vector3 BodyPos;
            public Quaternion BodyRot = Quaternion.identity;

            // v2.40 shots: the newest sample time already read, and each hand's state (0 = left, 1 = right).
            public long ShotsReadUpTo;
            public readonly ShotState[] Shot = { new ShotState(), new ShotState() };
            /// <summary>Interpolated trigger pull per hand, 0..1 (for the finger animation).</summary>
            public readonly float[] Pull = new float[2];

            // v2.42 hand animation (0 = left, 1 = right).
            public readonly HandRig[] Hands = new HandRig[2];
            // v2.49: the native gun model parts per hand (null for custom guns): colours, trigger and
            // the fire animation replayed on each shot.
            public readonly GunRig[] Guns = new GunRig[2];

            // v2.41 headshots: Time.time the effect started (-1 = none), the renderers it colours
            // (collected on the first one), and when this player last reported hitting this one.
            public float HeadshotStart = -1f;
            public List<HeadshotRenderer> HeadshotRenderers;
            public float LastHeadshotSent = -100f;
            /// <summary>v2.45: when this player last reported hitting each of this player's thrown guns (0 = left, 1 = right).</summary>
            public readonly float[] LastGunHitSent = { -100f, -100f };
            /// <summary>v2.51: each gun copy's pose at the end of last frame (LateTick), for the swept hit test.</summary>
            public readonly Vector3[] LastGunPos = new Vector3[2];
            public readonly Quaternion[] LastGunRot = { Quaternion.identity, Quaternion.identity };
            public readonly bool[] HasLastGun = new bool[2];

            // v2.44 cosmetics: the model key each slot should show (MpCosmetics.Slot* order) and the
            // one the current avatar was built with. A difference rebuilds the avatar.
            public readonly string[] WantedKeys = new string[MpCosmetics.SlotCount];
            public readonly string[] BuiltKeys = new string[MpCosmetics.SlotCount];

            /// <summary>Forgets what was read, so the next sample only sets a new baseline.</summary>
            public void ResetShots()
            {
                ShotsReadUpTo = 0;
                Shot[0].Reset();
                Shot[1].Reset();
            }

            // Spectator smoothing (2026-11-23), in-song only: arrival times (server ms) and needs (ms).
            public readonly List<long> NeedAt = new List<long>();
            public readonly List<long> Need = new List<long>();
            /// <summary>The delay in use (ms behind server time), -1 = not started.</summary>
            public double SongDelayMs = -1;
            public double SongDelayTargetMs = SongDelayStartMs;
            public long SongDelayStartedAt;
            // What was shown last frame (root space), and the fading gap after running out of samples.
            public bool WasPastNewest;
            public readonly Vector3[] ShownPos = new Vector3[PartCount];
            public readonly Quaternion[] ShownRot = new Quaternion[PartCount];
            public readonly bool[] ShownHas = new bool[PartCount];
            public readonly Vector3[] ErrPos = new Vector3[PartCount];
            public readonly Quaternion[] ErrRot = new Quaternion[PartCount];
            public readonly bool[] HasErr = new bool[PartCount];
            // For the debug dump.
            public int ExtrapolatedFrames, HeldFrames, SnapBacks;

            /// <summary>Starts the adaptive delay and the pose smoothing over (new samples don't carry over a gap).</summary>
            public void ResetSmoothing()
            {
                NeedAt.Clear();
                Need.Clear();
                SongDelayMs = -1;
                SongDelayTargetMs = SongDelayStartMs;
                WasPastNewest = false;
                for (int p = 0; p < PartCount; p++)
                {
                    ShownHas[p] = false;
                    HasErr[p] = false;
                }
            }
        }

        private static readonly Dictionary<string, Remote> remotes = new Dictionary<string, Remote>();

        private static bool subscribed;
        private static bool wasInSong;
        private static long nextPoseAtMs;
        private static float nextGunColorPoll;

        // This player's shots per hand (0 = left, 1 = right), counted by the Gun.UpdateTrigger
        // postfix below and reset on every welcome (v2.40: "since the connection opened").
        private static readonly long[] localShots = new long[2];

        // Local rig (for sending, and as the template source).
        private static Transform localHead;
        private static KataHand localKataL, localKataR;
        private static Gun localGunL, localGunR;
        private static Transform localGunPoseL, localGunPoseR; // tricks/mesh, kept while thrown
        private static float nextRigLookup;
        private static bool loggedRigMissing;

        // Templates, under an inactive holder that survives scene loads.
        private static GameObject templateHolder;
        private static GameObject tplHead, tplBody, tplHandL, tplHandR, tplGunL, tplGunR;
        private static bool templatesReady;
        private static bool gunCollidersL, gunCollidersR; // the gun templates got their colliders
        private static int headColliders, bodyColliders;  // colliders AddMeshColliders gave head and body
        private static float nextTemplateTry;

        // Disc template, under its own inactive holder so it can be rebuilt on its own when the
        // environment changes. discSource is the scene object it was copied from.
        private static GameObject discHolder;
        private static GameObject tplDisc;
        private static IntPtr discSource = IntPtr.Zero;
        private static bool discCollider; // the disc template got a collider
        private static float nextDiscCheck;

        private static GameObject avatarHolder;

        // Fading discs: the menu buttons found, this check's target points, and the ghost shader.
        private static readonly List<MenuButton> menuButtons = new List<MenuButton>();
        private static readonly List<Vector3> buttonPoints = new List<Vector3>();
        private static float nextButtonRefresh;
        private static float nextBlockCheck;
        private static Shader ghostShader;
        private static bool ghostShaderMissing;

        // Dimming unready platforms: the overlay shader.
        private static Shader shadeShader;
        private static bool shadeShaderMissing;
        private static bool loggedButtonRefreshError;

        // Spectator camera, for the name labels.
        private static Camera spectatorCam;
        private static float nextSpectatorCheck;
        private static bool splitNames; // two labels per player (spectator in third person)

        // Interpolation output, reused every frame.
        private static readonly Vector3[] curPos = new Vector3[PartCount];
        private static readonly Quaternion[] curRot = new Quaternion[PartCount];
        private static readonly bool[] curHas = new bool[PartCount];
        private static readonly float[] curPull = new float[2];
        private static readonly float[][] curHandAnim = { new float[3], new float[3] };
        private static readonly float[][] curFingers = { new float[5], new float[5] };
        private static readonly bool[] curHasFingers = new bool[2];

        // v2.42: whether each hand template got its Knuckles glove, and how many of its finger bones were found.
        private static readonly bool[] gloveTemplate = new bool[2];
        private static readonly int[] gloveBonesFound = new int[2];
        // Reused per finger while posing a glove.
        private static readonly float[] gloveHeld = new float[5], gloveSeg1 = new float[5], gloveSeg2 = new float[5];
        // v2.49: each native gun model template's parts, by the template root's pointer, and the
        // property block that colours them.
        private static readonly Dictionary<IntPtr, GunParts> gunParts = new Dictionary<IntPtr, GunParts>();
        private static MaterialPropertyBlock gunBlock;
        // Knuckles: this player's own eased "spin" per hand, since the game doesn't compute one there.
        private static readonly float[] localSpin = new float[2];
        // The hand Animator's parameter and layer names, read once from KataHand's statics.
        private static string animFlex, animPinch, animPointLayer, animThumbLayer;

        // Headshots (v2.41).
        private static PostprocController postprocController;
        private static MaterialPropertyBlock headshotBlock;
        private static int headshotsSent, headshotsReceived;

        // Rebounds and thrown guns hit by remote shots.
        private static int ricochetsShown, thrownGunHits;
        // This player's own shots on the others (v2.45): queued per hand by the UpdateTrigger postfix, read in LateTick.
        private static readonly int[] pendingShotFrame = { -1, -1 };
        private static int localRebounds, localBeamsNotFound, gunHitsSent, gunHitsReceived;
        private static System.Reflection.MethodInfo particleCreateAndPlay;
        private static bool particleCallFailed, ricochetSoundFailed;
        private static int selfHeadshotsSent;
        private static int songPoseFrames; // v2.53: frames spent sending poses in a song while watched (debug dump)
        private static float lastSelfHeadshotSent = -100f;
        // Thrown-gun headshots (v2.48), per hand: the gun's solid box (found while in hand, kept while
        // thrown), last frame's box centre while thrown, and when that gun last headshot someone.
        private static readonly BoxCollider[] thrownHeadBox = new BoxCollider[2];
        private static readonly Vector3[] thrownHeadLastCenter = new Vector3[2];
        private static readonly bool[] thrownHeadHasLast = new bool[2];
        private static readonly float[] lastThrownHeadshot = { -100f, -100f };
        private static int thrownHeadshotsSent;
        private static int returningHeadshotsSent; // v2.67: of thrownHeadshotsSent, those while the gun was flying back
        private static bool thrownHeadshotFailed;

        // v2.51 thrown-gun hits. Own gun poses per hand (the tricks/mesh pose, stamped with the same
        // server time as the pose sent), oldest first, for judging other players' shots as they saw them.
        private struct OwnGunPose
        {
            public long T;
            public Vector3 Pos;
            public Quaternion Rot;
            public bool Thrown;
        }
        private static readonly List<OwnGunPose>[] ownGunHistory = { new List<OwnGunPose>(), new List<OwnGunPose>() };
        private static long lastHistoryRecordMs;
        private static int rewoundHits, grazeHits, sweptHits, liveFallbackTests;

        /// <summary>
        /// v2.51 solo test (set from UnityExplorer, off by default, never saved): each of this player's
        /// shots while one of their own guns is thrown is judged again RenderDelayMs + 2 x
        /// SoloFakeLatencyMs later, as another player's shot would be on this screen: once the old way
        /// (thin ray on the live gun) and once the new way (rewound, fattened). Both results are logged.
        /// Works offline too. SoloGunHitPush also pushes the gun on a new-way hit (off by default: the
        /// native shot already pushed it, so the second push would be on top of it).
        /// </summary>
        public static bool SoloGunHitTest = false;
        public static long SoloFakeLatencyMs = 50;
        public static bool SoloGunHitPush = false;
        private struct SoloShot
        {
            public Vector3 Position;
            public Vector3 Forward;
            public long ShotT;      // as if it were the shooter's pose sample time (so the rewind lands on the fire time)
            public long DueLocalMs; // when it would be drawn on this screen
        }
        private static readonly List<SoloShot> soloShots = new List<SoloShot>();
        private static readonly int[] pendingSoloFrame = { -1, -1 };
        private static int soloTested, soloOldHits, soloNewHits, soloNewExact;

        // Cosmetics (v2.44): templates per slot and model key (under templateHolder), and the custom
        // models waiting to be loaded (one per frame).
        private class SlotTemplate
        {
            public GameObject Template;
            /// <summary>Custom only: the meshes, materials and textures made for it, destroyed with it.</summary>
            public List<UnityEngine.Object> Owned;
            public string PackageId;
            public float LastUsed;
        }

        private class PendingLoad
        {
            public int Slot;
            public string FullKey;
            public string PackageId;
            public string Name;
            public MpModelConfig Config;
        }

        private static readonly Dictionary<string, SlotTemplate> slotTemplates = new Dictionary<string, SlotTemplate>();
        private static readonly HashSet<string> failedTemplates = new HashSet<string>();
        private static readonly List<PendingLoad> pendingLoads = new List<PendingLoad>();
        private static readonly HashSet<string> pendingKeys = new HashSet<string>();
        private static float nextTemplateSweep;
        private static int customLoads, customLoadFailures;

        // ── Per frame ──

        /// <summary>Once per frame from ExScoring.OnUpdate, after MpSession.Tick.</summary>
        public static void Tick()
        {
            if (!subscribed)
            {
                subscribed = true;
                MpSession.OnPoses += HandlePoses;
                // A new connection counts shots from 0 (19.13.4); receivers re-baseline on the drop.
                MpSession.OnConnected += _ =>
                {
                    localShots[0] = 0;
                    localShots[1] = 0;
                };
                // A new rate starts its schedule now rather than waiting out the old interval.
                MpSession.OnPoseRateChanged += _ => nextPoseAtMs = 0;
                MpSession.OnHeadshot += HandleHeadshot;
                MpSession.OnGunHit += HandleGunHit;
            }

            // v2.44: finished downloads, packaging and uploads report back here, even outside a lobby.
            MpAssets.Tick();

            if (!MpSession.InLobby)
            {
                wasInSong = false;
                // A replay (Replays.cs) is watched offline too: only its player is kept and drawn.
                if (Replays.Active && !InSong())
                {
                    TickReplayOnly("not in a lobby");
                    return;
                }
                if (remotes.Count > 0) DestroyAll("not in a lobby");
                return;
            }

            if (InSong())
            {
                if (!wasInSong)
                {
                    wasInSong = true;
                    HideAndClearAll();
                }
                SendSongPoseIfWatched(); // v2.53
                return;
            }
            wasInSong = false;

            if (!MpSession.PresenceEnabled)
            {
                // Reconnected to a server without the feature, or still handshaking.
                if (Replays.Active)
                {
                    TickReplayOnly("presence off on this connection");
                    return;
                }
                if (remotes.Count > 0) DestroyAll("presence off on this connection");
                return;
            }

            MpCosmetics.Tick(InSongScene());
            RemoveRemotesNotInLobby();
            ProcessPendingLoad();
            SweepTemplates();
            CheckDisc();
            UpdateLocalSpin();
            SendPoseIfDue();
            // Not on the end screen either: another mod's temporary in-song colours must never go out.
            if (!InSongScene()) PollGunColors();
            Render();
        }

        /// <summary>In a song, except on a match's end screen (presence resumes there).</summary>
        private static bool InSong()
        {
            return InSongScene() && !MpGameplay.OnResultsScreen;
        }

        /// <summary>Anywhere from launching a song until leaving it, end screen included.</summary>
        private static bool InSongScene()
        {
            MenuState.State state = ExScoring.menuState;
            return state == MenuState.State.Launching || state == MenuState.State.Launched;
        }

        // ── Sending ──

        /// <summary>
        /// One pose every 1000 / PoseRateHz ms. The next send time steps by exactly one interval, so
        /// the average rate is right even though sends can only happen on frames (at 30 Hz and
        /// 90 fps a plain "time since last send" check drifts down to ~22/s). After a stall it
        /// restarts from now instead of catching up in a burst, so the server's 1.5x limit is never
        /// approached.
        /// </summary>
        private static void SendPoseIfDue()
        {
            long now = MpSession.LocalNowMs;
            if (now < nextPoseAtMs) return;
            if (!MpSession.IsConnected) return;
            if (!FindLocalRig()) return;

            long interval = Math.Max(1, (long)Math.Round(1000.0 / Math.Max(1, MpSession.PoseRateHz)));
            nextPoseAtMs = nextPoseAtMs <= 0 || now - nextPoseAtMs >= interval ? now + interval : nextPoseAtMs + interval;

            long t = MpSession.ServerNowMs;
            RecordOwnGunPoses(t); // v2.51: exactly what the others will interpolate, for rewinding their shots

            MpSession.SendPose(BuildPose(t));
        }

        /// <summary>This player's pose message for time t, from the local rig (FindLocalRig must have succeeded).</summary>
        private static JObject BuildPose(long t)
        {
            JObject pose = new JObject
            {
                ["t"] = t,
                ["head"] = PartJson(localHead),
                ["lHand"] = PartJson(localKataL != null ? localKataL.transform : null),
                ["rHand"] = PartJson(localKataR != null ? localKataR.transform : null),
                ["lGun"] = PartJson(GunPoseTransform(localGunL, ref localGunPoseL)),
                ["rGun"] = PartJson(GunPoseTransform(localGunR, ref localGunPoseR)),
                ["lTrigger"] = TriggerDown(localGunL),
                ["rTrigger"] = TriggerDown(localGunR),
                ["lPull"] = PullJson(localGunL),
                ["rPull"] = PullJson(localGunR),
                ["lShots"] = localShots[0],
                ["rShots"] = localShots[1]
            };

            // v2.42 (19.15.3): hand animation, and finger curls with finger tracking.
            bool knuckles = UsingKnuckles();
            pose["lHandAnim"] = HandAnimJson(localKataL, 0, knuckles);
            pose["rHandAnim"] = HandAnimJson(localKataR, 1, knuckles);
            pose["lFingers"] = FingersJson(localKataL, knuckles);
            pose["rFingers"] = FingersJson(localKataR, knuckles);
            if (InSong()) pose["songTick"] = SongTickJson(); // v2.53
            return pose;
        }

        // ── Hooks for Replays (record and watch, no server needed) ──

        /// <summary>In a song, end screen excluded: when a recording runs.</summary>
        internal static bool InSongForRecording => InSong();

        /// <summary>The pose this player would send right now, stamped t, or null without a rig. Nothing is sent.</summary>
        internal static JObject BuildRecordingPose(long t)
        {
            return FindLocalRig() ? BuildPose(t) : null;
        }

        /// <summary>Takes one pose entry of the replay player as if the server had listed it. Outside songs, in a lobby or not.</summary>
        internal static void InjectReplayPose(MpPoseEntry entry)
        {
            if (entry == null || entry.userId == null || InSong()) return;
            AcceptEntry(entry);
        }

        /// <summary>Removes the replay player, with their avatar.</summary>
        internal static void RemoveReplayPlayer(string userId)
        {
            if (userId == null || !remotes.TryGetValue(userId, out Remote remote)) return;
            DestroyAvatar(remote);
            remotes.Remove(userId);
            Log($"{userId} removed (replay)");
        }

        /// <summary>The replay player (Replays.cs), who is in no lobby list and no poses message.</summary>
        private static bool IsReplayPlayer(Remote remote)
        {
            return Replays.Active && remote.UserId == Replays.UserId;
        }

        /// <summary>
        /// Outside a lobby (or without presence) while a replay is watched: every other player is
        /// removed, and the replay player is drawn as in a lobby.
        /// </summary>
        private static void TickReplayOnly(string reason)
        {
            List<string> gone = null;
            foreach (Remote remote in remotes.Values)
            {
                if (IsReplayPlayer(remote)) continue;
                (gone ?? (gone = new List<string>())).Add(remote.UserId);
            }
            if (gone != null)
            {
                foreach (string userId in gone)
                {
                    DestroyAvatar(remotes[userId]);
                    remotes.Remove(userId);
                }
                Log($"{gone.Count} avatar(s) removed ({reason}), the replay kept");
            }
            CheckDisc();
            Render();
        }

        /// <summary>
        /// v2.53: in a song, this player's pose still goes out while someone is watching them (the
        /// server's watchers message) and Allow Spectators is on. The server relays it to the
        /// watchers only, and drops it when nobody is watching. Never in practice mode (its song
        /// speed can differ from 1, which watchers can't follow).
        /// </summary>
        private static void SendSongPoseIfWatched()
        {
            if (!Config.AllowSpectators || Replays.InPracticeMode) return;
            if (!MpSession.PresenceEnabled || !MpSession.SpectateEnabled || MpSession.WatcherCount <= 0) return;
            UpdateLocalSpin();
            SendPoseIfDue();
            SpectatorSong.SendInfoIfDue(); // what is being played, for the watchers' audio and chart
            SpectatorEvents.FlushIfDue();  // hits, misses and sustains, for the watchers' targets
            songPoseFrames++;
        }

        // ── For SpectatorTargets (the watched player's colours) ──

        /// <summary>
        /// A player's gun colours as the lobby has them (the defaults without any). The replay
        /// player has the colours saved in the recording.
        /// </summary>
        internal static void GetGunColors(string userId, out Color left, out Color right)
        {
            left = DefaultLeftColor;
            right = DefaultRightColor;
            try
            {
                if (userId == Replays.UserId)
                {
                    Replays.TryGetGunColors(out left, out right);
                    return;
                }

                MpLobbyState lobby = MpSession.Lobby;
                MpPlayerState player = lobby != null && userId != null ? lobby.FindPlayer(userId) : null;
                if (player != null && player.gunColors != null)
                {
                    left = ToColor(player.gunColors.left, DefaultLeftColor);
                    right = ToColor(player.gunColors.right, DefaultRightColor);
                }
            }
            catch
            {
                // keep the defaults
            }
        }

        /// <summary>
        /// Where a drawn remote player's gun fires from (hand 0 = left, 1 = right), in world space.
        /// False while their avatar or that gun isn't shown. For the spectator window's sustain beam.
        /// </summary>
        internal static bool TryGetRemoteFirepoint(string userId, int hand, out Vector3 position, out Vector3 forward)
        {
            position = Vector3.zero;
            forward = Vector3.forward;
            if (userId == null || !remotes.TryGetValue(userId, out Remote remote)) return false;
            if (remote.Root == null || !remote.Root.activeSelf) return false;
            Transform gunPart = hand == 0 ? remote.LGun : remote.RGun;
            if (gunPart == null || !gunPart.gameObject.activeSelf) return false;
            Transform firepoint = hand == 0 ? remote.LFire : remote.RFire;
            if (firepoint == null) firepoint = gunPart;
            position = firepoint.position;
            forward = firepoint.forward;
            return true;
        }

        private static bool chainShotFailed;

        /// <summary>
        /// A watched in-song player's chain node shot (hand 0 = left, 1 = right), for the spectator
        /// window. Natively a chain node isn't a press (Target.Update calls Gun.Fire with
        /// useChainBeam), so it never raises the shot count and PlayShot never sees it. Gun.Fire's
        /// chain branch draws no GunBeam (SpectatorTargets draws the ChainBeam), but still plays
        /// the muzzle flash and the gun's fire animation: those two, on SongOnlyLayer.
        /// </summary>
        internal static void PlaySpectatorChainShot(string userId, int hand)
        {
            if (chainShotFailed) return;
            try
            {
                if (userId == null || !remotes.TryGetValue(userId, out Remote remote) || !remote.InSong) return;
                if (remote.Root == null || !remote.Root.activeSelf) return;
                Transform gunPart = hand == 0 ? remote.LGun : remote.RGun;
                if (gunPart == null || !gunPart.gameObject.activeSelf) return;
                Transform firepoint = hand == 0 ? remote.LFire : remote.RFire;
                if (firepoint == null) firepoint = gunPart;

                Gun local = hand == 0 ? localGunL : localGunR;
                if (local == null) return;
                ShotFx fx = EnsureShotFx(remote, hand, local);
                if (fx == null) return;
                SongLayerShotFx(fx);

                if (IsAlive(fx.Muzzle)) fx.Muzzle.Play(firepoint.position, firepoint.forward, gunPart.eulerAngles.z);
                if (remote.Guns[hand] != null) remote.Guns[hand].FireStart = Time.time; // the model's fire animation (UpdateGun)
            }
            catch (Exception ex)
            {
                chainShotFailed = true;
                MelonLogger.Log($"[MpPresence] chain shot effect for {userId} {HandName(hand)} failed (no more from now on): {ex}");
            }
        }

        // ── For SpectatorSong (the watcher's audio and chart) ──

        // A watched player's song position is carried this far past their newest pose before it counts as lost.
        private const long SongTickExtrapolateMs = 500;

        /// <summary>This client is watching userId and they are listed as in a song right now.</summary>
        internal static bool IsRemoteInSong(string userId)
        {
            return userId != null && remotes.TryGetValue(userId, out Remote remote) && remote.Present && remote.InSong;
        }

        /// <summary>
        /// A watched in-song player's song position, in ticks, at the moment their avatar is drawn
        /// (RenderDelayMs behind the server clock, like their pose), from the songTick of the
        /// samples around it. moving = the position is advancing (false while they are paused).
        /// False when there is no usable position: not in a song, no songTick, or their newest
        /// pose is more than SongTickExtrapolateMs old.
        /// </summary>
        internal static bool TryGetSongTick(string userId, out double tick, out bool moving)
        {
            tick = 0;
            moving = false;
            if (userId == null || !remotes.TryGetValue(userId, out Remote remote)) return false;
            if (!remote.Present || !remote.InSong) return false;

            List<Sample> samples = remote.Samples;
            long renderTime = RenderTimeOf(remote, MpSession.ServerNowMs);

            // The newest sample at or before the render time, and the one after it.
            Sample a = null, b = null;
            for (int i = 0; i < samples.Count; i++)
            {
                if (!samples[i].HasSongTick) continue;
                if (samples[i].T <= renderTime) a = samples[i];
                else { b = samples[i]; break; }
            }
            if (a == null && b == null) return false;

            if (a != null && b != null)
            {
                double frac = b.T > a.T ? (double)(renderTime - a.T) / (b.T - a.T) : 0;
                tick = a.SongTick + (b.SongTick - a.SongTick) * frac;
                moving = b.SongTick > a.SongTick;
                return true;
            }

            if (a == null)
            {
                // Before their first sample (they just appeared): start from it.
                tick = b.SongTick;
                moving = false;
                return true;
            }

            // Past their newest sample: carry on at the rate of the last two, for a short while.
            if (renderTime - a.T > SongTickExtrapolateMs) return false;
            Sample previous = null;
            for (int i = samples.Count - 1; i >= 0; i--)
            {
                if (samples[i].HasSongTick && samples[i].T < a.T) { previous = samples[i]; break; }
            }
            tick = a.SongTick;
            if (previous != null && a.SongTick > previous.SongTick)
            {
                double ticksPerMs = (a.SongTick - previous.SongTick) / (a.T - previous.T);
                tick += ticksPerMs * (renderTime - a.T);
                moving = true;
            }
            return true;
        }

        /// <summary>The song position in ticks (AudioDriver's Audio tick), 1 decimal, or null when it can't be read.</summary>
        private static JToken SongTickJson()
        {
            try
            {
                AudioDriver audio = AudioDriver.I;
                if (audio == null) return JValue.CreateNull();
                float tick = audio.GetTick(AudioDriver.TickContext.Audio);
                if (float.IsNaN(tick) || float.IsInfinity(tick) || tick < 0f) return JValue.CreateNull();
                return Math.Round((double)tick, 1);
            }
            catch
            {
                return JValue.CreateNull();
            }
        }

        /// <summary>The same check KataHand.Update makes: VRHardwareSetup hardware 4 poses the hands from the SteamVR skeleton.</summary>
        private static bool UsingKnuckles()
        {
            try
            {
                VRHardwareSetup setup = VRHardwareSetup.I;
                return setup != null && (int)setup.hardware == KnucklesHardware;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Knuckles: this player's own "spin" per hand, eased like KataHand's blends (InputValueRateChange:
        /// 20 per second toward 1 while the gun does a trick, toward 0 otherwise). The game only
        /// computes m_spinningBlend for the normal hand.
        /// </summary>
        private static void UpdateLocalSpin()
        {
            float step = HandBlendRate * Time.deltaTime;
            for (int h = 0; h < 2; h++)
            {
                Gun gun = h == 0 ? localGunL : localGunR;
                bool tricking = false;
                try
                {
                    tricking = gun != null && (int)gun.GetCurrentTrick() != 0;
                }
                catch
                {
                    // leave it at false
                }
                localSpin[h] = Mathf.MoveTowards(localSpin[h], tricking ? 1f : 0f, step);
            }
        }

        /// <summary>
        /// [point, thumbsUp, spin] for one hand (19.15.3). Normal hand: KataHand's own blends.
        /// Knuckles: worked out from the curls (point = 1 - index, thumbsUp = 1 - thumb) and the eased
        /// spin. Null for a missing or inactive hand.
        /// </summary>
        private static JToken HandAnimJson(KataHand hand, int h, bool knuckles)
        {
            if (hand == null || !hand.gameObject.activeInHierarchy) return JValue.CreateNull();
            try
            {
                if (knuckles)
                {
                    Valve.VR.SteamVR_Behaviour_Skeleton skeleton = hand.knucklesHand;
                    if (skeleton == null || !skeleton.gameObject.activeInHierarchy) return JValue.CreateNull();
                    return new JArray(Round2(1f - skeleton.indexCurl), Round2(1f - skeleton.thumbCurl), Round2(localSpin[h]));
                }
                return new JArray(Round2(hand.m_pointBlend), Round2(hand.m_thumbsUpBlend), Round2(hand.m_spinningBlend));
            }
            catch
            {
                return JValue.CreateNull();
            }
        }

        /// <summary>[thumb, index, middle, ring, pinky] curls from the SteamVR skeleton (Knuckles only), else null.</summary>
        private static JToken FingersJson(KataHand hand, bool knuckles)
        {
            if (!knuckles || hand == null || !hand.gameObject.activeInHierarchy) return JValue.CreateNull();
            try
            {
                Valve.VR.SteamVR_Behaviour_Skeleton skeleton = hand.knucklesHand;
                if (skeleton == null || !skeleton.gameObject.activeInHierarchy) return JValue.CreateNull();
                return new JArray(Round2(skeleton.thumbCurl), Round2(skeleton.indexCurl), Round2(skeleton.middleCurl),
                                  Round2(skeleton.ringCurl), Round2(skeleton.pinkyCurl));
            }
            catch
            {
                return JValue.CreateNull();
            }
        }

        private static double Round2(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) v = 0f;
            return Math.Round((double)Mathf.Clamp01(v), 2);
        }

        /// <summary>Trigger pull 0..1 with 2 decimals (what the server keeps), or null without a gun.</summary>
        private static JToken PullJson(Gun gun)
        {
            if (gun == null) return JValue.CreateNull();
            if (GunOutOfHand(gun)) return 0.0; // thrown: the game skips the pull too
            try
            {
                float pull = gun.GetTriggerPullAmount();
                if (float.IsNaN(pull) || float.IsInfinity(pull)) return JValue.CreateNull();
                return Math.Round((double)Mathf.Clamp01(pull), 2);
            }
            catch
            {
                return JValue.CreateNull();
            }
        }

        /// <summary>
        /// A registered press (the gun fires) on one of this player's guns: +1 to that hand's count.
        /// Called from the Gun.UpdateTrigger postfix, in menus and in songs alike; counts go out with
        /// the next pose, so shots in a song are never seen by anyone (receivers re-baseline after
        /// a song, as they hid this player).
        /// </summary>
        private static void CountLocalShot(Gun gun)
        {
            int hand = HandOf(gun);
            if (hand < 0) return;
            if (localShots[hand] < int.MaxValue) localShots[hand]++; // the contract caps counts at 2^31 - 1
        }

        /// <summary>
        /// 0 = left, 1 = right, -1 = not one of the player's two guns. Matched against the rig when
        /// it's known, else Gun.controller (1 = left, 2 = right, as in PreciseTiming).
        /// </summary>
        private static int HandOf(Gun gun)
        {
            if (gun == null) return -1;
            if (localGunL != null && gun.Pointer == localGunL.Pointer) return 0;
            if (localGunR != null && gun.Pointer == localGunR.Pointer) return 1;
            int controller = (int)gun.controller;
            if (controller == 1) return 0;
            if (controller == 2) return 1;
            return -1;
        }

        private static JToken PartJson(Transform t)
        {
            if (t == null || !t.gameObject.activeInHierarchy) return JValue.CreateNull();
            Vector3 p = t.position;
            Quaternion q = t.rotation;
            return new JArray(
                Math.Round((double)p.x, 3), Math.Round((double)p.y, 3), Math.Round((double)p.z, 3),
                Math.Round((double)q.x, 4), Math.Round((double)q.y, 4), Math.Round((double)q.z, 4), Math.Round((double)q.w, 4));
        }

        /// <summary>
        /// The transform a gun's pose is read from: tricks/mesh, which follows gun tricks and sits on
        /// the Gun's origin at rest. Looked up under the Gun on every call; while it isn't there (the
        /// gun is thrown, "tricks" is out from under the Gun) the last one found is used wherever it
        /// is. Falls back to the Gun itself if none was ever found or it was destroyed.
        /// </summary>
        private static Transform GunPoseTransform(Gun gun, ref Transform cached)
        {
            if (gun == null) return null;
            Transform found = gun.transform.Find(GunPosePath);
            if (found != null) cached = found;
            else if (!IsAlive(cached)) cached = null;
            return cached != null ? cached : gun.transform;
        }

        /// <summary>Not null, not destroyed by Unity, and its managed wrapper not collected (a Component also needs its GameObject).</summary>
        private static bool IsAlive(UnityEngine.Object o)
        {
            if (o == null) return false;
            try
            {
                if (o.WasCollected) return false;
                Component component = o.TryCast<Component>();
                return component == null || component.gameObject != null;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>For the debug dump: where a gun's pose transform currently is.</summary>
        private static string GunPoseState(Gun gun, Transform cached)
        {
            if (gun == null) return "no gun";
            if (!IsAlive(cached)) return "root";
            return gun.transform.Find(GunPosePath) != null ? "mesh" : "thrown";
        }

        /// <summary>
        /// The gun is out of the hand (thrown, or flying back): Gun.IsUsingPhysics. The game still
        /// registers trigger presses then (Gun.UpdateTrigger returns true) but the gun doesn't fire,
        /// so nothing about the trigger is sent or counted while this is true.
        /// </summary>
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

        private static bool TriggerDown(Gun gun)
        {
            if (gun == null) return false;
            if (GunOutOfHand(gun)) return false; // no gun in the hand to press
            try
            {
                return gun.GetTriggerPullAmount() >= gun.GetTriggerThreshold();
            }
            catch
            {
                return false;
            }
        }

        private static void PollGunColors()
        {
            if (Time.unscaledTime < nextGunColorPoll) return;
            nextGunColorPoll = Time.unscaledTime + GunColorPollSeconds;

            PlayerPreferences prefs = PlayerPreferences.I;
            if (prefs == null || prefs.GunColorLeft == null || prefs.GunColorRight == null) return;

            Color left = prefs.GunColorLeft.mVal;
            Color right = prefs.GunColorRight.mVal;
            MpSession.SetGunColors(new[] { left.r, left.g, left.b }, new[] { right.r, right.g, right.b });
        }

        /// <summary>Finds (and caches) the local head, hands and guns. Retries every 2 s while incomplete.</summary>
        private static bool FindLocalRig()
        {
            if (localHead != null && localKataL != null && localKataR != null && localGunL != null && localGunR != null) return true;
            if (Time.unscaledTime < nextRigLookup) return localHead != null;
            nextRigLookup = Time.unscaledTime + RigLookupRetrySeconds;

            try
            {
                KataCameraRig rig = KataCameraRig.I;
                if (rig != null && rig.cameraRig != null) localHead = rig.cameraRig.centerEyeAnchor;

                var hands = UnityEngine.Object.FindObjectsOfType<KataHand>();
                for (int i = 0; i < hands.Length; i++)
                {
                    KataHand hand = hands[i];
                    if (hand == null) continue;
                    if (hand.name == "HandLeft") localKataL = hand;
                    else if (hand.name == "HandRight") localKataR = hand;
                }

                var guns = UnityEngine.Object.FindObjectsOfType<Gun>();
                for (int i = 0; i < guns.Length; i++)
                {
                    Gun gun = guns[i];
                    if (gun == null) continue;
                    Transform parent = gun.transform.parent;
                    bool underLeft = parent != null && localKataL != null && parent.Pointer == localKataL.transform.Pointer;
                    bool underRight = parent != null && localKataR != null && parent.Pointer == localKataR.transform.Pointer;
                    if (underLeft || (!underRight && gun.name == "GunLeft")) localGunL = gun;
                    else if (underRight || gun.name == "GunRight") localGunR = gun;
                }
            }
            catch (Exception ex)
            {
                Log($"local rig lookup failed: {ex.Message}");
            }

            bool complete = localHead != null && localKataL != null && localKataR != null && localGunL != null && localGunR != null;
            if (!complete && !loggedRigMissing)
            {
                loggedRigMissing = true;
                Log($"local rig incomplete: head={localHead != null} handL={localKataL != null} handR={localKataR != null} gunL={localGunL != null} gunR={localGunR != null}");
            }
            if (complete) loggedRigMissing = false;
            return localHead != null;
        }

        // ── Receiving ──

        private static void HandlePoses(MpPoses poses)
        {
            if (poses == null || !MpSession.InLobby || InSong()) return;

            HashSet<string> present = new HashSet<string>();
            if (poses.players != null)
            {
                foreach (MpPoseEntry entry in poses.players)
                {
                    if (entry == null || entry.userId == null || entry.userId == MpSession.MyUserId) continue;
                    present.Add(entry.userId);
                    AcceptEntry(entry);
                }
            }

            foreach (Remote remote in remotes.Values)
            {
                if (present.Contains(remote.UserId)) continue;
                if (IsReplayPlayer(remote)) continue; // fed by Replays, never by the server
                if (remote.Present) Log($"{remote.UserId} left the poses (song, disconnected or stale), hiding");
                remote.Present = false;
                remote.Samples.Clear();
                remote.BodyInit = false;
                remote.ResetShots(); // coming back, their count only sets a new baseline
                remote.ResetSmoothing();
            }
        }

        /// <summary>One player's entry from a poses message: marks them present and buffers the sample.</summary>
        private static void AcceptEntry(MpPoseEntry entry)
        {
            if (!remotes.TryGetValue(entry.userId, out Remote remote))
            {
                remote = new Remote { UserId = entry.userId };
                remotes[entry.userId] = remote;
            }
            remote.Present = true;
            if (remote.InSong != entry.inSong)
            {
                // v2.53: entering or leaving a song while watched. The avatar is rebuilt with
                // or without the song look, and the old samples don't carry over the gap.
                remote.InSong = entry.inSong;
                Log($"{remote.UserId} is {(entry.inSong ? "in a song (watched): spectator window only" : "back in the menus")}");
                if (remote.Root != null) DestroyAvatar(remote);
                remote.Samples.Clear();
                remote.BodyInit = false;
                remote.ResetShots();
                remote.ResetSmoothing();
            }
            AddSample(remote, entry);
        }

        private static void AddSample(Remote remote, MpPoseEntry entry)
        {
            List<Sample> samples = remote.Samples;
            if (samples.Count > 0 && entry.t <= samples[samples.Count - 1].T) return; // out of order or repeated

            // Spectator smoothing: until this arrived, the newest sample was the previous one, so a
            // render time any later than it would have run out.
            if (remote.InSong && samples.Count > 0) RecordNeed(remote, MpSession.ServerNowMs - samples[samples.Count - 1].T);

            Sample sample = new Sample { T = entry.t, LTrigger = entry.lTrigger, RTrigger = entry.rTrigger };
            ReadPart(entry.head, sample, PartHead);
            ReadPart(entry.lHand, sample, PartLHand);
            ReadPart(entry.rHand, sample, PartRHand);
            ReadPart(entry.lGun, sample, PartLGun);
            ReadPart(entry.rGun, sample, PartRGun);
            ReadPull(entry.lPull, sample, 0);
            ReadPull(entry.rPull, sample, 1);
            ReadShots(entry.lShots, sample, 0);
            ReadShots(entry.rShots, sample, 1);
            sample.HasHandAnim[0] = ReadUnitValues(entry.lHandAnim, sample.HandAnim[0]);
            sample.HasHandAnim[1] = ReadUnitValues(entry.rHandAnim, sample.HandAnim[1]);
            sample.HasFingers[0] = ReadUnitValues(entry.lFingers, sample.Fingers[0]);
            sample.HasFingers[1] = ReadUnitValues(entry.rFingers, sample.Fingers[1]);
            sample.HasSongTick = entry.songTick.HasValue && !double.IsNaN(entry.songTick.Value)
                && !double.IsInfinity(entry.songTick.Value) && entry.songTick.Value >= 0;
            sample.SongTick = sample.HasSongTick ? entry.songTick.Value : 0;
            samples.Add(sample);

            // Keep about a second, never fewer than two.
            long cutoff = entry.t - SampleKeepMs;
            while (samples.Count > 2 && samples[0].T < cutoff) samples.RemoveAt(0);
        }

        private static void ReadPart(float[] a, Sample sample, int part)
        {
            sample.Has[part] = false;
            if (a == null || a.Length != 7) return;
            for (int i = 0; i < 7; i++)
            {
                if (float.IsNaN(a[i]) || float.IsInfinity(a[i])) return;
            }

            Quaternion q = new Quaternion(a[3], a[4], a[5], a[6]);
            float mag = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
            if (mag < 0.0001f) return;

            sample.Pos[part] = new Vector3(a[0], a[1], a[2]);
            sample.Rot[part] = new Quaternion(q.x / mag, q.y / mag, q.z / mag, q.w / mag);
            sample.Has[part] = true;
        }

        private static void ReadPull(float? value, Sample sample, int hand)
        {
            sample.HasPull[hand] = value.HasValue && !float.IsNaN(value.Value) && !float.IsInfinity(value.Value);
            sample.Pull[hand] = sample.HasPull[hand] ? Mathf.Clamp01(value.Value) : 0f;
        }

        /// <summary>v2.42: an array of exactly dest.Length finite numbers, clamped to 0..1. False (dest untouched) otherwise.</summary>
        private static bool ReadUnitValues(float[] source, float[] dest)
        {
            if (source == null || source.Length != dest.Length) return false;
            for (int i = 0; i < source.Length; i++)
            {
                if (float.IsNaN(source[i]) || float.IsInfinity(source[i])) return false;
            }
            for (int i = 0; i < source.Length; i++) dest[i] = Mathf.Clamp01(source[i]);
            return true;
        }

        private static void ReadShots(long? value, Sample sample, int hand)
        {
            sample.HasShots[hand] = value.HasValue && value.Value >= 0;
            sample.Shots[hand] = sample.HasShots[hand] ? value.Value : 0;
        }

        private static void RemoveRemotesNotInLobby()
        {
            if (remotes.Count == 0) return;
            MpLobbyState lobby = MpSession.Lobby;

            List<string> gone = null;
            foreach (Remote remote in remotes.Values)
            {
                if (lobby != null && lobby.FindPlayer(remote.UserId) != null) continue;
                if (IsReplayPlayer(remote)) continue; // Replays removes it itself
                if (gone == null) gone = new List<string>();
                gone.Add(remote.UserId);
            }
            if (gone == null) return;

            foreach (string userId in gone)
            {
                DestroyAvatar(remotes[userId]);
                remotes.Remove(userId);
                Log($"{userId} left the lobby, avatar removed");
            }
        }

        // ── Drawing ──

        private static void Render()
        {
            if (remotes.Count == 0) return;

            long serverNow = MpSession.ServerNowMs;
            float dt = Time.deltaTime;
            foreach (Remote remote in remotes.Values) UpdateSongDelay(remote, serverNow, dt);

            // Show Other Players off hides every other player, but not the replay player (a replay
            // was asked for, and is only seen in the spectator window).
            bool showOthers = Config.ShowOtherPlayers;
            if (!showOthers)
            {
                bool replayShown = false;
                foreach (Remote remote in remotes.Values)
                {
                    if (IsReplayPlayer(remote))
                    {
                        replayShown = true;
                        continue;
                    }
                    long renderTime = RenderTimeOf(remote, serverNow);
                    // Shots are still read, so the baselines stay current and turning it back on
                    // doesn't replay a burst. Nothing fires while it's off.
                    if (remote.Present && remote.Samples.Count > 0) ReadShotsUpTo(remote, renderTime, false);
                    SetVisible(remote, false);
                    ResetDiscFade(remote, true);
                }
                if (!replayShown) return;
            }
            int mySeat = MpSession.MySeat;
            MpLobbyState lobby = MpSession.Lobby;

            CheckSpectator();
            Transform headsetEye = localHead;
            if (headsetEye == null && Camera.main != null) headsetEye = Camera.main.transform;
            Transform spectatorEye = splitNames && spectatorCam != null ? spectatorCam.transform : null;

            bool fadeDiscs = Config.FadeBlockingPlatforms;
            bool checkBlocks = fadeDiscs && headsetEye != null && PrepareBlockCheck(headsetEye);
            Vector3 eyePos = headsetEye != null ? headsetEye.position : Vector3.zero;

            foreach (Remote remote in remotes.Values)
            {
                if (!showOthers && !IsReplayPlayer(remote)) continue; // hidden above
                if (!remote.Present || remote.Samples.Count == 0)
                {
                    SetVisible(remote, false);
                    continue;
                }

                long renderTime = RenderTimeOf(remote, serverNow);

                if (!EnsureTemplates())
                {
                    ReadShotsUpTo(remote, renderTime, false); // keep the baselines while there's nothing to draw
                    continue;
                }

                MpPlayerState player = lobby != null ? lobby.FindPlayer(remote.UserId) : null;

                // v2.44: which models this player wears; a change rebuilds the avatar.
                ResolveCosmetics(remote, player);
                if (remote.Root != null && !KeysMatch(remote))
                {
                    Log($"{remote.UserId}: models changed ({KeysDump(remote.BuiltKeys)} -> {KeysDump(remote.WantedKeys)}), rebuilding the avatar");
                    DestroyAvatar(remote);
                }

                if (remote.Root == null && !BuildAvatar(remote))
                {
                    ReadShotsUpTo(remote, renderTime, false); // keep the baselines while there's nothing to draw
                    continue;
                }

                if (remote.InSong && !remote.SongLook) ApplySongLook(remote); // v2.53

                int seat = player != null ? player.seat : 0;
                if (player == null && IsReplayPlayer(remote)) seat = (Math.Max(0, mySeat) + 1) % Spots.Length; // the spot after this player's (offline: one spot ahead)
                Vector3 rootPosition = LayoutOffset(seat, mySeat);
                Quaternion rootRotation = Quaternion.identity;
                SpectatorDiorama.Place(remote.Root.transform, ref rootPosition, ref rootRotation); // no-op unless a diorama is shown for this avatar
                remote.Root.transform.position = rootPosition;
                remote.Root.transform.rotation = rootRotation;

                ApplyColors(remote, player);

                bool pastNewest = Interpolate(remote.Samples, renderTime, remote.InSong ? MaxExtrapolateMs : 0, out bool extrapolated);
                if (remote.InSong) SmoothSongPose(remote, pastNewest, extrapolated, dt);
                remote.Pull[0] = curPull[0];
                remote.Pull[1] = curPull[1];
                UpdateBody(remote, dt);

                SetPart(remote.Head, PartHead);
                SetPart(remote.LHand, PartLHand);
                SetPart(remote.RHand, PartRHand);
                SetPart(remote.LGun, PartLGun);
                SetPart(remote.RGun, PartRGun);

                if (remote.Body != null)
                {
                    bool showBody = curHas[PartHead] && remote.BodyInit;
                    if (remote.Body.gameObject.activeSelf != showBody) remote.Body.gameObject.SetActive(showBody);
                    if (showBody)
                    {
                        remote.Body.localPosition = remote.BodyPos;
                        remote.Body.localRotation = remote.BodyRot;
                    }
                }

                if (remote.InSong) HideNames(remote);
                else UpdateNames(remote, player, headsetEye, spectatorEye);

                SetVisible(remote, true);
                UpdateHeadshotFx(remote);

                if (fadeDiscs && !remote.InSong) UpdateDiscFade(remote, checkBlocks, eyePos);
                else ResetDiscFade(remote, true);

                // After the fade, so a ghosted disc's colour is darkened on top of this frame's alpha.
                if (!remote.InSong) UpdateDiscShade(remote, player, lobby);

                // After the parts are placed and shown, so a beam leaves from this frame's gun.
                // v2.53: an in-song player's shots are drawn for the spectator window only (PlayShot).
                ReadShotsUpTo(remote, renderTime, true);

                for (int h = 0; h < 2; h++)
                {
                    UpdateHand(remote, h);
                    UpdateGun(remote, h);
                }
            }
        }

        // ── Hand animation (v2.42) and native gun parts (v2.49) ──

        /// <summary>
        /// Poses one remote hand copy from this frame's interpolated values (19.15.4):
        ///  - finger curls (a finger-tracking sender): the Knuckles glove shows instead of the normal
        ///    hand, posed by PoseGlove
        ///  - otherwise the normal hand's Animator, driven exactly like KataHand.UpdateAnimStates (Ghidra
        ///    2026-10-30) from HandAnim and the trigger pull, the grip axis taken as 0 (it isn't sent
        ///    and only moves Flex between 0.2 and 0.25):
        ///      Flex   = Lerp(Lerp(0.2, 0.25, grip), 0, spin)
        ///      Pinch  = Lerp(Lerp(0, 0.5, trigger), 0.3, spin)
        ///      Point Layer weight = Lerp(Lerp(0, 0.2, 1 - trigger) + Lerp(0, 0.1, point), 0, spin)
        ///      Thumb Layer weight = Lerp(Lerp(0, 0.2, thumbsUp), 1, spin)
        /// </summary>
        private static void UpdateHand(Remote remote, int h)
        {
            HandRig rig = remote.Hands[h];
            Transform part = h == 0 ? remote.LHand : remote.RHand;
            if (rig == null || part == null || !part.gameObject.activeInHierarchy) return;

            bool glove = curHasFingers[h] && rig.Glove != null;
            if (rig.Glove != null && rig.Glove.activeSelf != glove) rig.Glove.SetActive(glove);
            if (rig.Normal != null && rig.Normal.activeSelf == glove) rig.Normal.SetActive(!glove);
            if (glove)
            {
                PoseGlove(rig, h);
                rig.Mode = "glove";
                return;
            }
            rig.ThrownInit = false;

            Animator animator = rig.Animator;
            if (animator == null || !ReadAnimNames())
            {
                rig.Mode = "-";
                return;
            }
            if (!animator.enabled) animator.enabled = true;
            if (rig.PointLayer == -2)
            {
                rig.PointLayer = animator.GetLayerIndex(animPointLayer);
                rig.ThumbLayer = animator.GetLayerIndex(animThumbLayer);
            }

            float[] values = curHandAnim[h];
            float point = values[0], thumbsUp = values[1], spin = values[2];
            float trigger = remote.Pull[h];
            const float grip = 0f;

            animator.SetFloat(animFlex, Mathf.Lerp(Mathf.Lerp(0.2f, 0.25f, grip), 0f, spin));
            animator.SetFloat(animPinch, Mathf.Lerp(Mathf.Lerp(0f, 0.5f, trigger), 0.3f, spin));
            if (rig.PointLayer >= 0)
                animator.SetLayerWeight(rig.PointLayer, Mathf.Lerp(Mathf.Lerp(0f, 0.2f, 1f - trigger) + Mathf.Lerp(0f, 0.1f, point), 0f, spin));
            if (rig.ThumbLayer >= 0)
                animator.SetLayerWeight(rig.ThumbLayer, Mathf.Lerp(Mathf.Lerp(0f, 0.2f, thumbsUp), 1f, spin));
            rig.Mode = "anim";
        }

        /// <summary>
        /// Poses a remote glove's fingers from this frame's curls and the gun's state, between the
        /// captured GlovePoses:
        ///  - gun in hand: each finger from Open (at its open curl) to Closed (at its closed curl),
        ///    held at Closed beyond (the game's gun poser keeps the hand there)
        ///  - gun thrown: Open to ClosedNoGun, then ClosedNoGun to Fist up to curl 1. The thumb's
        ///    curl barely changes from ClosedNoGun to Fist, so its second step follows the middle finger
        ///  - gun spinning: the thrown rules, except the index, which goes to its Spin pose
        /// "Thrown" is the gun's pose being more than GunThrownDistance from the hand, eased at
        /// GunThrownBlendRate; "spinning" is HandAnim's spin (already eased by the sender) while
        /// the gun isn't thrown.
        /// </summary>
        private static void PoseGlove(HandRig rig, int h)
        {
            int handPart = h == 0 ? PartLHand : PartRHand;
            int gunPart = h == 0 ? PartLGun : PartRGun;
            bool thrown = curHas[handPart] && curHas[gunPart] && (curPos[gunPart] - curPos[handPart]).sqrMagnitude > GunThrownDistance * GunThrownDistance;
            float target = thrown ? 1f : 0f;
            if (!rig.ThrownInit)
            {
                rig.Thrown = target;
                rig.ThrownInit = true;
            }
            else rig.Thrown = Mathf.MoveTowards(rig.Thrown, target, GunThrownBlendRate * Time.deltaTime);

            // A throw is a trick too, so the sender's spin is 1 while the gun is thrown: the Spin
            // pose only counts while the gun is in hand.
            float spin = Mathf.Clamp01(curHandAnim[h][2]) * (1f - rig.Thrown);
            rig.LastSpin = spin;
            float[] curls = curFingers[h];

            for (int f = 0; f < 5; f++)
            {
                float c = Mathf.Clamp01(curls[f]);
                gloveHeld[f] = SafeInverseLerp(GloveOpenCurls[f], GloveClosedCurls[f], c);
                gloveSeg1[f] = SafeInverseLerp(GloveOpenCurls[f], GloveNoGunCurls[f], c);
                gloveSeg2[f] = SafeInverseLerp(GloveNoGunCurls[f], 1f, c);
            }
            gloveSeg2[FingerThumb] = gloveSeg2[FingerMiddle];

            Transform[] bones = rig.GloveBones;
            for (int i = 0; i < bones.Length; i++)
            {
                Transform bone = bones[i];
                if (bone == null) continue;
                int f = GloveBoneFinger[i];

                Quaternion held = Quaternion.Slerp(GloveOpen[i], GloveClosed[i], gloveHeld[f]);
                Quaternion noGun = gloveSeg2[f] > 0f
                    ? Quaternion.Slerp(GloveClosedNoGun[i], GloveFist[i], gloveSeg2[f])
                    : Quaternion.Slerp(GloveOpen[i], GloveClosedNoGun[i], gloveSeg1[f]);
                Quaternion rot = Quaternion.Slerp(held, noGun, rig.Thrown);
                if (spin > 0f) rot = Quaternion.Slerp(rot, f == FingerIndex ? GloveSpin[i] : noGun, spin);
                bone.localRotation = rot;
            }
        }

        /// <summary>Where c sits between a and b, 0..1. When the two are (nearly) equal: 1 once c reaches b, else 0.</summary>
        private static float SafeInverseLerp(float a, float b, float c)
        {
            if (Mathf.Abs(b - a) < 0.05f) return c >= b ? 1f : 0f;
            return Mathf.Clamp01((c - a) / (b - a));
        }

        /// <summary>The hand Animator's names from KataHand's statics ("Flex", "Pinch", "Point Layer", "Thumb Layer"), read once.</summary>
        private static bool ReadAnimNames()
        {
            if (animFlex != null) return true;
            try
            {
                animFlex = KataHand.ANIM_PARAM_NAME_FLEX;
                animPinch = KataHand.ANIM_PARAM_NAME_PINCH;
                animPointLayer = KataHand.ANIM_LAYER_NAME_POINT;
                animThumbLayer = KataHand.ANIM_LAYER_NAME_THUMB;
            }
            catch (Exception ex)
            {
                Log($"hand animator names unreadable: {ex.Message}");
                animFlex = null;
            }
            return animFlex != null;
        }

        /// <summary>
        /// v2.49, a remote native gun model each frame:
        ///  - the trigger as Gun.Update moves it: fingerTrigger.localPosition = (0, 0, -0.7 x pull),
        ///    0 while the gun is thrown (the game skips the pull while using physics)
        ///  - after each shot, the transforms the gun's fire clip moves (sampled per template,
        ///    MakeGunTemplate) replay their sampled poses, then go back to rest. Applied after the
        ///    trigger, so the clip wins where both touch the same transform (the Animator runs after
        ///    Gun.Update natively). The recoil kick itself (tricks/mesh) arrives with the sender's pose.
        /// The muzzle stays at rest (its Animator in its default state, offColor from ApplyColors).
        /// </summary>
        private static void UpdateGun(Remote remote, int h)
        {
            GunRig rig = remote.Guns[h];
            Transform part = h == 0 ? remote.LGun : remote.RGun;
            if (rig == null || part == null || !part.gameObject.activeInHierarchy) return;

            if (rig.Trigger != null)
            {
                float z = RemoteGunThrown(remote, h) ? 0f : TriggerTravel * Mathf.Clamp01(remote.Pull[h]) * rig.Parts.TriggerScale;
                rig.Trigger.localPosition = new Vector3(0f, 0f, z);
            }

            float start = rig.FireStart;
            if (rig.Fire == null || rig.Fire.Length == 0 || start < 0f) return;
            GunParts parts = rig.Parts;
            float length = parts.FireLength;
            float t = Time.time - start;
            if (t >= length || length <= 0f)
            {
                for (int i = 0; i < rig.Fire.Length; i++)
                {
                    if (rig.Fire[i] == null) continue;
                    rig.Fire[i].localPosition = rig.FireRestPos[i];
                    rig.Fire[i].localRotation = rig.FireRestRot[i];
                }
                rig.FireStart = -1f;
                return;
            }

            for (int i = 0; i < rig.Fire.Length; i++)
            {
                Transform target = rig.Fire[i];
                Vector3[] pos = parts.FirePos[i];
                Quaternion[] rot = parts.FireRot[i];
                if (target == null || pos.Length < 2) continue;
                float at = Mathf.Clamp01(t / length) * (pos.Length - 1);
                int i0 = Mathf.Min((int)at, pos.Length - 2);
                float f = at - i0;
                target.localPosition = Vector3.Lerp(pos[i0], pos[i0 + 1], f);
                target.localRotation = Quaternion.Slerp(rot[i0], rot[i0 + 1], f);
            }
        }

        // ── Name labels ──

        /// <summary>
        /// Every SpectatorCheckSeconds: finds SpectatorCam and decides whether each player needs a
        /// second label for it (it is on and in third person: renders 15, never 20).
        /// </summary>
        private static void CheckSpectator()
        {
            if (Time.unscaledTime < nextSpectatorCheck) return;
            nextSpectatorCheck = Time.unscaledTime + SpectatorCheckSeconds;

            bool split = false;
            try
            {
                if (spectatorCam == null || spectatorCam.WasCollected)
                {
                    spectatorCam = null;
                    GameObject go = GameObject.Find(SpectatorCamName);
                    if (go != null) spectatorCam = go.GetComponent<Camera>();
                }

                if (spectatorCam != null && spectatorCam.enabled && spectatorCam.gameObject.activeInHierarchy)
                {
                    int mask = spectatorCam.cullingMask;
                    split = (mask & (1 << SpectatorNameLayer)) != 0 && (mask & (1 << HeadsetNameLayer)) == 0;
                }
            }
            catch (Exception ex)
            {
                Log($"spectator camera check failed: {ex.Message}");
                spectatorCam = null;
            }

            if (split != splitNames) Log(split ? "spectator in third person: one name label per camera" : "spectator off or in first person: one shared name label");
            splitNames = split;
        }

        /// <summary>
        /// Text, visibility, layer and facing of a player's labels. Called after the parts are
        /// placed, so the head's world position is current.
        /// </summary>
        /// <summary>v2.53: an in-song avatar has no name labels.</summary>
        private static void HideNames(Remote remote)
        {
            if (remote.NameHeadset != null && remote.NameHeadset.gameObject.activeSelf) remote.NameHeadset.gameObject.SetActive(false);
            if (remote.NameSpectator != null && remote.NameSpectator.gameObject.activeSelf) remote.NameSpectator.gameObject.SetActive(false);
        }

        /// <summary>
        /// 2026-11-21: shows (diorama) or hides (window: its camera sits in the head) the head and body
        /// of the in-song avatar on this root, the renderers ApplySongLook turned off. From
        /// SpectatorDiorama.Show and Hide, so the window camera never sees the inside of the head.
        /// </summary>
        internal static void SetSongHeadBodyShown(Transform root, bool shown)
        {
            if (root == null) return;
            foreach (Remote remote in remotes.Values)
            {
                if (remote.Root == null || remote.Root.transform != root) continue;
                if (!remote.SongLook) return; // ApplySongLook will ask IsShownFor itself
                SetRenderersEnabled(remote.SongHiddenRenderers, shown);
                Log($"{remote.UserId}: head and body {(shown ? "shown" : "hidden")} ({remote.SongHiddenRenderers.Count} renderers)");
                return;
            }
        }

        private static void SetRenderersEnabled(List<Renderer> renderers, bool enabled)
        {
            for (int i = renderers.Count - 1; i >= 0; i--)
            {
                Renderer r = renderers[i];
                if (r == null) { renderers.RemoveAt(i); continue; }
                if (r.enabled != enabled) r.enabled = enabled;
            }
        }

        /// <summary>
        /// v2.53: makes a freshly built avatar a spectator-window-only one, for a watched player in a
        /// song: every object on SongOnlyLayer, the head's and body's renderers off (the window's
        /// camera sits at the head; the objects stay, since the window reads the head's pose), and
        /// every collider off, so nothing of this player's bounces off or hits something they can't
        /// see. Never undone: the avatar is rebuilt when the player is back in the menus.
        /// </summary>
        private static void ApplySongLook(Remote remote)
        {
            remote.SongLook = true;
            try
            {
                SetLayerRecursive(remote.Root, SongOnlyLayer);

                // Shown again while the diorama shows this avatar (a disc rebuild runs this again
                // on the same root): the window camera is off then.
                bool shown = SpectatorDiorama.IsShownFor(remote.Root.transform);
                for (int p = 0; p < 2; p++)
                {
                    Transform part = p == 0 ? remote.Head : remote.Body;
                    if (part == null) continue;
                    var renderers = part.GetComponentsInChildren<Renderer>(true);
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        Renderer r = renderers[i];
                        if (r == null || !r.enabled) continue;
                        if (!remote.SongHiddenRenderers.Contains(r)) remote.SongHiddenRenderers.Add(r);
                    }
                }
                SetRenderersEnabled(remote.SongHiddenRenderers, shown);

                var colliders = remote.Root.GetComponentsInChildren<Collider>(true);
                for (int i = 0; i < colliders.Length; i++)
                {
                    if (colliders[i] != null) colliders[i].enabled = false;
                }
                Log($"{remote.UserId}: song look applied (layer {SongOnlyLayer}, {colliders.Length} colliders off)");
            }
            catch (Exception ex)
            {
                Log($"{remote.UserId}: song look failed: {ex.Message}");
            }
        }

        private static void UpdateNames(Remote remote, MpPlayerState player, Transform headsetEye, Transform spectatorEye)
        {
            if (remote.NameHeadset == null) return;

            // Built while the game font wasn't loaded (it used to need the Main page showing):
            // switch to it as soon as it is, instead of waiting for a rebuild.
            if (!remote.NameFontApplied && LobbyPanel.TryGetGameFont(out _, out _))
            {
                bool headset = ReapplyNameFont(remote.NameHeadset, remote.OwnedMaterials);
                bool spectator = ReapplyNameFont(remote.NameSpectator, remote.OwnedMaterials);
                remote.NameFontApplied = headset && spectator;
                if (remote.NameFontApplied) Log($"{remote.UserId}: name labels switched to the game font");
            }

            string name = player != null ? (player.nickname ?? "").Trim() : "";
            if (name != remote.AppliedName)
            {
                remote.AppliedName = name;
                string text = "<noparse>" + name.Replace("</noparse>", "") + "</noparse>";
                remote.NameHeadset.text = text;
                if (remote.NameSpectator != null) remote.NameSpectator.text = text;
            }

            bool show = Config.ShowPlayerNames && name.Length > 0 && remote.Head != null && curHas[PartHead];
            Vector3 position = show ? remote.Head.position + Vector3.up * NameHeight : Vector3.zero;

            ShowName(remote.NameHeadset, show, splitNames ? HeadsetNameLayer : SharedNameLayer, position, headsetEye);
            ShowName(remote.NameSpectator, show && splitNames && spectatorEye != null, SpectatorNameLayer, position, spectatorEye);
        }

        private static void ShowName(TextMeshPro label, bool show, int layer, Vector3 position, Transform eye)
        {
            if (label == null) return;
            GameObject go = label.gameObject;
            if (go.activeSelf != show) go.SetActive(show);
            if (!show) return;

            if (go.layer != layer) SetLayerRecursive(go, layer); // TMP sub-meshes are children

            Transform t = label.transform;
            t.position = position;
            if (eye == null) return;
            // TextMeshPro reads from its -Z side, so +Z points away from the viewer; upright, no roll.
            Vector3 away = position - eye.position;
            if (away.sqrMagnitude > 0.0001f) t.rotation = Quaternion.LookRotation(away, Vector3.up);
        }

        /// <summary>A hidden label under the avatar root, with its own material (kept in owned).</summary>
        private static TextMeshPro CreateNameLabel(GameObject root, string name, List<Material> owned)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(root.transform, false);
            try
            {
                TextMeshPro text = go.AddComponent<TextMeshPro>();
                text.fontSize = NameFontSize;
                text.alignment = TextAlignmentOptions.Bottom;
                text.enableWordWrapping = false;
                text.overflowMode = TextOverflowModes.Overflow;
                text.richText = true;
                text.color = Color.white;
                ApplyNameFont(text);
                // fontMaterial makes this label's own material instance, so the outline never
                // touches the game's shared font material.
                Material mat = text.fontMaterial;
                if (mat != null) owned.Add(mat);
                text.outlineWidth = NameOutlineWidth;
                text.outlineColor = Color.black;
                text.rectTransform.pivot = new Vector2(0.5f, 0f); // grows upward from the label point
                text.rectTransform.sizeDelta = new Vector2(3f, 0.5f);
                go.SetActive(false); // shown once there is a head and a name
                return text;
            }
            catch (Exception ex)
            {
                Log($"name label {name} failed: {ex.Message}");
                UnityEngine.Object.Destroy(go);
                return null;
            }
        }

        /// <summary>The default TextMeshPro material is dim in game; copies a native label's (LobbyPanel's cached one).</summary>
        private static void ApplyNameFont(TextMeshPro target)
        {
            LobbyPanel.ApplyGameFont(target); // keeps the default when none is loaded; retried in UpdateNames
        }

        /// <summary>Whether the label already uses the game font (a missing label counts as done).</summary>
        private static bool HasGameFont(TextMeshPro label)
        {
            if (label == null) return true;
            return LobbyPanel.TryGetGameFont(out TMP_FontAsset font, out _) && label.font == font;
        }

        /// <summary>
        /// Switches a label made with the default font to the game font: a new outlined material
        /// instance replaces (and destroys) the old one in owned. True once the label has it.
        /// </summary>
        private static bool ReapplyNameFont(TextMeshPro label, List<Material> owned)
        {
            if (label == null) return true;
            try
            {
                if (!LobbyPanel.TryGetGameFont(out TMP_FontAsset font, out Material material)) return false;
                if (label.font == font) return true;

                Material old = label.fontSharedMaterial; // this label's own instance, from CreateNameLabel
                label.font = font;
                label.fontSharedMaterial = material;
                Material mat = label.fontMaterial; // a new instance, so the outline stays off the shared one
                if (mat != null) owned.Add(mat);
                label.outlineWidth = NameOutlineWidth;
                label.outlineColor = Color.black;
                if (old != null && old != mat && owned.Remove(old)) UnityEngine.Object.Destroy(old);
                return true;
            }
            catch (Exception ex)
            {
                Log($"switching a name label to the game font failed: {ex.Message}");
                return true; // don't retry every frame
            }
        }

        private static void SetPart(Transform part, int index)
        {
            if (part == null) return;
            bool has = curHas[index];
            if (part.gameObject.activeSelf != has) part.gameObject.SetActive(has);
            if (!has) return;
            part.localPosition = curPos[index];
            part.localRotation = curRot[index];
        }

        /// <summary>
        /// Fills curPos/curRot/curHas for renderTime from the samples around it. Returns whether
        /// renderTime is past the newest sample. Past it, with maxExtrapolateMs > 0, positions and
        /// rotations carry on along the last two samples' motion for up to maxExtrapolateMs (and at
        /// most one sample gap), then hold (extrapolated = it moved them); otherwise the last is held.
        /// </summary>
        private static bool Interpolate(List<Sample> samples, long renderTime, long maxExtrapolateMs, out bool extrapolated)
        {
            extrapolated = false;
            Sample a = null, b = null;
            int aIndex = -1;
            for (int i = 0; i < samples.Count; i++)
            {
                if (samples[i].T <= renderTime)
                {
                    a = samples[i];
                    aIndex = i;
                }
                else
                {
                    b = samples[i];
                    break;
                }
            }

            bool pastNewest = b == null;
            if (a == null) a = b;   // render time before the first sample: show the first
            if (b == null) b = a;   // after the last: hold the last (or extrapolate, below)

            float frac = 0f;
            if (a != b && b.T > a.T) frac = Mathf.Clamp01((float)(renderTime - a.T) / (b.T - a.T));

            for (int p = 0; p < PartCount; p++)
            {
                if (a.Has[p] && b.Has[p])
                {
                    curPos[p] = Vector3.Lerp(a.Pos[p], b.Pos[p], frac);
                    curRot[p] = Quaternion.Slerp(a.Rot[p], b.Rot[p], frac);
                    curHas[p] = true;
                }
                else
                {
                    Sample nearest = frac < 0.5f ? a : b;
                    curHas[p] = nearest.Has[p];
                    if (curHas[p])
                    {
                        curPos[p] = nearest.Pos[p];
                        curRot[p] = nearest.Rot[p];
                    }
                }
            }

            // Trigger pull (v2.40): lerped when both sides have one, otherwise the nearer side's
            // pull, or its trigger bool as 0/1 when it has none (a v2.39 sender).
            for (int h = 0; h < 2; h++)
            {
                float pa = a.HasPull[h] ? a.Pull[h] : (a.Trigger(h) ? 1f : 0f);
                float pb = b.HasPull[h] ? b.Pull[h] : (b.Trigger(h) ? 1f : 0f);
                curPull[h] = a.HasPull[h] && b.HasPull[h] ? Mathf.Lerp(pa, pb, frac) : (frac < 0.5f ? pa : pb);

                // v2.42 (19.15.4): lerped; with one side only, that side; with neither, the rest
                // values (HandAnim [0, 0, 0], no fingers).
                LerpUnitValues(a.HasHandAnim[h], a.HandAnim[h], b.HasHandAnim[h], b.HandAnim[h], frac, curHandAnim[h]);
                curHasFingers[h] = LerpUnitValues(a.HasFingers[h], a.Fingers[h], b.HasFingers[h], b.Fingers[h], frac, curFingers[h]);
            }

            // Spectator smoothing: past the newest sample, carry on along the last motion for a while.
            if (pastNewest && maxExtrapolateMs > 0 && aIndex > 0)
            {
                Sample prev = samples[aIndex - 1];
                long gap = a.T - prev.T;
                long over = Math.Min(renderTime - a.T, Math.Min(maxExtrapolateMs, gap));
                if (gap > 0 && over > 0)
                {
                    float k = (float)over / gap;
                    for (int p = 0; p < PartCount; p++)
                    {
                        if (!a.Has[p] || !prev.Has[p]) continue;
                        curPos[p] = a.Pos[p] + (a.Pos[p] - prev.Pos[p]) * k;
                        // The last step's turn, k of it again (k <= 1, so a plain Slerp).
                        Quaternion turn = a.Rot[p] * Quaternion.Inverse(prev.Rot[p]);
                        curRot[p] = Quaternion.Slerp(Quaternion.identity, turn, k) * a.Rot[p];
                    }
                    extrapolated = true;
                }
            }
            return pastNewest;
        }

        // ── Spectator smoothing (2026-11-23) ──

        /// <summary>When this remote is drawn: an in-song (watched) player at their adaptive delay, anyone else RenderDelayMs behind.</summary>
        private static long RenderTimeOf(Remote remote, long serverNow)
        {
            if (!remote.InSong) return serverNow - RenderDelayMs;
            double delay = remote.SongDelayMs >= 0 ? remote.SongDelayMs : SongDelayStartMs;
            return serverNow - (long)Math.Round(delay);
        }

        /// <summary>Adds one arrival's need and works out the new target delay from the window.</summary>
        private static void RecordNeed(Remote remote, long need)
        {
            long now = MpSession.ServerNowMs;
            remote.NeedAt.Add(now);
            remote.Need.Add(Math.Max(0, need));
            while (remote.NeedAt.Count > 1 && now - remote.NeedAt[0] > LatenessWindowMs)
            {
                remote.NeedAt.RemoveAt(0);
                remote.Need.RemoveAt(0);
            }

            needScratch.Clear();
            needScratch.AddRange(remote.Need);
            needScratch.Sort();
            int index = (int)Math.Ceiling(SongDelayPercentile * (needScratch.Count - 1));
            long target = needScratch[Math.Max(0, Math.Min(needScratch.Count - 1, index))] + SongDelayMarginMs;
            remote.SongDelayTargetMs = Math.Max(SongDelayMinMs, Math.Min(SongDelayMaxMs, target));
        }
        private static readonly List<long> needScratch = new List<long>();

        /// <summary>Once per frame: moves an in-song remote's delay toward its target (at once while warming up).</summary>
        private static void UpdateSongDelay(Remote remote, long serverNow, float dt)
        {
            if (!remote.InSong || !remote.Present) return;

            double target = remote.SongDelayTargetMs;
            if (remote.SongDelayMs < 0)
            {
                remote.SongDelayMs = target;
                remote.SongDelayStartedAt = serverNow;
                return;
            }
            if (serverNow - remote.SongDelayStartedAt < SongDelayWarmupMs)
            {
                remote.SongDelayMs = target;
                return;
            }

            double diff = target - remote.SongDelayMs;
            double step = (diff > 0 ? SongDelayGrowRate : SongDelayShrinkRate) * Math.Max(0f, Math.Min(0.1f, dt)) * 1000.0;
            remote.SongDelayMs = Math.Abs(diff) <= step ? target : remote.SongDelayMs + Math.Sign(diff) * step;
        }

        /// <summary>
        /// After Interpolate, for an in-song remote: when real samples are back after running out
        /// (extrapolated or held), the gap between last frame's pose and the real path is kept and
        /// faded out over SnapBackSeconds, so the avatar (and the window's camera in its head)
        /// glides back instead of snapping. Records what is shown for the next frame.
        /// </summary>
        private static void SmoothSongPose(Remote remote, bool pastNewest, bool extrapolated, float dt)
        {
            if (pastNewest)
            {
                if (extrapolated) remote.ExtrapolatedFrames++;
                else remote.HeldFrames++;
            }

            if (remote.WasPastNewest && !pastNewest)
            {
                bool any = false;
                for (int p = 0; p < PartCount; p++)
                {
                    remote.HasErr[p] = false;
                    if (!remote.ShownHas[p] || !curHas[p]) continue;
                    Vector3 err = remote.ShownPos[p] - curPos[p];
                    if (err.sqrMagnitude > SnapBackMaxDistance * SnapBackMaxDistance) continue;
                    remote.ErrPos[p] = err;
                    remote.ErrRot[p] = remote.ShownRot[p] * Quaternion.Inverse(curRot[p]);
                    remote.HasErr[p] = true;
                    any = true;
                }
                if (any) remote.SnapBacks++;
            }
            remote.WasPastNewest = pastNewest;

            float keep = (float)Math.Exp(-Math.Max(0f, dt) / SnapBackSeconds);
            for (int p = 0; p < PartCount; p++)
            {
                if (remote.HasErr[p])
                {
                    if (!curHas[p])
                    {
                        remote.HasErr[p] = false;
                    }
                    else
                    {
                        remote.ErrPos[p] *= keep;
                        remote.ErrRot[p] = Quaternion.Slerp(Quaternion.identity, remote.ErrRot[p], keep);
                        curPos[p] += remote.ErrPos[p];
                        curRot[p] = remote.ErrRot[p] * curRot[p];
                        if (remote.ErrPos[p].sqrMagnitude < 1e-8f && 1f - Math.Abs(remote.ErrRot[p].w) < 1e-7f)
                            remote.HasErr[p] = false;
                    }
                }
                remote.ShownHas[p] = curHas[p];
                if (curHas[p])
                {
                    remote.ShownPos[p] = curPos[p];
                    remote.ShownRot[p] = curRot[p];
                }
            }
        }

        /// <summary>Fills dest from two samples' values (see Interpolate). Returns whether either side had any.</summary>
        private static bool LerpUnitValues(bool hasA, float[] a, bool hasB, float[] b, float frac, float[] dest)
        {
            for (int i = 0; i < dest.Length; i++)
            {
                if (hasA && hasB) dest[i] = Mathf.Lerp(a[i], b[i], frac);
                else if (hasA) dest[i] = a[i];
                else if (hasB) dest[i] = b[i];
                else dest[i] = 0f;
            }
            return hasA || hasB;
        }

        // ── Shots from others (v2.40, 19.13.4) ──

        /// <summary>
        /// Reads every sample render time has passed since the last call, in order, and fires the
        /// shots they show. The very first read (or the first after the player was hidden) only
        /// takes the newest passed sample as the baseline, so a player appearing never fires shots
        /// from before they were drawn.
        /// </summary>
        private static void ReadShotsUpTo(Remote remote, long renderTime, bool fire)
        {
            List<Sample> samples = remote.Samples;

            if (remote.ShotsReadUpTo == 0)
            {
                Sample newestPassed = null;
                for (int i = 0; i < samples.Count && samples[i].T <= renderTime; i++) newestPassed = samples[i];
                if (newestPassed == null) return; // nothing passed yet
                for (int h = 0; h < 2; h++) ReadShotSample(remote, newestPassed, h, false, true);
                remote.ShotsReadUpTo = newestPassed.T;
                return;
            }

            for (int i = 0; i < samples.Count; i++)
            {
                Sample sample = samples[i];
                if (sample.T > renderTime) break;
                if (sample.T <= remote.ShotsReadUpTo) continue;
                for (int h = 0; h < 2; h++) ReadShotSample(remote, sample, h, fire, false);
                remote.ShotsReadUpTo = sample.T;
            }
        }

        /// <summary>One hand of one sample: the count when the sender has one, else the trigger edge.</summary>
        private static void ReadShotSample(Remote remote, Sample sample, int hand, bool fire, bool baselineOnly)
        {
            ShotState state = remote.Shot[hand];

            if (sample.HasShots[hand])
            {
                state.HasLastTrigger = false; // switching back to the bool later starts it fresh
                long count = sample.Shots[hand];

                if (!state.HasBaseline || baselineOnly)
                {
                    state.Baseline = count;
                    state.HasBaseline = true;
                    return;
                }

                if (count < state.Baseline)
                {
                    // They reconnected and count from 0 again.
                    Log($"{remote.UserId} shot count {HandName(hand)} went {state.Baseline} -> {count} (reconnected?), new baseline");
                    state.Baseline = count;
                    return;
                }

                long rise = count - state.Baseline;
                state.Baseline = count;
                // Older clients count presses on a thrown gun too: the baseline moves on (so later
                // shots stay in step) but nothing is shown while that gun is out of their hand.
                if (rise > 0 && fire && RemoteGunThrown(remote, hand))
                {
                    Log($"{remote.UserId} {HandName(hand)} shot count +{rise} while the gun is thrown, ignored");
                    return;
                }
                if (rise > 0) FireShots(remote, hand, (int)Math.Min(rise, MaxShotsPerJump), rise, fire, sample.T);
                return;
            }

            // No count: one shot per false -> true trigger change.
            state.HasBaseline = false;
            bool trigger = sample.Trigger(hand);
            if (!baselineOnly && state.HasLastTrigger && !state.LastTrigger && trigger && !(fire && RemoteGunThrown(remote, hand))) FireShots(remote, hand, 1, 1, fire, sample.T);
            state.LastTrigger = trigger;
            state.HasLastTrigger = true;
        }

        /// <summary>
        /// count shots on one hand (rise = what the count went up by, before the cap): logged, and
        /// shown on the avatar's gun the way the game shows its own (PlayShot).
        /// </summary>
        private static void FireShots(Remote remote, int hand, int count, long rise, bool fire, long sampleT)
        {
            if (!fire || count <= 0) return;
            ShotState state = remote.Shot[hand];
            state.Fired += count;

            string capped = rise > count ? $" (count rose by {rise}, capped at {MaxShotsPerJump})" : "";
            string source = remote.Samples.Count > 0 && remote.Samples[remote.Samples.Count - 1].HasShots[hand] ? "count" : "trigger";
            // Not for a watched player in a song: that would be several lines a second.
            if (!remote.InSong) Log($"{remote.UserId} shot {HandName(hand)}{(count > 1 ? " x" + count : "")}{capped} [{source}], {state.Fired} so far");

            try
            {
                PlayShot(remote, hand, count, sampleT);
            }
            catch (Exception ex)
            {
                MelonLogger.Log($"[MpPresence] shot effect for {remote.UserId} {HandName(hand)} failed: {ex}");
            }
        }

        // ── Shot effects (the game's success beam, muzzle flash and beam dust) ──

        /// <summary>
        /// What Gun.Fire shows for a shot, from the remote gun's firepoint (Ghidra, 2026-10-29; the
        /// same steps checked in game from the UnityExplorer console the same day):
        ///  - beam: the next of BeamPoolSize success beams, at the firepoint, forward along it, roll
        ///    = the gun's world z angle (Quaternion.Euler(local x, local y, roll)), prefab scale and
        ///    speed, then GunBeam.Fire (it animates and switches itself off)
        ///  - muzzle flash: MuzzleFlash.Play(position, forward, roll)
        ///  - beam dust: Gun.DoBeamDust's steps on UGPUManager's shared dust system for that hand
        /// Only while the avatar and that gun are shown. The beam is in that player's gun colour; the
        /// muzzle flash and dust take the game's per-hand colour slot, so they show this player's
        /// own colours for that hand. One muzzle flash and one dust burst however many shots came at once.
        /// </summary>
        private static void PlayShot(Remote remote, int hand, int count, long sampleT)
        {
            if (remote.Root == null || !remote.Root.activeSelf) return;
            Transform gunPart = hand == 0 ? remote.LGun : remote.RGun;
            Transform firepoint = hand == 0 ? remote.LFire : remote.RFire;
            if (gunPart == null || !gunPart.gameObject.activeSelf) return;
            if (firepoint == null) firepoint = gunPart;

            Gun local = hand == 0 ? localGunL : localGunR;
            if (local == null) return;

            ShotFx fx = EnsureShotFx(remote, hand, local);
            if (fx == null) return;
            PaintBeamTexture(fx, RemoteGunColor(remote, hand));

            Vector3 position = firepoint.position;
            Vector3 forward = firepoint.forward;
            float roll = gunPart.eulerAngles.z;

            if (remote.InSong)
            {
                // v2.53: a watched player's shot during their song, for the spectator window only:
                // the beam, the muzzle flash and the gun's fire animation, all on SongOnlyLayer.
                // It meets nothing here (no rebounds, no thrown guns), and there's no beam dust
                // (one shared system, which would show in this player's own world).
                SongLayerShotFx(fx);
                // A shot that hit a target goes to where it hit (their spectateEvents), else straight ahead.
                if (SpectatorTargets.TryGetShotAim(remote.UserId, hand, out Vector3 hitPoint))
                {
                    Vector3 toHit = hitPoint - position;
                    if (toHit.sqrMagnitude > 0.01f) forward = toHit.normalized;
                }
                // Shown as a spectator diorama: the beams (made under KataConfig, outside the avatar
                // root) are shrunk with it.
                float dioramaScale = SpectatorDiorama.ScaleOf(remote.Root != null ? remote.Root.transform : null);
                int songBeams = Math.Min(count, BeamPoolSize);
                for (int i = 0; i < songBeams; i++)
                {
                    fx.Cycle = (fx.Cycle + 1) % fx.Beams.Length;
                    FireBeam(fx.Beams[fx.Cycle], fx.Prefab, position, forward, roll, dioramaScale);
                }
                if (IsAlive(fx.Muzzle)) fx.Muzzle.Play(position, forward, roll);
                if (remote.Guns[hand] != null) remote.Guns[hand].FireStart = Time.time;
                return;
            }

            // What the shot meets (Gun.Fire's miss branch): this player's thrown guns get pushed, and
            // the nearest thrown gun or platform bounces the beam (menu glass doesn't, see FindRicochet).
            // v2.51: this player's own guns are judged where the shooter saw them (rewound by the
            // shot's sample time), not where they are now; the live thin test only without a history.
            ThrownGunHit gunHit = FindThrownGunHitRewound(position, forward, sampleT, out bool judged);
            if (!judged)
            {
                gunHit = FindThrownGunHit(position, forward);
                liveFallbackTests++;
            }
            bool bounces = FindRicochet(position, forward, gunPart.position, gunHit, false, out Ricochet ricochet);

            int beams = Math.Min(count, BeamPoolSize);
            for (int i = 0; i < beams; i++)
            {
                fx.Cycle = (fx.Cycle + 1) % fx.Beams.Length; // BeamPool.GetBeam
                GunBeam beam = fx.Beams[fx.Cycle];
                FireBeam(beam, fx.Prefab, position, forward, roll);
                if (bounces) FireRicochetBeam(fx, beam, ricochet, position, forward);
                // With "gunHit" the shooter decides and tells us (HandleGunHit); without it (an older
                // server) the shot as drawn here decides, so the push still happens, never twice.
                if (gunHit.Gun != null && !MpSession.GunHitEnabled) PushThrownGun(gunHit.Gun, gunHit.Toy, gunHit.PushPoint, forward);
            }
            if (bounces)
            {
                ricochetsShown++;
                PlayRicochetSound(gunPart.position);
                PlayRicochetParticle(ricochet, forward, gunPart.rotation);
            }

            if (IsAlive(fx.Muzzle)) fx.Muzzle.Play(position, forward, roll);
            PlayBeamDust(local, hand, position, forward);
            if (remote.Guns[hand] != null) remote.Guns[hand].FireStart = Time.time; // the model's fire animation (UpdateGun)
        }

        /// <summary>Puts a watched in-song player's beams and muzzle flash on SongOnlyLayer (once: they are rebuilt with the avatar).</summary>
        private static void SongLayerShotFx(ShotFx fx)
        {
            for (int i = 0; i < fx.Beams.Length; i++)
            {
                GunBeam beam = fx.Beams[i];
                if (IsAlive(beam) && beam.gameObject.layer != SongOnlyLayer) SetLayerRecursive(beam.gameObject, SongOnlyLayer);
            }
            if (IsAlive(fx.Muzzle) && fx.Muzzle.gameObject.layer != SongOnlyLayer) SetLayerRecursive(fx.Muzzle.gameObject, SongOnlyLayer);
        }

        /// <summary>
        /// Gun.Fire's placement of a pooled beam, then GunBeam.Fire. Scale: the spectator diorama's (1
        /// otherwise), on the beam's size only. GunBeam.speed is per beam length (Gun.Fire's rebound
        /// cut keeps speed x length), so a shorter beam already moves slower in metres; scaling the
        /// speed too made it last 1 / scale times as long.
        /// </summary>
        private static void FireBeam(GunBeam beam, GunBeam prefab, Vector3 position, Vector3 forward, float roll, float scale = 1f)
        {
            if (!IsAlive(beam)) return;
            Transform t = beam.transform;
            t.position = position;
            t.forward = forward;
            Vector3 local = t.localEulerAngles;
            t.localRotation = Quaternion.Euler(local.x, local.y, roll);
            t.localScale = prefab.transform.localScale * scale;
            beam.speed = prefab.speed;
            beam.Fire();
        }

        // ── Rebounds and thrown guns (Gun.Fire's miss branch, Gun.OnThrownShootableHit) ──

        /// <summary>Where a remote shot bounces: the point, the surface normal, and how far from the firepoint.</summary>
        private struct Ricochet
        {
            public Vector3 Point;
            public Vector3 Normal;
            public float Distance;
            public string Surface; // debug
        }

        /// <summary>One of this player's thrown guns hit by a remote shot (Gun is null when none was).</summary>
        private struct ThrownGunHit
        {
            public Gun Gun;
            public ShootableToy Toy;
            /// <summary>Where the beam meets the gun, on the beam's own line (bounces are drawn here).</summary>
            public Vector3 Point;
            /// <summary>The same spot of the gun where the gun is now (pushes land here; = Point unless rewound).</summary>
            public Vector3 PushPoint;
            public float Distance;
            /// <summary>The thin beam hit the gun's box itself (false: only within ShotHitRadius of it).</summary>
            public bool Exact;
        }

        /// <summary>
        /// The nearest of this player's own thrown guns on the shot's line. Only this player's guns:
        /// each client simulates its own, so the others see the push through this player's poses.
        /// The line is tested against the colliders of the gun's thrownShootable (falling back to the
        /// solid box on GunX/tricks), whatever their layer.
        /// </summary>
        private static ThrownGunHit FindThrownGunHit(Vector3 position, Vector3 forward)
        {
            ThrownGunHit best = default;
            best.Distance = float.MaxValue;
            Ray ray = new Ray(position, forward);
            for (int h = 0; h < 2; h++)
            {
                Gun gun = h == 0 ? localGunL : localGunR;
                if (!IsThrown(gun)) continue;
                ShootableToy toy = gun.thrownShootable;
                if (!IsAlive(toy)) continue;
                if (!RaycastThrownGun(gun, toy, ray, best.Distance, out RaycastHit hit)) continue;
                best.Gun = gun;
                best.Toy = toy;
                best.Point = hit.point;
                best.PushPoint = hit.point;
                best.Distance = hit.distance;
                best.Exact = true;
            }
            return best;
        }

        // ── v2.51: own gun pose history and rewound hits ──

        /// <summary>
        /// Stores both guns' tricks/mesh poses with time t (the same server time as the pose being
        /// sent), dropping anything older than OwnGunHistoryKeepMs.
        /// </summary>
        private static void RecordOwnGunPoses(long t)
        {
            lastHistoryRecordMs = MpSession.LocalNowMs;
            for (int h = 0; h < 2; h++)
            {
                List<OwnGunPose> history = ownGunHistory[h];
                Gun gun = h == 0 ? localGunL : localGunR;
                if (!IsAlive(gun))
                {
                    history.Clear();
                    continue;
                }
                Transform pose = h == 0 ? GunPoseTransform(gun, ref localGunPoseL) : GunPoseTransform(gun, ref localGunPoseR);
                if (pose == null) continue;
                if (history.Count > 0)
                {
                    long last = history[history.Count - 1].T;
                    if (t < last) history.Clear();                                     // the clock stepped back
                    else if (t == last) history.RemoveAt(history.Count - 1);           // recorded twice this ms: keep the newer
                }
                history.Add(new OwnGunPose { T = t, Pos = pose.position, Rot = pose.rotation, Thrown = IsThrown(gun) });
                int drop = 0;
                while (drop < history.Count - 1 && history[drop].T < t - OwnGunHistoryKeepMs) drop++;
                if (drop > 0) history.RemoveRange(0, drop);
            }
        }

        /// <summary>
        /// The own gun's pose at time t, interpolated as the other players do (lerp / slerp between
        /// samples, the newest held past the end). False before the oldest sample or without one.
        /// </summary>
        private static bool OwnGunPoseAt(int hand, long t, out Vector3 pos, out Quaternion rot, out bool thrown)
        {
            pos = Vector3.zero;
            rot = Quaternion.identity;
            thrown = false;
            List<OwnGunPose> history = ownGunHistory[hand];
            if (history.Count == 0 || t < history[0].T) return false;
            for (int i = history.Count - 1; i >= 0; i--)
            {
                OwnGunPose a = history[i];
                if (a.T > t) continue;
                if (i == history.Count - 1)
                {
                    pos = a.Pos;
                    rot = a.Rot;
                    thrown = a.Thrown;
                    return true;
                }
                OwnGunPose b = history[i + 1];
                float f = b.T > a.T ? (float)(t - a.T) / (b.T - a.T) : 1f;
                pos = Vector3.Lerp(a.Pos, b.Pos, f);
                rot = Quaternion.Slerp(a.Rot, b.Rot, f);
                thrown = a.Thrown && b.Thrown;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Another player's shot on this player's own thrown guns, judged where that shooter saw them.
        /// The shot's sample time is the shooter's server time when they sent it (at most one pose
        /// interval after the press); they were drawing this player's poses RenderDelayMs behind
        /// that. So the gun is put back where it was at every step from (sampleT - RenderDelayMs -
        /// one interval) to (sampleT - RenderDelayMs), latest first, and the beam tested against its
        /// box there (fattened by ShotHitRadius). The gun must have been thrown then and still be now.
        /// judged = false when there's nothing to rewind with (no history covering that time, no box):
        /// the caller then falls back to the live test.
        /// </summary>
        private static ThrownGunHit FindThrownGunHitRewound(Vector3 position, Vector3 forward, long sampleT, out bool judged)
        {
            ThrownGunHit best = default;
            best.Distance = float.MaxValue;
            judged = false;

            long interval = Math.Max(1, (long)Math.Round(1000.0 / Math.Max(1, MpSession.PoseRateHz)));
            long newest = sampleT - RenderDelayMs;
            long oldest = newest - interval;

            for (int h = 0; h < 2; h++)
            {
                Gun gun = h == 0 ? localGunL : localGunR;
                if (!IsAlive(gun)) continue;
                BoxCollider box = ThrownHeadBox(gun, h);
                Transform poseNow = h == 0 ? GunPoseTransform(gun, ref localGunPoseL) : GunPoseTransform(gun, ref localGunPoseR);
                if (box == null || poseNow == null) continue;
                if (!BoxInPoseFrame(box, poseNow, out Vector3 boxCenter, out Quaternion boxRot, out Vector3 half)) continue;
                if (!OwnGunPoseAt(h, oldest, out _, out _, out _) && !OwnGunPoseAt(h, newest, out _, out _, out _)) continue;
                judged = true;
                if (!IsThrown(gun)) continue;

                for (int s = 0; s <= RewindSteps; s++)
                {
                    long t = newest - (newest - oldest) * s / RewindSteps;
                    if (!OwnGunPoseAt(h, t, out Vector3 p, out Quaternion q, out bool thrownThen) || !thrownThen) continue;
                    Vector3 center = p + q * boxCenter;
                    Quaternion rot = q * boxRot;
                    if (!BeamMeetsBox(position, forward, center, rot, half, best.Distance, out float distance, out bool exact)) continue;

                    Vector3 point = position + forward * distance;
                    ShootableToy toy = null;
                    try { toy = gun.thrownShootable; } catch { }
                    best.Gun = gun;
                    best.Toy = toy;
                    best.Point = point;
                    best.PushPoint = poseNow.position + poseNow.rotation * (Quaternion.Inverse(q) * (point - p));
                    best.Distance = distance;
                    best.Exact = exact;
                    break; // the latest time that hits
                }
            }
            if (best.Gun != null)
            {
                rewoundHits++;
                if (!best.Exact) grazeHits++;
            }
            return best;
        }

        /// <summary>
        /// A BoxCollider in the frame of a pose transform (its position and rotation only, no scale,
        /// matching what poses carry): centre, rotation and world-size half extents.
        /// </summary>
        private static bool BoxInPoseFrame(BoxCollider box, Transform pose, out Vector3 center, out Quaternion rot, out Vector3 half)
        {
            center = Vector3.zero;
            rot = Quaternion.identity;
            half = Vector3.zero;
            if (box == null || pose == null) return false;
            Transform t = box.transform;
            Quaternion inverse = Quaternion.Inverse(pose.rotation);
            center = inverse * (t.TransformPoint(box.center) - pose.position);
            rot = inverse * t.rotation;
            Vector3 scale = t.lossyScale;
            half = new Vector3(
                Mathf.Abs(box.size.x * scale.x) * 0.5f,
                Mathf.Abs(box.size.y * scale.y) * 0.5f,
                Mathf.Abs(box.size.z * scale.z) * 0.5f);
            return half.x > 0f || half.y > 0f || half.z > 0f;
        }

        /// <summary>
        /// Whether a beam (unit direction) meets a box, or passes within ShotHitRadius of it, before
        /// maxDistance. distance is where along the beam: the entry point on a real hit, otherwise the
        /// beam's closest approach to the box centre (kept inside the fattened box), so the point
        /// stays on the beam's own line either way.
        /// </summary>
        private static bool BeamMeetsBox(Vector3 origin, Vector3 dir, Vector3 center, Quaternion rot, Vector3 half, float maxDistance, out float distance, out bool exact)
        {
            distance = 0f;
            exact = false;
            float limit = Math.Min(maxDistance, ShotRayLength);
            Quaternion inverse = Quaternion.Inverse(rot);
            Vector3 o = inverse * (origin - center);
            Vector3 d = inverse * dir;

            if (Slab(o, d, half, out float enter, out float exit) && exit >= 0f && enter <= limit)
            {
                distance = Math.Max(enter, 0f);
                exact = true;
                return true;
            }

            Vector3 fat = half + new Vector3(ShotHitRadius, ShotHitRadius, ShotHitRadius);
            if (!Slab(o, d, fat, out enter, out exit) || exit < 0f || enter > limit) return false;
            float closest = Vector3.Dot(center - origin, dir);
            distance = Mathf.Clamp(closest, Math.Max(enter, 0f), exit);
            return distance <= limit;
        }

        /// <summary>Ray against an axis-aligned box at the origin (slab test): the entry and exit distances.</summary>
        private static bool Slab(Vector3 o, Vector3 d, Vector3 half, out float enter, out float exit)
        {
            enter = float.MinValue;
            exit = float.MaxValue;
            // Per axis, not the Vector3 indexer (not reliably there on the unhollowed struct).
            return SlabAxis(o.x, d.x, half.x, ref enter, ref exit)
                && SlabAxis(o.y, d.y, half.y, ref enter, ref exit)
                && SlabAxis(o.z, d.z, half.z, ref enter, ref exit);
        }

        private static bool SlabAxis(float o, float d, float half, ref float enter, ref float exit)
        {
            if (Math.Abs(d) < 1e-8f) return Math.Abs(o) <= half;
            float t1 = (-half - o) / d;
            float t2 = (half - o) / d;
            if (t1 > t2) { float swap = t1; t1 = t2; t2 = swap; }
            if (t1 > enter) enter = t1;
            if (t2 < exit) exit = t2;
            return enter <= exit;
        }

        /// <summary>
        /// v2.67, thrown-gun headshots only: the gun is out of the hand, either held in the throw
        /// (IsThrown) or flying back after it's released. GetCurrentTrick only reports Throw while the
        /// throw is held; once released the gun stays on physics and reels in (mRigidBodyReelIn 0 -> 1)
        /// until EndThrowTrick puts it back, so IsUsingPhysics covers the return (as in GunTricks.cs).
        /// returning is true for that second part.
        /// </summary>
        private static bool IsOutOfHand(Gun gun, out bool returning)
        {
            returning = false;
            if (IsThrown(gun)) return true;
            if (!IsAlive(gun)) return false;
            try
            {
                returning = gun.rigidBody != null && gun.IsUsingPhysics();
                return returning;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>The gun is out of the hand in a throw trick (Gun.GetCurrentTrick).</summary>
        private static bool IsThrown(Gun gun)
        {
            if (!IsAlive(gun)) return false;
            try
            {
                return gun.GetCurrentTrick() == Gun.Trick.Throw && gun.rigidBody != null;
            }
            catch
            {
                return false;
            }
        }

        private static bool RaycastThrownGun(Gun gun, ShootableToy toy, Ray ray, float maxDistance, out RaycastHit best)
        {
            best = default;
            bool found = false;
            float nearest = Math.Min(maxDistance, ShotRayLength);
            var colliders = toy.GetComponentsInChildren<Collider>(false);
            if (colliders == null || colliders.Length == 0)
            {
                Transform tricks = gun.transform.Find(GunColliderPath);
                if (tricks != null) colliders = tricks.GetComponents<Collider>();
            }
            if (colliders == null) return false;
            for (int i = 0; i < colliders.Length; i++)
            {
                Collider collider = colliders[i];
                if (collider == null || !collider.enabled || collider.isTrigger) continue;
                if (!collider.Raycast(ray, out RaycastHit hit, nearest)) continue;
                nearest = hit.distance;
                best = hit;
                found = true;
            }
            return found;
        }

        /// <summary>
        /// Gun.OnThrownShootableHit for a shot from another player: rigidBody.AddForceAtPosition(the
        /// shooter's forward x 100, the hit point, ForceMode.Force), with the shot's own forward
        /// standing in for the shooter's rewound firepoint. lastShotPosition is set as ShootableToy.OnHit does.
        /// </summary>
        private static void PushThrownGun(Gun gun, ShootableToy toy, Vector3 point, Vector3 forward)
        {
            try
            {
                Rigidbody body = gun.rigidBody;
                if (body == null) return;
                if (IsAlive(toy)) toy.lastShotPosition = point;
                body.AddForceAtPosition(forward * ThrownShotForce, point, ForceMode.Force);
                thrownGunHits++;
            }
            catch (Exception ex)
            {
                Log($"pushing a thrown gun failed: {ex.Message}");
            }
        }

        /// <summary>
        /// gunHit (v2.45): another player's shot hit one of this player's guns while thrown. The point
        /// comes in that gun's local space (the pose this player sends: tricks/mesh, kept while thrown),
        /// so it lands on the same spot of the gun however far it moved since. Nothing happens if the
        /// gun is already back in hand.
        /// </summary>
        private static void HandleGunHit(MpGunHit hit)
        {
            try
            {
                gunHitsReceived++;
                if (InSong()) return;
                int hand = hit.hand == "l" ? 0 : 1;
                Gun gun = hand == 0 ? localGunL : localGunR;
                if (!IsThrown(gun)) return;
                Transform pose = hand == 0 ? localGunPoseL : localGunPoseR;
                if (pose == null) pose = gun.transform;
                Vector3 point = pose.TransformPoint(new Vector3(hit.point[0], hit.point[1], hit.point[2]));
                Vector3 dir = new Vector3(hit.dir[0], hit.dir[1], hit.dir[2]);
                if (dir.sqrMagnitude < 1e-6f) return;
                ShootableToy toy = null;
                try { toy = gun.thrownShootable; } catch { }
                PushThrownGun(gun, toy, point, dir.normalized);
                Log($"gunHit: {hit.shooter ?? "?"} pushed my {hit.hand} gun");
            }
            catch (Exception ex)
            {
                Log($"gunHit failed: {ex.Message}");
            }
        }

        // ── This player's own shots on the other players (rebounds off their discs and guns, gunHit) ──

        /// <summary>The shot is worth checking: in a lobby, presence on, others shown, not in a song.</summary>
        private static bool LocalShotsInteract()
        {
            return MpSession.PresenceEnabled && MpSession.InLobby && Config.ShowOtherPlayers && remotes.Count > 0 && !InSong();
        }

        /// <summary>
        /// From the Gun.UpdateTrigger postfix: this gun fires this frame. Gun.Fire runs after
        /// UpdateTrigger in the same Gun.Update, and it can't be patched (PreciseTiming.cs), so the
        /// shot is looked at in LateTick, once native has drawn its beam.
        /// </summary>
        private static void QueueLocalShot(Gun gun)
        {
            if (SoloGunHitTest && !InSong())
            {
                int soloHand = HandOf(gun);
                if (soloHand >= 0) pendingSoloFrame[soloHand] = Time.frameCount;
            }
            if (!LocalShotsInteract()) return;
            int hand = HandOf(gun);
            if (hand < 0) return;
            pendingShotFrame[hand] = Time.frameCount;
        }

        /// <summary>From Main.OnLateUpdate: this frame's queued shots, after every Gun.Update.</summary>
        public static void LateTick()
        {
            try
            {
                TickSoloTest();
            }
            catch (Exception ex)
            {
                Log($"solo gun hit test failed: {ex.Message}");
            }

            for (int h = 0; h < 2; h++)
            {
                int frame = pendingShotFrame[h];
                if (frame < 0) continue;
                pendingShotFrame[h] = -1;
                if (frame != Time.frameCount) continue;
                Gun gun = h == 0 ? localGunL : localGunR;
                if (!IsAlive(gun)) continue;
                try
                {
                    HandleLocalShot(gun, h);
                }
                catch (Exception ex)
                {
                    Log($"own shot on other players failed: {ex.Message}");
                }
            }

            CheckThrownGunHeadshots();
            RememberRemoteGunPoses();

            try
            {
                ReapplySightColors();
            }
            catch (Exception ex)
            {
                Log($"remote sight colours failed: {ex.Message}");
            }
        }

        /// <summary>
        /// v2.51 solo test (SoloGunHitTest): records this player's own gun poses when no pose is being
        /// sent (offline, or outside a lobby), queues this frame's shots taken while a gun of theirs is
        /// thrown, and judges the ones that are due both ways (old: thin ray on the live gun; new:
        /// rewound and fattened, exactly as another player's shot is judged in PlayShot).
        /// </summary>
        private static void TickSoloTest()
        {
            if (!SoloGunHitTest)
            {
                if (soloShots.Count > 0) soloShots.Clear();
                return;
            }
            if (InSong()) return;
            FindLocalRig();

            long nowLocal = MpSession.LocalNowMs;
            long interval = Math.Max(1, (long)Math.Round(1000.0 / Math.Max(1, MpSession.PoseRateHz)));
            if (nowLocal - lastHistoryRecordMs >= interval) RecordOwnGunPoses(MpSession.ServerNowMs); // sends aren't recording

            for (int h = 0; h < 2; h++)
            {
                int frame = pendingSoloFrame[h];
                if (frame < 0) continue;
                pendingSoloFrame[h] = -1;
                if (frame != Time.frameCount) continue;
                if (!IsThrown(localGunL) && !IsThrown(localGunR)) continue;
                Gun gun = h == 0 ? localGunL : localGunR;
                if (!IsAlive(gun) || gun.firepoint == null) continue;
                soloShots.Add(new SoloShot
                {
                    Position = gun.firepoint.position,
                    Forward = gun.firepoint.forward,
                    // The shooter (this player) saw the gun live at the fire time; as a pose sample
                    // time that is fire time + RenderDelayMs, so the rewind lands back on it.
                    ShotT = MpSession.ServerNowMs + RenderDelayMs,
                    DueLocalMs = nowLocal + RenderDelayMs + 2 * Math.Max(0, SoloFakeLatencyMs)
                });
            }

            for (int i = 0; i < soloShots.Count; i++)
            {
                SoloShot shot = soloShots[i];
                if (shot.DueLocalMs > nowLocal) continue;
                soloShots.RemoveAt(i);
                i--;

                ThrownGunHit oldWay = FindThrownGunHit(shot.Position, shot.Forward);
                ThrownGunHit newWay = FindThrownGunHitRewound(shot.Position, shot.Forward, shot.ShotT, out bool judged);
                soloTested++;
                if (oldWay.Gun != null) soloOldHits++;
                if (newWay.Gun != null)
                {
                    soloNewHits++;
                    if (newWay.Exact) soloNewExact++;
                }
                string newText = !judged ? "no history" : (newWay.Gun != null ? $"hit{(newWay.Exact ? "" : " (within " + ShotHitRadius * 100f + " cm)")} at {newWay.Distance:F2} m" : "miss");
                Log($"solo gun hit test (+{RenderDelayMs + 2 * Math.Max(0, SoloFakeLatencyMs)} ms): old={(oldWay.Gun != null ? $"hit at {oldWay.Distance:F2} m" : "miss")} new={newText} [{soloTested} shots: old {soloOldHits}, new {soloNewHits}]");

                if (SoloGunHitPush && newWay.Gun != null && IsThrown(newWay.Gun))
                    PushThrownGun(newWay.Gun, newWay.Toy, newWay.PushPoint, shot.Forward);
            }
        }

        /// <summary>
        /// One of this player's shots, after native drew it:
        ///  - finds native's beam (the pooled beam that just left the firepoint, the miss pool in menus),
        ///    and whether native already bounced it (Gun.Fire cuts the beam to the hit: localScale.z
        ///    shorter than the prefab's)
        ///  - the nearest other player's disc or thrown gun copy on the beam's line (FindRicochet,
        ///    localShot), closer than native's own bounce
        ///  - a thrown gun copy hit there: gunHit to its owner, with the point in that gun's local space
        ///  - a bounce there: native's beam is cut to it, native's own rebound beam (if any, farther
        ///    away) is switched off, and a rebound beam from the gun's own miss pool leaves as in
        ///    Gun.Fire, with the ricochet particle. Native's particle at its own (farther) bounce point
        ///    has already played and stays
        /// Without native's beam (none found) the firepoint's line is used, for gunHit only.
        /// </summary>
        private static void HandleLocalShot(Gun gun, int hand)
        {
            Transform firepoint = gun.firepoint;
            if (firepoint == null) return;

            GunBeam main = FindNativeBeam(gun, firepoint.position, out Gun.BeamPool mainPool, out int mainIndex);
            Vector3 position = main != null ? main.transform.position : firepoint.position;
            Vector3 forward = main != null ? main.transform.forward : firepoint.forward;
            if (main == null) localBeamsNotFound++;

            float nativeDistance = float.MaxValue;
            GunBeam mainPrefab = mainPool != null ? mainPool.mPrefab : null;
            if (main != null && mainPrefab != null)
            {
                float cut = main.transform.localScale.z;
                if (cut < mainPrefab.transform.localScale.z - 1e-3f) nativeDistance = cut;
            }

            // gunHit: the nearest thrown gun copy in front of anything that stops the beam.
            bool found = FindRicochet(position, forward, gun.transform.position, default, true, out Ricochet ricochet);
            float stop = Math.Min(nativeDistance, found ? ricochet.Distance + 1e-3f : float.MaxValue);
            RemoteGunHit gunHit = FindRemoteGunHit(position, forward, stop);
            if (gunHit.Remote != null) SendGunHitFor(gunHit, forward);

            if (!found || ricochet.Distance >= nativeDistance || main == null || mainPrefab == null) return;

            // Native bounced farther away (menu glass behind the disc): its rebound beam goes.
            if (nativeDistance < float.MaxValue) HideNativeRebound(gun, mainPool, mainIndex, firepoint.position);

            Transform mt = main.transform;
            Vector3 scale = mainPrefab.transform.localScale;
            main.speed = scale.z / Math.Max(ricochet.Distance, 1e-4f) * mainPrefab.speed;
            scale.z = ricochet.Distance;
            mt.localScale = scale;

            Gun.BeamPool missPool = gun.mMissBeams;
            GunBeam missPrefab = missPool != null ? missPool.mPrefab : null;
            GunBeam beam = missPool != null ? missPool.GetBeam() : null;
            if (IsAlive(beam) && missPrefab != null)
            {
                Vector3 direction = Vector3.Reflect(forward, ricochet.Normal) + UnityEngine.Random.onUnitSphere * RicochetScatter;
                if (direction.sqrMagnitude > 1e-8f)
                {
                    Transform t = beam.transform;
                    t.position = ricochet.Point;
                    t.rotation = Quaternion.LookRotation(direction, Vector3.Cross(forward, direction));
                    t.localScale = missPrefab.transform.localScale;
                    beam.speed = missPrefab.speed;
                    beam.Fire();
                }
            }
            if (nativeDistance == float.MaxValue) PlayRicochetSound(gun.transform.position); // a native bounce already played it
            PlayRicochetParticle(ricochet, forward, gun.transform.rotation);
            localRebounds++;
        }

        /// <summary>
        /// The beam native just fired: of the current and previous beam in the gun's miss and success
        /// pools, the active one that starts at the firepoint (within NativeBeamMatchDistance) with the
        /// least travel. Null if none.
        /// </summary>
        private static GunBeam FindNativeBeam(Gun gun, Vector3 firepoint, out Gun.BeamPool pool, out int index)
        {
            pool = null;
            index = -1;
            GunBeam best = null;
            float bestTravel = float.MaxValue;
            Gun.BeamPool[] pools = { gun.mMissBeams, gun.mSuccessBeams };
            foreach (Gun.BeamPool candidate in pools)
            {
                if (candidate == null) continue;
                var beams = candidate.mBeams;
                if (beams == null || beams.Length == 0) continue;
                int cycle = candidate.mCycle;
                for (int back = 0; back < 2; back++)
                {
                    int i = ((cycle - back) % beams.Length + beams.Length) % beams.Length;
                    GunBeam beam = beams[i];
                    if (!IsAlive(beam) || !beam.gameObject.activeInHierarchy) continue;
                    if ((beam.transform.position - firepoint).sqrMagnitude > NativeBeamMatchDistance * NativeBeamMatchDistance) continue;
                    float travel = beam.mTravel;
                    if (travel >= bestTravel) continue;
                    bestTravel = travel;
                    best = beam;
                    pool = candidate;
                    index = i;
                }
            }
            return best;
        }

        /// <summary>
        /// Switches off the rebound beam native fired for this shot: the miss pool's beam right after
        /// the main one (or its current one when the main beam came from the success pool), if it is
        /// active and away from the firepoint.
        /// </summary>
        private static void HideNativeRebound(Gun gun, Gun.BeamPool mainPool, int mainIndex, Vector3 firepoint)
        {
            Gun.BeamPool missPool = gun.mMissBeams;
            if (missPool == null) return;
            var beams = missPool.mBeams;
            if (beams == null || beams.Length == 0) return;
            int i = mainPool != null && mainPool.Pointer == missPool.Pointer ? (mainIndex + 1) % beams.Length : missPool.mCycle;
            GunBeam beam = beams[i];
            if (!IsAlive(beam) || !beam.gameObject.activeSelf) return;
            if ((beam.transform.position - firepoint).sqrMagnitude <= NativeBeamMatchDistance * NativeBeamMatchDistance) return;
            beam.gameObject.SetActive(false);
        }

        /// <summary>gunHit to the gun copy's owner, at most once per GunHitSendCooldown per gun.</summary>
        private static void SendGunHitFor(RemoteGunHit hit, Vector3 forward)
        {
            if (!MpSession.GunHitEnabled) return;
            float now = Time.unscaledTime;
            if (now - hit.Remote.LastGunHitSent[hit.Hand] < GunHitSendCooldown) return;
            hit.Remote.LastGunHitSent[hit.Hand] = now;
            Vector3 local = hit.GunPart.InverseTransformPoint(hit.PushPoint); // v2.51: the spot on the gun, not on the beam
            MpSession.SendGunHit(hit.Remote.UserId, hit.Hand == 0 ? "l" : "r", local, forward.normalized);
            gunHitsSent++;
            Log($"gunHit: shot {hit.Remote.UserId}'s {(hit.Hand == 0 ? "left" : "right")} gun at {hit.Distance:F2} m");
        }

        /// <summary>
        /// What a shot bounces off, nearest first (Gun.Fire, Ghidra 2026-11-07):
        ///  - a thrown gun whose thrownShootable has shouldRicochet: at the hit point, normal =
        ///    normalize(shooter's gun position - gun position). For a remote shot that is one of this
        ///    player's own (gunHit) or a shown remote player's gun copy; for this player's own shot
        ///    only the copies (native already handles its own guns)
        ///  - a platform (KataConfig.groundDisc's CheckIntersection, normal = its up): every shown
        ///    disc copy, tested by moving the line into the copy's place (the copies are only shifted,
        ///    never turned), and for a remote shot this player's own platform too. A ghosted disc
        ///    (Fading discs) is skipped, as this player's own shots go through it then
        /// Menu glass (KataConfig.mRicochetRects) is left out on purpose: another player's beam goes
        /// through glass on this client, and for this player's own shots native handles glass.
        /// Gun.Fire checks them in that order; here the nearest wins, since a shot can cross several
        /// (another player's disc in front of this one's, say). The overdrive condition on the floor
        /// is song-only, and nothing here runs in songs.
        /// </summary>
        private static bool FindRicochet(Vector3 position, Vector3 forward, Vector3 shooterGun, ThrownGunHit gunHit, bool localShot, out Ricochet best)
        {
            best = default;
            best.Distance = float.MaxValue;
            bool found = false;

            if (!localShot && gunHit.Gun != null && IsAlive(gunHit.Toy) && gunHit.Toy.shouldRicochet)
            {
                Vector3 normal = shooterGun - gunHit.Toy.transform.position;
                if (normal.sqrMagnitude > 1e-8f)
                {
                    best = new Ricochet { Point = gunHit.Point, Normal = normal.normalized, Distance = gunHit.Distance, Surface = "my thrown gun" };
                    found = true;
                }
            }

            // Remote players' thrown gun copies (they bounce like a native thrown gun).
            if (LocalToyRicochets())
            {
                RemoteGunHit copyHit = FindRemoteGunHit(position, forward, best.Distance);
                if (copyHit.Remote != null)
                {
                    Vector3 normal = shooterGun - copyHit.GunPart.position;
                    if (normal.sqrMagnitude > 1e-8f)
                    {
                        best = new Ricochet { Point = copyHit.Point, Normal = normal.normalized, Distance = copyHit.Distance, Surface = copyHit.Remote.UserId + "'s thrown gun" };
                        found = true;
                    }
                }
            }

            KataConfig config = KataConfig.I;
            if (config == null) return found;

            DiscIntersectable disc = config.groundDisc;
            if (IsAlive(disc) && disc.gameObject.activeInHierarchy)
            {
                Vector3 up = disc.transform.up;
                if (!localShot) found |= TryDisc(disc, Vector3.zero, up, position, forward, "my platform", ref best);
                foreach (Remote remote in remotes.Values)
                {
                    if (remote.Root == null || !remote.Root.activeSelf || remote.InSong) continue;
                    if (remote.Disc == null || !remote.Disc.gameObject.activeInHierarchy) continue;
                    if (remote.Fade != null && remote.Fade.Swapped) continue;
                    found |= TryDisc(disc, remote.Root.transform.position, up, position, forward, remote.UserId + "'s platform", ref best);
                }
            }

            // No menu glass: other players' beams pass through it on this client.
            return found;
        }

        /// <summary>
        /// Whether thrown guns bounce shots: this player's own thrownShootable.shouldRicochet (the
        /// remote copies have no toy of their own; every player's gun comes from the same prefab).
        /// </summary>
        private static bool LocalToyRicochets()
        {
            Gun gun = IsAlive(localGunR) ? localGunR : localGunL;
            if (!IsAlive(gun)) return true;
            try
            {
                ShootableToy toy = gun.thrownShootable;
                return !IsAlive(toy) || toy.shouldRicochet;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>A remote player's thrown gun copy on a shot's line (Remote is null when none was).</summary>
        private struct RemoteGunHit
        {
            public Remote Remote;
            public int Hand;
            public Transform GunPart;
            /// <summary>Where the beam meets the gun copy, on the beam's own line (bounces are drawn here).</summary>
            public Vector3 Point;
            /// <summary>The same spot of the gun copy at its pose this frame (what gunHit is made from).</summary>
            public Vector3 PushPoint;
            public float Distance;
        }

        /// <summary>
        /// A remote player's gun counts as thrown when its pose is more than GunThrownDistance from
        /// that hand (the same test the glove uses). Both parts must be shown.
        /// </summary>
        private static bool RemoteGunThrown(Remote remote, int hand)
        {
            Transform gun = hand == 0 ? remote.LGun : remote.RGun;
            Transform handPart = hand == 0 ? remote.LHand : remote.RHand;
            if (gun == null || handPart == null) return false;
            if (!gun.gameObject.activeSelf || !handPart.gameObject.activeSelf) return false;
            return (gun.position - handPart.position).sqrMagnitude > GunThrownDistance * GunThrownDistance;
        }

        /// <summary>
        /// The nearest shown remote thrown gun copy on the line, closer than maxDistance. v2.51: tested
        /// against the copy's box (the GunX/tricks box copy) fattened by ShotHitRadius, at this frame's
        /// pose and SweepSteps poses back toward last frame's (poses come at 30 Hz, so a spinning copy
        /// jumps between frames), this frame's pose first. A copy without a BoxCollider falls back to
        /// its colliders' thin raycast. The point is on the beam's line; PushPoint is that spot of the
        /// gun at this frame's pose.
        /// </summary>
        private static RemoteGunHit FindRemoteGunHit(Vector3 position, Vector3 forward, float maxDistance)
        {
            RemoteGunHit best = default;
            float nearest = Math.Min(maxDistance, ShotRayLength);
            Ray ray = new Ray(position, forward);
            bool synced = false;
            foreach (Remote remote in remotes.Values)
            {
                if (remote.Root == null || !remote.Root.activeSelf || remote.InSong) continue;
                for (int h = 0; h < 2; h++)
                {
                    if (!RemoteGunThrown(remote, h)) continue;
                    Transform gun = h == 0 ? remote.LGun : remote.RGun;

                    BoxCollider box = RemoteGunBox(gun);
                    if (box != null && BoxInPoseFrame(box, gun, out Vector3 boxCenter, out Quaternion boxRot, out Vector3 half))
                    {
                        Vector3 posNow = gun.position;
                        Quaternion rotNow = gun.rotation;
                        bool sweep = remote.HasLastGun[h] && (remote.LastGunPos[h] - posNow).sqrMagnitude <= SweepMaxTravel * SweepMaxTravel;
                        int steps = sweep ? SweepSteps : 0;
                        for (int s = 0; s <= steps; s++)
                        {
                            float f = steps > 0 ? (float)s / steps : 0f; // 0 = this frame, 1 = last frame
                            Vector3 p = s == 0 ? posNow : Vector3.Lerp(posNow, remote.LastGunPos[h], f);
                            Quaternion q = s == 0 ? rotNow : Quaternion.Slerp(rotNow, remote.LastGunRot[h], f);
                            if (!BeamMeetsBox(position, forward, p + q * boxCenter, q * boxRot, half, nearest, out float distance, out bool exact)) continue;
                            Vector3 point = position + forward * distance;
                            nearest = distance;
                            best = new RemoteGunHit
                            {
                                Remote = remote,
                                Hand = h,
                                GunPart = gun,
                                Point = point,
                                PushPoint = posNow + rotNow * (Quaternion.Inverse(q) * (point - p)),
                                Distance = distance
                            };
                            if (s > 0) sweptHits++;
                            if (!exact) grazeHits++;
                            break; // the pose nearest this frame that hits
                        }
                        continue;
                    }

                    if (!synced)
                    {
                        Physics.SyncTransforms(); // the copies are moved by their transforms
                        synced = true;
                    }
                    var colliders = gun.GetComponentsInChildren<Collider>(false);
                    if (colliders == null) continue;
                    for (int i = 0; i < colliders.Length; i++)
                    {
                        Collider collider = colliders[i];
                        if (collider == null || !collider.enabled) continue;
                        if (!collider.Raycast(ray, out RaycastHit hit, nearest)) continue;
                        nearest = hit.distance;
                        best = new RemoteGunHit { Remote = remote, Hand = h, GunPart = gun, Point = hit.point, PushPoint = hit.point, Distance = hit.distance };
                    }
                }
            }
            return best;
        }

        /// <summary>The gun copy's solid box (the GunX/tricks box copy), or null.</summary>
        private static BoxCollider RemoteGunBox(Transform gun)
        {
            if (gun == null) return null;
            var boxes = gun.GetComponentsInChildren<BoxCollider>(false);
            if (boxes == null) return null;
            for (int i = 0; i < boxes.Length; i++)
            {
                BoxCollider box = boxes[i];
                if (box != null && box.enabled && !box.isTrigger) return box;
            }
            return null;
        }

        /// <summary>From LateTick, after everything this frame: each gun copy's pose, for next frame's sweep.</summary>
        private static void RememberRemoteGunPoses()
        {
            foreach (Remote remote in remotes.Values)
            {
                for (int h = 0; h < 2; h++)
                {
                    Transform gun = h == 0 ? remote.LGun : remote.RGun;
                    bool shown = remote.Root != null && remote.Root.activeSelf && gun != null && gun.gameObject.activeSelf;
                    remote.HasLastGun[h] = shown;
                    if (!shown) continue;
                    remote.LastGunPos[h] = gun.position;
                    remote.LastGunRot[h] = gun.rotation;
                }
            }
        }

        /// <summary>The native disc test on a copy shifted by offset: the line is moved back by it, the hit forward again.</summary>
        private static bool TryDisc(DiscIntersectable disc, Vector3 offset, Vector3 up, Vector3 position, Vector3 forward, string surface, ref Ricochet best)
        {
            if (!disc.CheckIntersection(position - offset, forward, out Vector3 point)) return false;
            point += offset;
            float distance = Vector3.Distance(position, point);
            if (distance >= best.Distance) return false;
            best = new Ricochet { Point = point, Normal = up, Distance = distance, Surface = surface };
            return true;
        }

        /// <summary>
        /// Gun.Fire's rebound for one beam: the beam already fired is cut to end at the hit
        /// (localScale.z = distance, speed x old z / distance), then the next rebound beam leaves the
        /// hit point along Reflect(beam forward, normal) + Random.onUnitSphere x 0.15, up =
        /// Cross(forward, that), with the miss prefab's scale and speed. Without a miss pool the
        /// success pool is used.
        /// </summary>
        private static void FireRicochetBeam(ShotFx fx, GunBeam first, Ricochet ricochet, Vector3 position, Vector3 forward)
        {
            Vector3 beamForward = forward;
            if (IsAlive(first))
            {
                Transform ft = first.transform;
                beamForward = ft.forward;
                Vector3 scale = ft.localScale;
                float distance = Vector3.Distance(position, ricochet.Point);
                if (distance > 1e-4f)
                {
                    first.speed = scale.z / distance * first.speed;
                    scale.z = distance;
                    ft.localScale = scale;
                }
            }

            GunBeam prefab;
            GunBeam beam;
            if (fx.MissBeams != null && fx.MissPrefab != null)
            {
                fx.MissCycle = (fx.MissCycle + 1) % fx.MissBeams.Length;
                beam = fx.MissBeams[fx.MissCycle];
                prefab = fx.MissPrefab;
            }
            else
            {
                fx.Cycle = (fx.Cycle + 1) % fx.Beams.Length;
                beam = fx.Beams[fx.Cycle];
                prefab = fx.Prefab;
            }
            if (!IsAlive(beam) || prefab == null) return;

            Vector3 direction = Vector3.Reflect(beamForward, ricochet.Normal) + UnityEngine.Random.onUnitSphere * RicochetScatter;
            if (direction.sqrMagnitude < 1e-8f) return;
            Transform t = beam.transform;
            t.position = ricochet.Point;
            t.rotation = Quaternion.LookRotation(direction, Vector3.Cross(forward, direction));
            t.localScale = prefab.transform.localScale;
            beam.speed = prefab.speed;
            beam.Fire();
        }

        /// <summary>
        /// Gun.Fire's rebound sound: KataConfig.emitterPool.PlayEvent("event:/gameplay/ricochet", the
        /// shooting gun's position). Logged once and given up on if it throws.
        /// </summary>
        private static void PlayRicochetSound(Vector3 gunPosition)
        {
            if (ricochetSoundFailed) return;
            try
            {
                KataConfig config = KataConfig.I;
                OneshotEmitterPool pool = config != null ? config.emitterPool : null;
                if (pool == null) return;
                pool.PlayEvent(RicochetSoundEvent, gunPosition);
            }
            catch (Exception ex)
            {
                ricochetSoundFailed = true;
                Log($"ricochet sound failed, not trying again: {ex.Message}");
            }
        }

        /// <summary>
        /// Gun.Fire's ricochet particle: ParticleInstantiator.CreateAndPlay(KataConfig.ricochetParticlePrefab,
        /// hit - forward x distance x 0.1, the shooting gun's rotation, no parent, 3, false, 1). Called by
        /// reflection, so a different signature only costs the particle (logged once).
        /// </summary>
        private static void PlayRicochetParticle(Ricochet ricochet, Vector3 forward, Quaternion gunRotation)
        {
            if (particleCallFailed) return;
            try
            {
                KataConfig config = KataConfig.I;
                GameObject prefab = config != null ? config.ricochetParticlePrefab : null;
                if (prefab == null) return;

                if (particleCreateAndPlay == null)
                {
                    Type type = typeof(KataConfig).Assembly.GetType("ParticleInstantiator");
                    if (type != null)
                    {
                        foreach (System.Reflection.MethodInfo m in type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                        {
                            if (m.Name == "CreateAndPlay" && m.GetParameters().Length == 7) { particleCreateAndPlay = m; break; }
                        }
                    }
                    if (particleCreateAndPlay == null)
                    {
                        particleCallFailed = true;
                        Log("ParticleInstantiator.CreateAndPlay (7 arguments) not found, rebounds show no particle");
                        return;
                    }
                }

                var ps = particleCreateAndPlay.GetParameters();
                Type modeType = ps[4].ParameterType;
                object mode = modeType.IsEnum ? Enum.ToObject(modeType, RicochetParticleMode) : Convert.ChangeType(RicochetParticleMode, modeType);
                Vector3 at = ricochet.Point - forward * (ricochet.Distance * 0.1f);
                particleCreateAndPlay.Invoke(null, new object[] { prefab, at, gunRotation, null, mode, false, 1f });
            }
            catch (Exception ex)
            {
                particleCallFailed = true;
                Log($"ricochet particle failed, not trying again: {ex.Message}");
            }
        }

        /// <summary>
        /// Gun.DoBeamDust's steps at another position: the shared dust system for that hand moved
        /// to the firepoint and pointed along the shot, the beam emitter shape, then a burst emitted
        /// at once. SetBeamEmitterShape is called on the local gun of the same hand, which picks
        /// the same system.
        /// </summary>
        private static void PlayBeamDust(Gun local, int hand, Vector3 position, Vector3 forward)
        {
            UGPUManager gpu = UGPUManager.I;
            if (gpu == null) return;
            GPUParticleSystem dust = hand == 0 ? gpu.beamDustLeft : gpu.beamDustRight;
            if (dust == null) return;

            Transform t = dust.transform;
            t.position = position;
            t.forward = forward;
            local.SetBeamEmitterShape((GPUParticleSystem.EmitterShape)BeamDustEmitterShape);
            if (!dust.gameObject.activeInHierarchy) return;
            dust.burstNum += BeamDustBurst;
            dust.Update();
        }

        /// <summary>
        /// This remote hand's effects, built on first use (or again if something destroyed them, e.g.
        /// a scene change took the muzzle flash's parent). Null while the local gun isn't set up yet.
        /// </summary>
        private static ShotFx EnsureShotFx(Remote remote, int hand, Gun local)
        {
            ShotFx fx = remote.Fx[hand];
            if (fx != null && ShotFxAlive(fx)) return fx;
            if (fx != null)
            {
                Log($"{remote.UserId} {HandName(hand)}: shot effects were destroyed, rebuilding");
                DestroyShotFx(fx);
                remote.Fx[hand] = null;
            }

            KataConfig config = KataConfig.I;
            GunBeam prefab = local.successBeamPrefab;
            if (config == null || prefab == null) return null;

            fx = new ShotFx { Prefab = prefab, Beams = new GunBeam[BeamPoolSize] };
            try
            {
                // The texture first, so the beams' materials can use it from the start.
                if (!PaintBeamTexture(fx, RemoteGunColor(remote, hand)))
                {
                    Log($"{remote.UserId} {HandName(hand)}: no beam texture yet, beams keep the prefab look");
                }

                // Gun.SetUp: Instantiate under KataConfig, Init, hidden until fired.
                for (int i = 0; i < BeamPoolSize; i++)
                {
                    GunBeam beam = UnityEngine.Object.Instantiate<GunBeam>(prefab, config.transform);
                    beam.name = $"MpBeam {HandName(hand)} {remote.UserId}";
                    beam.Init();
                    UseBeamMaterials(fx, beam);
                    beam.gameObject.SetActive(false);
                    fx.Beams[i] = beam;
                }

                // The rebound beams: the same, from the miss prefab (Gun.SetUp's mMissBeams).
                GunBeam missPrefab = local.missBeamPrefab;
                if (missPrefab != null)
                {
                    fx.MissPrefab = missPrefab;
                    fx.MissBeams = new GunBeam[BeamPoolSize];
                    for (int i = 0; i < BeamPoolSize; i++)
                    {
                        GunBeam beam = UnityEngine.Object.Instantiate<GunBeam>(missPrefab, config.transform);
                        beam.name = $"MpRicochetBeam {HandName(hand)} {remote.UserId}";
                        beam.Init();
                        UseBeamMaterials(fx, beam);
                        beam.gameObject.SetActive(false);
                        fx.MissBeams[i] = beam;
                    }
                }

                // Gun.CreateMuzzleFlash: under instantiateParent, linked to the local gun of the
                // same hand for its colour slot.
                if (local.muzzleFlashPrefab != null)
                {
                    Transform parent = config.instantiateParent;
                    MuzzleFlash muzzle = parent != null
                        ? UnityEngine.Object.Instantiate<MuzzleFlash>(local.muzzleFlashPrefab, parent)
                        : UnityEngine.Object.Instantiate<MuzzleFlash>(local.muzzleFlashPrefab);
                    muzzle.name = $"MpMuzzleFlash {HandName(hand)} {remote.UserId}";
                    muzzle.mGun = local;
                    muzzle.UpdateColor();
                    fx.Muzzle = muzzle;
                }

                remote.Fx[hand] = fx;
                Log($"{remote.UserId} {HandName(hand)}: shot effects built ({BeamPoolSize} beams, rebound beams={fx.MissBeams != null}, muzzle flash={fx.Muzzle != null}, texture={fx.Texture != null})");
                return fx;
            }
            catch (Exception ex)
            {
                MelonLogger.Log($"[MpPresence] building shot effects for {remote.UserId} {HandName(hand)} failed: {ex}");
                DestroyShotFx(fx);
                return null;
            }
        }

        /// <summary>
        /// TargetColorSetter.GetBeamMaterial with this player's texture: each beam quad gets a copy
        /// of its own material (one copy per source material, shared by the pool) with mainTexture
        /// set. The noise line keeps its shared white material, as on the game's own beams.
        /// </summary>
        private static void UseBeamMaterials(ShotFx fx, GunBeam beam)
        {
            if (fx.Texture == null) return;
            var meshes = beam.meshes;
            if (meshes == null) return;
            for (int i = 0; i < meshes.Length; i++)
            {
                MeshRenderer quad = meshes[i];
                if (quad == null) continue;
                Material source = quad.sharedMaterial;
                if (source == null) continue;
                if (!fx.Materials.TryGetValue(source.Pointer, out Material copy) || copy == null)
                {
                    copy = new Material(source) { mainTexture = fx.Texture };
                    copy.hideFlags = HideFlags.DontUnloadUnusedAsset; // only the mod holds it between shots
                    fx.Materials[source.Pointer] = copy;
                }
                quad.sharedMaterial = copy;
            }
        }

        /// <summary>
        /// Paints fx.Texture in color, the way TargetColorSetter makes the player's own beam textures
        /// (checked in game 2026-10-29): CreateTexturesBeam needs an existing texture (it doesn't
        /// make one), so the first time the native one is copied, then CreateTexturesBeam and
        /// ShiftTextureColors (from beamTextureRed) repaint it. Only repainted when the colour changes.
        /// </summary>
        private static bool PaintBeamTexture(ShotFx fx, Color color)
        {
            string key = $"{color.r:F3},{color.g:F3},{color.b:F3}";
            if (fx.Texture != null && key == fx.TextureColorKey) return true;

            TargetColorSetter setter = TargetColorSetter.I;
            if (setter == null) return false;

            if (fx.Texture == null)
            {
                RenderTexture source = setter.mBeamTextureRight != null ? setter.mBeamTextureRight : setter.mBeamTextureLeft;
                if (source == null) return false;
                fx.Texture = UnityEngine.Object.Instantiate<RenderTexture>(source);
                fx.Texture.name = "MpBeamTexture";
                fx.Texture.hideFlags = HideFlags.DontUnloadUnusedAsset;
            }

            RenderTexture texture = fx.Texture;
            setter.CreateTexturesBeam(color, ref texture);
            if (texture != null && texture.Pointer != fx.Texture.Pointer)
            {
                // The game handed back a different texture: use that one everywhere.
                UnityEngine.Object.Destroy(fx.Texture);
                fx.Texture = texture;
                fx.Texture.hideFlags = HideFlags.DontUnloadUnusedAsset;
                foreach (Material material in fx.Materials.Values)
                {
                    if (material != null) material.mainTexture = texture;
                }
            }
            if (setter.beamTextureRed != null) setter.ShiftTextureColors(color, setter.beamTextureRed, fx.Texture);

            fx.TextureColorKey = key;
            return true;
        }

        /// <summary>That player's gun colour for one hand (0 = left), with the same defaults as their gun models.</summary>
        private static Color RemoteGunColor(Remote remote, int hand)
        {
            MpPlayerState player = MpSession.Lobby?.FindPlayer(remote.UserId);
            MpGunColors colors = player != null ? player.gunColors : null;
            if (hand == 0) return ToColor(colors != null ? colors.left : null, DefaultLeftColor);
            return ToColor(colors != null ? colors.right : null, DefaultRightColor);
        }

        private static bool ShotFxAlive(ShotFx fx)
        {
            if (fx.Beams == null) return false;
            for (int i = 0; i < fx.Beams.Length; i++)
            {
                if (!IsAlive(fx.Beams[i])) return false;
            }
            if (fx.MissBeams != null)
            {
                for (int i = 0; i < fx.MissBeams.Length; i++)
                {
                    if (!IsAlive(fx.MissBeams[i])) return false;
                }
            }
            return fx.Muzzle == null || IsAlive(fx.Muzzle);
        }

        private static void DestroyShotFx(ShotFx fx)
        {
            if (fx == null) return;
            try
            {
                if (fx.Beams != null)
                {
                    foreach (GunBeam beam in fx.Beams)
                    {
                        if (IsAlive(beam)) UnityEngine.Object.Destroy(beam.gameObject);
                    }
                }
                if (fx.MissBeams != null)
                {
                    foreach (GunBeam beam in fx.MissBeams)
                    {
                        if (IsAlive(beam)) UnityEngine.Object.Destroy(beam.gameObject);
                    }
                }
                if (IsAlive(fx.Muzzle)) UnityEngine.Object.Destroy(fx.Muzzle.gameObject);
                foreach (Material material in fx.Materials.Values)
                {
                    if (IsAlive(material)) UnityEngine.Object.Destroy(material);
                }
                if (IsAlive(fx.Texture)) UnityEngine.Object.Destroy(fx.Texture);
            }
            catch (Exception ex)
            {
                Log($"destroying shot effects failed: {ex.Message}");
            }
            fx.Materials.Clear();
            fx.Beams = null;
            fx.MissBeams = null;
            fx.Muzzle = null;
            fx.Texture = null;
        }

        private static string HandName(int hand)
        {
            return hand == 0 ? "L" : "R";
        }

        /// <summary>TorsoTrack.Update on the interpolated remote head and hands.</summary>
        private static void UpdateBody(Remote remote, float dt)
        {
            if (!curHas[PartHead])
            {
                remote.BodyInit = false;
                return;
            }

            Vector3 head = curPos[PartHead];
            Vector3 dir = curRot[PartHead] * Vector3.forward;
            if (curHas[PartLHand]) dir += curPos[PartLHand] - head;
            if (curHas[PartRHand]) dir += curPos[PartRHand] - head;
            dir.y = 0f;

            Quaternion target = dir.sqrMagnitude > 0.000001f ? Quaternion.LookRotation(dir.normalized) : remote.BodyRot;

            if (!remote.BodyInit)
            {
                remote.BodyInit = true;
                remote.BodyPos = head;
                remote.BodyRot = target;
                return;
            }

            float t = Mathf.Clamp01(dt * TorsoFollowRate);
            remote.BodyPos = Vector3.Lerp(remote.BodyPos, head, t);
            remote.BodyRot = Quaternion.Slerp(remote.BodyRot, target, t);
        }

        private static void ApplyColors(Remote remote, MpPlayerState player)
        {
            Color left = DefaultLeftColor;
            Color right = DefaultRightColor;
            if (player != null && player.gunColors != null)
            {
                left = ToColor(player.gunColors.left, DefaultLeftColor);
                right = ToColor(player.gunColors.right, DefaultRightColor);
            }
            else if (IsReplayPlayer(remote))
            {
                Replays.TryGetGunColors(out left, out right); // the colours saved in the recording
            }

            string key = $"{left.r:F3},{left.g:F3},{left.b:F3}|{right.r:F3},{right.g:F3},{right.b:F3}";
            if (key == remote.AppliedColorKey) return;
            remote.AppliedColorKey = key;

            foreach (Material mat in remote.TintLeft) if (mat != null) mat.SetColor("_Color", left);
            foreach (Material mat in remote.TintRight) if (mat != null) mat.SetColor("_Color", right);

            // v2.49: native gun models, as GunModel.UpdateColor does it (a property block on _Color,
            // which wins over the material tints above).
            ApplyGunRigColors(remote.Guns[0], left, right);
            ApplyGunRigColors(remote.Guns[1], right, left);
        }

        /// <summary>
        /// GunModel.UpdateColor (Ghidra 2026-11-10) on a remote native gun: gunMetalMeshes,
        /// gunGlowMeshes and tintedParticles' renderers get this gun's colour, otherGunMetalMeshes and
        /// otherGunGlowMeshes the other hand's, through a MaterialPropertyBlock on _Color (string
        /// literal 5740, as SetMaterialColor). Then the muzzle at rest, as Muzzle.UpdateMuzzle with
        /// mMuzzle = 0: offColor = colour x 0.5 (alpha kept) on every renderer under it; set last, since
        /// the game sets it every frame after the colour change.
        /// v2.61: the form indicator gets the own colour too (formIndicator.color = own; its materials,
        /// GunFormIndicator / GunMuzzle / GunMuzzleGlow, are orange in the asset and the game only colours
        /// them through a property block, which a copy doesn't keep). The muzzle and form colours are
        /// kept on the rig and re-applied every frame by ReapplySightColors.
        /// </summary>
        private static void ApplyGunRigColors(GunRig rig, Color own, Color other)
        {
            if (rig == null) return;
            if (gunBlock == null) gunBlock = new MaterialPropertyBlock();
            rig.OwnColor = own;
            rig.MuzzleColor = new Color(own.r * MuzzleOffFactor, own.g * MuzzleOffFactor, own.b * MuzzleOffFactor, own.a);
            rig.HasColor = true;
            SetRendererColor(rig.Own, own);
            SetRendererColor(rig.Other, other);
            SetRendererColor(rig.Form, rig.OwnColor);
            SetRendererColor(rig.Muzzle, rig.MuzzleColor);
        }

        /// <summary>
        /// v2.61, from LateTick (after every Animator): the muzzle and form indicator colours again on
        /// every shown remote gun, as the game sets them every frame (Muzzle.UpdateMuzzle,
        /// FormIndicator.UpdateForm), so an Animator writing _Color (muzzle_appear / muzzle_disappear /
        /// muzzle_loop) can't leave them at the asset's orange.
        /// </summary>
        private static void ReapplySightColors()
        {
            if (remotes.Count == 0) return;
            if (gunBlock == null) gunBlock = new MaterialPropertyBlock();
            foreach (Remote remote in remotes.Values)
            {
                if (remote.Root == null || !remote.Root.activeSelf) continue;
                for (int h = 0; h < 2; h++)
                {
                    GunRig rig = remote.Guns[h];
                    if (rig == null || !rig.HasColor) continue;
                    SetRendererColor(rig.Form, rig.OwnColor);
                    SetRendererColor(rig.Muzzle, rig.MuzzleColor);
                }
            }
        }

        private static void SetRendererColor(List<Renderer> renderers, Color color)
        {
            if (renderers.Count == 0) return;
            gunBlock.Clear();
            gunBlock.SetColor(ColorProperty, color);
            for (int i = 0; i < renderers.Count; i++)
            {
                if (renderers[i] != null) renderers[i].SetPropertyBlock(gunBlock);
            }
        }

        private static Color ToColor(float[] c, Color fallback)
        {
            if (c == null || c.Length < 3) return fallback;
            return new Color(Mathf.Clamp01(c[0]), Mathf.Clamp01(c[1]), Mathf.Clamp01(c[2]), 1f);
        }

        private static void SetVisible(Remote remote, bool visible)
        {
            if (remote.Root != null && remote.Root.activeSelf != visible) remote.Root.SetActive(visible);
        }

        // ── Avatars ──

        private static bool BuildAvatar(Remote remote)
        {
            if (!EnsureTemplates()) return false;

            try
            {
                if (avatarHolder == null)
                {
                    avatarHolder = new GameObject("MpPresenceAvatars");
                    UnityEngine.Object.DontDestroyOnLoad(avatarHolder);
                }

                GameObject root = new GameObject("MpAvatar " + remote.UserId);
                root.transform.SetParent(avatarHolder.transform, false);
                remote.Root = root;

                // v2.44: each slot from the template its key names, or the default.
                remote.Head = CopyPart(TemplateFor(remote, MpCosmetics.SlotHead, tplHead), root, "Head");
                remote.Body = CopyPart(TemplateFor(remote, MpCosmetics.SlotBody, tplBody), root, "Body");
                remote.LHand = CopyPart(tplHandL, root, "HandL");
                remote.RHand = CopyPart(tplHandR, root, "HandR");
                GameObject gunTplL = TemplateFor(remote, MpCosmetics.SlotLGun, tplGunL);
                GameObject gunTplR = TemplateFor(remote, MpCosmetics.SlotRGun, tplGunR);
                remote.LGun = CopyPart(gunTplL, root, "GunL");
                remote.RGun = CopyPart(gunTplR, root, "GunR");
                remote.LFire = remote.LGun.Find(FirepointName);
                remote.RFire = remote.RGun.Find(FirepointName);
                remote.Hands[0] = MakeHandRig(remote.LHand);
                remote.Hands[1] = MakeHandRig(remote.RHand);
                remote.Guns[0] = MakeGunRig(remote.LGun, gunTplL);
                remote.Guns[1] = MakeGunRig(remote.RGun, gunTplR);
                remote.Disc = CopyDisc(root);
                remote.NameHeadset = CreateNameLabel(root, "NameHeadset", remote.OwnedMaterials);
                remote.NameSpectator = CreateNameLabel(root, "NameSpectator", remote.OwnedMaterials);
                remote.AppliedName = null;
                remote.NameFontApplied = HasGameFont(remote.NameHeadset) && HasGameFont(remote.NameSpectator);

                CollectGunMaterials(remote.LGun, remote.TintLeft, remote.OwnedMaterials);
                CollectGunMaterials(remote.RGun, remote.TintRight, remote.OwnedMaterials);
                CollectAvatarTints(remote.Head, remote);
                CollectAvatarTints(remote.Body, remote);
                remote.AppliedColorKey = null;

                Log($"avatar built for {remote.UserId} ({remote.TintLeft.Count}+{remote.TintRight.Count} tinted materials, models {KeysDump(remote.BuiltKeys)})");
                return true;
            }
            catch (Exception ex)
            {
                MelonLogger.Log($"[MpPresence] building the avatar for {remote.UserId} failed: {ex}");
                DestroyAvatar(remote);
                return false;
            }
        }

        private static Transform CopyPart(GameObject template, GameObject root, string name)
        {
            GameObject part = GameObject.Instantiate(template, root.transform);
            part.name = name;
            part.SetActive(false); // shown once it has a pose
            return part.transform;
        }

        /// <summary>Gives every gun renderer its own materials and keeps the tinted ones.</summary>
        private static void CollectGunMaterials(Transform gun, List<Material> tinted, List<Material> owned)
        {
            if (gun == null) return;
            var renderers = gun.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null) continue;
                var mats = renderer.materials; // instantiates this renderer's own copies
                for (int j = 0; j < mats.Length; j++)
                {
                    Material mat = mats[j];
                    if (mat == null) continue;
                    owned.Add(mat);
                    if (IsTintedMaterial(mat.name)) tinted.Add(mat);
                }
            }
        }

        /// <summary>
        /// Heads and bodies (v2.44): the parts the game colours by object name (colorleft/glowleft,
        /// colorright/glowright) get this avatar's own material copies, coloured per side.
        /// </summary>
        private static void CollectAvatarTints(Transform part, Remote remote)
        {
            if (part == null) return;
            var renderers = part.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null) continue;
                string name = renderer.gameObject.name;
                List<Material> tint = StartsWithAny(name, LeftTintObjects) ? remote.TintLeft : (StartsWithAny(name, RightTintObjects) ? remote.TintRight : null);
                if (tint == null) continue;
                var mats = renderer.materials; // this renderer's own copies
                for (int j = 0; j < mats.Length; j++)
                {
                    Material mat = mats[j];
                    if (mat == null) continue;
                    remote.OwnedMaterials.Add(mat);
                    if (mat.HasProperty(ColorProperty)) tint.Add(mat);
                }
            }
        }

        private static bool StartsWithAny(string name, string[] prefixes)
        {
            if (name == null) return false;
            foreach (string prefix in prefixes)
            {
                if (name.StartsWith(prefix, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static bool IsTintedMaterial(string name)
        {
            if (name == null) return false;
            foreach (string prefix in TintedMaterialPrefixes)
            {
                if (name.StartsWith(prefix, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static void DestroyAvatar(Remote remote)
        {
            for (int hand = 0; hand < 2; hand++)
            {
                DestroyShotFx(remote.Fx[hand]);
                remote.Fx[hand] = null;
            }
            remote.LFire = remote.RFire = null;
            for (int hand = 0; hand < 2; hand++)
            {
                remote.Hands[hand] = null;
                remote.Guns[hand] = null; // its renderers and transforms go with the root
            }

            foreach (Material mat in remote.OwnedMaterials)
            {
                if (mat != null) UnityEngine.Object.Destroy(mat);
            }
            remote.OwnedMaterials.Clear();
            remote.TintLeft.Clear();
            remote.TintRight.Clear();
            remote.AppliedColorKey = null;

            ResetDiscFade(remote, false); // the disc goes with the root
            ResetDiscShade(remote);       // its overlays too

            if (remote.Root != null) UnityEngine.Object.Destroy(remote.Root);
            remote.Root = null;
            remote.Head = remote.Body = remote.LHand = remote.RHand = remote.LGun = remote.RGun = null;
            remote.Disc = null;
            remote.NameHeadset = remote.NameSpectator = null;
            remote.AppliedName = null;
            remote.NameFontApplied = false;
            remote.SongLook = false;
            remote.SongHiddenRenderers.Clear(); // destroyed with the root
            remote.BodyInit = false;
            remote.HeadshotStart = -1f;
            remote.HeadshotRenderers = null; // destroyed with the root
            for (int s = 0; s < remote.BuiltKeys.Length; s++) remote.BuiltKeys[s] = null;
        }

        private static void DestroyAll(string reason)
        {
            foreach (Remote remote in remotes.Values) DestroyAvatar(remote);
            remotes.Clear();
            Log($"all avatars removed ({reason})");
        }

        private static void HideAndClearAll()
        {
            foreach (Remote remote in remotes.Values)
            {
                SetVisible(remote, false);
                remote.Present = false;
                remote.Samples.Clear();
                remote.BodyInit = false;
                remote.ResetShots();
                EndHeadshotFx(remote);
                ResetDiscFade(remote, true);
            }
            if (remotes.Count > 0) Log("song started, avatars hidden");
        }

        // ── Layout ──

        private static Vector2 SpotOf(int seat)
        {
            return seat >= 0 && seat < Spots.Length ? Spots[seat] : Vector2.zero;
        }

        /// <summary>Spot number shown in the docs (seat + 1), or 0 for no seat.</summary>
        private static int SpotNumber(int seat)
        {
            return seat >= 0 && seat < Spots.Length ? seat + 1 : 0;
        }

        /// <summary>
        /// Where a remote player's whole avatar (and disc) is shifted to: their spot minus ours, so
        /// our own spot lands where we stand and the grid looks the same from every seat.
        /// </summary>
        private static Vector3 LayoutOffset(int seat, int mySeat)
        {
            Vector2 theirs = SpotOf(seat);
            Vector2 mine = SpotOf(mySeat);
            return new Vector3((theirs.x - mine.x) * SpotSpacing, 0f, (theirs.y - mine.y) * SpotSpacing);
        }

        // ── Discs ──

        /// <summary>
        /// Every DiscCheckSeconds (outside songs): finds the environment's platform and, when it is a
        /// different object from last time (or gone), rebuilds the disc template and every copy. A
        /// failed build isn't retried until the platform object changes.
        /// </summary>
        private static void CheckDisc()
        {
            if (Time.unscaledTime < nextDiscCheck) return;
            nextDiscCheck = Time.unscaledTime + DiscCheckSeconds;

            GameObject source = null;
            try
            {
                source = GameObject.Find(DiscPath);
            }
            catch (Exception ex)
            {
                Log($"disc lookup failed: {ex.Message}");
            }

            IntPtr pointer = source != null ? source.Pointer : IntPtr.Zero;
            if (pointer == discSource) return;
            discSource = pointer;

            DestroyDiscTemplate();
            if (source != null)
            {
                try
                {
                    BuildDiscTemplate(source);
                    Log($"disc template built from {DiscPath}");
                }
                catch (Exception ex)
                {
                    MelonLogger.Log($"[MpPresence] building the disc template failed: {ex}");
                    DestroyDiscTemplate();
                }
            }
            else
            {
                Log($"no {DiscPath} in this environment, players get no disc");
            }

            foreach (Remote remote in remotes.Values)
            {
                if (remote.Root == null) continue;
                ResetDiscFade(remote, false); // its disc is replaced below
                ResetDiscShade(remote);
                if (remote.Disc != null) UnityEngine.Object.Destroy(remote.Disc.gameObject);
                remote.Disc = CopyDisc(remote.Root);
                remote.SongLook = false; // v2.53: an in-song avatar's new disc gets the song look again
            }
        }

        /// <summary>
        /// A stripped copy of the platform holding its exact world pose (template root at the
        /// origin), so a copy under an avatar root lands at the local platform's place plus the
        /// grid offset. Materials stay shared with the scene so the reactive shaders keep working.
        /// </summary>
        private static void BuildDiscTemplate(GameObject source)
        {
            discHolder = new GameObject("MpPresenceDiscTemplate");
            discHolder.SetActive(false); // nothing copied under it ever runs Awake
            UnityEngine.Object.DontDestroyOnLoad(discHolder);

            tplDisc = new GameObject("TplDisc");
            tplDisc.transform.SetParent(discHolder.transform, false);

            Transform src = source.transform;
            GameObject copy = GameObject.Instantiate(source, tplDisc.transform);
            copy.name = source.name;
            copy.SetActive(true);
            copy.transform.localPosition = src.position;
            copy.transform.localRotation = src.rotation;
            copy.transform.localScale = src.lossyScale;

            Strip(copy);

            // The platform's collider is a sibling (Static/GroundCollider), copied at its world pose
            // like the mesh. No Rigidbody: the disc only moves when the seats change.
            discCollider = false;
            GameObject colliderSource = null;
            try
            {
                colliderSource = GameObject.Find(DiscColliderPath);
            }
            catch (Exception ex)
            {
                Log($"disc collider lookup failed: {ex.Message}");
            }
            BoxCollider box = colliderSource != null ? colliderSource.GetComponent<BoxCollider>() : null;
            discCollider = AddColliderCopy(tplDisc, null, box, "Collider");
            if (!discCollider) Log($"no {DiscColliderPath} BoxCollider, discs get no collider");
        }

        private static Transform CopyDisc(GameObject root)
        {
            if (tplDisc == null || root == null) return null;
            GameObject disc = GameObject.Instantiate(tplDisc, root.transform);
            disc.name = "Disc";
            return disc.transform;
        }

        private static void DestroyDiscTemplate()
        {
            if (discHolder != null) UnityEngine.Object.Destroy(discHolder);
            discHolder = null;
            tplDisc = null;
            discCollider = false;
        }

        // ── Fading discs that hide a menu button ──

        /// <summary>
        /// Refreshes the button list when due and, when a blocking check is due, collects this
        /// check's target points (visible buttons in front of the headset). True when the discs
        /// should be tested this frame.
        /// </summary>
        private static bool PrepareBlockCheck(Transform eye)
        {
            float now = Time.unscaledTime;
            if (now >= nextButtonRefresh)
            {
                nextButtonRefresh = now + ButtonRefreshSeconds;
                RefreshMenuButtons();
            }

            if (now < nextBlockCheck) return false;
            nextBlockCheck = now + BlockCheckSeconds;

            buttonPoints.Clear();
            Vector3 eyePos = eye.position;
            Vector3 forward = eye.forward;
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
            return true;
        }

        /// <summary>Every GunButton in the scene with a collider (on itself, or else a child).</summary>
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
                    if (collider == null) collider = button.gameObject.GetComponentInChildren<Collider>(true);
                    if (collider == null) continue;
                    menuButtons.Add(new MenuButton { Button = button, Collider = collider });
                }
            }
            catch (Exception ex)
            {
                if (!loggedButtonRefreshError)
                {
                    loggedButtonRefreshError = true;
                    MelonLogger.Log($"[MpPresence] finding the menu buttons failed: {ex}");
                }
            }
        }

        /// <summary>
        /// Per frame for a shown avatar: builds the disc's fade state when needed, tests it against
        /// this check's button points when one is due, and moves the fade toward its target.
        /// </summary>
        private static void UpdateDiscFade(Remote remote, bool check, Vector3 eyePos)
        {
            if (remote.Disc == null)
            {
                ResetDiscFade(remote, false);
                return;
            }

            // A ghost destroyed behind our back (an asset unload) would swap the disc to a missing
            // material (pink): rebuild the state, putting the scene's materials back first if swapped.
            if (remote.Fade != null && remote.Fade.Disc == remote.Disc && remote.Fade.Ghost == null)
            {
                Log($"{remote.UserId}'s disc ghost material was destroyed, rebuilding its fade");
                ResetDiscFade(remote, true);
            }

            if (remote.Fade == null || remote.Fade.Disc != remote.Disc)
            {
                ResetDiscFade(remote, false);
                remote.Fade = MakeDiscFade(remote.Disc);
                if (remote.Fade == null) return;
            }

            DiscFade fade = remote.Fade;
            float now = Time.unscaledTime;
            if (check)
            {
                fade.Blocking = DiscBlocksAButton(fade, eyePos);
                if (fade.Blocking) fade.BlockedUntil = now + BlockHoldSeconds;
            }

            float target = now < fade.BlockedUntil ? 1f : 0f;
            float next = Mathf.MoveTowards(fade.Amount, target, Time.unscaledDeltaTime / DiscFadeSeconds);
            if (next == fade.Amount && fade.Swapped == (next > 0f)) return;
            fade.Amount = next;
            ApplyDiscFade(fade);
        }

        /// <summary>True when a line from the headset to any button point enters one of the disc's renderers first.</summary>
        private static bool DiscBlocksAButton(DiscFade fade, Vector3 eyePos)
        {
            if (buttonPoints.Count == 0) return false;

            // The renderers' bounds, and their union as a quick first test.
            int count = fade.Renderers.Length;
            Bounds[] bounds = new Bounds[count];
            bool any = false;
            Bounds all = default;
            for (int r = 0; r < count; r++)
            {
                MeshRenderer renderer = fade.Renderers[r];
                if (renderer == null || !renderer.enabled) continue;
                bounds[r] = renderer.bounds;
                if (!any) { all = bounds[r]; any = true; }
                else all.Encapsulate(bounds[r]);
            }
            if (!any) return false;

            for (int i = 0; i < buttonPoints.Count; i++)
            {
                Vector3 toButton = buttonPoints[i] - eyePos;
                float distance = toButton.magnitude;
                if (distance < 0.001f) continue;
                Ray ray = new Ray(eyePos, toButton / distance);

                if (!all.IntersectRay(ray, out float hitAll) || hitAll >= distance) continue;
                for (int r = 0; r < count; r++)
                {
                    if (fade.Renderers[r] == null || !fade.Renderers[r].enabled) continue;
                    if (bounds[r].IntersectRay(ray, out float hit) && hit < distance) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// The fade state for one disc copy: its enabled mesh renderers with their materials, its
        /// colliders, and its own ghost material. Null when the ghost shader isn't in the game.
        /// </summary>
        private static DiscFade MakeDiscFade(Transform disc)
        {
            if (ghostShader == null)
            {
                if (ghostShaderMissing) return null;
                ghostShader = Shader.Find(GhostShaderName);
                if (ghostShader == null)
                {
                    ghostShaderMissing = true;
                    Log($"no {GhostShaderName} shader, discs won't fade");
                    return null;
                }
            }

            try
            {
                var found = disc.GetComponentsInChildren<MeshRenderer>(true);
                List<MeshRenderer> renderers = new List<MeshRenderer>();
                for (int i = 0; i < found.Length; i++)
                {
                    // The shade's own overlays (dimming) aren't part of the platform.
                    if (found[i] != null && found[i].enabled && found[i].gameObject.name != ShadeObjectName) renderers.Add(found[i]);
                }

                DiscFade fade = new DiscFade { Disc = disc };
                fade.Ghost = new Material(ghostShader) { name = "MpDiscGhost", color = GhostColor };
                // Between fades only the mod holds the ghost, and Unity can't see that: without this,
                // the game's own Resources.UnloadUnusedAssets destroys it and the next fade swaps the
                // renderers to a dead material, which draws pink. Destroyed by ResetDiscFade instead.
                fade.Ghost.hideFlags = HideFlags.DontUnloadUnusedAsset;
                fade.Renderers = renderers.ToArray();
                fade.Originals = new Il2CppReferenceArray<Material>[fade.Renderers.Length];
                fade.GhostSets = new Il2CppReferenceArray<Material>[fade.Renderers.Length];
                for (int r = 0; r < fade.Renderers.Length; r++)
                {
                    var shared = fade.Renderers[r].sharedMaterials;
                    Material[] originals = new Material[shared.Length];
                    Material[] ghosts = new Material[shared.Length];
                    for (int m = 0; m < shared.Length; m++)
                    {
                        originals[m] = shared[m];
                        ghosts[m] = fade.Ghost;
                    }
                    fade.Originals[r] = new Il2CppReferenceArray<Material>(originals);
                    fade.GhostSets[r] = new Il2CppReferenceArray<Material>(ghosts);
                }

                var colliders = disc.GetComponentsInChildren<Collider>(true);
                fade.Colliders = new Collider[colliders.Length];
                for (int i = 0; i < colliders.Length; i++) fade.Colliders[i] = colliders[i];
                return fade;
            }
            catch (Exception ex)
            {
                MelonLogger.Log($"[MpPresence] preparing a disc fade failed: {ex}");
                return null;
            }
        }

        /// <summary>
        /// Swaps to the ghost (colliders off) as soon as the fade starts and back (colliders on) once
        /// it is fully undone; in between, the ghost's alpha follows the fade.
        /// </summary>
        private static void ApplyDiscFade(DiscFade fade)
        {
            bool faded = fade.Amount > 0f;
            if (faded != fade.Swapped)
            {
                SwapDiscMaterials(fade, faded);
                fade.Swapped = faded;
            }

            if (faded && fade.Ghost != null)
            {
                Color color = GhostColor;
                color.a = Mathf.Lerp(GhostStartAlpha, GhostAlpha, fade.Amount);
                fade.Ghost.color = color;
            }
        }

        private static void SwapDiscMaterials(DiscFade fade, bool ghost)
        {
            for (int r = 0; r < fade.Renderers.Length; r++)
            {
                MeshRenderer renderer = fade.Renderers[r];
                if (!IsAlive(renderer)) continue;
                renderer.sharedMaterials = ghost ? fade.GhostSets[r] : fade.Originals[r];
            }
            for (int i = 0; i < fade.Colliders.Length; i++)
            {
                Collider collider = fade.Colliders[i];
                if (IsAlive(collider)) collider.enabled = !ghost;
            }
        }

        /// <summary>
        /// Drops a remote's fade state and destroys its ghost material. With restore, a faded disc
        /// gets its own materials and colliders back first (when the disc itself is being
        /// destroyed, there is nothing to restore).
        /// </summary>
        private static void ResetDiscFade(Remote remote, bool restore)
        {
            DiscFade fade = remote.Fade;
            if (fade == null) return;
            remote.Fade = null;

            if (restore && fade.Swapped)
            {
                try
                {
                    SwapDiscMaterials(fade, false);
                }
                catch (Exception ex)
                {
                    Log($"restoring a faded disc failed: {ex.Message}");
                }
            }
            if (fade.Ghost != null) UnityEngine.Object.Destroy(fade.Ghost);
            fade.Ghost = null;
        }

        /// <summary>For the debug dump: the fade amount and whether the last check found a block.</summary>
        private static string DiscFadeDump(Remote remote)
        {
            DiscFade fade = remote.Fade;
            if (fade == null) return "-";
            return $"{fade.Amount:F2}{(fade.Blocking ? " blocking" : "")} renderers={fade.Renderers.Length} colliders={fade.Colliders.Length}";
        }

        // ── Dimming unready platforms ──

        /// <summary>
        /// True when this player's disc should be dark: the setting is on, the lobby is between
        /// matches, and they aren't ready (nor spectating, v2.55) or are reconnecting.
        /// </summary>
        private static bool WantsDarkDisc(MpPlayerState player, MpLobbyState lobby)
        {
            if (!Config.DimUnreadyPlatforms) return false;
            if (lobby == null || lobby.phase != "lobby" || player == null) return false;
            // v2.55: a spectating player made their choice and doesn't hold up the start: bright disc.
            if (MpSession.SpectatorRoleEnabled && player.spectating && player.connected) return false;
            return !player.ready || !player.connected;
        }

        /// <summary>
        /// Per frame for a shown avatar: builds the overlays when the disc is first seen with the
        /// setting on (or was replaced), starting at its state; then moves the shade toward its target, and shows it on the
        /// overlays, or on the ghost material while the disc is faded.
        /// </summary>
        private static void UpdateDiscShade(Remote remote, MpPlayerState player, MpLobbyState lobby)
        {
            bool dark = WantsDarkDisc(player, lobby);
            float target = dark ? 1f : 0f;

            if (remote.Disc == null)
            {
                ResetDiscShade(remote);
                return;
            }

            DiscShade shade = remote.Shade;
            bool stale = shade != null &&
                         (shade.Disc != remote.Disc || shade.Overlays.Length == 0 || !IsAlive(shade.Overlays[0]) ||
                          shade.Material == null); // destroyed by an asset unload: the overlays would draw pink
            if (stale)
            {
                ResetDiscShade(remote);
                shade = null;
            }
            if (shade == null)
            {
                // Built whenever the setting is on (overlays start off), so later changes fade.
                if (!Config.DimUnreadyPlatforms) return;
                shade = remote.Shade = MakeDiscShade(remote.Disc);
                if (shade == null) return;
                shade.Amount = target; // first sight: start at the state, no fade-in
            }

            shade.Dark = dark;
            shade.Amount = Mathf.MoveTowards(shade.Amount, target, Time.unscaledDeltaTime / ShadeSeconds);

            // A ghosted disc draws the ghost material instead; darken that, and keep the overlays off.
            DiscFade fade = remote.Fade;
            bool ghosted = fade != null && fade.Swapped && fade.Ghost != null;
            if (ghosted)
            {
                float keep = 1f - ShadeAlpha * shade.Amount;
                Color ghost = fade.Ghost.color; // alpha already set by this frame's fade
                ghost.r = GhostColor.r * keep;
                ghost.g = GhostColor.g * keep;
                ghost.b = GhostColor.b * keep;
                fade.Ghost.color = ghost;
            }

            bool show = !ghosted && shade.Amount > 0f;
            if (show != shade.Shown)
            {
                for (int i = 0; i < shade.Overlays.Length; i++)
                {
                    if (IsAlive(shade.Overlays[i])) shade.Overlays[i].enabled = show;
                }
                shade.Shown = show;
            }
            if (show && shade.Material != null)
            {
                Color color = Color.black;
                color.a = ShadeAlpha * shade.Amount;
                shade.Material.color = color;
            }
        }

        /// <summary>
        /// The dimming for one disc copy: a ShadeObjectName child under each of its enabled mesh
        /// renderers, drawing the same mesh with this disc's own dark material, switched off for now.
        /// Null when the shader isn't in the game or the disc has nothing drawn.
        /// </summary>
        private static DiscShade MakeDiscShade(Transform disc)
        {
            if (shadeShader == null)
            {
                if (shadeShaderMissing) return null;
                shadeShader = Shader.Find(ShadeShaderName);
                if (shadeShader == null)
                {
                    shadeShaderMissing = true;
                    Log($"no {ShadeShaderName} shader, unready platforms won't dim");
                    return null;
                }
            }

            Material material = null;
            List<GameObject> made = new List<GameObject>();
            try
            {
                material = new Material(shadeShader) { name = "MpDiscShade", color = new Color(0f, 0f, 0f, 0f) };
                material.hideFlags = HideFlags.DontUnloadUnusedAsset; // like the ghost; destroyed by ResetDiscShade

                var found = disc.GetComponentsInChildren<MeshRenderer>(true);
                List<MeshRenderer> overlays = new List<MeshRenderer>();
                for (int i = 0; i < found.Length; i++)
                {
                    MeshRenderer source = found[i];
                    if (source == null || !source.enabled || source.gameObject.name == ShadeObjectName) continue;
                    MeshFilter filter = source.GetComponent<MeshFilter>();
                    if (filter == null || filter.sharedMesh == null) continue;

                    GameObject go = new GameObject(ShadeObjectName);
                    made.Add(go);
                    go.layer = source.gameObject.layer;
                    go.transform.SetParent(source.transform, false); // same pose and scale as the platform piece

                    MeshFilter overlayFilter = go.AddComponent<MeshFilter>();
                    overlayFilter.sharedMesh = filter.sharedMesh;

                    // One slot per submesh, all the shade, so every part of the piece is covered.
                    int slots = Math.Max(1, source.sharedMaterials.Length);
                    Material[] mats = new Material[slots];
                    for (int m = 0; m < slots; m++) mats[m] = material;

                    MeshRenderer overlay = go.AddComponent<MeshRenderer>();
                    overlay.sharedMaterials = new Il2CppReferenceArray<Material>(mats);
                    overlay.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    overlay.receiveShadows = false;
                    overlay.enabled = false;
                    overlays.Add(overlay);
                }

                if (overlays.Count == 0)
                {
                    UnityEngine.Object.Destroy(material);
                    Log("disc has no mesh to shade, unready platforms won't dim");
                    return null;
                }

                return new DiscShade { Disc = disc, Overlays = overlays.ToArray(), Material = material };
            }
            catch (Exception ex)
            {
                MelonLogger.Log($"[MpPresence] preparing a disc shade failed: {ex}");
                foreach (GameObject go in made)
                {
                    if (go != null) UnityEngine.Object.Destroy(go);
                }
                if (material != null) UnityEngine.Object.Destroy(material);
                return null;
            }
        }

        /// <summary>
        /// Drops a remote's dimming: destroys its overlays (when the disc is still there) and its
        /// material. A ghosted disc's colour goes back to normal on the fade's next change.
        /// </summary>
        private static void ResetDiscShade(Remote remote)
        {
            DiscShade shade = remote.Shade;
            if (shade == null) return;
            remote.Shade = null;

            try
            {
                foreach (MeshRenderer overlay in shade.Overlays)
                {
                    if (IsAlive(overlay)) UnityEngine.Object.Destroy(overlay.gameObject);
                }
            }
            catch (Exception ex)
            {
                Log($"removing a disc shade failed: {ex.Message}");
            }
            if (shade.Material != null) UnityEngine.Object.Destroy(shade.Material);
            shade.Material = null;
        }

        /// <summary>For the debug dump: the shade amount and whether it wants to be dark.</summary>
        private static string DiscShadeDump(Remote remote)
        {
            DiscShade shade = remote.Shade;
            if (shade == null) return "-";
            return $"{shade.Amount:F2}{(shade.Dark ? " dark" : "")}{(shade.Shown ? " shown" : "")} overlays={shade.Overlays.Length}";
        }

        // ── Templates ──

        private static bool EnsureTemplates()
        {
            if (templatesReady) return true;
            if (Time.unscaledTime < nextTemplateTry) return false;
            nextTemplateTry = Time.unscaledTime + TemplateRetrySeconds;

            try
            {
                return BuildTemplates();
            }
            catch (Exception ex)
            {
                MelonLogger.Log($"[MpPresence] building the avatar templates failed: {ex}");
                DestroyTemplates();
                return false;
            }
        }

        private static bool BuildTemplates()
        {
            FindLocalRig();
            if (localHead == null || localKataL == null || localKataR == null || localGunL == null || localGunR == null)
            {
                Log("templates: local rig not complete yet");
                return false;
            }

            AvatarSelector selector = AvatarSelector.I;
            if (selector == null || selector.avatars == null || selector.avatars.Count == 0)
            {
                Log("templates: AvatarSelector not ready yet");
                return false;
            }

            GameObject defaultMask = selector.avatars[0].head;
            GameObject defaultTorso = selector.avatars[0].body;
            if (defaultMask == null || defaultTorso == null || defaultMask.transform.parent == null || defaultTorso.transform.parent == null)
            {
                Log("templates: default head/body not found");
                return false;
            }

            GameObject handL = localKataL.normalHand;
            GameObject handR = localKataR.normalHand;
            Transform gunModelL = FindGunModel(localGunL.transform);
            Transform gunModelR = FindGunModel(localGunR.transform);
            if (handL == null || handR == null || gunModelL == null || gunModelR == null)
            {
                Log($"templates: hands or gun models missing (handL={handL != null} handR={handR != null} gunL={gunModelL != null} gunR={gunModelR != null})");
                return false;
            }

            DestroyTemplates();
            templateHolder = new GameObject("MpPresenceTemplates");
            templateHolder.SetActive(false); // nothing copied under it ever runs Awake
            UnityEngine.Object.DontDestroyOnLoad(templateHolder);

            // Head: 3rdPersonHead with only the default mask (customhead and the other masks go).
            Transform headSource = defaultMask.transform.parent;
            tplHead = MakeTemplate("TplHead", localHead, headSource);
            Transform headCopy = tplHead.transform.GetChild(0);
            for (int i = headCopy.childCount - 1; i >= 0; i--)
            {
                Transform child = headCopy.GetChild(i);
                if (child.name == defaultMask.name) child.gameObject.SetActive(true);
                else GameObject.DestroyImmediate(child.gameObject);
            }
            SetLayerRecursive(tplHead, AvatarLayer);

            // Body: the default torso under its body point (3rdPersonBody).
            tplBody = MakeTemplate("TplBody", defaultTorso.transform.parent, defaultTorso.transform);
            SetLayerRecursive(tplBody, AvatarLayer);

            // Head and body collisions, from the meshes actually drawn (added after the layer pass, so
            // they stay on the Player layer). A missing one only costs the collisions.
            headColliders = AddMeshColliders(tplHead);
            bodyColliders = AddMeshColliders(tplBody);
            if (headColliders == 0 || bodyColliders == 0)
                Log($"head/body colliders missing (head={headColliders} body={bodyColliders}), those parts won't collide");

            // Hands: normalHand under HandLeft/HandRight.
            // v2.42: the hands keep their Animator, driven per remote player (UpdateHand), and each
            // also gets a copy of that side's Knuckles glove, shown for senders with finger tracking.
            tplHandL = MakeTemplate("TplHandL", localKataL.transform, handL.transform, true);
            tplHandR = MakeTemplate("TplHandR", localKataR.transform, handR.transform, true);
            AddGlove(tplHandL, localKataL, handL.layer, 0, "left");
            AddGlove(tplHandR, localKataR, handR.layer, 1, "right");

            // Guns: the default model, anchored on the same transform the pose is sent from
            // (tricks/mesh), so its offset doesn't include a trick that happens to be playing now.
            // Keeps its 0.021 scale; template-owned material copies so nothing points at the local
            // gun's instances.
            // (FindGunModel finds nothing mid-throw, so a build then fails above and is retried.)
            // v2.49: as a native model (MakeGunTemplate): muzzle, trigger, colours, effects and the
            // fire animation, which also replays the slide.
            tplGunL = MakeGunTemplate("TplGunL", GunPoseTransform(localGunL, ref localGunPoseL), gunModelL, localGunL);
            tplGunR = MakeGunTemplate("TplGunR", GunPoseTransform(localGunR, ref localGunPoseR), gunModelR, localGunR);
            OwnMaterials(tplGunL);
            OwnMaterials(tplGunR);

            // Where shots leave from: the local gun's firepoint (GunX/tricks/firepoint), placed
            // relative to the same anchor as the model.
            AddFirepointMarker(tplGunL, localGunL, ModelFirepoint(gunModelL.GetComponent<GunModel>(), localGunL), localGunPoseL);
            AddFirepointMarker(tplGunR, localGunR, ModelFirepoint(gunModelR.GetComponent<GunModel>(), localGunR), localGunPoseR);

            // Gun collisions: the solid collider on tricks, and a kinematic Rigidbody so the copy can
            // be moved every frame. A missing collider only costs the collisions, not the avatar.
            gunCollidersL = AddGunCollider(tplGunL, localGunL, localGunPoseL);
            gunCollidersR = AddGunCollider(tplGunR, localGunR, localGunPoseR);
            if (!gunCollidersL || !gunCollidersR)
                Log($"gun colliders missing (L={gunCollidersL} R={gunCollidersR}), those guns won't collide");

            templatesReady = true;
            Log("templates built (default mask, torso, hands, Gun1)");
            return true;
        }

        /// <summary>
        /// A template root standing where the anchor is (scale = the anchor's world scale), holding a
        /// stripped copy of source placed relative to the anchor exactly as it is in the game.
        /// keepAnimator keeps the source's Animator (the hands, v2.42).
        /// </summary>
        private static GameObject MakeTemplate(string name, Transform anchor, Transform source, bool keepAnimator = false)
        {
            GameObject root = new GameObject(name);
            root.transform.SetParent(templateHolder.transform, false);
            root.transform.localScale = anchor.lossyScale;

            GameObject copy = GameObject.Instantiate(source.gameObject, root.transform);
            copy.name = source.name;
            copy.SetActive(true); // the source may be inactive (another model selected locally)
            copy.transform.localPosition = anchor.InverseTransformPoint(source.position);
            copy.transform.localRotation = Quaternion.Inverse(anchor.rotation) * source.rotation;
            copy.transform.localScale = Divide(source.lossyScale, anchor.lossyScale);

            Strip(copy, keepAnimator);
            return root;
        }

        /// <summary>
        /// Adds a stripped copy of that side's Knuckles glove (KataHand.knucklesHand, the SteamVR
        /// skeleton holding vr_glove_model_audicahand) to a hand template, as a GloveChildName child
        /// placed relative to the KataHand as the glove is in the game (the same way MakeTemplate
        /// places the normal hand), on the normal hand's layer, switched off until a sender with
        /// finger tracking needs it. The glove exists in the scene on every headset, only active on
        /// Knuckles. Without it, or without all GloveBoneNames, finger tracking falls back to HandAnim
        /// on the normal hand.
        /// </summary>
        private static void AddGlove(GameObject template, KataHand kata, int layer, int side, string label)
        {
            gloveTemplate[side] = false;
            gloveBonesFound[side] = 0;
            if (template == null || kata == null) return;
            try
            {
                Valve.VR.SteamVR_Behaviour_Skeleton skeleton = kata.knucklesHand;
                if (skeleton == null)
                {
                    Log($"{label} glove: KataHand has no knucklesHand, finger tracking uses the normal hand");
                    return;
                }

                Transform anchor = kata.transform;
                Transform source = skeleton.transform;
                GameObject copy = GameObject.Instantiate(source.gameObject, template.transform);
                copy.name = GloveChildName;
                copy.transform.localPosition = anchor.InverseTransformPoint(source.position);
                copy.transform.localRotation = Quaternion.Inverse(anchor.rotation) * source.rotation;
                copy.transform.localScale = Divide(source.lossyScale, anchor.lossyScale);
                Strip(copy);
                SetLayerRecursive(copy, layer);

                // The glove's mesh, and everything between it and the copy, switched on (only the
                // copy itself is switched on and off afterwards).
                int meshes = 0;
                var skins = copy.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                for (int i = 0; i < skins.Length; i++)
                {
                    SkinnedMeshRenderer skin = skins[i];
                    if (skin == null) continue;
                    skin.enabled = true;
                    skin.updateWhenOffscreen = true; // the bones move while the mesh's bounds don't
                    for (Transform t = skin.transform; t != null && t.Pointer != copy.transform.Pointer; t = t.parent)
                        if (!t.gameObject.activeSelf) t.gameObject.SetActive(true);
                    meshes++;
                }

                int found = 0;
                for (int i = 0; i < GloveBoneNames.Length; i++)
                    if (FindChildNamed(copy.transform, GloveBoneNames[i]) != null) found++;
                gloveBonesFound[side] = found;

                copy.SetActive(false);
                if (meshes == 0 || found < GloveBoneNames.Length)
                {
                    Log($"{label} glove: {meshes} meshes, {found}/{GloveBoneNames.Length} finger bones, finger tracking uses the normal hand");
                    GameObject.DestroyImmediate(copy);
                    return;
                }
                gloveTemplate[side] = true;
                Log($"{label} glove: copied ({meshes} meshes, {found} finger bones, layer {layer})");
            }
            catch (Exception ex)
            {
                MelonLogger.Log($"[MpPresence] copying the {label} glove failed: {ex}");
                Transform leftover = template.transform.Find(GloveChildName);
                if (leftover != null) GameObject.DestroyImmediate(leftover.gameObject);
            }
        }

        /// <summary>
        /// v2.49: a gun template from a native GunModel (Gun1 or a built-in), placed like MakeTemplate,
        /// that keeps what the model shows natively (Ghidra 2026-11-10):
        ///  - muzzle (GunModel.muzzle): its object, renderers and Animator stay, only the Muzzle script
        ///    goes. Natively Muzzle.UpdateMuzzle lerps offColor..color by how long the gun has been
        ///    aimed at a target and sets one Animator bool at 0.9; neither is known for a remote player,
        ///    so it stays at rest: the bool never set, offColor from ApplyGunRigColors. Switched on, as
        ///    GunModel.Update does once outside its start scene.
        ///  - form indicator: its object stays as the prefab has it, without its script (it only reacts
        ///    to what the player aims at)
        ///  - fingerTrigger: moved from the pull (UpdateGun)
        ///  - the colour lists (GunModel.UpdateColor): own colour, other hand's colour
        ///  - the model's own Animators, legacy Animations, particle systems, sprites, trails and lines
        ///    (GunModelKeepTypes), which run by themselves natively; tintedParticles get the colour
        ///  - onlyOnQuest objects switched off (GunModel.Awake on PC)
        ///  - the transforms the gun's fire animation moves (SampleFireClip: every clip on the gun-level
        ///    controller tried against this model), replayed on remote shots
        /// Everything else is stripped as in MakeTemplate. The parts are recorded in gunParts under the
        /// template root's pointer.
        /// </summary>
        private static GameObject MakeGunTemplate(string name, Transform anchor, Transform source, Gun gun)
        {
            GunModel model = source != null ? source.GetComponent<GunModel>() : null;
            if (model == null)
            {
                Log($"{name}: no GunModel on {(source != null ? source.name : "null")}, copied without its native parts");
                return MakeTemplate(name, anchor, source);
            }

            GameObject root = new GameObject(name);
            root.transform.SetParent(templateHolder.transform, false);
            root.transform.localScale = anchor.lossyScale;

            GameObject copy = GameObject.Instantiate(source.gameObject, root.transform);
            copy.name = source.name;
            copy.SetActive(true); // the source may be inactive (another model selected locally)
            copy.transform.localPosition = anchor.InverseTransformPoint(source.position);
            copy.transform.localRotation = Quaternion.Inverse(anchor.rotation) * source.rotation;
            copy.transform.localScale = Divide(source.lossyScale, anchor.lossyScale);

            GunParts parts = new GunParts { Name = name + " (" + source.name + ")" };
            Transform src = source, dst = copy.transform;

            // Right after Instantiate the copy has the source's exact hierarchy, so each part maps by
            // its sibling-index path. Stripping changes the indices, so the template paths come after.
            List<Transform> own = new List<Transform>();
            List<Transform> other = new List<Transform>();
            AddMappedRenderers(model.gunMetalMeshes, src, dst, own);
            AddMappedRenderers(model.gunGlowMeshes, src, dst, own);
            AddMappedRenderers(model.otherGunMetalMeshes, src, dst, other);
            AddMappedRenderers(model.otherGunGlowMeshes, src, dst, other);
            // tintedParticles: every particle renderer under each (GunModel.UpdateColor). Read as plain
            // Components, since this mod never touches the ParticleSystem types (EitherHandFix.cs).
            Il2CppReferenceArray<Component> tinted = TintedParticles(model);
            for (int i = 0; tinted != null && i < tinted.Length; i++)
            {
                Component ps = tinted[i];
                if (ps == null) continue;
                var psRenderers = ps.GetComponentsInChildren<Renderer>(true);
                for (int j = 0; j < psRenderers.Length; j++)
                {
                    if (psRenderers[j] == null || TypeName(psRenderers[j]) != "ParticleSystemRenderer") continue;
                    Transform mapped = MapToCopy(psRenderers[j].transform, src, dst);
                    if (mapped != null) own.Add(mapped);
                }
            }

            Muzzle muzzle = model.muzzle;
            FormIndicator form = model.formIndicator;
            Transform muzzleCopy = muzzle != null ? MapToCopy(muzzle.transform, src, dst) : null;
            Transform formCopy = form != null ? MapToCopy(form.transform, src, dst) : null;
            Transform triggerCopy = model.fingerTrigger != null ? MapToCopy(model.fingerTrigger, src, dst) : null;

            if (!model.isQuest)
            {
                var questOnly = model.onlyOnQuest;
                for (int i = 0; questOnly != null && i < questOnly.Length; i++)
                {
                    Transform mapped = questOnly[i] != null ? MapToCopy(questOnly[i].transform, src, dst) : null;
                    if (mapped != null) mapped.gameObject.SetActive(false);
                }
            }

            List<FireSample> moving = new List<FireSample>();
            parts.FireNote = SampleFireClip(gun, source, moving, out parts.FireLength);
            List<Transform> fireCopies = new List<Transform>();
            List<FireSample> fireKept = new List<FireSample>();
            foreach (FireSample sample in moving)
            {
                Transform mapped = MapToCopy(sample.Source, src, dst);
                if (mapped == null) continue;
                fireCopies.Add(mapped);
                fireKept.Add(sample);
            }

            StripRules rules = new StripRules { KeepTypes = GunModelKeepTypes };
            if (muzzleCopy != null) rules.KeepObjects.Add(muzzleCopy.gameObject.Pointer);
            if (formCopy != null) rules.KeepObjects.Add(formCopy.gameObject.Pointer);
            Strip(copy, false, rules);

            // Paths from the template root, now that the hierarchy is final (the firepoint marker and
            // collider added afterwards go after the model, so they don't shift these).
            Transform rootT = root.transform;
            foreach (Transform t in own) AddPath(parts.Own, rootT, t);
            foreach (Transform t in other) AddPath(parts.Other, rootT, t);
            if (muzzleCopy != null)
            {
                muzzleCopy.gameObject.SetActive(true);
                parts.Muzzle = PathFrom(rootT, muzzleCopy);
            }
            if (formCopy != null) parts.Form = PathFrom(rootT, formCopy);
            if (triggerCopy != null) parts.Trigger = PathFrom(rootT, triggerCopy);
            for (int i = 0; i < fireCopies.Count; i++)
            {
                int[] path = fireCopies[i] != null ? PathFrom(rootT, fireCopies[i]) : null;
                if (path == null) continue;
                parts.Fire.Add(path);
                parts.FirePos.Add(fireKept[i].Pos);
                parts.FireRot.Add(fireKept[i].Rot);
            }

            var kept = copy.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < kept.Length; i++)
            {
                if (kept[i] == null) continue;
                switch (TypeName(kept[i]))
                {
                    case "Animator": case "Animation": parts.Animators++; break;
                    case "ParticleSystem": parts.Particles++; break;
                    case "SpriteRenderer": parts.Sprites++; break;
                    case "TrailRenderer": parts.Trails++; break;
                    case "LineRenderer": parts.Lines++; break;
                }
            }
            StringBuilder removed = new StringBuilder();
            foreach (KeyValuePair<string, int> entry in rules.Removed)
            {
                if (removed.Length > 0) removed.Append(", ");
                removed.Append(entry.Key).Append(" x").Append(entry.Value);
            }
            parts.Removed = removed.ToString();

            gunParts[root.Pointer] = parts;
            Log($"gun template {GunPartsDump(parts)}");
            return root;
        }

        /// <summary>
        /// The transforms under model that the gun's fire animation moves, with their local poses at
        /// FireSamplesPerSecond. The gun-level Animator (Gun.mAnimator, which Gun.Fire triggers) has
        /// one controller for every model (Gun.UpdateGunModel never swaps it), so each of its clips is
        /// sampled against this model, on the local gun itself (the model may be inactive there). Every
        /// transform under the Animator is put back before each clip and at the end (and the gun's
        /// Animator rewrites them this frame anyway), so nothing shows. The clip used:
        ///  - gun_fire, when it moves anything on this model
        ///  - otherwise the clip with "fire" or "shoot" in its name that moves the most
        ///  - otherwise none (a clip that only moves the model for a spin or an idle mustn't replay on shots)
        /// Every clip's name, length and moving count is logged, so a model with its own fire clip shows
        /// up. The clip's paths are relative to the Animator, so the model must be under it (not mid-throw).
        /// Returns a note for the dump.
        /// </summary>
        private static string SampleFireClip(Gun gun, Transform model, List<FireSample> moving, out float length)
        {
            length = 0f;
            if (gun == null || model == null) return "no gun";

            Transform[] all = null;
            Vector3[] savedPos = null;
            Quaternion[] savedRot = null;
            try
            {
                Animator animator = gun.GetComponent<Animator>();
                if (animator == null) animator = gun.gameObject.GetComponentInChildren<Animator>(true);
                RuntimeAnimatorController controller = animator != null ? animator.runtimeAnimatorController : null;
                if (controller == null) return "no gun Animator controller";

                GameObject animated = animator.gameObject; // the clips' paths are relative to the Animator
                if (!model.IsChildOf(animated.transform)) return "model not under the gun's Animator (thrown?)";

                var clips = controller.animationClips;
                if (clips == null || clips.Length == 0) return "no clips";

                var transforms = animated.GetComponentsInChildren<Transform>(true);
                all = new Transform[transforms.Length];
                savedPos = new Vector3[all.Length];
                savedRot = new Quaternion[all.Length];
                for (int i = 0; i < all.Length; i++)
                {
                    all[i] = transforms[i];
                    savedPos[i] = all[i].localPosition;
                    savedRot[i] = all[i].localRotation;
                }
                var modelTransforms = model.GetComponentsInChildren<Transform>(true);

                // A controller lists a clip once per state using it.
                HashSet<IntPtr> seen = new HashSet<IntPtr>();
                StringBuilder report = new StringBuilder();
                List<FireSample> best = null;
                string bestName = null;
                int bestRank = 0; // 2 = gun_fire, 1 = a "fire"/"shoot" clip
                float bestLength = 0f;
                for (int c = 0; c < clips.Length; c++)
                {
                    AnimationClip clip = clips[c];
                    if (clip == null || !seen.Add(clip.Pointer)) continue;
                    if (clip.length <= 0f)
                    {
                        report.Append(report.Length > 0 ? ", " : "").Append(clip.name).Append(" (empty)");
                        continue;
                    }

                    RestorePoses(all, savedPos, savedRot);
                    List<FireSample> found = SampleClip(clip, animated, modelTransforms);
                    report.Append(report.Length > 0 ? ", " : "").Append($"{clip.name} {clip.length:F2}s moves {found.Count}");

                    string lower = clip.name.ToLowerInvariant();
                    int rank = clip.name == GunFireClipName ? 2 : (lower.Contains("fire") || lower.Contains("shoot") ? 1 : 0);
                    if (rank == 0 || found.Count == 0) continue;
                    if (best == null || rank > bestRank || (rank == bestRank && found.Count > best.Count))
                    {
                        best = found;
                        bestName = clip.name;
                        bestRank = rank;
                        bestLength = clip.length;
                    }
                }
                Log($"fire clips on {model.name}: {report}");

                if (best == null) return "no fire clip moves this model";
                moving.AddRange(best);
                length = bestLength;
                return $"{bestName}: {best.Count} moving over {bestLength:F3} s";
            }
            catch (Exception ex)
            {
                MelonLogger.Log($"[MpPresence] sampling the fire clips on {model.name} failed: {ex}");
                moving.Clear();
                length = 0f;
                return "failed";
            }
            finally
            {
                if (all != null) RestorePoses(all, savedPos, savedRot);
            }
        }

        /// <summary>One clip sampled at FireSamplesPerSecond: the model's transforms it moves, with their poses.</summary>
        private static List<FireSample> SampleClip(AnimationClip clip, GameObject animated, Il2CppArrayBase<Transform> modelTransforms)
        {
            int count = Mathf.Max(2, Mathf.CeilToInt(clip.length * FireSamplesPerSecond) + 1);
            Vector3[][] pos = new Vector3[modelTransforms.Length][];
            Quaternion[][] rot = new Quaternion[modelTransforms.Length][];
            for (int j = 0; j < modelTransforms.Length; j++)
            {
                pos[j] = new Vector3[count];
                rot[j] = new Quaternion[count];
            }
            for (int i = 0; i < count; i++)
            {
                clip.SampleAnimation(animated, clip.length * i / (count - 1));
                for (int j = 0; j < modelTransforms.Length; j++)
                {
                    if (modelTransforms[j] == null) continue;
                    pos[j][i] = modelTransforms[j].localPosition;
                    rot[j][i] = modelTransforms[j].localRotation;
                }
            }

            List<FireSample> found = new List<FireSample>();
            for (int j = 0; j < modelTransforms.Length; j++)
            {
                if (modelTransforms[j] == null) continue;
                bool moves = false;
                for (int i = 1; i < count && !moves; i++)
                {
                    moves = (pos[j][i] - pos[j][0]).sqrMagnitude > FireMoveEpsilon * FireMoveEpsilon
                            || Quaternion.Angle(rot[j][i], rot[j][0]) > FireTurnEpsilon;
                }
                if (moves) found.Add(new FireSample { Source = modelTransforms[j], Pos = pos[j], Rot = rot[j] });
            }
            return found;
        }

        private static void RestorePoses(Transform[] all, Vector3[] savedPos, Quaternion[] savedRot)
        {
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] == null) continue;
                all[i].localPosition = savedPos[i];
                all[i].localRotation = savedRot[i];
            }
        }

        /// <summary>
        /// v2.49: a remote gun copy's native parts, from its template's GunParts (null for a template
        /// without, such as a custom model). Its Animators get root motion off and always animate,
        /// like the hands.
        /// </summary>
        private static GunRig MakeGunRig(Transform part, GameObject template)
        {
            if (part == null || template == null || !gunParts.TryGetValue(template.Pointer, out GunParts parts)) return null;

            GunRig rig = new GunRig { Parts = parts };
            foreach (int[] path in parts.Own) AddResolvedRenderer(part, path, rig.Own);
            foreach (int[] path in parts.Other) AddResolvedRenderer(part, path, rig.Other);
            Transform muzzle = ResolvePath(part, parts.Muzzle);
            if (muzzle != null)
            {
                // Muzzle.Init: every renderer under it.
                var renderers = muzzle.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length; i++) if (renderers[i] != null) rig.Muzzle.Add(renderers[i]);
            }
            Transform form = ResolvePath(part, parts.Form);
            if (form != null)
            {
                // v2.61: every renderer under it, as the muzzle (form_indicator and its FakeBloom glows).
                var formRenderers = form.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < formRenderers.Length; i++) if (formRenderers[i] != null) rig.Form.Add(formRenderers[i]);
            }
            rig.Trigger = ResolvePath(part, parts.Trigger);

            rig.Fire = new Transform[parts.Fire.Count];
            rig.FireRestPos = new Vector3[parts.Fire.Count];
            rig.FireRestRot = new Quaternion[parts.Fire.Count];
            for (int i = 0; i < parts.Fire.Count; i++)
            {
                Transform t = ResolvePath(part, parts.Fire[i]);
                rig.Fire[i] = t;
                if (t == null) continue;
                rig.FireRestPos[i] = t.localPosition;
                rig.FireRestRot[i] = t.localRotation;
            }

            var animators = part.GetComponentsInChildren<Animator>(true);
            for (int i = 0; i < animators.Length; i++)
            {
                if (animators[i] == null) continue;
                animators[i].applyRootMotion = false;
                animators[i].cullingMode = AnimatorCullingMode.AlwaysAnimate;
            }
            return rig;
        }

        /// <summary>
        /// GunModel.tintedParticles as plain Components, through Il2Cpp reflection, so the
        /// ParticleSystem type is never touched. Null when there are none or the field can't be read.
        /// </summary>
        private static Il2CppReferenceArray<Component> TintedParticles(GunModel model)
        {
            try
            {
                var field = model.GetIl2CppType().GetField("tintedParticles",
                    Il2CppSystem.Reflection.BindingFlags.Public | Il2CppSystem.Reflection.BindingFlags.NonPublic | Il2CppSystem.Reflection.BindingFlags.Instance);
                Il2CppSystem.Object value = field != null ? field.GetValue(model) : null;
                return value != null ? new Il2CppReferenceArray<Component>(value.Pointer) : null;
            }
            catch (Exception ex)
            {
                Log($"tintedParticles unreadable on {model.name}: {ex.Message}");
                return null;
            }
        }

        private static void AddMappedRenderers(Il2CppReferenceArray<Renderer> renderers, Transform src, Transform dst, List<Transform> into)
        {
            for (int i = 0; renderers != null && i < renderers.Length; i++)
            {
                Transform mapped = renderers[i] != null ? MapToCopy(renderers[i].transform, src, dst) : null;
                if (mapped != null) into.Add(mapped);
            }
        }

        private static void AddResolvedRenderer(Transform part, int[] path, List<Renderer> into)
        {
            Transform t = ResolvePath(part, path);
            Renderer renderer = t != null ? t.GetComponent<Renderer>() : null;
            if (renderer != null) into.Add(renderer);
        }

        private static void AddPath(List<int[]> into, Transform root, Transform t)
        {
            if (t == null) return; // stripped
            int[] path = PathFrom(root, t);
            if (path != null) into.Add(path);
        }

        /// <summary>The transform at the same place under dst as t is under src (an untouched copy), or null.</summary>
        private static Transform MapToCopy(Transform t, Transform src, Transform dst)
        {
            return ResolvePath(dst, PathFrom(src, t));
        }

        /// <summary>Sibling indices from root down to t (empty for root itself), or null when t isn't under root.</summary>
        private static int[] PathFrom(Transform root, Transform t)
        {
            if (root == null || t == null) return null;
            List<int> path = new List<int>();
            Transform at = t;
            while (at != null && at.Pointer != root.Pointer)
            {
                path.Add(at.GetSiblingIndex());
                at = at.parent;
            }
            if (at == null) return null;
            path.Reverse();
            return path.ToArray();
        }

        private static Transform ResolvePath(Transform root, int[] path)
        {
            if (root == null || path == null) return null;
            Transform at = root;
            for (int i = 0; i < path.Length; i++)
            {
                if (path[i] < 0 || path[i] >= at.childCount) return null;
                at = at.GetChild(path[i]);
            }
            return at;
        }

        private static string GunPartsDump(GunParts p)
        {
            return $"{p.Name}: own {p.Own.Count} other {p.Other.Count} muzzle={p.Muzzle != null} trigger={p.Trigger != null} form={p.Form != null} " +
                   $"fire {p.Fire.Count} ({p.FireNote}) kept animators {p.Animators} particles {p.Particles} sprites {p.Sprites} trails {p.Trails} lines {p.Lines} " +
                   (p.Sorted.Length > 0 ? $"sorted [{p.Sorted}]" : $"removed [{(p.Removed.Length > 0 ? p.Removed : "-")}]");
        }

        /// <summary>
        /// An empty FirepointName child of a gun template, placed relative to anchor (tricks/mesh)
        /// as the local gun's firepoint would be with that model (measured 2026-10-29 for Gun1: local
        /// (0, -0.13, 0.74), no rotation, 1.55 cm from the mesh origin). Gun.UpdateGunModel (Ghidra,
        /// 2026-11-03) only moves the firepoint's position, to the model's firepointPosition (the
        /// custom model: firepointDefaultPosition), so the rotation stays the firepoint's own.
        /// Without a firepoint it sits on the root.
        /// </summary>
        private static void AddFirepointMarker(GameObject template, Gun gun, Transform position, Transform anchor)
        {
            if (template == null) return;
            GameObject marker = new GameObject(FirepointName);
            marker.transform.SetParent(template.transform, false);

            Transform firepoint = gun != null ? gun.firepoint : null;
            if (firepoint == null || anchor == null)
            {
                Log($"{template.name}: no firepoint, shots leave from the gun's origin");
                return;
            }
            if (position == null) position = firepoint;
            marker.transform.localPosition = anchor.InverseTransformPoint(position.position);
            marker.transform.localRotation = Quaternion.Inverse(anchor.rotation) * firepoint.rotation;
        }

        /// <summary>Where the firepoint goes with this model: its firepointPosition, else the gun's current firepoint.</summary>
        private static Transform ModelFirepoint(GunModel model, Gun gun)
        {
            Transform position = model != null ? model.firepointPosition : null;
            if (position != null) return position;
            return gun != null ? gun.firepoint : null;
        }

        /// <summary>Copies the gun's solid tricks collider into a gun template and makes its root kinematic.</summary>
        private static bool AddGunCollider(GameObject template, Gun gun, Transform anchor)
        {
            if (template == null || gun == null || anchor == null) return false;

            Transform tricks = gun.transform.Find(GunColliderPath);
            BoxCollider box = tricks != null ? tricks.GetComponent<BoxCollider>() : null;
            if (box == null || box.isTrigger) return false;
            if (!AddColliderCopy(template, anchor, box, "Collider")) return false;

            Rigidbody rb = template.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;
            return true;
        }

        /// <summary>
        /// Gives a template colliders matching what it draws, whatever its shape: for every renderer
        /// that is enabled and switched on within the template, a "Collider" child (PartColliderLayer)
        /// holding a convex MeshCollider of its mesh when the mesh is readable, otherwise a BoxCollider
        /// of that mesh's own bounds (always available). The template root gets a kinematic Rigidbody
        /// so the copies can be moved every frame. Returns how many colliders were added.
        /// boxesOnly (custom models, v2.44): always the box, since a convex hull of a big mesh made at
        /// runtime (they are all readable) costs a hitch for little gain.
        /// </summary>
        private static int AddMeshColliders(GameObject template, bool boxesOnly = false)
        {
            if (template == null) return 0;
            Transform root = template.transform;
            int added = 0;

            var renderers = template.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null || !renderer.enabled || !ActiveUnder(renderer.transform, root)) continue;

                Mesh mesh = RendererMesh(renderer);
                if (mesh == null) continue;

                GameObject go = new GameObject("Collider");
                go.transform.SetParent(renderer.transform, false);
                go.layer = PartColliderLayer;

                string kind = "box";
                if (!boxesOnly && IsReadable(mesh))
                {
                    try
                    {
                        MeshCollider meshCollider = go.AddComponent<MeshCollider>();
                        meshCollider.convex = true;
                        meshCollider.sharedMesh = mesh;
                        kind = "shape";
                    }
                    catch (Exception ex)
                    {
                        Log($"{template.name}: convex collider for {mesh.name} failed ({ex.Message}), using its box");
                        MeshCollider failed = go.GetComponent<MeshCollider>();
                        if (failed != null) UnityEngine.Object.DestroyImmediate(failed);
                    }
                }
                if (kind == "box")
                {
                    Bounds b = mesh.bounds;
                    BoxCollider box = go.AddComponent<BoxCollider>();
                    box.center = b.center;
                    box.size = b.size;
                }

                Vector3 size = Vector3.Scale(mesh.bounds.size, renderer.transform.lossyScale);
                if (!boxesOnly) Log($"{template.name} collider: {renderer.name} ({mesh.name}) {kind}, {size.x:F2} x {size.y:F2} x {size.z:F2} m");
                added++;
            }

            if (added > 0)
            {
                Rigidbody rb = template.AddComponent<Rigidbody>();
                rb.isKinematic = true;
                rb.useGravity = false;
            }
            return added;
        }

        /// <summary>The renderer's mesh: SkinnedMeshRenderer.sharedMesh or its MeshFilter's.</summary>
        private static Mesh RendererMesh(Renderer renderer)
        {
            SkinnedMeshRenderer skinned = renderer.TryCast<SkinnedMeshRenderer>();
            if (skinned != null) return skinned.sharedMesh;
            MeshFilter filter = renderer.GetComponent<MeshFilter>();
            return filter != null ? filter.sharedMesh : null;
        }

        /// <summary>activeSelf on t and every parent up to (and including) root; the holder above is inactive on purpose.</summary>
        private static bool ActiveUnder(Transform t, Transform root)
        {
            while (t != null)
            {
                if (!t.gameObject.activeSelf) return false;
                if (t.Pointer == root.Pointer) return true;
                t = t.parent;
            }
            return true;
        }

        private static bool IsReadable(Mesh mesh)
        {
            try
            {
                return mesh.isReadable;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Adds a solid copy of source (size, center, layer, physics material) under a template root,
        /// placed relative to anchor as source is in the game (the same way MakeTemplate places the
        /// models). With no anchor the root stands for the world origin, as the disc template does.
        /// </summary>
        private static bool AddColliderCopy(GameObject root, Transform anchor, BoxCollider source, string name)
        {
            if (root == null || source == null) return false;

            Transform src = source.transform;
            GameObject go = new GameObject(name);
            go.transform.SetParent(root.transform, false);
            go.layer = source.gameObject.layer;
            if (anchor != null)
            {
                go.transform.localPosition = anchor.InverseTransformPoint(src.position);
                go.transform.localRotation = Quaternion.Inverse(anchor.rotation) * src.rotation;
                go.transform.localScale = Divide(src.lossyScale, anchor.lossyScale);
            }
            else
            {
                go.transform.localPosition = src.position;
                go.transform.localRotation = src.rotation;
                go.transform.localScale = src.lossyScale;
            }

            BoxCollider box = go.AddComponent<BoxCollider>();
            box.center = source.center;
            box.size = source.size;
            box.isTrigger = false;
            box.sharedMaterial = source.sharedMaterial;
            return true;
        }

        /// <summary>The first transform under root (root included) with that name.</summary>
        private static Transform FindChildNamed(Transform root, string name)
        {
            if (root == null) return null;
            var all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null && all[i].name == name) return all[i];
            }
            return null;
        }

        /// <summary>
        /// A remote hand copy's rig: the normal hand and its Animator (root motion off, since the
        /// hand's pose is set by MpPresence), and the glove with its finger bones when the template
        /// has one. The normal hand starts shown and the glove hidden.
        /// </summary>
        private static HandRig MakeHandRig(Transform part)
        {
            HandRig rig = new HandRig();
            if (part == null) return rig;

            for (int i = 0; i < part.childCount; i++)
            {
                Transform child = part.GetChild(i);
                if (child.name == GloveChildName) rig.Glove = child.gameObject;
                else if (rig.Normal == null) rig.Normal = child.gameObject;
            }

            if (rig.Normal != null)
            {
                rig.Animator = rig.Normal.GetComponentInChildren<Animator>(true);
                if (rig.Animator != null)
                {
                    rig.Animator.applyRootMotion = false;
                    rig.Animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                }
            }

            if (rig.Glove != null)
            {
                rig.GloveBones = new Transform[GloveBoneNames.Length];
                for (int i = 0; i < GloveBoneNames.Length; i++)
                {
                    rig.GloveBones[i] = FindChildNamed(rig.Glove.transform, GloveBoneNames[i]);
                    if (rig.GloveBones[i] == null)
                    {
                        rig.Glove.SetActive(false);
                        rig.Glove = null;
                        rig.GloveBones = null;
                        break;
                    }
                }
                if (rig.Glove != null) rig.Glove.SetActive(false);
            }
            return rig;
        }

        private static Transform FindGunModel(Transform gun)
        {
            Transform model = gun.Find("tricks/mesh/" + DefaultGunModelName);
            if (model != null) return model;

            var all = gun.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null && all[i].name == DefaultGunModelName) return all[i];
            }
            return null;
        }

        /// <summary>
        /// Removes gameplay-only objects, then every component but the visual ones. rules (v2.49,
        /// native gun models) keeps some objects whole and some component types anywhere, and counts
        /// what goes.
        /// </summary>
        private static void Strip(GameObject root, bool keepAnimator = false, StripRules rules = null)
        {
            var transforms = root.GetComponentsInChildren<Transform>(true);
            List<GameObject> doomed = new List<GameObject>();
            for (int i = 0; i < transforms.Length; i++)
            {
                Transform t = transforms[i];
                if (t == null || t.Pointer == root.transform.Pointer) continue;
                if (rules != null && rules.KeepObjects.Contains(t.gameObject.Pointer)) continue;
                var components = t.GetComponents<Component>();
                for (int j = 0; j < components.Length; j++)
                {
                    Component c = components[j];
                    if (c == null) continue;
                    string type = TypeName(c);
                    if (rules != null && rules.KeepTypes != null && rules.KeepTypes.Contains(type)) continue;
                    if (RemoveObjectTypes.Contains(type))
                    {
                        doomed.Add(t.gameObject);
                        if (rules != null) CountRemoved(rules, "object with " + type);
                        break;
                    }
                }
            }
            foreach (GameObject go in doomed)
            {
                if (go != null) GameObject.DestroyImmediate(go); // a doomed child of a doomed parent is already gone
            }

            // A component another one requires can't go first, so a few passes.
            for (int pass = 0; pass < 3; pass++)
            {
                bool removedAny = false;
                var components = root.GetComponentsInChildren<Component>(true);
                for (int i = 0; i < components.Length; i++)
                {
                    Component c = components[i];
                    if (c == null) continue;
                    string type = TypeName(c);
                    if (KeepComponentTypes.Contains(type) || (keepAnimator && type == "Animator")) continue;
                    if (rules != null && rules.KeepTypes != null && rules.KeepTypes.Contains(type)) continue;
                    UnityEngine.Object.DestroyImmediate(c);
                    removedAny = true;
                    if (rules != null) CountRemoved(rules, type);
                }
                if (!removedAny) break;
            }
        }

        private static void CountRemoved(StripRules rules, string what)
        {
            rules.Removed.TryGetValue(what, out int n);
            rules.Removed[what] = n + 1;
        }

        /// <summary>v2.49 debug: a remote gun copy's resolved native parts.</summary>
        private static string GunRigDump(GunRig rig)
        {
            if (rig == null) return "-";
            return $"own {rig.Own.Count} other {rig.Other.Count} muzzle {rig.Muzzle.Count} form {rig.Form.Count} trigger={rig.Trigger != null} fire {rig.Fire?.Length ?? 0}{(rig.FireStart >= 0f ? " playing" : "")}";
        }

        private static void OwnMaterials(GameObject root)
        {
            var renderers = root.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] != null)
                {
                    // The getter swaps in this renderer's own copies; assigning them back makes the
                    // intent explicit (and keeps the compiler from flagging an unused read).
                    renderers[i].materials = renderers[i].materials;
                }
            }
        }

        private static void DestroyTemplates()
        {
            // v2.44: avatars may share a custom template's meshes and materials, so they go first, and
            // the built-in and custom templates go with the holder.
            foreach (Remote remote in remotes.Values) DestroyAvatar(remote);
            foreach (SlotTemplate entry in slotTemplates.Values) MpCustomModels.DestroyOwned(entry.Owned);
            slotTemplates.Clear();
            failedTemplates.Clear();
            pendingLoads.Clear();
            pendingKeys.Clear();

            templatesReady = false;
            if (templateHolder != null) UnityEngine.Object.Destroy(templateHolder);
            templateHolder = null;
            tplHead = tplBody = tplHandL = tplHandR = tplGunL = tplGunR = null;
            gunParts.Clear(); // v2.49: their templates went with the holder
            gloveTemplate[0] = gloveTemplate[1] = false;
            gloveBonesFound[0] = gloveBonesFound[1] = 0;
            gunCollidersL = gunCollidersR = false;
            headColliders = bodyColliders = 0;
        }

        private static void SetLayerRecursive(GameObject root, int layer)
        {
            var all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null) all[i].gameObject.layer = layer;
            }
        }

        private static string TypeName(Component c)
        {
            try
            {
                return c.GetIl2CppType().Name;
            }
            catch
            {
                return "";
            }
        }

        private static Vector3 Divide(Vector3 a, Vector3 b)
        {
            return new Vector3(
                Mathf.Abs(b.x) > 0.000001f ? a.x / b.x : 1f,
                Mathf.Abs(b.y) > 0.000001f ? a.y / b.y : 1f,
                Mathf.Abs(b.z) > 0.000001f ? a.z / b.z : 1f);
        }

        // ── Cosmetics (v2.44) ──

        private static string TemplateKey(int slot, string modelKey)
        {
            return slot + "|" + modelKey;
        }

        /// <summary>Fills remote.WantedKeys from the player's cosmetics, starting whatever downloads and loads they need.</summary>
        private static void ResolveCosmetics(Remote remote, MpPlayerState player)
        {
            MpCosmeticsState cosmetics = player != null ? player.cosmetics : null;
            for (int s = 0; s < MpCosmetics.SlotCount; s++)
            {
                string key;
                try
                {
                    key = ResolveSlot(s, cosmetics != null ? cosmetics.Get(s) : null);
                }
                catch (Exception ex)
                {
                    Log($"{remote.UserId}: resolving slot {s} failed ({ex.Message}), showing the default");
                    key = DefaultModelKey;
                }
                remote.WantedKeys[s] = key;
            }
        }

        /// <summary>
        /// The model key one slot shows right now: a built-in (built on the spot), a custom model that
        /// is loaded, or the default while it isn't (or can't be).
        /// </summary>
        private static string ResolveSlot(int s, MpCosmeticSlot slot)
        {
            if (slot == null || slot.kind == null || slot.kind == "default") return DefaultModelKey;
            float now = Time.unscaledTime;

            if (slot.kind == "builtin")
            {
                int index = slot.index ?? -1;
                if (index <= 0 || index > MpCosmetics.MaxBuiltinIndex) return DefaultModelKey; // 0 is the default model
                string key = "b" + index;
                string full = TemplateKey(s, key);
                if (slotTemplates.TryGetValue(full, out SlotTemplate existing))
                {
                    existing.LastUsed = now;
                    return key;
                }
                if (failedTemplates.Contains(full)) return DefaultModelKey;

                GameObject template = null;
                try
                {
                    template = BuildBuiltinTemplate(s, index);
                }
                catch (Exception ex)
                {
                    MelonLogger.Log($"[MpPresence] building built-in model {index} for slot {s} failed: {ex}");
                }
                if (template == null)
                {
                    failedTemplates.Add(full);
                    Log($"built-in model {index} for slot {s} unavailable, showing the default");
                    return DefaultModelKey;
                }
                slotTemplates[full] = new SlotTemplate { Template = template, LastUsed = now };
                Log($"built-in template {template.name} built");
                return key;
            }

            if (slot.kind == "custom")
            {
                if (!Config.ShowCustomAvatars) return DefaultModelKey;
                string package = slot.package;
                if (package == null || package.Length != 64) return DefaultModelKey;
                string key = "c" + package + "|" + ConfigKey(slot.config);
                string full = TemplateKey(s, key);
                if (slotTemplates.TryGetValue(full, out SlotTemplate existing))
                {
                    existing.LastUsed = now;
                    return key;
                }
                if (failedTemplates.Contains(full)) return DefaultModelKey;

                MpAssets.PackageInfo info = MpAssets.Request(package);
                if (info == null || info.Status != MpAssets.PackageStatus.Ready) return DefaultModelKey;
                if (pendingKeys.Add(full))
                {
                    pendingLoads.Add(new PendingLoad { Slot = s, FullKey = full, PackageId = package, Name = slot.name, Config = slot.config });
                }
                return DefaultModelKey;
            }

            return DefaultModelKey; // an unknown kind from a newer server
        }

        private static bool KeysMatch(Remote remote)
        {
            for (int s = 0; s < MpCosmetics.SlotCount; s++)
            {
                if ((remote.WantedKeys[s] ?? DefaultModelKey) != (remote.BuiltKeys[s] ?? DefaultModelKey)) return false;
            }
            return true;
        }

        /// <summary>The template a slot's wanted key names (recording it as built), or the default.</summary>
        private static GameObject TemplateFor(Remote remote, int s, GameObject fallback)
        {
            string key = remote.WantedKeys[s] ?? DefaultModelKey;
            if (key != DefaultModelKey && slotTemplates.TryGetValue(TemplateKey(s, key), out SlotTemplate entry) && entry.Template != null)
            {
                remote.BuiltKeys[s] = key;
                return entry.Template;
            }
            remote.BuiltKeys[s] = DefaultModelKey;
            return fallback;
        }

        /// <summary>A built-in head or body (avatars[index]) or gun (gunModels / gunModelsExtras), copied from the local rig.</summary>
        private static GameObject BuildBuiltinTemplate(int s, int index)
        {
            if (s == MpCosmetics.SlotHead || s == MpCosmetics.SlotBody)
            {
                AvatarSelector selector = AvatarSelector.I;
                if (selector == null || selector.avatars == null || index >= selector.avatars.Count) return null;
                GameObject source = s == MpCosmetics.SlotHead ? selector.avatars[index].head : selector.avatars[index].body;
                if (source == null || source.transform.parent == null) return null;

                GameObject template;
                if (s == MpCosmetics.SlotHead)
                {
                    // As the default: 3rdPersonHead with only this mask kept.
                    template = MakeTemplate("TplHead b" + index, localHead, source.transform.parent);
                    Transform headCopy = template.transform.GetChild(0);
                    for (int i = headCopy.childCount - 1; i >= 0; i--)
                    {
                        Transform child = headCopy.GetChild(i);
                        if (child.name == source.name) child.gameObject.SetActive(true);
                        else GameObject.DestroyImmediate(child.gameObject);
                    }
                }
                else
                {
                    template = MakeTemplate("TplBody b" + index, source.transform.parent, source.transform);
                }
                SetLayerRecursive(template, AvatarLayer);
                AddMeshColliders(template);
                return template;
            }

            int hand = s == MpCosmetics.SlotLGun ? 0 : 1;
            Gun gun = hand == 0 ? localGunL : localGunR;
            if (gun == null) return null;
            GunModel model = GunModelAt(gun, index);
            if (model == null) return null;

            Transform anchor = hand == 0 ? GunPoseTransform(gun, ref localGunPoseL) : GunPoseTransform(gun, ref localGunPoseR);
            if (anchor == null) return null;
            GameObject gunTemplate = MakeGunTemplate($"TplGun{HandName(hand)} b{index}", anchor, model.transform, gun); // v2.49: with its native parts
            OwnMaterials(gunTemplate);
            AddFirepointMarker(gunTemplate, gun, ModelFirepoint(model, gun), anchor);
            AddGunCollider(gunTemplate, gun, anchor);
            return gunTemplate;
        }

        /// <summary>Built-in gun index (MpCosmetics): 0-31 gunModels, 32-63 gunModelsExtras.</summary>
        private static GunModel GunModelAt(Gun gun, int index)
        {
            if (index < MpCosmetics.GunExtrasBase)
            {
                var models = gun.gunModels;
                return models != null && index < models.Length ? models[index] : null;
            }
            var extras = gun.gunModelsExtras;
            int extra = index - MpCosmetics.GunExtrasBase;
            return extras != null && extra < extras.Length ? extras[extra] : null;
        }

        /// <summary>
        /// One custom model loaded per frame, outside songs (MpCustomModels does the loading). A model
        /// that can't be shown stays the default for this session.
        /// </summary>
        private static void ProcessPendingLoad()
        {
            if (pendingLoads.Count == 0 || !templatesReady) return;
            PendingLoad load = pendingLoads[0];
            pendingLoads.RemoveAt(0);
            pendingKeys.Remove(load.FullKey);
            if (slotTemplates.ContainsKey(load.FullKey) || failedTemplates.Contains(load.FullKey)) return;

            MpAssets.PackageInfo info = MpAssets.Request(load.PackageId);
            if (info == null || info.Status != MpAssets.PackageStatus.Ready) return;

            float started = Time.realtimeSinceStartup;
            List<UnityEngine.Object> owned = new List<UnityEngine.Object>();
            GameObject template = null;
            string error;
            try
            {
                template = BuildCustomTemplate(load, info.ObjPath, owned, out error);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                MelonLogger.Log($"[MpPresence] loading custom model {load.Name} failed: {ex}");
            }

            if (template == null)
            {
                failedTemplates.Add(load.FullKey);
                customLoadFailures++;
                MpCustomModels.DestroyOwned(owned);
                MelonLogger.Log($"[MpPresence] custom model \"{load.Name}\" ({MpAssets.Short(load.PackageId)}) can't be shown: {error}");
                return;
            }

            slotTemplates[load.FullKey] = new SlotTemplate { Template = template, Owned = owned, PackageId = load.PackageId, LastUsed = Time.unscaledTime };
            customLoads++;
            MpAssets.Touch(load.PackageId);
            Log($"custom model \"{load.Name}\" ({MpAssets.Short(load.PackageId)}) loaded for slot {load.Slot} in {(Time.realtimeSinceStartup - started) * 1000f:F0} ms, {owned.Count} owned object(s)");
        }

        /// <summary>
        /// A custom model's template: a root standing where the slot's anchor is (as MakeTemplate's),
        /// with a frame placed where the game puts the player's own custom model (AvatarSelector's
        /// customHead / customBody, the gun's customModel), at world scale 1 (mirrored for the left
        /// gun, as CustomModelLoader.UpdateCustomGun does), holding the loaded parts.
        /// </summary>
        private static GameObject BuildCustomTemplate(PendingLoad load, string objPath, List<UnityEngine.Object> owned, out string error)
        {
            error = null;
            int s = load.Slot;
            Transform anchor, frameSource;
            Vector3 worldScale = Vector3.one;
            Gun gun = null;

            if (s == MpCosmetics.SlotHead || s == MpCosmetics.SlotBody)
            {
                AvatarSelector selector = AvatarSelector.I;
                GameObject slotObject = selector == null ? null : (s == MpCosmetics.SlotHead ? selector.customHead : selector.customBody);
                if (slotObject == null || selector.avatars == null || selector.avatars.Count == 0 || selector.avatars[0].body == null)
                {
                    error = "the game's avatar isn't ready";
                    return null;
                }
                frameSource = slotObject.transform;
                anchor = s == MpCosmetics.SlotHead ? localHead : selector.avatars[0].body.transform.parent; // CenterEyeAnchor / 3rdPersonBody
            }
            else
            {
                int hand = s == MpCosmetics.SlotLGun ? 0 : 1;
                gun = hand == 0 ? localGunL : localGunR;
                if (gun == null || gun.customModel == null)
                {
                    error = "the game's gun isn't ready";
                    return null;
                }
                frameSource = gun.customModel.transform;
                anchor = hand == 0 ? GunPoseTransform(gun, ref localGunPoseL) : GunPoseTransform(gun, ref localGunPoseR);
                if (hand == 0) worldScale = new Vector3(-1f, 1f, 1f);
            }
            if (anchor == null || frameSource == null)
            {
                error = "no anchor for this slot";
                return null;
            }

            GameObject root = new GameObject($"TplCustom {s} {MpAssets.Short(load.PackageId)}");
            root.transform.SetParent(templateHolder.transform, false);
            root.transform.localScale = anchor.lossyScale;

            GameObject frame = new GameObject("custom");
            frame.transform.SetParent(root.transform, false);
            frame.transform.localPosition = anchor.InverseTransformPoint(frameSource.position);
            frame.transform.localRotation = Quaternion.Inverse(anchor.rotation) * frameSource.rotation;
            frame.transform.localScale = Divide(worldScale, anchor.lossyScale);

            if (!MpCustomModels.Load(s, objPath, load.Config, frame.transform, gun, owned, out MpCustomModels.CustomGunParts customParts, out error))
            {
                UnityEngine.Object.Destroy(root);
                return null;
            }

            if (gun == null)
            {
                SetLayerRecursive(root, AvatarLayer);
                AddMeshColliders(root, true);
            }
            else
            {
                AddFirepointMarker(root, gun, gun.firepointDefaultPosition, anchor);
                AddGunCollider(root, gun, anchor);
                RegisterCustomGunParts(root, customParts, gun, load.Name);
            }
            return root;
        }

        /// <summary>
        /// v2.50: a custom gun template's parts (MpCustomModels.CustomGunParts, sorted as
        /// Gun.UpdateGunModel does) as GunParts paths from the template root, so its avatars are
        /// coloured, their trigger moved and their muzzle kept at rest like a native gun's
        /// (MakeGunRig, UpdateGun, ApplyGunRigColors). No fire animation: the gun's clips only
        /// animate the native models' parts. The trigger's travel is scaled by the gun's customModel
        /// scale (the parts sit under a world-scale-1 frame here).
        /// </summary>
        private static void RegisterCustomGunParts(GameObject root, MpCustomModels.CustomGunParts custom, Gun gun, string modelName)
        {
            if (root == null || custom == null) return;
            GunParts parts = new GunParts { Name = root.name + " (\"" + modelName + "\")", FireNote = "custom: none" };
            Transform rootT = root.transform;
            foreach (Renderer r in custom.Own) if (r != null) AddPath(parts.Own, rootT, r.transform);
            foreach (Renderer r in custom.Other) if (r != null) AddPath(parts.Other, rootT, r.transform);
            if (custom.Muzzle != null) parts.Muzzle = PathFrom(rootT, custom.Muzzle);
            if (custom.Form != null) parts.Form = PathFrom(rootT, custom.Form);
            if (custom.Trigger != null) parts.Trigger = PathFrom(rootT, custom.Trigger);
            Transform customModel = gun != null && gun.customModel != null ? gun.customModel.transform : null;
            if (customModel != null) parts.TriggerScale = Mathf.Abs(customModel.lossyScale.z);
            if (parts.Muzzle != null) parts.Animators = 1;
            parts.Sorted = custom.Summary;
            gunParts[root.Pointer] = parts;
            Log($"gun template {GunPartsDump(parts)}");
        }

        /// <summary>Every TemplateSweepSeconds: destroys custom templates no avatar has worn for CustomTemplateKeepSeconds.</summary>
        private static void SweepTemplates()
        {
            if (Time.unscaledTime < nextTemplateSweep) return;
            nextTemplateSweep = Time.unscaledTime + TemplateSweepSeconds;
            if (slotTemplates.Count == 0) return;

            HashSet<string> worn = new HashSet<string>();
            foreach (Remote remote in remotes.Values)
            {
                for (int s = 0; s < MpCosmetics.SlotCount; s++)
                {
                    if (remote.BuiltKeys[s] != null) worn.Add(TemplateKey(s, remote.BuiltKeys[s]));
                    if (remote.WantedKeys[s] != null) worn.Add(TemplateKey(s, remote.WantedKeys[s]));
                }
            }

            List<string> drop = null;
            float now = Time.unscaledTime;
            foreach (KeyValuePair<string, SlotTemplate> entry in slotTemplates)
            {
                if (entry.Value.Owned == null) continue; // built-ins stay (cheap, shared meshes)
                if (worn.Contains(entry.Key) || now - entry.Value.LastUsed < CustomTemplateKeepSeconds) continue;
                if (drop == null) drop = new List<string>();
                drop.Add(entry.Key);
            }
            if (drop == null) return;

            foreach (string key in drop)
            {
                SlotTemplate entry = slotTemplates[key];
                slotTemplates.Remove(key);
                if (entry.Template != null)
                {
                    gunParts.Remove(entry.Template.Pointer); // v2.50: a custom gun's parts
                    UnityEngine.Object.Destroy(entry.Template);
                }
                MpCustomModels.DestroyOwned(entry.Owned);
                Log($"custom template {key} unused, destroyed");
            }
        }

        /// <summary>A short, stable key for a custom slot's config (part of the template key: the config changes the mesh).</summary>
        private static string ConfigKey(MpModelConfig c)
        {
            if (c == null) return "-";
            return $"{VecKey(c.scaleFactor)};{VecKey(c.positionOffset)};{VecKey(c.orientationOffset)};{FloatKey(c.shading)};{FloatKey(c.reflection)};{(c.recalculateNormals.HasValue ? (c.recalculateNormals.Value ? "1" : "0") : "-")}";
        }

        private static string VecKey(float[] v)
        {
            if (v == null || v.Length != 3) return "-";
            return FloatKey(v[0]) + "," + FloatKey(v[1]) + "," + FloatKey(v[2]);
        }

        private static string FloatKey(float? v)
        {
            return v.HasValue ? v.Value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) : "-";
        }

        /// <summary>For logs and the dump: "head,body,lGun,rGun" model keys, custom ones shortened.</summary>
        private static string KeysDump(string[] keys)
        {
            StringBuilder sb = new StringBuilder();
            for (int s = 0; s < keys.Length; s++)
            {
                if (s > 0) sb.Append(',');
                string key = keys[s] ?? DefaultModelKey;
                sb.Append(key.StartsWith("c", StringComparison.Ordinal) && key.Length > 13 ? key.Substring(0, 13) : key);
            }
            return sb.ToString();
        }

        // ── Debug ──

        /// <summary>Logs the presence state through MelonLogger.</summary>
        public static void DebugDump()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"[MpPresence] presence={MpSession.PresenceEnabled} inLobby={MpSession.InLobby} inSong={InSong()} results={MpGameplay.OnResultsScreen} show={Config.ShowOtherPlayers} mySeat={MpSession.MySeat} templates={templatesReady}");
            sb.AppendLine($"[MpPresence] rig: head={localHead != null} handL={localKataL != null} handR={localKataR != null} gunL={localGunL != null} gunR={localGunR != null} gunPoseL={GunPoseState(localGunL, localGunPoseL)} gunPoseR={GunPoseState(localGunR, localGunPoseR)}");
            sb.AppendLine($"[MpPresence] disc: template={tplDisc != null} source={(discSource != IntPtr.Zero ? "found" : "none")} collider={discCollider} mySpot={SpotNumber(MpSession.MySeat)}");
            sb.AppendLine($"[MpPresence] disc fade: setting={Config.FadeBlockingPlatforms} buttons={menuButtons.Count} points={buttonPoints.Count} shader={(ghostShader != null ? "found" : (ghostShaderMissing ? "missing" : "not looked up"))}");
            sb.AppendLine($"[MpPresence] disc dim: setting={Config.DimUnreadyPlatforms} phase={MpSession.Lobby?.phase ?? "-"} shader={(shadeShader != null ? "found" : (shadeShaderMissing ? "missing" : "not looked up"))}");
            sb.AppendLine($"[MpPresence] names: show={Config.ShowPlayerNames} spectatorCam={(spectatorCam != null ? "found" : "none")} split={splitNames}");
            sb.AppendLine($"[MpPresence] colliders: gunL={gunCollidersL} gunR={gunCollidersR} head={headColliders} body={bodyColliders}");
            int customTemplates = 0;
            foreach (SlotTemplate entry in slotTemplates.Values) if (entry.Owned != null) customTemplates++;
            sb.AppendLine($"[MpPresence] cosmetics: connection={MpSession.CosmeticsEnabled} showCustom={Config.ShowCustomAvatars} templates={slotTemplates.Count} (custom {customTemplates}) failed={failedTemplates.Count} pendingLoads={pendingLoads.Count} loaded={customLoads} loadFailures={customLoadFailures}");
            sb.AppendLine($"[MpPresence] headshots: connection={MpSession.HeadshotEnabled} effects={Config.HeadshotEffects} sounds={Config.HeadshotSounds} sent={headshotsSent} (own head {selfHeadshotsSent}, thrown gun {thrownHeadshotsSent} (returning {returningHeadshotsSent}){(thrownHeadshotFailed ? " FAILED" : "")}) received={headshotsReceived} postproc={(IsAlive(postprocController) ? "found" : "not looked up / none")}");
            sb.AppendLine($"[MpPresence] my shots on others: rebounds={localRebounds} nativeBeamNotFound={localBeamsNotFound} gunHit connection={MpSession.GunHitEnabled} sent={gunHitsSent} received={gunHitsReceived}");
            sb.AppendLine($"[MpPresence] remote shots: rebounds={ricochetsShown} thrownGunHits={thrownGunHits} particle={(particleCallFailed ? "failed" : (particleCreateAndPlay != null ? "found" : "not looked up"))} thrown L={IsThrown(localGunL)} R={IsThrown(localGunR)}");
            sb.AppendLine($"[MpPresence] gun hit tests (v2.51): radius={ShotHitRadius * 100f} cm rewoundHits={rewoundHits} graze={grazeHits} swept={sweptHits} liveFallback={liveFallbackTests} history L={ownGunHistory[0].Count} R={ownGunHistory[1].Count}");
            sb.AppendLine($"[MpPresence] solo gun hit test: {(SoloGunHitTest ? "ON" : "off")} fakeLatency={SoloFakeLatencyMs} ms push={SoloGunHitPush} shots={soloTested} oldHits={soloOldHits} newHits={soloNewHits} (exact {soloNewExact}) pending={soloShots.Count}");
            sb.AppendLine($"[MpPresence] spectate (v2.53): connection={MpSession.SpectateEnabled} allow={Config.AllowSpectators} watchers={MpSession.WatcherCount} songPoseFrames={songPoseFrames}");
            sb.AppendLine($"[MpPresence] sending: {MpSession.PoseRateHz} Hz ({(MpSession.PoseRateEnabled ? "server" : "default")}), my shots L={localShots[0]} R={localShots[1]}, pull L={PullJson(localGunL)} R={PullJson(localGunR)}");
            bool knuckles = UsingKnuckles();
            sb.AppendLine($"[MpPresence] hands: knuckles={knuckles} handAnim L={JsonDump(HandAnimJson(localKataL, 0, knuckles))} R={JsonDump(HandAnimJson(localKataR, 1, knuckles))} fingers L={JsonDump(FingersJson(localKataL, knuckles))} R={JsonDump(FingersJson(localKataR, knuckles))}");
            sb.AppendLine($"[MpPresence] gloves: L={GloveTemplateDump(0)} R={GloveTemplateDump(1)}");
            foreach (GunParts parts in gunParts.Values) sb.AppendLine($"[MpPresence] gun model {GunPartsDump(parts)}");
            foreach (Remote remote in remotes.Values)
            {
                long renderTime = RenderTimeOf(remote, MpSession.ServerNowMs);
                MpPlayerState player = MpSession.Lobby?.FindPlayer(remote.UserId);
                long newest = remote.Samples.Count > 0 ? remote.Samples[remote.Samples.Count - 1].T : 0;
                if (remote.InSong)
                {
                    long maxNeed = 0;
                    foreach (long n in remote.Need) maxNeed = Math.Max(maxNeed, n);
                    sb.AppendLine($"[MpPresence]   {remote.UserId} song smoothing: delay={remote.SongDelayMs:F0} ms target={remote.SongDelayTargetMs:F0} ms " +
                                  $"(needs {remote.Need.Count} in {LatenessWindowMs / 1000} s, max {maxNeed} ms) frames extrapolated={remote.ExtrapolatedFrames} held={remote.HeldFrames} snapBacks={remote.SnapBacks}");
                }
                sb.AppendLine($"[MpPresence]   {remote.UserId} \"{player?.nickname}\" seat={player?.seat} present={remote.Present} samples={remote.Samples.Count} " +
                              $"newest={(newest > 0 ? (newest - renderTime) + " ms ahead of render" : "-")} " +
                              $"shots L={ShotDump(remote, 0)} R={ShotDump(remote, 1)} fx L={FxDump(remote.Fx[0])} R={FxDump(remote.Fx[1])} pull L={remote.Pull[0]:F2} R={remote.Pull[1]:F2} hand L={HandDump(remote, 0)} R={HandDump(remote, 1)} gun L={GunRigDump(remote.Guns[0])} R={GunRigDump(remote.Guns[1])} headshotFx={(remote.HeadshotStart >= 0f ? "on" : "off")} discFade={DiscFadeDump(remote)} ready={player?.ready} connected={player?.connected} discShade={DiscShadeDump(remote)} models={KeysDump(remote.BuiltKeys)} wanted={KeysDump(remote.WantedKeys)} built={remote.Root != null} visible={remote.Root != null && remote.Root.activeSelf} colors={player?.gunColors != null} name={(remote.NameHeadset != null && remote.NameHeadset.gameObject.activeSelf ? "headset@" + remote.NameHeadset.gameObject.layer : "off")}/{(remote.NameSpectator != null && remote.NameSpectator.gameObject.activeSelf ? "spectator" : "off")}");
            }
            foreach (string line in sb.ToString().TrimEnd().Split('\n')) MelonLogger.Log(line.TrimEnd('\r'));
        }

        private static string JsonDump(JToken token)
        {
            return token == null || token.Type == JTokenType.Null ? "null" : token.ToString(Newtonsoft.Json.Formatting.None);
        }

        private static string GloveTemplateDump(int side)
        {
            return gloveTemplate[side] ? $"ok({gloveBonesFound[side]} bones)" : $"none({gloveBonesFound[side]}/{GloveBoneNames.Length} bones)";
        }

        /// <summary>
        /// For the debug dump: how a remote hand is driven ("anim", "glove" or "-"), with the glove's
        /// gun state (thrown and spin, 0..1) and whether the copy has an Animator and a glove.
        /// </summary>
        private static string HandDump(Remote remote, int h)
        {
            HandRig rig = remote.Hands[h];
            if (rig == null) return "none";
            string state = rig.Mode == "glove" ? $" thrown={rig.Thrown:F2} spin={rig.LastSpin:F2}" : "";
            return $"{rig.Mode}({state.TrimStart()}{(state.Length > 0 ? " " : "")}animator={rig.Animator != null} glove={rig.Glove != null})";
        }

        /// <summary>For the debug dump: whether a hand's shot effects exist and are intact.</summary>
        private static string FxDump(ShotFx fx)
        {
            if (fx == null) return "none";
            return (ShotFxAlive(fx) ? "ok" : "broken") + $"(rebound={fx.MissBeams != null} muzzle={fx.Muzzle != null} tex={fx.Texture != null} color={fx.TextureColorKey ?? "-"})";
        }

        /// <summary>For the debug dump: shots fired, and the baseline (or "trigger" for the bool fallback).</summary>
        private static string ShotDump(Remote remote, int hand)
        {
            ShotState state = remote.Shot[hand];
            string tracking = state.HasBaseline ? "at " + state.Baseline : (state.HasLastTrigger ? "trigger" : "none");
            return $"{state.Fired} ({tracking})";
        }

        // ── Headshots (v2.41, 19.14) ──

        /// <summary>
        /// One of this player's guns just fired (Gun.UpdateTrigger returned true): did the shot hit a
        /// shown remote avatar's head first? If so, report it and play the effect on that avatar.
        /// </summary>
        private static void CheckHeadshot(Gun gun)
        {
            if (!MpSession.HeadshotEnabled || !MpSession.PresenceEnabled || !MpSession.InLobby) return;
            if (!Config.ShowOtherPlayers || remotes.Count == 0 || InSong()) return;
            int hand = HandOf(gun);
            if (hand < 0) return;
            Transform firepoint = gun.firepoint;
            if (firepoint == null) return;

            // The avatar parts are moved by their transforms; make the colliders follow before casting.
            Physics.SyncTransforms();
            var hits = Physics.RaycastAll(firepoint.position, firepoint.forward, HeadshotRayLength,
                1 << PartColliderLayer, QueryTriggerInteraction.Ignore);
            if (hits == null || hits.Length == 0) return;

            Remote victim = null;
            bool victimHead = false;
            float nearest = float.MaxValue;
            for (int i = 0; i < hits.Length; i++)
            {
                RaycastHit hit = hits[i];
                Collider collider = hit.collider;
                if (collider == null || hit.distance >= nearest) continue;
                Remote owner = RemoteOwning(collider.transform, out bool isHead);
                if (owner == null) continue; // the local guns, or anything else on the layer
                nearest = hit.distance;
                victim = owner;
                victimHead = isHead;
            }
            if (victim == null || !victimHead) return; // a miss, or their body or gun took it

            SendHeadshotOn(victim, $"{(hand == 0 ? "left" : "right")} gun hit {victim.UserId}'s head at {nearest:F2} m");
        }

        /// <summary>
        /// Reports a headshot on another player and plays the effect on their avatar, unless that player
        /// was reported less than HeadshotSendCooldown ago. True when it was sent.
        /// </summary>
        private static bool SendHeadshotOn(Remote victim, string logLine)
        {
            float now = Time.unscaledTime;
            if (now - victim.LastHeadshotSent < HeadshotSendCooldown) return false;
            victim.LastHeadshotSent = now;
            headshotsSent++;
            Log("headshot: " + logLine);

            MpSession.SendHeadshot(victim.UserId);
            PlayRemoteHeadshot(victim); // the server never echoes it back (19.14.2)
            return true;
        }

        /// <summary>
        /// v2.48, from LateTick: did one of this player's thrown guns touch a shown remote avatar's head
        /// this frame? Since v2.67 "thrown" here means out of the hand (IsOutOfHand): held in the throw,
        /// or flying back after it's released. The gun's solid tricks box, grown by ThrownHeadMargin, is overlapped against the
        /// Player layer where it is now, and swept from where it was last frame. Only a head counts
        /// (RemoteOwning skips the local guns and anything that isn't another player). After a hit,
        /// that gun waits ThrownHeadshotCooldown before it can headshot anyone again.
        /// </summary>
        private static void CheckThrownGunHeadshots()
        {
            bool allowed = MpSession.HeadshotEnabled && MpSession.PresenceEnabled && MpSession.InLobby
                && Config.ShowOtherPlayers && remotes.Count > 0 && !InSong() && !thrownHeadshotFailed;
            bool synced = false;

            for (int h = 0; h < 2; h++)
            {
                Gun gun = h == 0 ? localGunL : localGunR;
                BoxCollider box = ThrownHeadBox(gun, h);
                if (!allowed || box == null || !IsOutOfHand(gun, out bool returning))
                {
                    thrownHeadHasLast[h] = false;
                    continue;
                }

                try
                {
                    Transform t = box.transform;
                    Vector3 center = t.TransformPoint(box.center);
                    Vector3 scale = t.lossyScale;
                    Vector3 half = new Vector3(
                        Mathf.Abs(box.size.x * scale.x) * 0.5f + ThrownHeadMargin,
                        Mathf.Abs(box.size.y * scale.y) * 0.5f + ThrownHeadMargin,
                        Mathf.Abs(box.size.z * scale.z) * 0.5f + ThrownHeadMargin);
                    Quaternion rotation = t.rotation;
                    Vector3 last = thrownHeadHasLast[h] ? thrownHeadLastCenter[h] : center;
                    thrownHeadLastCenter[h] = center;
                    thrownHeadHasLast[h] = true;

                    if (Time.unscaledTime - lastThrownHeadshot[h] < ThrownHeadshotCooldown) continue;

                    if (!synced)
                    {
                        Physics.SyncTransforms(); // the avatar copies are moved by their transforms
                        synced = true;
                    }

                    int mask = 1 << PartColliderLayer;
                    Remote victim = null;
                    var overlaps = Physics.OverlapBox(center, half, rotation, mask, QueryTriggerInteraction.Ignore);
                    if (overlaps != null)
                    {
                        for (int i = 0; i < overlaps.Length && victim == null; i++)
                            victim = HeadOwner(overlaps[i]);
                    }

                    // A fast gun can cross a head between two frames: sweep from last frame's position.
                    Vector3 travel = center - last;
                    float distance = travel.magnitude;
                    if (victim == null && distance > 0.001f)
                    {
                        var hits = Physics.BoxCastAll(last, half, travel / distance, rotation, distance, mask, QueryTriggerInteraction.Ignore);
                        if (hits != null)
                        {
                            float nearest = float.MaxValue;
                            for (int i = 0; i < hits.Length; i++)
                            {
                                RaycastHit hit = hits[i];
                                if (hit.distance >= nearest) continue;
                                Remote owner = HeadOwner(hit.collider);
                                if (owner == null) continue;
                                nearest = hit.distance;
                                victim = owner;
                            }
                        }
                    }
                    if (victim == null) continue;

                    if (SendHeadshotOn(victim, $"thrown {(h == 0 ? "left" : "right")} gun{(returning ? " (returning)" : "")} hit {victim.UserId}'s head"))
                    {
                        lastThrownHeadshot[h] = Time.unscaledTime;
                        thrownHeadshotsSent++;
                        if (returning) returningHeadshotsSent++;
                    }
                }
                catch (Exception ex)
                {
                    thrownHeadshotFailed = true; // logged once, not every frame
                    Log($"thrown gun headshot check failed, turned off for this session: {ex.Message}");
                }
            }
        }

        /// <summary>The shown remote avatar whose head this collider is part of, or null.</summary>
        private static Remote HeadOwner(Collider collider)
        {
            if (collider == null) return null;
            Remote owner = RemoteOwning(collider.transform, out bool isHead);
            return isHead ? owner : null;
        }

        /// <summary>
        /// A local gun's solid box on GunX/tricks. Looked up under the Gun while it's in hand; while the
        /// gun is thrown "tricks" isn't under the Gun anymore, so the box found last is kept.
        /// </summary>
        private static BoxCollider ThrownHeadBox(Gun gun, int hand)
        {
            if (!IsAlive(gun)) return null;
            Transform tricks = gun.transform.Find(GunColliderPath);
            if (tricks != null)
            {
                BoxCollider box = tricks.GetComponent<BoxCollider>();
                thrownHeadBox[hand] = box != null && !box.isTrigger ? box : null;
            }
            else if (!IsAlive(thrownHeadBox[hand]))
            {
                thrownHeadBox[hand] = null;
            }
            return thrownHeadBox[hand];
        }

        /// <summary>
        /// This player shot their own head (v2.43): the native effect has already played here; tell the
        /// lobby so everyone else plays it on this player's avatar. Only called for native shots
        /// (a real gun), never for the mod's own OnShotHead calls.
        /// </summary>
        private static void ReportSelfHeadshot(Gun gun)
        {
            if (!MpSession.HeadshotEnabled || !MpSession.PresenceEnabled || !MpSession.InLobby) return;
            if (InSong()) return;
            string me = MpSession.MyUserId;
            if (string.IsNullOrEmpty(me)) return;

            float now = Time.unscaledTime;
            if (now - lastSelfHeadshotSent < HeadshotSendCooldown) return;
            lastSelfHeadshotSent = now;
            headshotsSent++;
            selfHeadshotsSent++;
            int hand = HandOf(gun);
            Log($"headshot: shot my own head ({(hand == 0 ? "left" : hand == 1 ? "right" : "unknown")} gun)");

            MpSession.SendHeadshot(me);
        }

        /// <summary>The shown remote avatar a collider belongs to, and whether it is part of its head. Null for anything else.</summary>
        private static Remote RemoteOwning(Transform t, out bool isHead)
        {
            isHead = false;
            foreach (Remote remote in remotes.Values)
            {
                if (remote.Root == null || !remote.Root.activeSelf || remote.InSong) continue;
                if (!t.IsChildOf(remote.Root.transform)) continue;
                isHead = remote.Head != null && t.IsChildOf(remote.Head);
                return remote;
            }
            return null;
        }

        /// <summary>
        /// A headshot relayed by the server (19.14.3): on this player, the native effect; on someone
        /// else, the avatar effect, ignored when their avatar isn't shown (the contract's rule).
        /// </summary>
        private static void HandleHeadshot(MpHeadshot headshot)
        {
            if (headshot == null) return;
            headshotsReceived++;
            if (!Config.HeadshotEffects || InSong()) return;

            if (headshot.target == MpSession.MyUserId)
            {
                PlayLocalHeadshot();
                return;
            }

            if (!remotes.TryGetValue(headshot.target, out Remote remote)) return;
            if (remote.Root == null || !remote.Root.activeSelf || remote.InSong || remote.Head == null || !remote.Head.gameObject.activeSelf) return;
            PlayRemoteHeadshot(remote);
        }

        /// <summary>This player was hit: exactly what shooting your own head does.</summary>
        private static void PlayLocalHeadshot()
        {
            PostprocController controller = FindPostproc();
            if (controller == null)
            {
                Log("headshot on me: no PostprocController, effect skipped");
                return;
            }
            controller.OnShotHead(localHead != null ? localHead.position : Vector3.zero, null);
        }

        /// <summary>Starts (or restarts) the effect on a remote avatar, with the sound when Headshot Sounds is on.</summary>
        private static void PlayRemoteHeadshot(Remote remote)
        {
            if (!Config.HeadshotEffects) return;
            remote.HeadshotStart = Time.time;
            if (Config.HeadshotSounds) PlayHeadshotSound();
        }

        /// <summary>
        /// The native headshot sound alone: OnShotHead plays it and sets mShotHeadCountdown, which is
        /// put straight back (nothing runs in between), so this player's screen doesn't flash and an
        /// effect of their own already running carries on unchanged.
        /// </summary>
        private static void PlayHeadshotSound()
        {
            PostprocController controller = FindPostproc();
            if (controller == null) return;
            float before = controller.mShotHeadCountdown;
            controller.OnShotHead(Vector3.zero, null);
            controller.mShotHeadCountdown = before;
        }

        private static PostprocController FindPostproc()
        {
            if (!IsAlive(postprocController)) postprocController = UnityEngine.Object.FindObjectOfType<PostprocController>();
            return postprocController;
        }

        /// <summary>
        /// Each frame while shown: the effect's colour on that avatar's head, body and hands, on
        /// BlendPostproc's curve (see the class notes). Ends itself after about 2 s.
        /// </summary>
        private static void UpdateHeadshotFx(Remote remote)
        {
            if (remote.HeadshotStart < 0f) return;
            float c = 1f - (Time.time - remote.HeadshotStart) * HeadshotDrainPerSecond;
            if (c <= 0f || !Config.HeadshotEffects)
            {
                EndHeadshotFx(remote);
                return;
            }

            if (remote.HeadshotRenderers == null) remote.HeadshotRenderers = CollectHeadshotRenderers(remote);
            if (headshotBlock == null) headshotBlock = new MaterialPropertyBlock();

            float c2 = c * c;
            Color tint = Color.HSVToRGB(Mathf.Repeat(c2, 1f), c, 1f);
            float boost = Mathf.Min(Mathf.Pow(2f, 4f * c2), HeadshotMaxBoost);

            foreach (HeadshotRenderer entry in remote.HeadshotRenderers)
            {
                if (entry.Renderer == null) continue;
                Color color = new Color(entry.Base.r * tint.r * boost, entry.Base.g * tint.g * boost, entry.Base.b * tint.b * boost, entry.Base.a);
                headshotBlock.Clear();
                headshotBlock.SetColor(ColorProperty, color);
                entry.Renderer.SetPropertyBlock(headshotBlock);
            }
        }

        /// <summary>Stops the effect and gives the renderers back their material's own colour.</summary>
        private static void EndHeadshotFx(Remote remote)
        {
            if (remote.HeadshotStart < 0f) return;
            remote.HeadshotStart = -1f;
            if (remote.HeadshotRenderers == null) return;
            if (headshotBlock == null) headshotBlock = new MaterialPropertyBlock();
            headshotBlock.Clear(); // an empty block overrides nothing
            foreach (HeadshotRenderer entry in remote.HeadshotRenderers)
            {
                if (entry.Renderer != null) entry.Renderer.SetPropertyBlock(headshotBlock);
            }
        }

        /// <summary>Every renderer under the head, body and hands whose material has _Color (ShinyHands).</summary>
        private static List<HeadshotRenderer> CollectHeadshotRenderers(Remote remote)
        {
            var list = new List<HeadshotRenderer>();
            Transform[] parts = { remote.Head, remote.Body, remote.LHand, remote.RHand };
            foreach (Transform part in parts)
            {
                if (part == null) continue;
                var renderers = part.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer renderer = renderers[i];
                    if (renderer == null) continue;
                    Material mat = renderer.sharedMaterial;
                    if (mat == null || !mat.HasProperty(ColorProperty)) continue;
                    list.Add(new HeadshotRenderer { Renderer = renderer, Base = mat.GetColor(ColorProperty) });
                }
            }
            Log($"headshot effect on {remote.UserId}: {list.Count} renderer(s)");
            return list;
        }

        private static void Log(string message)
        {
            DebugLog.Log("[MpPresence] " + message);
        }

        /// <summary>
        /// Counts this player's shots (v2.40): Gun.UpdateTrigger returns true on the frame a press
        /// registers, which is when the gun fires (menus included). PreciseTiming has its own
        /// postfix on the same method; the two are independent, so this works with Precise Shot
        /// Timing off. Not Gun.Fire: patching that breaks shots that hit no target (PreciseTiming.cs).
        /// </summary>
        [HarmonyPatch(typeof(Gun), "UpdateTrigger")]
        private static class Gun_UpdateTrigger_CountShots
        {
            private static void Postfix(Gun __instance, bool __result)
            {
                if (!__result) return;
                // A press while the gun is thrown registers but doesn't fire: no count, no
                // headshot check, no queued shot (rebounds, gunHit).
                if (GunOutOfHand(__instance)) return;
                try
                {
                    CountLocalShot(__instance);
                }
                catch (Exception ex)
                {
                    Log($"shot count failed: {ex.Message}");
                }
                try
                {
                    CheckHeadshot(__instance);
                }
                catch (Exception ex)
                {
                    Log($"headshot check failed: {ex.Message}");
                }
                try
                {
                    QueueLocalShot(__instance); // rebounds off other players' discs and guns, gunHit (LateTick)
                }
                catch (Exception ex)
                {
                    Log($"queueing own shot failed: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Shooting your own head (v2.43): the game's head toy calls OnShotHead(position, gun) with the
        /// gun that fired. The mod's own calls (PlayLocalHeadshot, PlayHeadshotSound) pass a null gun,
        /// which is how they are told apart (checked in game 2026-11-02: native self-shots pass
        /// GunLeft/GunRight). A postfix, so the native effect and sound always run first.
        /// </summary>
        [HarmonyPatch(typeof(PostprocController), "OnShotHead", new Type[] { typeof(Vector3), typeof(Gun) })]
        private static class PostprocController_OnShotHead_ReportSelf
        {
            private static void Postfix(Gun gun)
            {
                if (gun == null) return; // one of the mod's own calls
                try
                {
                    ReportSelfHeadshot(gun);
                }
                catch (Exception ex)
                {
                    Log($"own headshot report failed: {ex.Message}");
                }
            }
        }
    }
}