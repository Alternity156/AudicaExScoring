using System;
using System.Collections.Generic;
using UnhollowerBaseLib;
using UnityEngine;

namespace ExScoringMod
{
    internal static class ChainArrow
    {
        private const string ArrowObjectName = "ExChainArrow";

        private static readonly Dictionary<int, Color> DefaultChainColors = new Dictionary<int, Color>();

        // One shared material for every arrow, ever. Created once from whatever
        // chainLine sharedMaterial we first see, then reused via sharedMaterial so
        // arrows batch together instead of each holding a private clone. Color
        // comes from LineRenderer.startColor/endColor (not the material), and
        // travel/glow come from a per-renderer MaterialPropertyBlock, so a shared
        // material asset is all any arrow ever actually needs.
        private static Material sSharedArrowMaterial;

        // Caches the arrow LineRenderer per target so GetOrCreate/Hide don't need
        // to walk the transform hierarchy with Find() every frame.
        private static readonly Dictionary<int, LineRenderer> ArrowCache = new Dictionary<int, LineRenderer>();

        public static LineRenderer GetOrCreate(Target target)
        {
            int id = target.GetInstanceID();

            if (ArrowCache.TryGetValue(id, out LineRenderer cached) && cached != null)
                return cached;

            // Fallback for the rare case the cache missed (e.g. first call after
            // a pooled target got reused) but the arrow object still exists.
            Transform existing = target.transform.Find(ArrowObjectName);
            if (existing != null)
            {
                LineRenderer existingLr = existing.GetComponent<LineRenderer>();
                ArrowCache[id] = existingLr;
                return existingLr;
            }

            LineRenderer src = target.chainLine;
            if (src == null)
                return null;

            if (sSharedArrowMaterial == null)
            {
                // sharedMaterial never triggers Unity's auto-instancing, unlike .material.
                // We only ever need to read this once, to grab a shader/template for the
                // one arrow material every arrow will reuse from then on.
                Material template = src.sharedMaterial;
                if (template == null)
                {
                    DebugLog.Log("[ChainArrow] chainLine.sharedMaterial is null, skipping arrow creation");
                    return null;
                }
                sSharedArrowMaterial = new Material(template);
            }

            GameObject go = new GameObject(ArrowObjectName);
            go.transform.SetParent(target.transform, false);

            LineRenderer lr = go.AddComponent<LineRenderer>();
            lr.sharedMaterial = sSharedArrowMaterial;
            lr.widthMultiplier = src.widthMultiplier;
            lr.useWorldSpace = src.useWorldSpace;
            lr.textureMode = src.textureMode;
            lr.numCapVertices = src.numCapVertices;
            lr.numCornerVertices = src.numCornerVertices;
            lr.sortingLayerID = src.sortingLayerID;
            lr.sortingOrder = src.sortingOrder;
            lr.positionCount = 3;
            lr.enabled = false;

            ArrowCache[id] = lr;
            return lr;
        }

        public static void Hide(Target target)
        {
            int id = target.GetInstanceID();

            if (ArrowCache.TryGetValue(id, out LineRenderer cached) && cached != null)
            {
                cached.enabled = false;
                return;
            }

            Transform existing = target.transform.Find(ArrowObjectName);
            if (existing != null)
            {
                LineRenderer lr = existing.GetComponent<LineRenderer>();
                ArrowCache[id] = lr;
                lr.enabled = false;
            }
        }

        public static Color GetHandColor(Target.TargetHandType hand)
        {
            if (KataConfig.I == null)
                return Color.white;

            switch (hand)
            {
                case Target.TargetHandType.Left: return KataConfig.I.leftHandColor;
                case Target.TargetHandType.Right: return KataConfig.I.rightHandColor;
                case Target.TargetHandType.Either: return KataConfig.I.eitherHandColor;
                default: return Color.white;
            }
        }

        // Set only while a stats panel is being built for someone else's run (leaderboard stats),
        // so its graphs use that player's gun colors instead of ours. See GameplayStatsPanel.cs.
        private static Color? statsLeftColorOverride;
        private static Color? statsRightColorOverride;

        /// <summary>
        /// Overrides the left/right colors returned by GetStatsHandColor from "#RRGGBB" strings
        /// (ApiContract.md Section 14). Each hand is overridden independently; a null or unparsable
        /// value leaves that hand on the local color. Always pair with ClearStatsHandColorOverride.
        /// </summary>
        public static void SetStatsHandColorOverride(ExScoring.GunColorsData gunColors)
        {
            statsLeftColorOverride = null;
            statsRightColorOverride = null;
            if (gunColors == null) return;

            Color parsed;
            if (!string.IsNullOrEmpty(gunColors.left) && ColorUtility.TryParseHtmlString(gunColors.left, out parsed))
                statsLeftColorOverride = parsed;
            if (!string.IsNullOrEmpty(gunColors.right) && ColorUtility.TryParseHtmlString(gunColors.right, out parsed))
                statsRightColorOverride = parsed;
        }

        public static void ClearStatsHandColorOverride()
        {
            statsLeftColorOverride = null;
            statsRightColorOverride = null;
        }

        /// <summary>
        /// Hand color for the stats graphs (Timing / Aim / Song Timeline). Same as GetHandColor unless
        /// an override is active for that hand. Either-hand and other targets are never overridden.
        /// </summary>
        public static Color GetStatsHandColor(Target.TargetHandType hand)
        {
            if (hand == Target.TargetHandType.Left && statsLeftColorOverride.HasValue)
                return statsLeftColorOverride.Value;
            if (hand == Target.TargetHandType.Right && statsRightColorOverride.HasValue)
                return statsRightColorOverride.Value;
            return GetHandColor(hand);
        }

        public static Color GetChainHandColor(Target.TargetHandType hand)
        {
            Color c = GetHandColor(hand);
            return hand == Target.TargetHandType.Either ? c : c / 2;
        }

        public static void ApplyColor(LineRenderer lr, Color color)
        {
            lr.startColor = color;
            lr.endColor = color;
        }

        public static Color GetDefaultChainColor(LineRenderer chain)
        {
            int id = chain.GetInstanceID();
            if (!DefaultChainColors.TryGetValue(id, out Color c))
            {
                c = chain.startColor;
                DefaultChainColors[id] = c;
            }
            return c;
        }

        /// <summary>
        /// Chain line colour (Config.ChainLineColorMode), set once when a chain node spawns
        /// (TargetUpdateHooks.OnSpawned). It used to be set every frame from an
        /// UpdateChainLineAnim postfix; patching that method costs a managed allocation per chain
        /// node per frame (claude/Chain-Lag-Findings.md). The line's original colour is cached
        /// first, so a reused target goes back to it when the mode is Default.
        /// </summary>
        public static void ApplySpawnColor(Target target, Target.TargetHandType hand)
        {
            LineRenderer chain = target.chainLine;
            if (chain == null)
                return;

            Color original = GetDefaultChainColor(chain);
            ApplyColor(chain, Config.ChainLineColorMode == 1 ? GetChainHandColor(hand) : original);
        }

        /// <summary>
        /// Line-style arrow on a chain node's line, every frame. Called from the
        /// Target.UpdateChainLineAnim postfix, which TargetUpdateHooks only patches in when
        /// line-style arrows are on. Hides the arrow when the style or the arrow is off.
        /// </summary>
        public static void UpdateLineArrow(Target target)
        {
            if (!Config.EnableChainArrow || Config.ChainArrowStyle != 0)
            {
                Hide(target);
                return;
            }

            LineRenderer chain = target.chainLine;
            if (chain == null || !chain.enabled || chain.positionCount < 2)
            {
                Hide(target);
                return;
            }

            Vector3 p0 = chain.GetPosition(0);
            Vector3 p1 = chain.GetPosition(1);

            Vector3 dir = p1 - p0;
            float len = dir.magnitude;
            if (len < 0.0001f)
            {
                Hide(target);
                return;
            }
            dir /= len;

            // Grid-based "too short to bother" filter — chart data (pitch/gridOffset),
            // not live world position, so it's unaffected by view direction or by
            // whatever distance a mapper placed this particular note at.
            if (IsChainSegmentTooShort(target))
            {
                Hide(target);
                return;
            }

            // Concurrent-density thinning — once too many arrow-worthy chains are
            // active in the same frame, skip every Nth one evenly.
            if (!ShouldShowArrowForDensity())
            {
                Hide(target);
                return;
            }

            LineRenderer arrow = GetOrCreate(target);
            if (arrow == null)
                return;

            SyncRevealAnimation(target, arrow, chain);

            Vector3 mid = (p0 + p1) * 0.5f;
            Vector3 perp = Vector3.Cross(dir, target.transform.forward).normalized;

            float arrowSize = Mathf.Clamp(len * Config.ArrowLength, 0.02f, 0.5f);
            Vector3 back = -dir * arrowSize;
            Vector3 side = perp * arrowSize * 0.6f;

            arrow.SetPosition(0, mid + back + side);
            arrow.SetPosition(1, mid + dir * arrowSize);
            arrow.SetPosition(2, mid + back - side);
            arrow.widthMultiplier = Config.ArrowWidth;

            Target.TargetHandType hand = GetCachedHandType(target);
            Color arrowColor = Config.ArrowColorMode == 1
                ? GetChainHandColor(hand)
                : Color.white;
            ApplyColor(arrow, arrowColor);

            arrow.enabled = true;
        }

        private static readonly Dictionary<int, Target.TargetHandType> HandTypeCache = new Dictionary<int, Target.TargetHandType>();

        public static void CacheHandType(Target target, Target.TargetHandType handType)
        {
            HandTypeCache[target.GetInstanceID()] = handType;
        }

        public static Target.TargetHandType GetCachedHandType(Target target)
        {
            return HandTypeCache.TryGetValue(target.GetInstanceID(), out var hand)
                ? hand
                : Target.TargetHandType.None;
        }

        public static void ClearCache(Target target)
        {
            int id = target.GetInstanceID();
            HandTypeCache.Remove(id);
            ArrowCache.Remove(id);
            DefaultChainColors.Remove(target.chainLine != null ? target.chainLine.GetInstanceID() : -1);
            ForgetNodeTarget(target);
        }

        /// <summary>
        /// Mirrors the chain's own current reveal ("travel") and glow shader
        /// values onto the arrow's material, by reading them straight off the
        /// chain's material and copying them via the shared property IDs
        /// (Target.mChainTravelProperty.mID / mChainGlowProperty.mID). We do
        /// NOT call MaterialFloatPropertyUpdater.UpdateValue here -- it appears
        /// to be a stateful/damped updater (it has an internal mValue field),
        /// and the game's own UpdateChainLineAnim already calls it once per
        /// frame for the chain. Calling it a second time for the arrow would
        /// double-step that internal damping, which is what caused the arrow
        /// to visibly race ahead of the chain's real reveal on long lead-in
        /// windows (isolated chains / the first link in a sequence). Reading
        /// the already-updated value straight from the chain's material and
        /// copying it avoids touching that state a second time.
        /// </summary>
        public static void SyncRevealAnimation(Target target, LineRenderer arrow, LineRenderer chain)
        {
            if (arrow == null || chain == null)
                return;

            var travelProp = target.mChainTravelProperty;
            var glowProp = target.mChainGlowProperty;

            var chainBlock = sChainBlock ?? (sChainBlock = new MaterialPropertyBlock());
            var arrowBlock = sArrowBlock ?? (sArrowBlock = new MaterialPropertyBlock());

            chain.GetPropertyBlock(chainBlock);
            arrow.GetPropertyBlock(arrowBlock);

            if (travelProp != null)
            {
                float travelValue = chainBlock.GetFloat(travelProp.mID);
                arrowBlock.SetFloat(travelProp.mID, travelValue);
            }

            if (glowProp != null)
            {
                float glowValue = chainBlock.GetFloat(glowProp.mID);
                arrowBlock.SetFloat(glowProp.mID, glowValue);
            }

            arrow.SetPropertyBlock(arrowBlock);
        }

        private static MaterialPropertyBlock sChainBlock;
        private static MaterialPropertyBlock sArrowBlock;

        // ── Grid-based "too short to bother" filter ──
        // Uses chart data (pitch + gridOffset) rather than live world position, so
        // it's unaffected by which way the player's looking (VR head orientation)
        // and by whatever distance a mapper chose to place a given note at.
        // Mirrors DifficultyCalculator's GetTrueCoordinates.
        private static Vector2 GetGridCoordinates(SongCues.Cue cue)
        {
            float x = cue.pitch % 12;
            float y = (int)(cue.pitch / 12);
            x += cue.gridOffset.x;
            y += cue.gridOffset.y;
            return new Vector2(x, y);
        }

        public static bool IsChainSegmentTooShort(Target target)
        {
            var cue = target.mCue;
            if (cue == null || cue.chainPrevious == null)
                return false; // nothing to compare against; don't skip

            return IsGridSegmentTooShort(cue, cue.chainPrevious);
        }

        /// <summary>True when two cues are closer on the grid than Config.ChainArrowMinPitchDistance.</summary>
        public static bool IsGridSegmentTooShort(SongCues.Cue a, SongCues.Cue b)
        {
            if (a == null || b == null)
                return false;
            float dist = Vector2.Distance(GetGridCoordinates(a), GetGridCoordinates(b));
            return dist < Config.ChainArrowMinPitchDistance;
        }

        // ── Concurrent-density thinning ──
        // Once more than Config.ChainArrowMaxSimultaneous arrow-worthy chains are
        // active in the same frame, skip every Nth one so total arrow draw calls
        // stay bounded during extreme bursts. Skip level is based on last frame's
        // count (this frame's total isn't known until it's over), and only counts
        // chains that already passed the pitch-distance filter, so degenerate/
        // stacked chains don't eat into the budget.
        private static int sDensityFrame = -1;
        private static int sDensityIndexThisFrame = 0;
        private static int sDensityCountThisFrame = 0;
        private static int sDensityCountLastFrame = 0;
        private static int sDensitySkipLevel = 0;

        public static bool ShouldShowArrowForDensity()
        {
            int frame = Time.frameCount;
            if (frame != sDensityFrame)
            {
                sDensityCountLastFrame = sDensityCountThisFrame;
                sDensityCountThisFrame = 0;
                sDensityIndexThisFrame = 0;
                sDensityFrame = frame;

                int threshold = Mathf.Max(1, Config.ChainArrowMaxSimultaneous);
                sDensitySkipLevel = sDensityCountLastFrame <= threshold
                    ? 0
                    : (sDensityCountLastFrame - 1) / threshold;
            }

            sDensityCountThisFrame++;
            int index = sDensityIndexThisFrame++;

            return (index % (sDensitySkipLevel + 1)) == 0;
        }

        // ══════════════════════════════════════════════════════════════════
        //  Node style: the chain node itself is shaped as an arrow
        // ══════════════════════════════════════════════════════════════════
        //
        // The node's mesh (Box001) is a flat diamond, 0.97 wide and 0.06 thick, with its four
        // points on the mesh's +-X and +-Y axes (UnityExplorer dump, 2026-11-30). A shared copy of it
        // is turned into a kite: every vertex with x > 0 has its x multiplied by
        // Config.NodeArrowLength (the tip), every vertex with x < 0 by NodeBackScale (a short back),
        // and the top and bottom points (x = 0) stay put. Thickness, bevel and UVs are untouched, so
        // the node keeps the game's own material, colour and animation.
        //
        // Each frame (Target.Update postfix) the node's own localRotation is turned about its Z
        // axis so the mesh's +X (the tip) points at the next node of the chain, measured in the
        // targetholder's space so the node stays flat to the player. The node's animation doesn't
        // drive its root rotation (localEuler stayed 0 all along the flight in the dump), so
        // nothing overwrites it. The tail node (no chainNext) points the way the chain came in.
        //
        // Triangle style (ChainArrowStyle 2) uses the same copy-and-reshape, with the back half
        // scaled by 0: the back point folds onto the line between the top and bottom points, which
        // becomes a flat base (the back bevel walls flatten into a solid base wall). The whole mesh
        // is then shifted back along X by a third of the tip's reach, so the triangle's centroid
        // sits on the node's centre (where it's hit) instead of the base.
        //
        // A node that's filtered out (Min Node Distance / Max Simultaneous), or any node while the
        // style is Line or the arrow is off, gets its original mesh and an identity rotation back.
        // Chain sustain tails (ChainSustain.cs) keep their own look and are never reshaped.

        /// <summary>The back point of the kite, as a multiple of the diamond's normal point.</summary>
        private const float NodeBackScale = 0.55f;

        /// <summary>The back of the triangle: the back half is folded flat onto the base.</summary>
        private const float TriangleBackScale = 0f;

        public static bool NodeStyleActive => Config.EnableChainArrow && (Config.ChainArrowStyle == 1 || Config.ChainArrowStyle == 2);

        private static bool TriangleStyle => Config.ChainArrowStyle == 2;

        private class NodeState
        {
            public MeshFilter Filter;
            public Mesh OriginalMesh;
            public bool IsKite;
            public bool HasDir;
            public Vector2 LastDirLocal;
        }

        private class KiteMesh
        {
            public Mesh Mesh;
            public Vector3[] SrcVerts;
            public Vector3[] SrcNormals;
            public float BuiltLength = -1f;
            public bool Triangle;
        }

        // Keyed by the node Target's instance ID.
        private static readonly Dictionary<int, NodeState> NodeStates = new Dictionary<int, NodeState>();
        // Every spawned target by its cue index, so a node can find the target of cue.chainNext / chainPrevious.
        private static readonly Dictionary<int, Target> TargetsByCueIndex = new Dictionary<int, Target>();
        // One reshaped copy per original mesh and shape (keyed by the original's instance ID and
        // kite / triangle), shared by every node.
        private static readonly Dictionary<long, KiteMesh> KiteMeshes = new Dictionary<long, KiteMesh>();

        private static bool sNodeErrorLogged;
        private static bool sUnreadableLogged;

        /// <summary>Called from Target.InitFromSpawner (postfix) for every target.</summary>
        public static void RegisterNodeTarget(Target target, SongCues.Cue cue)
        {
            if (target == null || cue == null)
                return;

            TargetsByCueIndex[cue.index] = target;

            int id = target.GetInstanceID();
            NodeStates.TryGetValue(id, out NodeState existing);

            // A reused target: put it back to a plain diamond before anything else.
            if (existing != null && existing.IsKite)
                SetDiamond(target, existing);

            bool isNode = cue.behavior == Target.TargetBehavior.Chain && !ChainSustain.IsChainSustain(cue);
            if (!isNode)
            {
                if (existing != null)
                    NodeStates.Remove(id);
                return;
            }

            MeshFilter mf = target.GetComponent<MeshFilter>();
            if (mf == null || mf.sharedMesh == null)
            {
                NodeStates.Remove(id);
                return;
            }

            NodeState st = existing ?? new NodeState();
            st.Filter = mf;
            st.OriginalMesh = mf.sharedMesh;
            st.IsKite = false;
            st.HasDir = false;
            st.LastDirLocal = Vector2.zero;
            NodeStates[id] = st;
        }

        private static void ForgetNodeTarget(Target target)
        {
            NodeStates.Remove(target.GetInstanceID());

            var cue = target.mCue;
            if (cue != null && TargetsByCueIndex.TryGetValue(cue.index, out Target mapped)
                && mapped != null && mapped.Pointer == target.Pointer)
            {
                TargetsByCueIndex.Remove(cue.index);
            }
        }

        /// <summary>Called from Target.Update (postfix) for every target; does nothing for non-nodes.</summary>
        public static void UpdateNodeArrow(Target target)
        {
            if (target == null)
                return;
            if (!NodeStates.TryGetValue(target.GetInstanceID(), out NodeState st))
                return;

            try
            {
                if (!NodeStyleActive)
                {
                    if (st.IsKite)
                        SetDiamond(target, st);
                    return;
                }

                SongCues.Cue cue = target.mCue;
                if (cue == null)
                    return;

                SongCues.Cue next = cue.chainNext;
                SongCues.Cue prev = cue.chainPrevious;

                // Same filters as the line arrow, on the segment the node points along.
                SongCues.Cue other = next ?? prev;
                if (other != null && IsGridSegmentTooShort(cue, other))
                {
                    if (st.IsKite) SetDiamond(target, st);
                    return;
                }

                if (!ShouldShowArrowForDensity())
                {
                    if (st.IsKite) SetDiamond(target, st);
                    return;
                }

                if (!TryGetNodeDirection(target, st, next, prev, out Vector2 dirLocal))
                {
                    if (st.IsKite) SetDiamond(target, st);
                    return;
                }

                Mesh kite = GetKiteMesh(st.OriginalMesh, TriangleStyle);
                if (kite == null)
                {
                    if (st.IsKite) SetDiamond(target, st);
                    return;
                }

                if (!st.IsKite || st.Filter.sharedMesh == null || st.Filter.sharedMesh.Pointer != kite.Pointer)
                    st.Filter.sharedMesh = kite;
                st.IsKite = true;

                float angle = Mathf.Atan2(dirLocal.y, dirLocal.x) * 57.29578f; // Mathf.Rad2Deg is stripped from the unhollowed Mathf
                target.transform.localRotation = Quaternion.Euler(0f, 0f, angle);

                st.LastDirLocal = dirLocal;
                st.HasDir = true;
            }
            catch (Exception e)
            {
                if (!sNodeErrorLogged)
                {
                    sNodeErrorLogged = true;
                    DebugLog.Log("[ChainArrow] Node arrow update failed (logged once): " + e);
                }
            }
        }

        /// <summary>
        /// The way the node's tip should point, in the node's parent (targetholder) space, XY only.
        /// Order: the next node's live position; the last direction used; the way the chain came in
        /// (previous target's live position, then the node's own chain line). The tail has no next
        /// node, so it uses the way in, then its last direction.
        /// </summary>
        private static bool TryGetNodeDirection(Target target, NodeState st, SongCues.Cue next, SongCues.Cue prev, out Vector2 dirLocal)
        {
            dirLocal = Vector2.zero;
            Transform tr = target.transform;
            Vector3 pos = tr.position;

            if (next != null)
            {
                if (TryGetLiveTarget(next.index, out Target nextTarget)
                    && ToLocalDir(tr, nextTarget.transform.position - pos, out dirLocal))
                    return true;

                if (st.HasDir)
                {
                    dirLocal = st.LastDirLocal;
                    return true;
                }
            }

            if (prev != null && TryGetLiveTarget(prev.index, out Target prevTarget)
                && ToLocalDir(tr, pos - prevTarget.transform.position, out dirLocal))
                return true;

            LineRenderer chain = target.chainLine;
            if (chain != null && chain.positionCount >= 2)
            {
                Vector3 p0 = chain.GetPosition(0);
                Vector3 p1 = chain.GetPosition(1);
                if (!chain.useWorldSpace)
                {
                    p0 = chain.transform.TransformPoint(p0);
                    p1 = chain.transform.TransformPoint(p1);
                }
                if (ToLocalDir(tr, p1 - p0, out dirLocal))
                    return true;
            }

            if (st.HasDir)
            {
                dirLocal = st.LastDirLocal;
                return true;
            }

            return false;
        }

        private static bool ToLocalDir(Transform node, Vector3 worldDir, out Vector2 dirLocal)
        {
            Transform space = node.parent;
            Vector3 l = space != null ? space.InverseTransformDirection(worldDir) : worldDir;
            dirLocal = new Vector2(l.x, l.y);
            if (dirLocal.sqrMagnitude < 1e-10f)
                return false;
            dirLocal.Normalize();
            return true;
        }

        private static bool TryGetLiveTarget(int cueIndex, out Target target)
        {
            if (TargetsByCueIndex.TryGetValue(cueIndex, out target) && target != null)
            {
                var cue = target.mCue;
                if (cue != null && cue.index == cueIndex && target.gameObject.activeInHierarchy)
                    return true;
            }
            target = null;
            return false;
        }

        private static void SetDiamond(Target target, NodeState st)
        {
            if (st.Filter != null && st.OriginalMesh != null)
                st.Filter.sharedMesh = st.OriginalMesh;
            target.transform.localRotation = Quaternion.identity;
            st.IsKite = false;
        }

        private static Mesh GetKiteMesh(Mesh original, bool triangle)
        {
            if (original == null)
                return null;

            long key = ((long)original.GetInstanceID() << 1) | (triangle ? 1L : 0L);
            if (!KiteMeshes.TryGetValue(key, out KiteMesh km) || km.Mesh == null)
            {
                if (!original.isReadable)
                {
                    if (!sUnreadableLogged)
                    {
                        sUnreadableLogged = true;
                        DebugLog.Log("[ChainArrow] Chain node mesh '" + original.name + "' isn't readable, node arrows disabled");
                    }
                    return null;
                }

                km = new KiteMesh();
                km.Triangle = triangle;
                km.Mesh = UnityEngine.Object.Instantiate(original);
                km.Mesh.name = original.name + (triangle ? "_ExNodeTriangle" : "_ExNodeArrow");
                km.Mesh.hideFlags = HideFlags.DontUnloadUnusedAsset;

                Il2CppStructArray<Vector3> v = original.vertices;
                km.SrcVerts = new Vector3[v.Length];
                for (int i = 0; i < v.Length; i++) km.SrcVerts[i] = v[i];

                Il2CppStructArray<Vector3> n = original.normals;
                int nCount = n != null ? n.Length : 0;
                km.SrcNormals = new Vector3[nCount];
                for (int i = 0; i < nCount; i++) km.SrcNormals[i] = n[i];

                KiteMeshes[key] = km;
                DebugLog.Log("[ChainArrow] Built node " + (triangle ? "triangle" : "kite") + " mesh from '" + original.name + "' (" + km.SrcVerts.Length + " vertices)");
            }

            float length = Mathf.Clamp(Config.NodeArrowLength, 1f, 5f);
            if (Mathf.Abs(km.BuiltLength - length) > 0.0001f)
                ReshapeKite(km, length);

            return km.Mesh;
        }

        /// <summary>
        /// Stretches the +X half of the diamond by `length` and the -X half by the back scale
        /// (NodeBackScale for the kite, TriangleBackScale = 0 for the triangle).
        /// Normals get the matching inverse scale on X (x / scale, renormalised) so the bevel
        /// still lights correctly; for vertices on x = 0 the normal's own side decides the scale.
        /// At a back scale of 0, x / scale is replaced by its limit: a normal with any X part
        /// points straight back (the flattened base wall), one without keeps its Y and Z.
        /// The triangle is then shifted back by a third of its tip's reach so its centroid
        /// (base on x = 0, tip at maxX * length) sits on the node's origin.
        /// </summary>
        private static void ReshapeKite(KiteMesh km, float length)
        {
            float back = km.Triangle ? TriangleBackScale : NodeBackScale;
            int count = km.SrcVerts.Length;

            float shift = 0f;
            if (km.Triangle)
            {
                float maxX = 0f;
                for (int i = 0; i < count; i++)
                    if (km.SrcVerts[i].x > maxX) maxX = km.SrcVerts[i].x;
                shift = -(maxX * length) / 3f;
            }

            var verts = new Il2CppStructArray<Vector3>(count);
            for (int i = 0; i < count; i++)
            {
                Vector3 p = km.SrcVerts[i];
                float s = p.x > 0f ? length : back;
                verts[i] = new Vector3(p.x * s + shift, p.y, p.z);
            }
            km.Mesh.vertices = verts;

            if (km.SrcNormals.Length == count)
            {
                var normals = new Il2CppStructArray<Vector3>(count);
                for (int i = 0; i < count; i++)
                {
                    Vector3 p = km.SrcVerts[i];
                    Vector3 nrm = km.SrcNormals[i];
                    float side = p.x != 0f ? p.x : nrm.x;
                    float s = side > 0f ? length : (side < 0f ? back : 1f);

                    if (s > 0.0001f)
                    {
                        normals[i] = new Vector3(nrm.x / s, nrm.y, nrm.z).normalized;
                    }
                    else if (Mathf.Abs(nrm.x) > 0.0001f)
                    {
                        normals[i] = new Vector3(nrm.x > 0f ? 1f : -1f, 0f, 0f);
                    }
                    else
                    {
                        Vector3 yz = new Vector3(0f, nrm.y, nrm.z);
                        normals[i] = yz.sqrMagnitude > 1e-10f ? yz.normalized : new Vector3(-1f, 0f, 0f);
                    }
                }
                km.Mesh.normals = normals;
            }

            km.Mesh.RecalculateBounds();
            km.BuiltLength = length;
        }
    }
}