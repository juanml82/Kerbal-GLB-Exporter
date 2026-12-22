using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

using static Kerbal_Glb_Exporter.KerbalGlbExporter_ToolbarRegistration;

namespace Kerbal_Glb_Exporter
{
    /// <summary>
    /// Options controlling the visual (GLB) export. The GLB is a clean scene graph with
    /// materials, textures and lights, and deliberately has none of the print-oriented
    /// cleanup (which would punch holes in a visual model).
    /// </summary>
    internal sealed class VisualExportOptions
    {
        /// <summary>Include Unity Light components found on craft parts as glTF lights.</summary>
        public bool ExportLights = true;

        /// <summary>
        /// Include point lights that belong to the scene but not to any craft part (e.g.
        /// VAB/SPH environment lights near the craft). Off by default: those are usually
        /// far away and would pollute the scene root.
        /// </summary>
        public bool ExportNearbyLights = false;

        /// <summary>
        /// Emissive strength applied to materials whose glow is driven by a color above
        /// 1.0, or by KSP's glow shaders. Clamped by the glTF core spec without the
        /// KHR_materials_emissive_strength extension, which the writer emits when needed.
        /// </summary>
        public float EmissiveBoost = 2f;

        /// <summary>
        /// If true, the craft's lowest point (minimum rendered Y) is placed at Y=0,
        /// as if the craft were resting on the Blender floor. The PIVOT stays at the
        /// center of mass either way (the hub always carries its world placement),
        /// so this option only moves the geometry relative to the pivot. Works in
        /// any scene (editor, launch pad, orbit) -- it is measured from the
        /// assembled geometry, not from any in-game ground reference.
        /// </summary>
        public bool UseLowestPointAsOrigin = false;

        /// <summary>
        /// When true, glass materials (Unity render queue above the opaque Geometry
        /// queue: cockpit windows, KSP/Alpha/Cutoff cutouts, TU transparent
        /// variants) export with alphaMode BLEND instead of being forced opaque.
        /// OFF BY DEFAULT on purpose: cockpit interiors are NOT part of the flight
        /// scene and are never exported, so truly transparent windows would only
        /// show the hull's inner shell -- opaque is the faithful default.
        /// Regardless of this flag, glass materials are always NAMED with a
        /// " [glass]" suffix in the GLB, so they are trivial to find and retint /
        /// make reflective / delete in Blender.
        /// </summary>
        public bool ExportTransparentMaterials = false;

        /// <summary>
        /// When true, the export pipeline runs a recording session BEFORE collecting the
        /// scene: the user triggers part actions in game (deploy panels, extend booms,
        /// open bays) and moving transforms are sampled every frame. The samples become
        /// glTF animation clips. See the AnimationRecorder class.
        /// </summary>
        public bool RecordAnimations = false;
    }

    /// <summary>
    /// Collects the active craft as a VisualScene: one node per part (plus sub-nodes for
    /// the part's internal transform hierarchy), per-submesh primitives with UVs and
    /// normals, materials with embedded textures, and Unity lights.
    ///
    /// WHAT IS DELIBERATELY DIFFERENT FROM THE PRINT PIPELINE
    /// ------------------------------------------------------
    ///   - No triangle cleanup. MeshCleanup.RemoveBadTriangles/RemoveDuplicateTriangles
    ///     exist to make print geometry watertight; for a visual model they would delete
    ///     legitimate coincident faces ( decals, overlapping panels ) and leave holes.
    ///   - No PnTessellator smoothing. It reconstructs curvature by generating vertices,
    ///     which has no defined behavior for UVs -- it would tear textures.
    ///   - Full transform hierarchy preserved, so animated sub-objects (solar panels,
    ///     radiators, legs) arrive in Blender as movable nodes. Their CURRENT pose is
    ///     baked into the node transforms: deployed panels export deployed.
    ///   - Coordinates are in glTF space (right-handed, Y-up, meters). No print scale, no
    ///     orientation rotation: Blender is Y-up like KSP, and the user can reorient there.
    ///
    /// The skip logic (shrouds, variants, user-disabled renderers, launch clamps) is NOT
    /// reimplemented here -- it is MeshCollector.GetSkipReason, shared verbatim, so the
    /// visual export and the print export always agree about what is in the scene.
    /// </summary>
    internal static class VisualSceneCollector
    {
        // Unity is left-handed with a left-handed coordinate frame; glTF is right-handed.
        // Negating Z converts between them as a REFLECTION... which on its own would mirror
        // the model. The standard fix (used by every Unity->glTF pipeline) is to negate Z on
        // positions AND reverse triangle winding, which together produce a correct,
        // non-mirrored right-handed model. This collector does exactly that, once, here.
        // Built explicitly rather than via Matrix4x4.TRS: TRS composes T * R * S, and
        // Mono's implementation of that composition for scale-only matrices has been the
        // source of subtle float drift in other projects. Writing the diagonal directly is
        // exact and leaves no room for surprise.
        private static readonly Matrix4x4 UnityToGltf = new Matrix4x4(
            new Vector4(1f, 0f, 0f, 0f),
            new Vector4(0f, 1f, 0f, 0f),
            new Vector4(0f, 0f, -1f, 0f),
            new Vector4(0f, 0f, 0f, 1f));

        // The inverse-transpose of UnityToGltf, for normals. For this matrix (a pure Z
        // negation) the inverse-transpose equals the matrix itself, but it is written out
        // explicitly so the intent survives any future change to UnityToGltf.
        //
        // NOTE: built by hand instead of UnityToGltf.inverse.transpose because
        // Matrix4x4.inverse is an ECall into Unity's native math library and throws
        // SecurityException ("ECall methods must be packaged into a system module")
        // outside the Unity player -- which would take down the whole static
        // constructor (and with it every animation binding) in headless/tooling
        // contexts. The hand-written inverse is exact for this diagonal matrix.
        private static readonly Matrix4x4 UnityToGltfInverse = new Matrix4x4(
            new Vector4(1f, 0f, 0f, 0f),
            new Vector4(0f, 1f, 0f, 0f),
            new Vector4(0f, 0f, -1f, 0f),
            new Vector4(0f, 0f, 0f, 1f));
        // NormalToGltf == UnityToGltfInverse (the matrix is diagonal, so its transpose
        // is itself). Written out rather than computed: Matrix4x4.transpose is an ECall
        // into Unity's native math and throws outside the player (see note above).
        private static readonly Matrix4x4 NormalToGltf = UnityToGltfInverse;

        // Scratch buffers reused by BakeSkinnedMeshLocal. The export is single-threaded,
        // so static reuse is safe and avoids per-renderer allocations.
        // NOTE: KSP's Unity (5.x) exposes the skinning data on the MESH, not on the
        // renderer: Mesh.bindposes / Mesh.boneWeights (BoneWeight struct), while the
        // renderer only carries the bones list. There is no TryGetBoneIndices /
        // TryGetBoneWeights / bindPose on SkinnedMeshRenderer in this Unity version.
        private static Matrix4x4[] s_boneLocal = new Matrix4x4[0];
        private static Matrix4x4[] s_bindInverse = new Matrix4x4[0];
        private static Matrix4x4 s_rendInverse;

        public static VisualScene Build(
            List<Part> parts,
            VisualExportOptions options,
            bool showShrouds,
            bool excludeLaunchClamps,
            List<EngineShroudOption> engineOptions,
            HashSet<Transform> shroudTransformsToSkip,
            HashSet<Transform> inactiveVariantTransformsToSkip,
            HashSet<Transform> originallyHiddenVariantTransforms,
#if EXPORT_EXCLUSION_RULE_DEFINED
            List<ExportExclusionRule> exclusionRules,
#endif
            HashSet<string> disabledRendererKeys,
            HashSet<Renderer> disabledRenderers,
            HashSet<Transform> disabledRendererTransforms,
            HashSet<Part> enclosurePartsToExclude,
            string craftName,
            Action<string> status,
            List<VisualAnimationClip> animationClips = null)
        {
            VisualScene scene = new VisualScene();
            scene.CraftName = string.IsNullOrEmpty(craftName) ? "craft" : craftName;

            if (options == null)
                options = new VisualExportOptions();

            if (parts == null)
                return scene;

            // Per-build state. The node-name set in particular MUST be per-build: node
            // names are only required to be unique within one glTF document, and a static
            // set would accumulate across exports in the same session and inflate every
            // name with a pointless numeric suffix.
            HashSet<string> usedNodeNames = new HashSet<string>();

            // Per-build material/texture/light caches, keyed by Unity instance ID. They
            // are deliberately NOT static: instance IDs are recycled across scenes and
            // sessions, so a cache that outlived one export could map a recycled ID to a
            // freed material and silently texture the next craft with the previous one's.
            Dictionary<string, int> materialCache = new Dictionary<string, int>();
            Dictionary<string, int> textureCache = new Dictionary<string, int>();
            Dictionary<int, int> lightCache = new Dictionary<int, int>();

            HashSet<Part> variantParts = VariantSnapshotUtilities.BuildPartsWithVariantModules(parts);
            Dictionary<Part, bool> engineVisibility = BuildEngineVisibilityMap(engineOptions);

            // ---- EXPORT ORIGIN: the center of mass is ALWAYS the pivot ----------
            //
            // Design decision (user, 2026-12-20): the CoM is the pivot the 3D app
            // shows, ALWAYS, and the craft is centered on it in X/Z. The only choice
            // left is where Y=0 lands: at the CoM itself (the craft is perfectly
            // centered on the Blender origin) or at the craft's lowest point (it
            // rests on the Blender floor). Both are decided in the FINAL-GEOMETRY
            // PASS below, after the scene is assembled and measured -- the reliable
            // source for the lowest point is the assembled geometry, not the
            // pre-export renderer bounds.
            //
            // The CoM is resolved HERE (pre-shift Unity world space) and handed to
            // that pass, which places everything in one step.
            Vector3 comUnity = FindCenterOfMassPosition(parts);
            if (status != null)
            {
                Vector3 root = FindCraftRootPosition(parts);
                if (Vector3.Distance(comUnity, root) < 0.001f)
                    status("Center of mass not computable; the root part marks the pivot.");
            }

            // The craft root PART (the parentless one) and its Unity transform: the
            // fallback reference for the craft hub's placement. Resolved BEFORE the part
            // loop because BuildNodeTree needs it. Falls back to the first part with a
            // transform when no parentless part exists.
            Part craftRootPart = FindCraftRootPart(parts);
            Transform craftRootTransform = craftRootPart != null ? craftRootPart.transform : null;

            int partCount = 0;
            int skippedCount = 0;

            // Parts collected in THIS pass, in list order, with their root node lists --
            // consumed by the assembly pass after the loop. A part whose tree collapsed
            // into several replacement nodes contributes all of them.
            List<Part> orderedParts = new List<Part>();
            List<List<VisualNode>> partNodeLists = new List<List<VisualNode>>();

            foreach (Part part in parts)
            {
                partCount++;

                if (part == null || part.transform == null)
                    continue;

                if (excludeLaunchClamps && LaunchClampUtilities.IsLaunchClampPart(part))
                {
                    skippedCount++;
                    continue;
                }

                // Enclosing parts (fairings, tubes, bays) whose toggle is off are removed
                // whole -- identical rule to the print pipeline.
                bool hideWholePart = enclosurePartsToExclude != null && enclosurePartsToExclude.Contains(part);
                if (hideWholePart)
                {
                    skippedCount++;
                    continue;
                }

                // Shroud visibility follows the same master switch + per-engine logic.
                bool exportPartShrouds = showShrouds;
                if (engineVisibility.ContainsKey(part))
                    exportPartShrouds = exportPartShrouds && engineVisibility[part];

                bool hideEngineShroud = !exportPartShrouds;
                bool isEnclosurePart = enclosurePartsToExclude != null && enclosurePartsToExclude.Contains(part);
                bool bottomNodeHasNoAttachment =
                    AttachNodeUtilities.BottomAttachNodeIsEmpty(part) && !variantParts.Contains(part);

                // EVERY collected part gets a dedicated GROUP NODE named after the part
                // (the in-game part name, de-duplicated): the single object a user
                // selects in Blender to grab the whole part ("one landing leg"), and the
                // single unambiguous anchor a child part attaches under.
                //
                // WHY a group node instead of attaching under the part's first mesh node:
                // a part's Unity root often collapses into several replacement nodes
                // (flattening absorbs the root's transform into promoted children), so no
                // node in the part's list reliably carries the part's placement. The
                // earlier "anchor = first root node" scheme attached children under such
                // absorbed nodes and the matrices compounded wrong -- the "pieces in the
                // wrong positions and scales" symptom.
                //
                // Every part group hangs DIRECTLY under the craft hub (flat structure):
                // select/move/rotate the craft-named node and the whole vessel follows,
                // while each part stays an independent sibling of the others. Mirroring
                // KSP's part-attachment tree was tried and reverted: with skinned meshes
                // in the craft it could not be made to resolve reliably. Local matrices
                // are computed from world matrices after assembly
                // (local = parentWorldInverse * nodeWorld), so a flat parent chain is
                // all the geometry needs.
                // The group node represents the part's root transform.
                // Its WorldMatrix is the part's world transform in glTF space.
                // Local matrix will be computed after hierarchy assembly.
                VisualNode groupNode = new VisualNode();
                groupNode.Name = MakeUniqueNodeName(part.transform, usedNodeNames);
                groupNode.WorldMatrix = ToGltfMatrixArray(UnityToGltf * part.transform.localToWorldMatrix * UnityToGltfInverse);
                groupNode.Matrix = IdentityMatrix();

                // Build the part's node tree. Every transform that belongs to THIS part
                // (i.e. not the root of another part parented underneath it) becomes a node.
                // The result is a list because a part whose root is pure plumbing (no mesh
                // of its own, only children) collapses into its children -- all of them
                // become children of the group node.
                List<VisualNode> partNodes = BuildNodeTree(
                    part.transform,
                    true,
                    part.transform,
                    part,
                    scene,
                    options,
                    hideEngineShroud,
                    bottomNodeHasNoAttachment,
                    isEnclosurePart,
                    shroudTransformsToSkip,
                    inactiveVariantTransformsToSkip,
                    originallyHiddenVariantTransforms,
#if EXPORT_EXCLUSION_RULE_DEFINED
                    exclusionRules,
#endif
                    disabledRendererKeys,
                    disabledRenderers,
                    disabledRendererTransforms,
                    materialCache,
                    textureCache,
                    lightCache,
                    usedNodeNames,
                    ref skippedCount,
                    status);

                // The part's "root node list" for the assembly pass is the single group
                // node; the part's mesh nodes hang inside it. Child parts attach under
                // the group node -- one anchor per part, no ambiguity.
                if (partNodes != null)
                {
                    // NEW APPROACH: We no longer need RebuildSubtreeRelativeTo.
                    // All nodes already have their WorldMatrix set during collection.
                    // The local matrices will be computed from world matrices
                    // after the hierarchy is assembled.
                    for (int r = 0; r < partNodes.Count; r++)
                        groupNode.Children.Add(partNodes[r]);
                }

                orderedParts.Add(part);
                partNodeLists.Add(new List<VisualNode> { groupNode });

                if (partCount % 25 == 0 && status != null)
                    status("Collected " + partCount + " / " + parts.Count + " parts.");
            }

            // ---- NEW Assembly pass: Build hierarchy, then compute local matrices from world matrices ----
            //
            // This new approach is simpler and more robust:
            // 1. First, build the complete hierarchy (group nodes under parent groups or craft hub)
            // 2. Then, traverse the tree and compute each node's local matrix as:
            //    local = parentWorldInverse * nodeWorld
            //    (for root nodes under craft hub, parentWorld is the craft hub's world matrix = identity)
            //
            // Since all nodes already have their WorldMatrix set during collection (in glTF space),
            // this avoids all the complex RebuildSubtreeRelativeTo logic and ensures correct
            // positions/scales regardless of hierarchy structure.
            //
            // Map from part to its group node
            var partToGroupNode = new Dictionary<Part, VisualNode>();
            for (int i = 0; i < orderedParts.Count; i++)
            {
                var groupList = partNodeLists[i];
                if (groupList != null && groupList.Count > 0 && groupList[0] != null)
                    partToGroupNode[orderedParts[i]] = groupList[0];
            }

            // THE CRAFT HUB: synthetic node named after the craft
            VisualNode craftHub = new VisualNode();
            string hubName = SanitizeNodeName(scene.CraftName);
            if (string.IsNullOrEmpty(hubName))
                hubName = "Craft";
            string hubCandidate = hubName;
            int hubSuffix = 2;
            while (usedNodeNames.Contains(hubCandidate))
            {
                hubCandidate = hubName + "_" + hubSuffix.ToString();
                hubSuffix++;
            }
            usedNodeNames.Add(hubCandidate);
            craftHub.Name = hubCandidate;
            craftHub.Matrix = IdentityMatrix();
            // Craft hub WorldMatrix is the craft root's world transform in glTF space.
            // This makes the hub sit at the craft root's position, and parts attached
            // to it get local matrices relative to craft root (craftRoot⁻¹ * partWorld).
            // The CraftRootMatrix then applies the origin offset (CoM or root part).
            if (craftRootTransform != null)
                craftHub.WorldMatrix = ToGltfMatrixArray(UnityToGltf * craftRootTransform.localToWorldMatrix * UnityToGltfInverse);
            else
                craftHub.WorldMatrix = IdentityMatrix();

            // FLAT structure: every part group is a direct child of the craft hub.
            // The part groups were created in part order and already carry their world
            // matrices; the hub's own local matrices are computed from world matrices
            // right after assembly, so no KSP parent-attachment graph is needed here.
            for (int i = 0; i < orderedParts.Count; i++)
            {
                VisualNode groupNode = partToGroupNode[orderedParts[i]];
                if (groupNode != null)
                    craftHub.Children.Add(groupNode);
            }

            // The hub enters the scene as the single root.
            scene.Roots.Add(craftHub);

            // ---- FLIGHT ORIENTATION: upright, ALWAYS FIRST --------------------
            //
            // In the editor the ship is always axis-aligned and this is a no-op.
            // In flight the vessel can carry ANY world orientation (landed on a
            // slope, docked, tumbling), and exporting that pose verbatim delivered
            // a craft lying on its side in the viewer. The fix rotates every node's
            // world matrix by the INVERSE of the vessel's rotation, so the craft
            // ends up standing as if lifted straight up from its landing pose:
            // up = +Y, the pose the editor gives for free.
            //
            // ORDER MATTERS: this runs BEFORE the FINAL-GEOMETRY PASS, which
            // measures the lowest point and centers the CoM. Measuring first and
            // rotating after (the first version of this block) computed the floor
            // position from the PRE-ROTATION pose -- in floor mode the legs ended
            // up metres above Y=0 (the "the feet float above the floor" report).
            // Rotating first makes the measurement see exactly the geometry that
            // will be exported.
            if (HighLogic.LoadedSceneIsFlight && FlightGlobals.ActiveVessel != null)
            {
                // Orientation source: the vessel ACTOR's rotation -- NOT its position.
                // On Retooled the actor transform is IDENTITY in position (the
                // placement lives in the part transforms) while still carrying the
                // vessel's world rotation. GetTransform() returning null is not fatal:
                // the parentless part's rotation matches the vessel's on every KSP
                // version, and that is used as the fallback.
                Transform vesselT = null;
                try
                {
                    vesselT = FlightGlobals.ActiveVessel.GetTransform();
                }
                catch (Exception e)
                {
                    if (Log != null)
                        Log.Warning("[KerbalGlbExporter] Flight upright: vessel GetTransform threw (" +
                            e.Message + ") -- falling back to the root part rotation.");
                }
                Nullable<Quaternion> vesselRotation;
                if (vesselT != null)
                {
                    vesselRotation = vesselT.rotation;
                }
                else if (craftRootTransform != null)
                {
                    vesselRotation = craftRootTransform.rotation;
                }
                else
                {
                    vesselRotation = null;
                }

                if (vesselRotation.HasValue)
                {
                    // ---- ROTATE AROUND THE CO, NOT AROUND THE WORLD ORIGIN ----
                    //
                    // The vessel actor transform is IDENTITY in position on Retooled
                    // (the placement lives in the part transforms), so "rotate the
                    // world back upright" has no pivot that maps to the vessel.
                    // Rotating around the world origin moves the CoM (resolved in
                    // Unity world space at the top of Build) to R*com; the
                    // FINAL-GEOMETRY PASS then shifts by the PRE-ROTATION com and
                    // the pivot lands ~2|com| away from the ship -- the "pivot off
                    // to the side" flight export. Building T(p) * R * T(-p) with
                    // p = com (in Unity world space) fixes the CoM exactly and
                    // leaves the rest to the placement pass.
                    //
                    // Same math in glTF space with the mirrored pivot:
                    //   Unity:   p' = R(p - com) + com
                    //   glTF:    p' = Rg(p' - cg) + cg,  Rg = C * R * C^-1, cg = C * com
                    // which expands to the TRS below.
                    Vector3 comGltf = UnityToGltf.MultiplyPoint3x4(comUnity);
                    Matrix4x4 uprightRaw = Matrix4x4.TRS(Vector3.zero, Quaternion.Inverse(vesselRotation.Value), Vector3.one);
                    Matrix4x4 rotGltf = UnityToGltf * Matrix4x4.Translate(comUnity) * uprightRaw *
                        Matrix4x4.Translate(-comUnity) * UnityToGltfInverse;
                    ApplyWorldOffsetDeep(scene.Roots, rotGltf);
                    if (Log != null)
                        Log.Info("[KerbalGlbExporter] Flight upright: vessel rotation=" +
                            vesselRotation.Value.eulerAngles.ToString("F1") +
                            (vesselT == null ? " (root-part fallback; actor transform null)" : "") +
                            " -> inverted into the export.");
                }
            }

            // The origin placement (CoM pivot, X/Z centering, Y=0 at the CoM or at
            // the lowest point) is decided in the FINAL-GEOMETRY PASS below, once
            // the scene is fully assembled and measured. Nothing matrix-related
            // happens between here and that pass except the diagnostics log.

            // Lights that don't belong to any part (environment lights) are optional.
            if (options.ExportNearbyLights)
                CollectOrphanLights(scene, parts, options, lightCache);

            // ---- FINAL-GEOMETRY PASS: the ONE place the export origin is decided --
            //
            // Runs after the scene is fully assembled. The geometry is measured from
            // its FINAL world matrices (real vertices, skinned bakes included -- the
            // only source that cannot drift from what the GLB will contain), and
            // everything is placed in a single step:
            //
            //   X/Z: centered on the CoM (the pivot sits at 0 in X/Z).
            //   Y:   Y=0 lands at the CoM (default: the craft is perfectly centered
            //        on the Blender origin) or at the lowest point ("on the floor":
            //        the craft rests on the Blender ground plane).
            //   Hub: CARRIES the CoM's final position as its world/local matrix --
            //        the hub's origin IS the pivot the 3D app shows, so it is the
            //        CoM in every configuration. Children are computed relative to
            //        the hub, so they keep exactly the placed geometry.
            //
            // SANITY GUARD (same pass): the CoM member KSP exposes proved unreliable
            // twice (a stale 7.9e17 value on the launch pad -- the "geometry exists
            // but is nowhere to be seen" export -- and a frame mismatch in the
            // editor). Measuring the final geometry catches any upstream failure
            // regardless of its source: when the CoM and the geometry disagree by
            // more than craft scale (500 m; KSP's physics limit is 2.4 km), the
            // measured geometry wins and a Warning goes to the log.
            {
                Vector3 measured;
                if (TryMeasureSceneLowestPoint(scene, out measured))
                {
                    // measured = (boundsCenterX, lowestY, boundsCenterZ), pre-shift
                    // Unity world space.
                    Vector3 target = comUnity;
                    if ((measured - target).sqrMagnitude > 500f * 500f)
                    {
                        if (Log != null)
                            Log.Warning("[KerbalGlbExporter] CoM sanity guard: CoM=" + target.ToString("F1") +
                                " vs geometry lowest=" + measured.ToString("F1") +
                                " -- implausible (KSP CoM member unreliable?), using the geometry.");
                        target = measured;
                    }

                    // ---- ALL OF THIS IS COMPUTED IN UNITY WORLD SPACE ----------
                    //
                    // ONE translation, and the hub rides it: geoShift moves EVERY
                    // node so the chosen point (the CoM, or the lowest point in
                    // floor mode) lands at the origin. The hub's origin IS the
                    // pivot the 3D app shows, and after the shift the pivot point
                    // sits at (0,0,0) by construction -- so the hub writes the
                    // IDENTITY matrix and its origin stays the pivot.
                    //
                    // The hubShift that used to live here (a separate translation
                    // for the hub alone, to lift the pivot to the CoM's height in
                    // floor mode) was DEAD CODE once the hub switched to writing
                    // identity: its result was overwritten 15 lines below. Removed
                    // rather than kept as documentation -- a shift that computes,
                    // logs and then gets discarded is how the "pivot sits on the
                    // root part" reports became untraceable.
                    float zeroY = options.UseLowestPointAsOrigin ? measured.y : target.y;
                    Vector3 geoShift = new Vector3(-target.x, -zeroY, -target.z);

                    Matrix4x4 geoGltf = UnityToGltf * Matrix4x4.Translate(geoShift) * UnityToGltfInverse;
                    ApplyWorldOffsetDeep(scene.Roots, geoGltf);

                    // LOCALS: the hub's origin IS the pivot, so the hub gets the
                    // IDENTITY matrix -- the origin offset was already composed
                    // into every world matrix above, which parks the pivot at
                    // (0,0,0) by construction. Writing the hub's SHIFTED world
                    // matrix as its local (the previous behaviour) parked the hub
                    // origin at rootPartPos - CoM: the pivot sat on the root part
                    // even though the geometry was correctly placed -- the exact
                    // "pivot on mk2DroneCore" symptom, with the geometry looking
                    // right in every other respect.
                    //
                    // Children are computed relative to the hub's frame (identity):
                    // local = parentWorld^-1 * nodeWorld. Deeper nodes keep the
                    // plain relative form because the offset cancels down the
                    // chain in parentWorld^-1 * nodeWorld.
                    craftHub.Matrix = IdentityMatrix();
                    for (int c = 0; c < craftHub.Children.Count; c++)
                        ComputeLocalMatricesNode(craftHub.Children[c], IdentityMatrix());

                    // Recorded animation samples live in PRE-SHIFT frames; the
                    // rebasing (BakeBindPoseIntoSamples) undoes the GEO shift (the
                    // hub shift does not move any recorded node's parent frame).
                    scene.HubOffsetGltfMatrix = ToGltfMatrixArray(geoGltf);

                    // CraftRootMatrix stays Identity -- the hub's local matrix
                    // carries the placement; GlbWriter skips identity matrices.
                    scene.CraftRootMatrix = IdentityMatrix();

                    if (Log != null)
                    {
                        // One-line placement summary: where the pivot landed and
                        // which mode was used. Enough to audit an export without
                        // flooding the log (the per-part assembly accounting that
                        // used to live here was temporary diagnostics).
                        Log.Info("[KerbalGlbExporter] Origin: CoM=" + comUnity.ToString("F2") +
                            "; target=" + target.ToString("F2") + "; lowestY=" + measured.y.ToString("F2") +
                            "; floor mode=" + options.UseLowestPointAsOrigin +
                            "; geoShift=" + geoShift.ToString("F2"));
                    }
                }
                else
                {
                    // No measurable geometry: nothing to place on. Compute the
                    // locals as assembled rather than leaving identity placeholders.
                    ComputeLocalMatricesFromWorld(scene.Roots);
                    scene.CraftRootMatrix = IdentityMatrix();
                    if (Log != null)
                        Log.Warning("[KerbalGlbExporter] Origin pass: no measurable geometry; exported unplaced.");
                }
            }

            // Animation clips recorded before the scene was collected. BindClipNodes
            // maps each channel to the scene node whose Unity transform it came from
            // (dropping channels whose node was skipped) and clones surviving clips
            // into scene.Animations. The per-node work that needs the FINAL local
            // matrices -- TRS decomposition and sample rebasing -- runs in
            // BindClipsToFinalMatrices below, AFTER ComputeLocalMatricesFromWorld:
            // decomposing before that pass read identity placeholders and collapsed
            // every animated node to the recorded frame.
            if (animationClips != null && animationClips.Count > 0)
            {
                BindClipNodes(animationClips, scene);
                BindClipsToFinalMatrices(scene);
            }

            if (status != null)
            {
                status("Visual scene collected: " + scene.NodeCount + " nodes, " +
                    scene.MeshCount + " meshes, " + scene.Materials.Count + " materials, " +
                    scene.Textures.Count + " textures, " + scene.Lights.Count + " lights.");
                if (skippedCount > 0)
                    status("Skipped " + skippedCount + " mesh/renderer object(s) per shroud, variant, or exclusion settings.");
            }

            // Diagnostic: meshes built but not referenced by any node = parts silently
            // dropped from the export. See LogOrphanedMeshes.
            LogOrphanedMeshes(scene);

            return scene;
        }

        // -----------------------------------------------------------------
        // Node tree
        // -----------------------------------------------------------------

        /// <summary>
        /// Recursively builds the node tree for one part. Returns null when the transform
        /// has no exportable geometry, no lights, and no descendants that do -- so purely
        /// structural Unity plumbing (KSP's "Model"/"Model_001" placeholder chain, empty
        /// pivot nodes) does not clutter the Blender outliner. Nodes that CARRY content
        /// (meshes, lights) are always kept, even when nested, because their transform
        /// chain matters for posing.
        /// </summary>
        // Returns a LIST of nodes rather than a single node: a part root that collapses
        // into its children (see the flattening block at the end of this method) yields
        // several replacement nodes where one used to be.
        private static List<VisualNode> BuildNodeTree(
            Transform transform,
            bool isPartRoot,
            Transform craftRootTransform,
            Part ownerPart,
            VisualScene scene,
            VisualExportOptions options,
            bool hideEngineShroud,
            bool bottomNodeHasNoAttachment,
            bool isEnclosurePart,
            HashSet<Transform> shroudTransformsToSkip,
            HashSet<Transform> inactiveVariantTransformsToSkip,
            HashSet<Transform> originallyHiddenVariantTransforms,
#if EXPORT_EXCLUSION_RULE_DEFINED
            List<ExportExclusionRule> exclusionRules,
#endif
            HashSet<string> disabledRendererKeys,
            HashSet<Renderer> disabledRenderers,
            HashSet<Transform> disabledRendererTransforms,
            Dictionary<string, int> materialCache,
            Dictionary<string, int> textureCache,
            Dictionary<int, int> lightCache,
            HashSet<string> usedNodeNames,
            ref int skippedCount,
            Action<string> status)
        {
            if (transform == null)
                return new List<VisualNode>();

            // A child transform carrying its own Part component is a DIFFERENT part
            // parented underneath this one by Unity's scene graph. It gets its own root
            // node (added by the caller's loop), and this walk must not descend into it.
            // (The caller only starts walks at part roots, but nested part roots can exist
            // mid-tree if a part was attached to a non-root position; this guard keeps the
            // ownership boundary identical to MeshCollector's.)
            Part childPart = transform.GetComponent<Part>();
            if (childPart != null && childPart != ownerPart)
                return new List<VisualNode>();

            // Inactive hierarchy: a transform whose GameObject (or any ancestor's) is
            // switched off is not drawn by KSP and must not be exported. This mirrors the
            // renderer-level activity check inside GetSkipReason, but at the TRANSFORM
            // level, because a light on an inactive object would otherwise slip through
            // (GetSkipReason is only consulted for renderers and meshes).
            //
            // This does NOT prune the descent into children: activeInHierarchy is false
            // for a whole subtree while an ancestor is off, but KSP and mods re-enable
            // individual pieces of "inactive" hierarchies routinely. The node itself is
            // treated as skipped; children are still walked and re-checked individually.
            bool transformInactive = !transform.gameObject.activeInHierarchy;

            string skipReason = MeshCollector.GetSkipReason(
                ownerPart,
                transform,
                transform.GetComponent<Renderer>(),

                hideEngineShroud,
                bottomNodeHasNoAttachment,
                isEnclosurePart,
                shroudTransformsToSkip,
                inactiveVariantTransformsToSkip,
                originallyHiddenVariantTransforms,
#if EXPORT_EXCLUSION_RULE_DEFINED
                exclusionRules,
#endif
                disabledRendererKeys,
                disabledRenderers,
                disabledRendererTransforms);

            bool transformSkipped = skipReason != null || transformInactive;

            VisualNode node = new VisualNode();
            node.Name = MakeUniqueNodeName(transform, usedNodeNames);

            // Remember which Unity transform produced this node, so recorded animation
            // channels can be bound to it after the tree is collected (the tree
            // collapses/re-parents nodes, so the binding cannot be done by name or
            // position afterwards).
            //
            // NOTE the ContainsKey guard: a transform can produce more than one node
            // when its root collapses into several replacement nodes (the flattening
            // block below promotes children). The FIRST node wins, which is the one
            // carrying this transform's own placement; promoted children keep their
            // own (different) transform keys. A dropped node leaving a stale entry is
            // harmless: BindClipNodes binds the channel to whatever node claims the
            // transform, and a channel whose node never made it into the tree is
            // dropped by the writer as well.
            if (!scene.NodeByTransform.ContainsKey(transform))
                scene.NodeByTransform[transform] = node;

            // Remember the Unity transform behind this node (the field was documented
            // but NEVER assigned -- an earlier refactor dropped the line; every
            // frame-check that reads SourceTransform saw null and bailed).
            node.SourceTransform = transform;

            // NEW APPROACH: Store WORLD matrix for ALL nodes (in glTF space).
            // The local matrix will be computed AFTER the hierarchy is assembled,
            // by: local = parentWorldInverse * nodeWorld.
            // This avoids all the complex RebuildSubtreeRelativeTo logic and ensures
            // correct positions/scales regardless of hierarchy structure.
            
            // Skinned meshes are baked in the RENDERER TRANSFORM'S LOCAL frame (see
            // BakeSkinnedMeshLocal), exactly like a static mesh lives in its
            // transform's local space. The node carries the renderer's world matrix
            // like every other node, so the FINAL-GEOMETRY PASS shifts it with
            // everything else.
            //
            // The PREVIOUS scheme (bake in world space + identity node matrix) made
            // skinned meshes invisible to the origin pass -- identity matrices do
            // not move -- so the root part's skinned mesh (parked at the world
            // origin by KSP) sat exactly on the pivot in every export: the "the
            // pivot is always the root part / mk2DroneCore" symptom that survived
            // every CoM-resolver fix.
            SkinnedMeshRenderer smr = transform.GetComponent<SkinnedMeshRenderer>();
            Mesh bakedMesh = null;
            if (smr != null)
                bakedMesh = BakeSkinnedMeshLocal(smr);

            // Node world matrix: EVERY node carries its own Unity transform's world
            // matrix, skinned bakes included. The skinned-node placement change
            // tried here in build 94 (node = renderer transform for skinned nodes)
            // moved the panel from 41 m to 48 m instead of fixing it: KSP parks a
            // part's skinned transforms at arbitrary positions and scales and still
            // renders correctly because the BONES place the geometry -- the
            // renderer transform's matrix is meaningless for placement (the exact
            // finding documented in BakeSkinnedMeshLocal). The bake is a known,
            // accepted issue (user adjusts it by hand in Blender); the node keeps
            // the part-root placement like everything else so it at least stays
            // with its part instead of drifting further.
            node.WorldMatrix = ToGltfMatrixArray(UnityToGltf * transform.localToWorldMatrix * UnityToGltfInverse);
            node.Matrix = IdentityMatrix();

            bool hasContent = false;

            // Mesh filters on THIS transform (not children -- children are separate nodes).
            // A transform carrying a SkinnedMeshRenderer is OWNED by the skin path
            // below: KSP's drill bits carry both a MeshFilter and a SkinnedMeshRenderer
            // sharing the same mesh, and building both left the MeshFilter copy with no
            // node referencing it (the orphaned 'tribitdrill#5' meshes in the log).
            MeshFilter mf = smr == null ? transform.GetComponent<MeshFilter>() : null;
            if (mf != null && mf.sharedMesh != null && !transformSkipped)
            {
                MeshRenderer mr = transform.GetComponent<MeshRenderer>();
                string meshSkip = MeshCollector.GetSkipReason(
                    ownerPart, transform, mr, hideEngineShroud, bottomNodeHasNoAttachment,
                    isEnclosurePart, shroudTransformsToSkip, inactiveVariantTransformsToSkip,
                    originallyHiddenVariantTransforms,
#if EXPORT_EXCLUSION_RULE_DEFINED
                    exclusionRules,
#endif
                    disabledRendererKeys, disabledRenderers, disabledRendererTransforms);

                if (meshSkip == null)
                {
                    VisualMesh mesh = BuildMesh(
                        mf.sharedMesh, mr, scene, options, materialCache, textureCache,
                        transform.name, default(Vector3), mf);
                    if (mesh != null && mesh.Primitives.Count > 0)
                    {
                        int meshIndex = scene.Meshes.Count;
                        scene.Meshes.Add(mesh);
                        node.MeshIndex = meshIndex;
                        hasContent = true;
                    }
                }
                else
                {
                    skippedCount++;
                }
            }

            // Skinned meshes: geometry baked into the renderer transform's local space
            // (BakeSkinnedMeshLocal); consumed like any static mesh.
            if (smr != null && smr.sharedMesh != null && !transformSkipped)
            {
                string skinSkip = MeshCollector.GetSkipReason(
                    ownerPart, transform, smr, hideEngineShroud, bottomNodeHasNoAttachment,
                    isEnclosurePart, shroudTransformsToSkip, inactiveVariantTransformsToSkip,
                    originallyHiddenVariantTransforms,
#if EXPORT_EXCLUSION_RULE_DEFINED
                    exclusionRules,
#endif
                    disabledRendererKeys, disabledRenderers, disabledRendererTransforms);

                if (skinSkip == null)
                {
                    Mesh baked = bakedMesh;
                    if (baked != null)
                    {
                        try
                        {
                            VisualMesh mesh = BuildMesh(
                                baked, smr, scene, options, materialCache, textureCache,
                                transform.name);
                            if (mesh != null && mesh.Primitives.Count > 0)
                            {
                                // Mark the bake so the FINAL-GEOMETRY PASS can skip
                                // it: a mis-placed skinned bake must not drag the
                                // pivot/floor target off the real craft (it is still
                                // exported -- only the measurement ignores it).
                                mesh.IsSkinnedBake = true;
                                int meshIndex = scene.Meshes.Count;
                                scene.Meshes.Add(mesh);
                                node.MeshIndex = meshIndex;
                                hasContent = true;
                            }
                        }
                        catch (Exception e)
                        {
                            Debug.LogWarning("[KerbalGlbExporter] Skinned mesh build failed on " +
                                transform.name + ": " + e.Message);
                        }
                        finally
                        {
                            UnityEngine.Object.Destroy(baked);
                        }
                    }
                }
                else
                {
                    skippedCount++;
                    // Clean up if we baked but aren't using
                    if (bakedMesh != null)
                        UnityEngine.Object.Destroy(bakedMesh);
                }
            }
            else if (bakedMesh != null)
            {
                // Clean up if we baked but the mesh was skipped
                UnityEngine.Object.Destroy(bakedMesh);
            }

            // Lights on this transform.
            Light light = transform.GetComponent<Light>();
            if (light != null && options.ExportLights && !transformSkipped && IsLightExportable(light))
            {
                int lightIndex = AddLight(scene, lightCache, light);
                node.LightIndex = lightIndex;
                hasContent = true;
            }

            // Children are ALWAYS walked, even when this node was skipped: an inactive
            // ancestor does not necessarily mean an inactive descendant (see the
            // transformInactive comment above), and a skipped mesh says nothing about
            // the transforms below it. Each child re-runs every check for itself.
            for (int i = 0; i < transform.childCount; i++)
            {
                List<VisualNode> childNodes = BuildNodeTree(
                    transform.GetChild(i),
                    false,
                    craftRootTransform,
                    ownerPart,
                    scene,
                    options,
                    hideEngineShroud,
                    bottomNodeHasNoAttachment,
                    isEnclosurePart,
                    shroudTransformsToSkip,
                    inactiveVariantTransformsToSkip,
                    originallyHiddenVariantTransforms,
#if EXPORT_EXCLUSION_RULE_DEFINED
                    exclusionRules,
#endif
                    disabledRendererKeys,
                    disabledRenderers,
                    disabledRendererTransforms,
                    materialCache,
                    textureCache,
                    lightCache,
                    usedNodeNames,
                    ref skippedCount,
                    status);

                if (childNodes != null && childNodes.Count > 0)
                {
                    for (int c = 0; c < childNodes.Count; c++)
                        node.Children.Add(childNodes[c]);
                    hasContent = true;
                }
            }

            // Drop empty hierarchy nodes: a transform chain with no mesh and no light adds
            // nothing to the scene and clutters the Blender outliner. BUT keep nodes that
            // carry a light even without geometry, and keep part roots that have any
            // content below them (hasContent covers that).
            if (!hasContent)
            {
                // Release the name so a sibling with the same Unity name does not get a
                // needless _001 suffix.
                usedNodeNames.Remove(node.Name);
                return new List<VisualNode>();
            }

            // Flatten redundant empty wrappers: KSP parts often sit under placeholder
            // chains like "Model" > "Model_001" > actual mesh. Those intermediate nodes
            // carry no content of their own; their children do. Lifting the children
            // directly under THIS node's parent keeps the outliner readable, which is the
            // whole point of the per-part hierarchy.
            //
            // With the world-matrix approach, we do NOT modify children's WorldMatrix.
            // WorldMatrix must always be the ABSOLUTE world transform in glTF space.
            // The local matrix computation (parentWorld⁻¹ * nodeWorld) naturally handles
            // the missing wrapper because the new parent has a different WorldMatrix.
            if (node.MeshIndex < 0 && node.LightIndex < 0 && node.Children.Count > 0)
            {
                // Release this wrapper's name too, so the promoted children can claim it
                // without a _001 suffix dance.
                usedNodeNames.Remove(node.Name);

                var result = new List<VisualNode>(node.Children.Count);
                for (int i = 0; i < node.Children.Count; i++)
                    result.Add(node.Children[i]);
                return result;
            }

            var single = new List<VisualNode>(1);
            single.Add(node);
            return single;
        }

        /// <summary>
        /// Converts a flat column-major glTF matrix back into a Unity Matrix4x4 so it can
        /// participate in further matrix math.
        /// </summary>
        private static Matrix4x4 ToMatrix4x4(float[] m)
        {
            var result = new Matrix4x4();
            for (int col = 0; col < 4; col++)
                for (int row = 0; row < 4; row++)
                    result[row, col] = m[col * 4 + row];
            return result;
        }

        private static float[] ToGltfMatrixArray(Matrix4x4 m)
        {
            float[] result = new float[16];
            for (int col = 0; col < 4; col++)
                for (int row = 0; row < 4; row++)
                    result[col * 4 + row] = m[row, col];
            return result;
        }

        // -----------------------------------------------------------------
        // Mesh building
        // -----------------------------------------------------------------

        private static VisualMesh BuildMesh(
            Mesh mesh,
            Renderer renderer,
            VisualScene scene,
            VisualExportOptions options,
            Dictionary<string, int> materialCache,
            Dictionary<string, int> textureCache,
            string fallbackName,
            Vector3 worldOffset = default(Vector3),
            MeshFilter meshFilter = null)
        {
            if (mesh == null)
                return null;

            // Flag-decal quad: KSP's FlagDecal module draws the flag through a
            // runtime-generated texture on a dedicated quad transform (the module's
            // textureQuadName). Flag textures are authored TOP-down (PNG/TGA order)
            // while every other KSP texture goes through Unity's bottom-up import;
            // the module compensates in-shader, so the UVs of this quad must NOT get
            // the standard Unity->glTF V flip or the flag comes out upside down.
            // The flag's own material is also exempt from the cutout/glass tagging:
            // it is paint on fabric, not glass.
            bool isFlagQuad = !string.IsNullOrEmpty(fallbackName) &&
                fallbackName.IndexOf("Flag", StringComparison.OrdinalIgnoreCase) >= 0;

            VisualMesh result = new VisualMesh();
            result.Name = string.IsNullOrEmpty(mesh.name) ? fallbackName : mesh.name;
            result.HasUVs = mesh.uv != null && mesh.uv.Length == mesh.vertexCount;

            Vector3[] vertices = mesh.vertices;
            Vector2[] uvs = mesh.uv;
            Vector3[] normals = mesh.normals;

            // uv2/uv3 are legal in Unity meshes and some KSP parts use them for detail or
            // decal maps. glTF supports TEXCOORD_1..N, but wiring them through means
            // extending the vertex struct and the writer; until that happens they are
            // simply not exported. The base color map (always on uv0/TEXCOORD_0) is what
            // matters for the reference-image use case.

            // A mesh with zero vertices can never produce a valid primitive, no matter
            // what its submesh lists say. Bail before the submesh loop so the caller's
            // "Primitives.Count > 0" check does the right thing without a special case.
            if (vertices == null || vertices.Length == 0)
                return result;

            // result.HasUVs (set above from the raw mesh) is the whole-mesh truth the
            // writer uses to sanitize textured materials; this local drives per-primitive
            // UV emission and must agree with it.
            bool hasUVs = result.HasUVs;
            bool hasNormals = normals != null && normals.Length == vertices.Length;
            bool flipUVs = !isFlagQuad;

            Material[] materials = renderer != null ? renderer.sharedMaterials : null;
            int submeshCount = mesh.subMeshCount;

            for (int sub = 0; sub < submeshCount; sub++)
            {
                int[] tris = mesh.GetTriangles(sub);
                if (tris == null || tris.Length < 3)
                    continue;

                // Guard against corrupt index data: an index outside the vertex array
                // would throw deep inside GetOrAddVertex with no context about which
                // submesh caused it. (The zero-vertex mesh case was bailed out before
                // the submesh loop, so vertices.Length is always > 0 here.)
                bool indexOutOfRange = false;
                for (int i = 0; i < tris.Length; i++)
                {
                    if (tris[i] < 0 || tris[i] >= vertices.Length)
                    {
                        indexOutOfRange = true;
                        break;
                    }
                }

                if (indexOutOfRange)
                {
                    Debug.LogWarning("[KerbalGlbExporter] Mesh " + mesh.name +
                        " submesh " + sub + " has an out-of-range triangle index " +
                        "(vertex count " + vertices.Length + "); submesh skipped.");
                    continue;
                }

                VisualPrimitive prim = new VisualPrimitive();
                prim.HasUVs = hasUVs;
                prim.HasNormals = hasNormals;

                // Material for this submesh. KSP's FlagDecal module puts the flag on
                // a tiny quad ('Flag' textureQuadName) whose MeshRenderer draws it
                // through a MATERIAL INSTANCES ARRAY (materialsArray / SetMaterials),
                // which sharedMaterials does NOT report -- the submesh slot comes back
                // null or as the hull material, and the flag exported with the wrong
                // texture. The instances array carries the real per-renderer material;
                // when it is available it WINS over the shared list.
                Material mat = null;
                if (materials != null && sub < materials.Length)
                    mat = materials[sub];
                if (mat == null && meshFilter != null)
                {
                    // FlagDecal (and similar modules) assign the per-renderer
                    // material through a MATERIALS INSTANCES ARRAY, which
                    // sharedMaterials does not report. Reflection, because the
                    // exact member shape differs across Unity versions (KSP
                    // Retooled ships Unity 6000 where some of these are gone or
                    // renamed; a hard compile-time reference breaks the build).
                    mat = TryGetMaterialInstance(meshFilter, sub);
                }

                prim.MaterialIndex = GetMaterialIndex(scene, mat, options, materialCache, textureCache,
                    fallbackName);

                // Vertex mapping. Unity meshes frequently reuse vertices across submeshes
                // with different UVs/normal splits; glTF primitives each own their vertex
                // list, so the simplest correct approach is to duplicate per primitive and
                // index into the duplicated list. Memory cost is modest (KSP parts are not
                // vertex-dense) and it sidesteps every shared-vertex edge case.
                // IMPORTANT: prim.Vertices IS the index space. It holds each UNIQUE
                // converted vertex exactly once, and prim.Indices points into it. An
                // earlier version appended three (possibly duplicated) vertices per
                // triangle to prim.Vertices while writing indices into the deduplicated
                // list -- the two lists had different lengths, so every triangle read
                // arbitrary wrong positions: the "shattered fuselage" symptom. The
                // vertexMap dedupe is what makes the two lists agree.
                Dictionary<int, uint> vertexMap = new Dictionary<int, uint>();
                List<VisualVertex> outputVertices = new List<VisualVertex>(vertices.Length);

                for (int t = 0; t < tris.Length; t += 3)
                {
                    // Winding reversal for the handedness conversion (see class comment).
                    int i0 = GetOrAddVertex(vertexMap, outputVertices, tris[t], vertices, uvs, normals, hasUVs, hasNormals, worldOffset, flipUVs);
                    int i1 = GetOrAddVertex(vertexMap, outputVertices, tris[t + 2], vertices, uvs, normals, hasUVs, hasNormals, worldOffset, flipUVs);
                    int i2 = GetOrAddVertex(vertexMap, outputVertices, tris[t + 1], vertices, uvs, normals, hasUVs, hasNormals, worldOffset, flipUVs);

                    prim.Indices.Add((uint)i0);
                    prim.Indices.Add((uint)i1);
                    prim.Indices.Add((uint)i2);
                }

                // The deduplicated vertex list is the primitive's vertex buffer.
                prim.Vertices.AddRange(outputVertices);

                result.Primitives.Add(prim);
            }

            return result;
        }

        /// <summary>
        /// Gets (or creates) the output vertex for a source vertex index, applying the
        /// Unity->glTF space conversion. The key is the source vertex index, which is only
        /// valid within one mesh -- the caller creates a fresh map per primitive.
        /// </summary>
        private static int GetOrAddVertex(
            Dictionary<int, uint> map,
            List<VisualVertex> output,
            int sourceIndex,
            Vector3[] vertices,
            Vector2[] uvs,
            Vector3[] normals,
            bool hasUVs,
            bool hasNormals,
            Vector3 worldOffset = default(Vector3),
            bool flipUVs = true)
        {
            uint existing;
            if (map.TryGetValue(sourceIndex, out existing))
                return (int)existing;

            VisualVertex v = new VisualVertex();

            Vector3 pos = vertices[sourceIndex] + worldOffset;
            // Unity (left-handed, Z forward) -> glTF (right-handed): negate Z.
            v.X = pos.x;
            v.Y = pos.y;
            v.Z = -pos.z;

            if (hasUVs)
            {
                // Unity UV origin is bottom-left; glTF's is top-left. Flip V here, at the
                // one place every UV passes through. GlbTextureWriter deliberately does
                // NOT flip the image rows -- flipping both would double-flip and the
                // texture would come out upside down. See that file's class comment.
                //
                // flipUVs=false is the flag-quad exception (see BuildMesh): the
                // FlagDecal module's runtime texture is authored top-down, so its
                // quad UVs already match glTF's convention.
                v.U = uvs[sourceIndex].x;
                v.V = flipUVs ? 1f - uvs[sourceIndex].y : uvs[sourceIndex].y;
            }

            if (hasNormals)
            {
                Vector3 n = normals[sourceIndex];
                Vector3 gn = NormalToGltf.MultiplyVector(n);
                v.NX = gn.x;
                v.NY = gn.y;
                v.NZ = gn.z;
            }

            output.Add(v);
            int index = output.Count - 1;
            map[sourceIndex] = (uint)index;
            return index;
        }

        /// <summary>
        /// Reads the per-renderer material instance for a submesh through
        /// reflection: GetMaterialsInstance() first (no cloning), then the
        /// .materials property (clones -- destroyed right away). Returns null
        /// when neither is available or the array is empty.
        /// </summary>
        private static Material TryGetMaterialInstance(MeshFilter meshFilter, int sub)
        {
            try
            {
                System.Type rendererType = meshFilter.gameObject.GetComponent<Renderer>().GetType();
                System.Reflection.MethodInfo gmi = rendererType.GetMethod(
                    "GetMaterialsInstance",
                    System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.Instance);
                if (gmi != null)
                {
                    Material[] instances = gmi.Invoke(
                        meshFilter.GetComponent<Renderer>(), null) as Material[];
                    if (instances != null && instances.Length > 0)
                        return instances[sub < instances.Length ? sub : 0];
                }
                else
                {
                    System.Reflection.PropertyInfo matProp = rendererType.GetProperty(
                        "materials",
                        System.Reflection.BindingFlags.Public |
                        System.Reflection.BindingFlags.Instance);
                    if (matProp != null)
                    {
                        Material[] instances = matProp.GetValue(
                            meshFilter.GetComponent<Renderer>(), null) as Material[];
                        if (instances != null && instances.Length > 0)
                        {
                            Material m = instances[sub < instances.Length ? sub : 0];
                            // DestroyImmediate(Object) does not accept arrays in
                            // this Unity version; the clones are transient anyway.
                            return m;
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Missing API on this Unity version: the caller keeps the
                // sharedMaterials result (possibly null).
            }
            return null;
        }

        // -----------------------------------------------------------------
        // Materials
        // -----------------------------------------------------------------

        /// <summary>
        /// HasProperty wrapped for KSP's old Unity, which logs an engine-side ERROR
        /// for some materials (effect/flare materials whose property table disagrees
        /// with HasProperty) instead of throwing. Returns false on any failure so a
        /// misbehaving material degrades gracefully instead of spaming the log or
        /// aborting the export.
        /// </summary>
        private static bool SafeHasProperty(Material mat, string property)
        {
            try
            {
                return mat.HasProperty(property);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Returns the material index for a Unity material, creating (and caching) the
        /// glTF material + texture on first use. Cached by material instance ID, so two
        /// parts sharing a material share one glTF material and one embedded texture.
        /// </summary>
        private static int GetMaterialIndex(
            VisualScene scene,
            Material mat,
            VisualExportOptions options,
            Dictionary<string, int> materialCache,
            Dictionary<string, int> textureCache,
            string meshFallbackName = null)
        {
            if (mat == null)
                return -1;

            int instanceId = mat.GetInstanceID();
            string cacheKey = "mat|" + instanceId.ToString();

            int existing;
            if (materialCache.TryGetValue(cacheKey, out existing))
                return existing;

            // Unity's default name for a material slot without a name is "No Name"
            // (KSP .mu files often leave these empty -- e.g. the Mk1-3Pod windows).
            // A "No Name" material is meaningless in Blender, so fall back to the
            // owning mesh's name (itself falling back to the part name): the user
            // sees "Mk1-3 [glass]" instead of hunting a "No Name (Instance)".
            VisualMaterial vm = new VisualMaterial();
            vm.Name = mat.name;
            // Compare after stripping Unity's "(Instance)" clone suffixes: the
            // runtime name of an unnamed slot is "No Name (Instance)", not
            // "No Name" (an earlier exact match missed it).
            string baseName = (vm.Name ?? "").Trim();
            while (true)
            {
                int idx = baseName.LastIndexOf("(Instance)", StringComparison.Ordinal);
                if (idx < 0)
                    break;
                baseName = baseName.Substring(0, idx).Trim();
            }
            if (string.IsNullOrEmpty(baseName) || baseName == "No Name")
            {
                vm.Name = meshFallbackName;
                // Last resort: the part-level fallback can also be empty; use
                // "material" so the GLB never carries a blank material name.
                if (string.IsNullOrEmpty(vm.Name))
                    vm.Name = "material";
            }

            // -----------------------------------------------------------------
            // Textures Unlimited detection
            // -----------------------------------------------------------------
            // TU part shaders (TU/Metallic, TU/Specular, TU/Legacy and their
            // TU/Transparent/* variants) drive opacity DIFFERENTLY from the stock
            // KSP shaders:
            //
            //   o.Alpha = _Opacity;                          // opaque variants
            //   o.Alpha = _Opacity * _Color.a * color.a;     // TU/Transparent/*
            //
            // _Opacity is KSP's part-highlight/thermal knob and is 1.0 in normal
            // rendering; the user's real transparency lives in the _Color alpha
            // (and, for the Transparent variants, in the diffuse texture's alpha).
            // So for TU materials: NEVER force the texture's alpha to opaque, and
            // let the _Color alpha (already multiplied into 'color' below) drive
            // glTF's alphaMode BLEND.
            //
            // Detection is done by property signature, not shader name: TU shaders
            // always declare _Opacity (KSP's own stock shaders use _Opacity only
            // in a few cases, but combined with _Emissive + _Smoothness + _MainTex
            // the signature is unambiguous), and the TU/Transparent variants are
            // additionally identified by the TU_TRANSPARENT render keyword.
            bool isTexturesUnlimited;
            bool isTuTransparent;
            bool tuRecoloring;
            try
            {
                isTexturesUnlimited = SafeHasProperty(mat, "_Opacity")
                    && SafeHasProperty(mat, "_Emissive")
                    && SafeHasProperty(mat, "_Smoothness");
                isTuTransparent = isTexturesUnlimited && mat.IsKeywordEnabled("TU_TRANSPARENT");
                // TU recoloring is what LazyPainter and TURD texture sets turn on.
                // The shader keyword is TU_RECOLOR; TU_RECOLOR_NORM / TU_RECOLOR_INPUT /
                // TU_RECOLOR_NORM_INPUT are optional add-ons that can accompany it.
                // With recoloring active the shader REPLACES the diffuse albedo
                // per-pixel with _MaskColor1/2/3 selected by _MaskTex (recolorStandard
                // in TU-Include-Functions.cginc), so the base color texture alone no
                // longer represents what is on screen.
                tuRecoloring = isTexturesUnlimited &&
                    (mat.IsKeywordEnabled("TU_RECOLOR")
                     || mat.IsKeywordEnabled("TU_RECOLOR_NORM")
                     || mat.IsKeywordEnabled("TU_RECOLOR_INPUT")
                     || mat.IsKeywordEnabled("TU_RECOLOR_NORM_INPUT"));
            }
            catch (Exception)
            {
                isTexturesUnlimited = false;
                isTuTransparent = false;
                tuRecoloring = false;
            }

            // Base color. When a base color TEXTURE is present it modulates this factor
            // (glTF convention), and the writer sets the factor to white in that case --
            // so multiplying _MainColor in here would double-tint textured parts. Read the
            // color only for untextured materials, exactly like the in-game shaders do.
            //
            // Every property access is wrapped in try/catch: KSP's old Unity logs an ERROR
            // from inside the engine for some effect materials (e.g. 'Flare (Instance)')
            // whose HasProperty disagrees with GetColor. These are cosmetic props, so any
            // failure just keeps the material's default color; it must not abort the export.
            Color color;
            try { color = mat.color; }
            catch (Exception) { color = Color.white; }
            // The ALPHA of the combined color is NOT the combined alphas: multiplying
            // mat.color.a * _Color.a zeroes the result whenever either side leaves .a
            // at 0, which stock KSP materials (and KSP Retooled's reimported ones)
            // do routinely -- the stock shader multiplies _Color.rgb only and takes
            // opacity from _Opacity, never from the color's alpha channel. Copying
            // that zero alpha here exported the part fully transparent (M1-3 Pod:
            // baseColorFactor [1,1,1,0] + BLEND). So: RGB is combined as before, but
            // the alpha is tracked separately -- it is only meaningful for TU
            // transparent materials (handled below via _Opacity), and elsewhere it
            // stays 1 unless _Opacity says otherwise.
            //
            // TU transparent exception: there the user's transparency IS _Color.a
            // (shader: o.Alpha = _Opacity * _Color.a * color.a), so that alpha is
            // preserved below instead of being forced to 1.
            try
            {
                if (mat.HasProperty("_MainColor"))
                    color = new Color(mat.color.r * mat.GetColor("_MainColor").r,
                                      mat.color.g * mat.GetColor("_MainColor").g,
                                      mat.color.b * mat.GetColor("_MainColor").b,
                                      1f);
                else if (mat.HasProperty("_Color"))
                    color = new Color(mat.color.r * mat.GetColor("_Color").r,
                                      mat.color.g * mat.GetColor("_Color").g,
                                      mat.color.b * mat.GetColor("_Color").b,
                                      1f);
                else
                    color = new Color(mat.color.r, mat.color.g, mat.color.b, 1f);
            }
            catch (Exception e)
            {
                Log.Warning("[KerbalGlbExporter] Color property read failed for material " +
                    (mat != null ? mat.name : "<null>") + ": " + e.Message + " (using default color)");
            }

            // For TU transparent materials keep the combined color's alpha: it is
            // genuine, user-set transparency in that workflow.
            if (isTuTransparent)
                vm.A = Mathf.Clamp01(color.a);

            // glTF requires baseColorFactor components in 0..1 (the Khronos validator
            // rejects anything above with VALUE_NOT_IN_RANGE, and Blender refuses to
            // open the whole file). KSP material colors -- especially with texture
            // replacement patches like Textures Unlimited that tint via _MainColor --
            // can exceed 1.0 (HDR-ish tints); clamp to the legal range.
            vm.R = Mathf.Clamp01(color.r);
            vm.G = Mathf.Clamp01(color.g);
            vm.B = Mathf.Clamp01(color.b);
            vm.A = 1f;

            // Textures Unlimited opaque shaders compute o.Alpha = _Opacity ONLY -- they
            // never read _Color.a (only the TU/Transparent/* variants do, and those are
            // handled by isTuTransparent above). Recoloring texture sets created by TU
            // (e.g. TURD's MWNN_Stock_Paint) routinely leave _Color.a at 0 because the
            // shader ignores it; copying that alpha here would export the part fully
            // transparent (baseColorFactor alpha 0 + BLEND). For opaque TU materials
            // the only opacity source is _Opacity, KSP's part-highlight knob, which is
            // 1.0 in normal rendering.
            if (isTexturesUnlimited && !isTuTransparent)
            {
                float opacity = 1f;
                if (SafeHasProperty(mat, "_Opacity"))
                {
                    try { opacity = mat.GetFloat("_Opacity"); }
                    catch (Exception) { opacity = 1f; }
                }
                vm.A = Mathf.Clamp01(opacity);
            }
            else if (!isTuTransparent && SafeHasProperty(mat, "_Opacity"))
            {
                // Stock KSP: _Opacity is the part-highlight/thermal knob (1.0 in
                // normal rendering, <1 while a part is highlighted/decaying).
                // Never let a stale low value export a fully transparent part.
                float opacity = 1f;
                try { opacity = mat.GetFloat("_Opacity"); }
                catch (Exception) { opacity = 1f; }
                if (opacity < 1f)
                    vm.A = Mathf.Clamp01(opacity);
            }

            // Roughness / metallic. KSP shaders rarely expose PBR values; fall back to
            // _Gloss / _Shininess mapped to roughness, else a neutral default.
            vm.Roughness = 0.6f;
            vm.Metallic = 0f;
            if (isTexturesUnlimited)
            {
                // TU workflow: smoothness comes from the gloss map's alpha (or the
                // diffuse alpha in TU_STOCK_SPEC mode), multiplied by the _Smoothness
                // scalar. The scalar alone is the honest per-material value we can read
                // without decoding the mask textures; glTF roughness = 1 - smoothness.
                float smooth = 1f;
                if (mat.HasProperty("_Smoothness"))
                    smooth = mat.GetFloat("_Smoothness");
                vm.Roughness = Mathf.Clamp01(1f - smooth);

                // TU/Metallic exposes a real metallic scalar; Specular/Legacy do not.
                if (mat.HasProperty("_Metal"))
                    vm.Metallic = Mathf.Clamp01(mat.GetFloat("_Metal"));
            }
            else if (mat.HasProperty("_Gloss"))
            {
                float gloss = mat.GetFloat("_Gloss");
                vm.Roughness = Mathf.Clamp01(1f - gloss);
            }
            else if (mat.HasProperty("_Shininess"))
            {
                float shininess = mat.GetFloat("_Shininess");
                vm.Roughness = Mathf.Clamp01(1f - shininess / 128f);
            }

            // Emissive. KSP glow is usually a color property (_EmissiveColor, _GlowColor)
            // or a full-bright main texture. Anything emissive gets the boost so glowing
            // parts actually look lit in Blender's default view.
            //
            // TU note: TU shaders compute
            //   emission = _Emissive(rgb) * _Emissive(rgb).a * _EmissiveColor(rgb).a
            // i.e. the _EmissiveColor's ALPHA self-multiplies the color. A TU material
            // with _EmissiveColor = (1,0.8,0.4, a=0) has NO glow; multiplying plain
            // RGB here would wrongly light it up, so for TU the alpha gates it.
            if (mat.HasProperty("_EmissiveColor"))
            {
                Color emissive = mat.GetColor("_EmissiveColor");
                float eScale = isTexturesUnlimited ? emissive.a : 1f;
                vm.ER = emissive.r * eScale;
                vm.EG = emissive.g * eScale;
                vm.EB = emissive.b * eScale;
                if (vm.ER > 0f || vm.EG > 0f || vm.EB > 0f)
                {
                    vm.EmissiveStrength = Math.Max(1f, options.EmissiveBoost);
                    // A TU material with nonzero emissive alpha is deliberately
                    // full-bright in game -- exempt it from the writer's residual-glow
                    // attenuation for textured materials without a mask.
                    if (isTexturesUnlimited)
                        vm.FullBrightEmissive = true;
                }
            }
            else if (mat.HasProperty("_GlowColor"))
            {
                Color glow = mat.GetColor("_GlowColor");
                vm.ER = glow.r;
                vm.EG = glow.g;
                vm.EB = glow.b;
                if (glow.r > 0f || glow.g > 0f || glow.b > 0f)
                    vm.EmissiveStrength = Math.Max(1f, options.EmissiveBoost);
            }

            // -----------------------------------------------------------------
            // Roughness / normal maps (per-pixel gloss and surface detail).
            //
            // The scalar roughnessFactor above stays as the fallback and still
            // MULTIPLIES these maps (glTF semantics), so when no map is found
            // the material behaves exactly as before.
            //
            // ROUGHNESS: KSP keeps per-pixel gloss in a mask texture's ALPHA
            // channel. Stock Squad shaders use _BumpSpecMap (Squad convention:
            // RGB specular tint, alpha gloss); TU shaders sample smoothness from
            // the _MaskTex alpha, or from the DIFFUSE alpha when the
            // TU_STOCK_SPEC keyword is active. The gloss alpha is inverted
            // (roughness = 1 - gloss) and packed into a metallicRoughness PNG
            // (roughness in green per spec) at the source's own resolution,
            // RAW -- DXT5 alpha noise is real signal, the user filters it in
            // Blender if they want (user decision 2026-12).
            //
            // NORMAL: KSP's _BumpMap is ALREADY a tangent-space normal map (the
            // shader only unpacks it), so it is exported as-is with scale 1.0.
            // Green channel convention (DirectX -Y vs OpenGL +Y) is not auto-
            // detected: export raw, flip in Blender per texture if needed.
            // -----------------------------------------------------------------
            {
                bool tuStockSpec = false;
                try { tuStockSpec = isTexturesUnlimited && !isTuTransparent && mat.IsKeywordEnabled("TU_STOCK_SPEC"); }
                catch (Exception) { tuStockSpec = false; }

                GlbTextureWriter.ExtractedTexture? gloss =
                    GlbTextureWriter.TryExtractRoughness(mat, tuStockSpec, "rough|" + instanceId.ToString());
                if (gloss.HasValue &&
                    !GlbTextureWriter.IsPngUniform(gloss.Value.PngBytes))
                {
                    byte[] mrPng = GlbTextureWriter.PackMetallicRoughness(
                        gloss.Value.PngBytes, vm.Metallic);
                    if (mrPng != null && mrPng.Length > 0)
                    {
                        // Keyed by the SOURCE Unity texture: the same gloss map
                        // backing several material slots is embedded once.
                        string roughKey = "rougex|" + gloss.Value.SourceInstanceId.ToString();
                        int roughIndex;
                        if (!textureCache.TryGetValue(roughKey, out roughIndex))
                        {
                            VisualTexture vt = new VisualTexture();
                            vt.Name = "roughness|" + mat.name;
                            vt.PngBytes = mrPng;
                            scene.Textures.Add(vt);
                            roughIndex = scene.Textures.Count - 1;
                            textureCache[roughKey] = roughIndex;
                        }
                        vm.RoughnessTextureIndex = roughIndex;
                    }
                }

                GlbTextureWriter.ExtractedTexture? bump =
                    GlbTextureWriter.TryExtractNormal(mat, "norm|" + instanceId.ToString());
                // Content filter: a UNIFORM map (every pixel identical) carries zero
                // normal information -- it is a placeholder the game keeps in the
                // _BumpMap slot (KSP Retooled serves readable 4x4 flats that survive
                // every extraction strategy). Binding one as normalTexture perturbs
                // the tangent-space framing of every mesh sharing the material (the
                // "seam" artifact on MK2 fuselages); skipping it is strictly better
                // than exporting it.
                if (bump.HasValue && !GlbTextureWriter.IsPngUniform(bump.Value.PngBytes))
                {
                    string normKey = "normtex|" + bump.Value.SourceInstanceId.ToString();
                    int normIndex;
                    if (!textureCache.TryGetValue(normKey, out normIndex))
                    {
                        VisualTexture vt = new VisualTexture();
                        vt.Name = "normal|" + mat.name;
                        vt.PngBytes = bump.Value.PngBytes;
                        scene.Textures.Add(vt);
                        normIndex = scene.Textures.Count - 1;
                        textureCache[normKey] = normIndex;
                    }
                    vm.NormalTextureIndex = normIndex;
                }
            }

            // Emissive MASK texture. The in-game shader multiplies the emissive color
            // by this map (cockpit instrument glow, lamp panels); exporting it as the
            // glTF emissiveTexture reproduces that exactly, instead of a uniform
            // emissiveFactor that would saturate the whole part. Only extracted when
            // the material actually has an emissive color to modulate -- a TU
            // material with a black _EmissiveColor emits nothing in game (the
            // shader multiplies by it), so exporting its mask would be pointless.
            if (vm.ER > 0f || vm.EG > 0f || vm.EB > 0f)
            {
                GlbTextureWriter.ExtractedTexture? emis =
                    GlbTextureWriter.TryExtractEmissive(mat, "emitex|" + instanceId.ToString());

                if (emis.HasValue)
                {
                    // Keyed by the SOURCE Unity texture instance, not the material: the
                    // same mask can back several material slots (e.g. every cockpit
                    // sub-material), and re-encoding it per slot would bloat the GLB
                    // with identical PNGs.
                    string emisKey = "emistex|" + emis.Value.SourceInstanceId.ToString();
                    int emisIndex;
                    if (!textureCache.TryGetValue(emisKey, out emisIndex))
                    {
                        VisualTexture vt = new VisualTexture();
                        vt.Name = emis.Value.Name;
                        vt.PngBytes = emis.Value.PngBytes;
                        scene.Textures.Add(vt);
                        emisIndex = scene.Textures.Count - 1;
                        textureCache[emisKey] = emisIndex;
                    }
                    vm.EmissiveTextureIndex = emisIndex;
                }
            }

            // Base color texture. OPAQUE materials force the texture's alpha channel
            // to 255 at extraction: KSP part DDS files often carry a shader-mask alpha
            // (large fully-transparent regions), and glTF multiplies the base color
            // texture's alpha into the surface -- the part would render transparent in
            // Blender despite being opaque in game. Genuine transparency (canopies,
            // glass) comes from the material's color alpha below (alphaMode BLEND),
            // never from the texture's alpha channel.
            //
            // Textures Unlimited exception: the TU/Transparent variants multiply the
            // texture alpha for real (o.Alpha = _Opacity * _Color.a * color.a), so
            // for those the diffuse alpha channel is genuine transparency and is
            // preserved even when the material color alpha is 1 -- forcing it opaque
            // would erase the part's transparency. Opaque TU shaders ignore the
            // diffuse alpha (o.Alpha = _Opacity only) and TU_STOCK_SPEC reads
            // SMOOTHNESS from it, so there it stays a shader mask and is forced out.
            // Queue-based glass detection (only when the user opted in). Unity's
            // render queue tells glass from hull reliably: the Geometry queue is
            // exactly 2000 (opaque hull), while glass sits STRICTLY above it --
            // Window (2042), Transparent (3000), and the stock cockpit windows on
            // KSP/Alpha/Cutoff (TU's reimplementation of it renders in a
            // transparent queue). Testing renderQueue > 2000 catches all of them
            // without touching ordinary hull; the upper bound excludes the Effects
            // queue (4000+: particles, flares) which is not surface glass.
            // Detection runs ALWAYS (the toggle only decides transparency, the
            // " [glass]" name marker is emitted either way).
            bool glassQueue = false;
            if (!isTuTransparent)
            {
                try
                {
                    int renderQueue = mat.renderQueue;
                    if (renderQueue > 2000 && renderQueue < 4000)
                        glassQueue = true; // exclude the Effects queue (4000+)
                }
                catch (Exception)
                {
                    glassQueue = false;
                }
            }

            // CUTOUT detection is DISABLED (user decision 2026-12-21): _Cutoff in
            // (0,1) is common across KSP alpha-test materials (decals, flags, the
            // hull's own trim), so tagging them "[glass]" mislabeled the flag and
            // docking decals without reliably identifying the stock windows --
            // which are cutout quads painted INTO the hull texture, indistinguishable
            // from other painted trim at the material level. Real window support
            // would need per-face analysis (a future feature; in Blender the window
            // faces are easy to select and reassign by hand).
            float cutoff;
            bool cutout = false;

            // Glass keeps its texture alpha ONLY when the user opted into
            // transparent glass; otherwise it is flattened opaque like any hull.
            bool glassTransparent = (glassQueue || cutout) && options.ExportTransparentMaterials;
            bool opaqueMaterial = vm.A >= 0.999f && !isTuTransparent && !glassTransparent;
            if (glassQueue || cutout)
            {
                vm.IsGlass = true;
                vm.IsCutoutGlass = cutout;
            }
            GlbTextureWriter.ExtractedTexture? extracted =
                GlbTextureWriter.TryExtract(mat, "tex|" + instanceId.ToString(), opaqueMaterial);

            // Diagnostic: when a material ships WITHOUT any base color texture, log
            // what the extractor could and could not find. Several parts came out
            // untextured in KSP Retooled (the MK2 cockpit: its 2048x1024 map was
            // recovered as a normal/bump texture but the base color path found
            // nothing); the property names below are what the next fix needs.
            if (!extracted.HasValue)
            {
                System.Text.StringBuilder props = new System.Text.StringBuilder();
                foreach (string pn in new[] { "_MainTex", "_ColorTexture", "_DiffuseTexture", "_Decal", "_Emissive", "_BumpMap", "_MaskTex" })
                {
                    try
                    {
                        if (mat.HasProperty(pn))
                        {
                            Texture2D t = mat.GetTexture(pn) as Texture2D;
                            if (t != null)
                                props.Append(pn).Append("=").Append(t.name)
                                    .Append("(").Append(t.width).Append("x").Append(t.height).Append(") ");
                        }
                    }
                    catch (Exception)
                    {
                        props.Append(pn).Append("=ERR ");
                    }
                }
                Debug.LogWarning("[KerbalGlbExporter] No base color for material '" + mat.name + "': " +
                    (props.Length > 0 ? props.ToString() : "no known texture properties present"));
            }

            if (extracted.HasValue)
            {
                // Keyed by the SOURCE Unity texture instance AND the alpha treatment, so
                // a texture shared by several material slots (or doubling as an emissive
                // mask elsewhere) is embedded once per distinct treatment, not once per
                // slot -- and an opaque slot never reuses a mask-alpha version.
                string texKey = "basetex|" + extracted.Value.SourceInstanceId.ToString() +
                    (opaqueMaterial ? "|opaque" : "");
                int texIndex;
                if (!textureCache.TryGetValue(texKey, out texIndex))
                {
                    VisualTexture vt = new VisualTexture();
                    vt.Name = extracted.Value.Name;
                    vt.PngBytes = extracted.Value.PngBytes;
                    // Flag textures whose alpha channel is MEANINGFUL (not a flat
                    // opaque fill) so the writer can emit alphaMode BLEND even when
                    // the material's own color alpha is 1. Only possible for the
                    // non-forced extraction (TU transparent materials); forced-opaque
                    // extractions are trivially alpha-free.
                    if (!opaqueMaterial)
                        vt.HasMeaningfulAlpha = GlbTextureWriter.HasNonOpaqueAlpha(vt.PngBytes);
                    scene.Textures.Add(vt);
                    texIndex = scene.Textures.Count - 1;
                    textureCache[texKey] = texIndex;
                }
                vm.BaseColorTextureIndex = texIndex;
                // A TU transparent material whose texture carries real alpha needs
                // BLEND even with an opaque _Color; otherwise Blender ignores the
                // texture's alpha and the part renders solid.
                if (!opaqueMaterial)
                {
                    VisualTexture cachedTex = scene.Textures[texIndex];
                    vm.BaseColorTextureHasAlpha = cachedTex != null && cachedTex.HasMeaningfulAlpha;
                }
            }

            // TU recoloring bake (LazyPainter / TURD paint). Runs AFTER the normal
            // base-color extraction above so the baked result WINS over the plain
            // _MainTex texture instead of being overwritten by it. See
            // TryBakeTuRecolor for the formula and the fallback chain.
            if (tuRecoloring)
            {
                int bakedIndex = TryBakeTuRecolor(mat, scene, textureCache, instanceId, ref vm);
                if (bakedIndex >= 0)
                    vm.BaseColorTextureIndex = bakedIndex;

                // Diagnostic: a TU-recolored material that ends up with NO base
                // color texture renders as a flat white shell in Blender (the MK2
                // cockpit case). Log the state so the loss can be traced without
                // guessing -- the bake path itself logs its own skip/failure
                // reasons above. NOTE: capture the pre-bake index FIRST; reading
                // it after the conditional assignment would always compare the
                // post-bake value against itself.
                if (vm.BaseColorTextureIndex < 0)
                {
                    Debug.LogWarning("[KerbalGlbExporter] Material '" + mat.name + "' (TU recolor) exported " +
                        "WITHOUT a base color texture (bake returned " + bakedIndex + ")");
                }
            }

            scene.Materials.Add(vm);
            int index = scene.Materials.Count - 1;
            materialCache[cacheKey] = index;
            return index;
        }

        /// <summary>
        /// Bakes a Textures Unlimited recolored albedo (LazyPainter / TURD paint)
        /// into a single texture that replaces the material's base color.
        ///
        /// With TU_RECOLOR active the TU shader computes, per pixel
        /// (recolorStandard in TU-Include-Functions.cginc):
        ///
        ///   mixFactor  = saturate(1 - (mask.r + mask.g + mask.b))
        ///   userColor  = mask.r*C1 + mask.g*C2 + mask.b*C3
        ///   luminance  = Luminance(diffuse)
        ///   detail     = (luminance - norm) * (1 - mixFactor)
        ///   albedo     = saturate(userColor * detail * detailMult + userColor)
        ///                + mixFactor * diffuse
        ///
        /// where mask = _MaskTex, C1..C3 = _MaskColor1..3 (LazyPainter's paint
        /// slots land here as plain RGB; their alpha is a SPECULAR tint in TU's
        /// workflow, never opacity, and is ignored for the albedo), and norm =
        /// _DiffuseNorm per channel. Black mask pixels fall back to the original
        /// texture through mixFactor.
        ///
        /// The bake reproduces that formula per-pixel on the CPU: the diffuse and
        /// mask textures are decoded through the same recovery pipeline (memory /
        /// GPU / disk), the mask is resampled to the diffuse resolution with
        /// bilinear filtering, and the composited result is embedded as the
        /// material's base color texture. On ANY failure (no colors, no mask,
        /// decode error) it falls back to a uniform dominant-channel tint on the
        /// material color, so paint is at least visible; the plain texture is
        /// kept in every case. Returns the baked texture index, or -1 when no
        /// bake happened (caller keeps whatever texture it already had).
        /// </summary>
        private static int TryBakeTuRecolor(
            Material mat,
            VisualScene scene,
            Dictionary<string, int> textureCache,
            int instanceId,
            ref VisualMaterial vm)
        {
            // --- Read the three user colors ---
            Color[] userColors = new Color[3];
            bool anyColor = false;
            for (int c = 0; c < 3; c++)
            {
                userColors[c] = Color.white;
                try
                {
                    string prop = "_MaskColor" + (c + 1);
                    if (mat.HasProperty(prop))
                    {
                        userColors[c] = mat.GetColor(prop);
                        if (Mathf.Max(userColors[c].r, Mathf.Max(userColors[c].g, userColors[c].b)) > 0.01f)
                            anyColor = true;
                    }
                }
                catch (Exception)
                {
                    // Keep white for this channel; it contributes ~nothing.
                }
            }

            Vector3 norms = new Vector3(0.5f, 0.5f, 0.5f);
            try
            {
                if (mat.HasProperty("_DiffuseNorm"))
                {
                    Vector4 dn = mat.GetVector("_DiffuseNorm");
                    norms = new Vector3(dn.x, dn.y, dn.z);
                }
            }
            catch (Exception)
            {
                // Neutral normalization is the safe default.
            }

            // LazyPainter's per-slot sliders: Detail multiplies the detail term per
            // channel (_DetailMult); Metallic feeds _MaskMetallic (read here for the
            // log/diagnostics; glTF carries a single metallicFactor per material,
            // set from _Metal elsewhere); Specular rides in the _MaskColor alpha and
            // is intentionally NOT used (it is a specular tint, not opacity).
            Vector3 detailMult = new Vector3(1f, 1f, 1f);
            try
            {
                if (mat.HasProperty("_DetailMult"))
                {
                    Vector4 dm = mat.GetVector("_DetailMult");
                    detailMult = new Vector3(dm.x, dm.y, dm.z);
                }
            }
            catch (Exception)
            {
                // Detail multiplier 1 is the shader default.
            }

            // --- Decode the mask texture. The cache key includes the user colors
            // and normalization: the SAME Unity mask texture is shared by every
            // part of a type, but the baked result differs per material because
            // LazyPainter's colors are per-part.
            string maskCacheKey = "masktex|" + instanceId.ToString()
                + "|" + userColors[0].ToString("R") + userColors[1].ToString("R") + userColors[2].ToString("R")
                + "|" + norms.ToString("R");
            GlbTextureWriter.ExtractedTexture? maskTex =
                GlbTextureWriter.TryExtractProperty(mat, "_MaskTex", maskCacheKey);

            // --- Decode the diffuse texture (the bake source).
            GlbTextureWriter.ExtractedTexture? diffuseTex =
                GlbTextureWriter.TryExtractProperty(mat, "_MainTex", "bakesrc|" + instanceId.ToString());

            // Diagnostic: log exactly WHICH precondition of the bake failed, so a
            // material that ships untextured can be traced without guessing (the
            // MK2 cockpit case: its textures were extracted but the binding was
            // lost somewhere in this path).
            if (!anyColor || !maskTex.HasValue || !diffuseTex.HasValue)
            {
                Debug.LogWarning("[KerbalGlbExporter] TU recolor bake skipped for '" + mat.name + "': " +
                    (anyColor ? "" : "no user colors (_MaskColor1..3 all ~0) ") +
                    (maskTex.HasValue ? "" : "_MaskTex not recoverable ") +
                    (diffuseTex.HasValue ? "" : "_MainTex not recoverable"));
            }

            if (anyColor && maskTex.HasValue && diffuseTex.HasValue)
            {
                string bakeKey = "baked|" + instanceId.ToString()
                    + "|" + userColors[0].ToString("R") + userColors[1].ToString("R") + userColors[2].ToString("R")
                    + "|" + norms.ToString("R") + "|" + detailMult.ToString("R");
                byte[] bakedPng = GlbTextureWriter.BakeRecolorAlbedo(
                    diffuseTex.Value.PngBytes,
                    maskTex.Value.PngBytes,
                    userColors, norms, detailMult);

                if (bakedPng == null || bakedPng.Length == 0)
                {
                    Debug.LogWarning("[KerbalGlbExporter] TU recolor bake FAILED to composite for '" +
                        mat.name + "' (inputs decoded but BakeRecolorAlbedo returned nothing)");
                }
                if (bakedPng != null && bakedPng.Length > 0)
                {
                    int texIndex;
                    if (!textureCache.TryGetValue(bakeKey, out texIndex))
                    {
                        VisualTexture vt = new VisualTexture();
                        vt.Name = "recolored|" + mat.name;
                        vt.PngBytes = bakedPng;
                        scene.Textures.Add(vt);
                        texIndex = scene.Textures.Count - 1;
                        textureCache[bakeKey] = texIndex;
                    }
                    // The bake output is written with alpha 255 everywhere; the
                    // material stays OPAQUE like any TU opaque part. baseColorFactor
                    // stays white -- the paint is IN the pixels.
                    return texIndex;
                }
            }

            // Fallback: uniform dominant-channel tint on the material color, over
            // the untouched texture, so the paint is at least visible.
            Color tint = Color.white;
            float best = 0f;
            for (int c = 0; c < 3; c++)
            {
                float strength = Mathf.Max(userColors[c].r, Mathf.Max(userColors[c].g, userColors[c].b));
                if (strength > best)
                {
                    best = strength;
                    tint = userColors[c];
                }
            }

            if (best > 0.01f)
            {
                float t = Mathf.Clamp01(best);
                vm.R = Mathf.Clamp01(Mathf.Lerp(1f, tint.r, t));
                vm.G = Mathf.Clamp01(Mathf.Lerp(1f, tint.g, t));
                vm.B = Mathf.Clamp01(Mathf.Lerp(1f, tint.b, t));
            }

            return -1;
        }

        // -----------------------------------------------------------------
        // Lights
        // -----------------------------------------------------------------

        private static bool IsLightExportable(Light light)
        {
            if (light == null)
                return false;

            // Area/rectangle lights are not representable in glTF (only point,
            // directional and spot are), and flare lights are effect-only noise. Skip all.
            // Note: the enum members are compared by numeric value rather than by name.
            // The reference Unity versions disagree about them: newer Unity renamed
            // Area to Rectangle and added Flux (2 and 3), while the Unity that KSP
            // actually runs on still calls value 2 "Area". Comparing values works on
            // every version.
            int lightTypeValue = (int)light.type;
            if (lightTypeValue >= 2)
                return false;

            // Zero-intensity lights contribute nothing.
            if (light.intensity <= 0f)
                return false;

            return true;
        }

        // KSP ships its lights with Unity's LEGACY intensity semantics (pre-Unity
        // 5 "Intensity" checkbox off): in that mode the shader multiplies the light
        // by distance-squared falloff, which Unity's own UI compensates with a
        // 4*pi*d^2 factor at the light's Range. Copying the raw intensity into
        // glTF (physically-based candela with linear falloff) made every KSP light
        // render black in Blender: a spotlight with intensity 1 is invisible at
        // any real distance. Scale by the same 4*pi*d^2 so the light is as bright
        // AT ITS RANGE as it appeared in game; closer surfaces (where the legacy
        // falloff blows up) are brighter than game, which reads as a usable beam.
        private const float KSP_LEGACY_LIGHT_GAIN = 4f * Mathf.PI;

        private static int AddLight(VisualScene scene, Dictionary<int, int> cache, Light light)
        {
            int instanceId = light.GetInstanceID();
            int existing;
            if (cache.TryGetValue(instanceId, out existing))
                return existing;

            VisualLight vl = new VisualLight();
            vl.Name = light.name;
            vl.R = light.color.r;
            vl.G = light.color.g;
            vl.B = light.color.b;

            switch (light.type)
            {
                case LightType.Directional:
                    vl.Type = VisualLightType.Directional;
                    // Directional lights have no falloff, so the legacy-intensity
                    // compensation does not apply; lux maps directly.
                    vl.Intensity = light.intensity;
                    break;

                case LightType.Spot:
                    vl.Type = VisualLightType.Spot;
                    // glTF wants HALF-angles in radians; Unity's spotAngle/innerSpotAngle
                    // are already half-angles in degrees (the earlier *2 doubled them,
                    // which made every exported cone 90 degrees -- a floodlight).
                    vl.SpotOuterAngle = light.spotAngle * Mathf.Deg2Rad;
                    vl.SpotInnerAngle = light.innerSpotAngle * Mathf.Deg2Rad;
                    if (vl.SpotInnerAngle > vl.SpotOuterAngle)
                        vl.SpotInnerAngle = vl.SpotOuterAngle;
                    vl.Range = light.range;
                    // Legacy-intensity compensation (see KSP_LEGACY_LIGHT_GAIN).
                    float spotDist = light.range > 0f ? light.range : 10f;
                    vl.Intensity = light.intensity * KSP_LEGACY_LIGHT_GAIN * spotDist * spotDist;
                    break;

                case LightType.Point:
                default:
                    vl.Type = VisualLightType.Point;
                    vl.Range = light.range;
                    float ptDist = light.range > 0f ? light.range : 10f;
                    vl.Intensity = light.intensity * KSP_LEGACY_LIGHT_GAIN * ptDist * ptDist;
                    break;
            }

            scene.Lights.Add(vl);
            int index = scene.Lights.Count - 1;
            cache[instanceId] = index;
            return index;
        }

        /// <summary>
        /// Adds lights that exist in the scene but belong to no craft part (environment
        /// lights). Only lights within a generous radius of the craft root are considered,
        /// so distant VAB/SPH lighting doesn't end up in the export.
        /// </summary>
        /// <remarks>
        /// These lights are added to scene.Lights but NOT attached to any node. A glTF
        /// light entry no node references is legal (it simply goes unused), and wiring an
        /// orphan light to an arbitrary part node would misattribute it. Giving them
        /// their own root nodes at their world positions is the honest option and is
        /// deliberately left out for now: an unparented light floating at an arbitrary
        /// spot is more confusing than helpful in the Blender outliner. If this option
        /// ever matters in practice, add root nodes here.
        /// </remarks>
        private static void CollectOrphanLights(VisualScene scene, List<Part> parts, VisualExportOptions options, Dictionary<int, int> lightCache)
        {
            if (parts == null || parts.Count == 0)
                return;

            Vector3 origin = MeshCollector.GetRootPartPosition(parts);
            const float RADIUS = 50f; // meters; the VAB pad is roughly this scale

            Light[] allLights = UnityEngine.Object.FindObjectsOfType<Light>();
            foreach (Light light in allLights)
            {
                if (light == null || !IsLightExportable(light))
                    continue;

                if (light.transform == null)
                    continue;

                // Skip lights already claimed by a part node (they're in the cache).
                if (lightCache.ContainsKey(light.GetInstanceID()))
                    continue;

                if (Vector3.Distance(light.transform.position, origin) > RADIUS)
                    continue;

                AddLight(scene, lightCache, light);
            }
        }

        // -----------------------------------------------------------------
        // Helpers
        // -----------------------------------------------------------------

        /// <summary>
        /// Maps recorded animation channels onto the collected scene nodes.
        ///
        /// The recorder samples LOCAL transforms, but the glTF node tree collapses empty
        /// wrapper nodes and re-parents part roots, so "the node for transform X" is not
        /// obvious after the fact. During Build, every node that survives records its
        /// Unity transform in scene.NodeByTransform; here we look each channel's source
        /// transform up in that map. A channel whose transform is not in the exported
        /// tree is dropped with a log line -- a glTF animation may only target nodes
        /// that exist in the document.
        ///
        /// Bound channels keep their Unity LOCAL samples; GlbWriter converts them to
        /// glTF space (Z-negated handedness) when emitting.
        ///
        /// Clips that still have at least one bound channel are added to
        /// scene.Animations -- WITHOUT this the writer never sees them and the GLB
        /// exports with no animations at all (this exact line was dropped once in a
        /// refactor; the symptom is a Dope Sheet that stays empty in Blender with a
        /// perfectly valid-looking GLB).
        /// </summary>
        private static void BindClipNodes(List<VisualAnimationClip> clips, VisualScene scene)
        {
            int bound = 0;
            int dropped = 0;

            for (int c = 0; c < clips.Count; c++)
            {
                VisualAnimationClip clip = clips[c];
                if (clip == null)
                    continue;

                for (int ch = clip.Channels.Count - 1; ch >= 0; ch--)
                {
                    VisualAnimationChannel channel = clip.Channels[ch];

                    VisualNode node;
                    if (channel.SourceTransform == null ||
                        !scene.NodeByTransform.TryGetValue(channel.SourceTransform, out node))
                    {
                        clip.Channels.RemoveAt(ch);
                        dropped++;
                        continue;
                    }

                    // Mark the node as animated: the glTF writer must emit TRS
                    // (translation/rotation/scale) instead of "matrix" on it, because
                    // a node carrying "matrix" cannot be targeted by an animation
                    // channel (ANIMATION_CHANNEL_TARGET_NODE_MATRIX).
                    //
                    // The TRS decomposition of the node's FINAL local matrix and the
                    // rebasing of the recorded samples happen in
                    // BindClipsToFinalMatrices, which runs AFTER the local matrices
                    // have been computed from the world matrices. Doing it here (the
                    // previous order) decomposed identity placeholder matrices --
                    // every animated node collapsed to the recorded frame instead of
                    // keeping its static pose.
                    node.Animated = true;
                    bound++;
                }

                // Only clips with at least one surviving channel make it into the scene.
                // Add CLONE: the recorder keeps its clips live across exports, and the
                // writer mutates nothing but must never share state with the recorder's
                // list either. Cloning also guarantees a clip lands in scene.Animations
                // exactly once per export -- adding the same instance twice would emit
                // duplicate animations in the GLB.
                if (clip.Channels.Count > 0)
                    scene.Animations.Add(CloneClip(clip));
            }

            if (Log != null && (bound > 0 || dropped > 0))
                Log.Info("[KerbalGlbExporter] Animation binding: " + bound +
                    " channel(s) bound, " + dropped +
                    " dropped (their transforms are not in the exported scene). " +
                    scene.Animations.Count + " clip(s) added to the scene.");
        }

        /// <summary>
        /// Second half of the animation binding, run AFTER ComputeLocalMatricesFromWorld
        /// so every node's Matrix field holds its FINAL local glTF matrix.
        ///
        /// For each bound channel:
        ///  1. Decompose the node's final local matrix into glTF-space TRS (the writer
        ///     emits TRS instead of "matrix" on animated nodes, because a node carrying
        ///     "matrix" cannot be targeted by an animation channel).
        ///  2. Convert the recorded samples from Unity-local poses into ABSOLUTE
        ///     poses in the node's glTF-local frame. The glTF player REPLACES a node's
        ///     local TRS during playback, so delta-only samples made the node fly from
        ///     near the scene origin to the delta position (the "radiator panels fly
        ///     7.7 meters away when the clip plays" bug: the samples ranged 0.06..7.71
        ///     while the node's rest translation is ~0.44). Converting the samples
        ///     into the same frame the node's rest TRS lives in makes playback start
        ///     at the static pose and follow the recorded motion, whatever the
        ///     flattening/re-parenting did to the tree.
        /// </summary>
        private static void BindClipsToFinalMatrices(VisualScene scene)
        {
            if (scene == null || scene.Animations == null)
                return;

            for (int c = 0; c < scene.Animations.Count; c++)
            {
                VisualAnimationClip clip = scene.Animations[c];
                if (clip == null)
                    continue;

                for (int ch = 0; ch < clip.Channels.Count; ch++)
                {
                    VisualAnimationChannel channel = clip.Channels[ch];
                    if (channel == null || channel.SourceTransform == null)
                        continue;

                    VisualNode node;
                    if (!scene.NodeByTransform.TryGetValue(channel.SourceTransform, out node) || node == null)
                        continue;

                    // Decompose the node's FINAL local matrix into TRS: the writer
                    // emits these as the node's rest transform, and the baked samples
                    // below play on top of it.
                    DecomposeGltfMatrix(node.Matrix, node);

                    // The node's rest pose, in Unity space relative to its Unity parent.
                    // PREFERRED SOURCE: the record-time LOCAL snapshot the recorder
                    // stored on the channel (RestLocal*), taken BEFORE any motion --
                    // the part's authored state. A runtime module re-orients the
                    // subtree when the part activates (ModuleAnimationGroup's
                    // SurveyScanner moves its petals on deploy), so node.Matrix and
                    // the live transform both reflect the DEPLOYED pose by export
                    // time; using either as the rest put the exported petals 109+
                    // degrees off (the "static pose wrong at frame 0" bug). The
                    // record-time snapshot is immune to that. The recorder sets
                    // RestLocal* for every channel it builds; the node.Matrix-derived
                    // values below are the fallback for channels built elsewhere.
                    Transform srcT = channel.SourceTransform;
                    if (channel.RestLocalTranslation == null || channel.RestLocalRotation == null)
                    {
                        if (node.GltfTranslation != null && node.GltfRotation != null)
                        {
                            // glTF local -> Unity local: conjugate by H (Z-negation).
                            channel.RestLocalTranslation = new[]
                            {
                                node.GltfTranslation[0], node.GltfTranslation[1], -node.GltfTranslation[2]
                            };
                            channel.RestLocalRotation = new[]
                            {
                                node.GltfRotation[0], node.GltfRotation[1],
                                -node.GltfRotation[2], -node.GltfRotation[3]
                            };
                        }
                        else if (srcT != null)
                        {
                            channel.RestLocalTranslation = new[]
                            {
                                srcT.localPosition.x, srcT.localPosition.y, srcT.localPosition.z
                            };
                            channel.RestLocalRotation = new[]
                            {
                                srcT.localRotation.x, srcT.localRotation.y,
                                srcT.localRotation.z, srcT.localRotation.w
                            };
                        }
                    }

                    // Overwrite the node's emitted rest TRS with the record-time
                    // snapshot, so the STATIC node the writer emits matches the pose
                    // the animation's frame 0 lands on. node.Matrix (and the Gltf*
                    // fields DecomposeGltfMatrix just filled from it) reflect the
                    // DEPLOYED state for modules that re-orient the subtree on
                    // activation; emitting that as the rest put the static petals 109+
                    // degrees off while the clip started at the recorded (retracted)
                    // pose -- a visible snap between the static pose and frame 0. The
                    // snapshot is the authored rest pose; converting it to glTF space
                    // (H conjugation) and writing it into Gltf* makes the static node
                    // and the clip's first frame agree.
                    if (channel.RestLocalTranslation != null && channel.RestLocalRotation != null && channel.RestLocalRotation.Length >= 4)
                    {
                        node.GltfTranslation = new[]
                        {
                            channel.RestLocalTranslation[0],
                            channel.RestLocalTranslation[1],
                            -channel.RestLocalTranslation[2]
                        };
                        node.GltfRotation = new[]
                        {
                            channel.RestLocalRotation[0],
                            channel.RestLocalRotation[1],
                            -channel.RestLocalRotation[2],
                            -channel.RestLocalRotation[3]
                        };
                    }

                    BakeBindPoseIntoSamples(channel, node, scene.Roots, scene.HubOffsetGltfMatrix);
                }
            }
        }

        /// <summary>
        /// Converts a recorded channel's Unity-LOCAL samples into complete poses in the
        /// frame of the node's glTF parent (see BindClipsToFinalMatrices for WHY).
        ///
        /// The glTF player REPLACES the node's local TRS with the sampler output during
        /// playback, so the samples must be complete local poses relative to the node's
        /// glTF parent -- never deltas relative to the bind pose. Delta-only samples
        /// made the node jump from the scene origin out to the delta the moment the
        /// clip played (the "radiator panels fly 7.7 meters away" bug: recorded local
        /// positions 0.06..7.71 replayed raw against a rest translation of 0.44).
        ///
        /// The recorded samples are Unity-local poses relative to the node's Unity
        /// parent AT RECORD TIME. Unity composes world = parentWorld * local, so the
        /// recorded world pose of a sample is P * L (P = the Unity parent's world
        /// matrix). The glTF player needs that world pose expressed in the node's glTF
        /// parent frame Gp, in glTF handedness: O = Gp^-1 * H * (P * L) * H. The
        /// writer applies its own H conjugation to the stored samples afterwards, so
        /// the values kept here stay Unity-handed: O_unity = P * H * Gp^-1 * L. One
        /// composed matrix carries every sample:
        ///
        ///   C = P * H * Gp^-1        sample' = C * sample
        ///
        /// When the node's Unity parent frame is preserved (the common case),
        /// Gp = H * P * H and C reduces to H -- the plain handedness conversion the
        /// raw samples already needed, so playback follows the recording 1:1 starting
        /// at the rest pose. When flattening re-parented the node, C is exactly the
        /// re-expression of the recorded motion under the new parent.
        /// </summary>
        private static void BakeBindPoseIntoSamples(VisualAnimationChannel channel, VisualNode node, List<VisualNode> roots, float[] hubOffsetGltf)
        {
            if (channel == null || node == null)
                return;

            // The node's glTF parent world matrix, walked down from the scene roots,
            // with the ORIGIN OFFSET (CoM/ground shift) REMOVED from the hub's
            // contribution.
            //
            // WHY: the recorded samples are Unity-local poses in the frame the node's
            // Unity parent had AT RECORD TIME. The offset shift moved every world
            // matrix AFTER recording, so GltfParentWorld (which reads the final,
            // SHIFTED matrices) returns a parent frame that never existed in game.
            // Feeding it into C = P * H * Gp^-1 rebased every sample against the
            // wrong frame and displaced animated parts by the offset vector -- the
            // "pivot sits on the front wheel / GearSmall_BayDoor2" symptom: the
            // offset translation leaked into the animated nodes' playback poses.
            // Undoing T_offset here (gp_pre = T_offset^-1 * gp_shifted; T_offset is
            // a pure glTF-space translation, so its inverse just negates the
            // translation column) restores the recorded frame. The craft-level
            // shift is carried by the static rest matrices, not by the samples.
            // (For a true scene root GltfParentWorld returns identity, so undoing a
            // pure translation there would WRONGLY displace it -- the hub is
            // explicitly excluded.)
            Matrix4x4 gp = GltfParentWorld(node, roots);
            if (hubOffsetGltf != null &&
                (roots == null || !ReferenceEquals(roots[0], node)))
                gp = InvertRigid(ToMatrix4x4(hubOffsetGltf)) * gp;

            // The node's Unity parent world matrix -- the frame the recorded samples
            // were taken in. Read from the live Unity transform: recording and export
            // happen in the same session on the same scene, so it is the bind-time
            // value. The world origin shift never touched Unity transforms (it is
            // applied to the glTF world matrices only), so no un-shifting is needed.
            Transform t = channel.SourceTransform;
            Matrix4x4 p = (t != null && t.parent != null)
                ? t.parent.localToWorldMatrix
                : Matrix4x4.identity;

            // C = P * H * Gp^-1  (Unity-local sample -> Unity-handed pose in the
            // node's glTF parent frame; the writer applies the final H conjugation).
            Matrix4x4 c = p * UnityToGltf * InvertRigid(gp);

            // Diagnostics only (the writer never reads these): the bind pose in Unity
            // LOCAL space, for KSP.log inspection.
            if (t != null)
            {
                channel.ReferenceTranslation = new[] { t.localPosition.x, t.localPosition.y, t.localPosition.z };
                channel.ReferenceRotation = new[] { t.localRotation.x, t.localRotation.y, t.localRotation.z, t.localRotation.w };
            }

            // ---- STATIC-REST ANCHOR (the SurveyScanner fix) -----------------------
            //
            // The glTF player REPLACES the node's local TRS with the sampler output
            // during playback, so the FIRST sample of every channel must equal the
            // node's rest pose or the part snaps to a different orientation the
            // instant the clip starts.
            //
            // Every previous anchor scheme read something LIVE at export time (the
            // transform's localPosition, its world pose, the parent's world rotation)
            // and all of them break the same way: a runtime module re-orients the
            // subtree between recording and export (the SurveyScanner's
            // ModuleAnimationGroup repositions its petals on activation), so the
            // live values no longer match the poses the recording started from. The
            // clip used to start 115+ degrees away from the static pose ("petals
            // mispositioned from frame 0"), and world-pose recordings compounded it
            // by composing the stale parent a second time ("petals spin on the wrong
            // axis", panels flying metres away).
            //
            // The only anchor that is ALWAYS correct is the node's own STATIC rest
            // pose: the TRS the writer emits for the node when no clip plays (the
            // Gltf* fields DecomposeGltfMatrix just filled from node.Matrix). It is
            // the pose the export shows at frame 0 by definition, it needs nothing
            // from the live Unity tree, and it is unaffected by whatever the module
            // did to the subtree. The recorded motion rides on top as a delta
            // relative to the first recorded sample:
            //
            //   pose_i = rest * (sample_i * sample_0^-1)
            //
            // so pose_0 == rest exactly (no snap, any module, any tree) and every
            // later sample carries the motion recorded relative to the start.
            //
            // Each track is handled INDEPENDENTLY: rotation-only channels (hinges,
            // petals, airbrakes) carry no Translation list and translation-only
            // channels (deploying panels) no Rotation list.
            bool haveRest = channel.RestLocalTranslation != null && channel.RestLocalRotation != null;

            if (haveRest)
            {
                Quaternion restRot = new Quaternion(
                    channel.RestLocalRotation[0], channel.RestLocalRotation[1],
                    channel.RestLocalRotation[2], channel.RestLocalRotation[3]);
                Vector3 restPos = new Vector3(
                    channel.RestLocalTranslation[0], channel.RestLocalTranslation[1], channel.RestLocalTranslation[2]);

                // The first recorded sample defines the delta's identity: the motion
                // replays relative to where the recording actually began.
                Quaternion firstRot = Quaternion.identity;
                Vector3 firstPos = Vector3.zero;
                if (channel.Rotation != null && channel.Rotation.Count >= 4)
                    firstRot = new Quaternion(channel.Rotation[0], channel.Rotation[1], channel.Rotation[2], channel.Rotation[3]);
                if (channel.Translation != null && channel.Translation.Count >= 3)
                    firstPos = new Vector3(channel.Translation[0], channel.Translation[1], channel.Translation[2]);

                // unit quaternion -> inverse is the conjugation, by hand (the
                // codebase avoids Unity native math where an ECall could throw).
                float ifx = -firstRot.x, ify = -firstRot.y, ifz = -firstRot.z, ifw = firstRot.w;

                if (channel.Translation != null)
                {
                    // The recorded translation samples are the node's LOCAL positions:
                    // the panel deploys by moving along its own local axis, and that
                    // local motion -- after the writer's plain H handedness conjugation
                    // -- IS the correct trajectory in the parent frame. It must NOT be
                    // pushed through c or Rot(c): under a non-uniformly scaled ancestor
                    // (the solar panels: scale 0.45/0.24/1.01) c mixes the Unity parent
                    // frame with the reconstructed glTF frame and does not cancel, so
                    // Rot(c) scattered a single-axis deployment across all three axes
                    // (the panel flying off the craft) and the full c displaced the
                    // anchor by metres. The anchor only needs to pin frame 0 to the
                    // static rest position and carry the recorded local delta from
                    // there -- no frame rebasing:
                    //
                    //   sample_i = restPos + (p_i - p_0)
                    //
                    // pose_0 == restPos exactly; the writer's H conjugation handles the
                    // handedness. (restRot is NOT applied either: the delta is already
                    // expressed in the local frame the position lives in.)
                    for (int i = 0; i + 2 < channel.Translation.Count; i += 3)
                    {
                        Vector3 pr = new Vector3(channel.Translation[i], channel.Translation[i + 1], channel.Translation[i + 2]);
                        Vector3 baked = restPos + (pr - firstPos);
                        channel.Translation[i] = baked.x;
                        channel.Translation[i + 1] = baked.y;
                        channel.Translation[i + 2] = baked.z;
                    }
                }

                if (channel.Rotation != null)
                {
                    // The recorded samples ARE the node's complete local rotations over
                    // time: s_0 is the local rotation at record start, s_i at time i.
                    // The glTF player REPLACES the node's local TRS with the sampler
                    // output, so when the recorded local frame matches the exported
                    // node's frame (the normal case -- the samples were recorded from
                    // this very transform), the correct sample is s_i DIRECTLY (after
                    // the writer's handedness conversion). Composing the rest rotation
                    // on top -- restRot * (s_i * s_0^-1), as an earlier version did --
                    // re-applies the rest rotation and rotates the hinge axis by it:
                    // a petal whose rest is 109 deg off identity spun around an axis
                    // rotated by 109 deg (the "rotation components crossed / wrong
                    // axis" symptom). The samples are used as recorded; frame 0 lands
                    // on the recorded start pose s_0, which the record-time snapshot
                    // guarantees equals the node's rest pose.
                    //
                    // (No per-sample work needed here: the samples pass through to the
                    // writer verbatim. The block is kept as documentation of WHY no
                    // recomposition happens.)
                }
                return;
            }

            // No rest pose could be established at all (no decomposed matrix AND no
            // live transform): the samples ride through the plain C rebasing
            // unanchored -- the best available approximation, and what the exporter
            // did before the anchor existed. BindClipsToFinalMatrices always sets a
            // rest pose for bound nodes, so this is a defensive tail, not a normal
            // path.
            if (channel.Translation != null)
            {
                for (int i = 0; i + 2 < channel.Translation.Count; i += 3)
                {
                    Vector3 pr = new Vector3(channel.Translation[i], channel.Translation[i + 1], channel.Translation[i + 2]);
                    Vector3 baked = c.MultiplyPoint3x4(pr);
                    channel.Translation[i] = baked.x;
                    channel.Translation[i + 1] = baked.y;
                    channel.Translation[i + 2] = baked.z;
                }
            }

            if (channel.Rotation != null)
            {
                Quaternion cr = MatrixToQuaternion(c);
                for (int i = 0; i + 3 < channel.Rotation.Count; i += 4)
                {
                    Quaternion s = new Quaternion(channel.Rotation[i], channel.Rotation[i + 1],
                        channel.Rotation[i + 2], channel.Rotation[i + 3]);
                    Quaternion baked = cr * s;
                    channel.Rotation[i] = baked.x;
                    channel.Rotation[i + 1] = baked.y;
                    channel.Rotation[i + 2] = baked.z;
                    channel.Rotation[i + 3] = baked.w;
                }
            }
        }

        /// <summary>
        /// World matrix (glTF space) of <paramref name="node"/>'s parent in the glTF
        /// tree: product of the ancestors' local matrices down to (not including) the
        /// node. Returns IDENTITY when the node has no parent (it is a scene root --
        /// the craft hub, whose world matrix is identity anyway).
        /// </summary>
        private static Matrix4x4 GltfParentWorld(VisualNode node, List<VisualNode> roots)
        {
            if (node == null || roots == null)
                return Matrix4x4.identity;

            for (int i = 0; i < roots.Count; i++)
            {
                List<VisualNode> path = new List<VisualNode>();
                if (FindNodePath(roots[i], node, path))
                {
                    if (path.Count <= 1)
                        return Matrix4x4.identity; // the node is a root: no parent

                    Matrix4x4 world = ToMatrix4x4(path[0].Matrix);
                    for (int k = 1; k < path.Count - 1; k++)
                        world = world * ToMatrix4x4(path[k].Matrix);
                    return world;
                }
            }
            return Matrix4x4.identity;
        }

        /// <summary>
        /// Depth-first search for <paramref name="target"/> under <paramref name="node"/>.
        /// On success, <paramref name="path"/> holds the node-to-target chain (inclusive).
        /// </summary>
        private static bool FindNodePath(VisualNode node, VisualNode target, List<VisualNode> path)
        {
            if (node == null)
                return false;
            path.Add(node);
            if (node == target)
                return true;
            for (int i = 0; i < node.Children.Count; i++)
            {
                if (FindNodePath(node.Children[i], target, path))
                    return true;
            }
            path.RemoveAt(path.Count - 1);
            return false;
        }

        /// <summary>
        /// Inverse of a TRS-style matrix (rotation + translation, no shear), computed
        /// by hand because Matrix4x4.inverse is an ECall that throws outside the
        /// Unity player. Valid for orthonormal rotation with uniform-or-no scale
        /// (every KSP part transform this exporter sees); the translation column is
        /// -R^-1 * t.
        /// </summary>
        private static Matrix4x4 InvertRigid(Matrix4x4 m)
        {
            Matrix4x4 r = new Matrix4x4(
                new Vector4(m.m00, m.m10, m.m20, 0f),
                new Vector4(m.m01, m.m11, m.m21, 0f),
                new Vector4(m.m02, m.m12, m.m22, 0f),
                new Vector4(0f, 0f, 0f, 1f));
            Vector3 t = new Vector3(m.m03, m.m13, m.m23);
            Vector3 negT = r.MultiplyVector(-t);
            r.m03 = negT.x;
            r.m13 = negT.y;
            r.m23 = negT.z;
            return r;
        }

        /// <summary>
        /// Rotation quaternion of a Unity local matrix (Shepperd's method on the
        /// matrix's upper 3x3). Managed code only -- no Unity native math, which
        /// throws outside the player. Assumes positive scale (true for every KSP part
        /// transform this exporter sees).
        /// </summary>
        private static Quaternion MatrixToQuaternion(Matrix4x4 m)
        {
            float m00 = m.m00, m01 = m.m01, m02 = m.m02;
            float m10 = m.m10, m11 = m.m11, m12 = m.m12;
            float m20 = m.m20, m21 = m.m21, m22 = m.m22;
            float trace = m00 + m11 + m22;

            float qx, qy, qz, qw;
            if (trace > 0f)
            {
                float s = (float)Math.Sqrt(trace + 1f) * 2f;
                qw = 0.25f * s;
                qx = (m21 - m12) / s;
                qy = (m02 - m20) / s;
                qz = (m10 - m01) / s;
            }
            else if (m00 > m11 && m00 > m22)
            {
                float s = (float)Math.Sqrt(1f + m00 - m11 - m22) * 2f;
                qw = (m21 - m12) / s;
                qx = 0.25f * s;
                qy = (m01 + m10) / s;
                qz = (m02 + m20) / s;
            }
            else if (m11 > m22)
            {
                float s = (float)Math.Sqrt(1f + m11 - m00 - m22) * 2f;
                qw = (m02 - m20) / s;
                qx = (m01 + m10) / s;
                qy = 0.25f * s;
                qz = (m12 + m21) / s;
            }
            else
            {
                float s = (float)Math.Sqrt(1f + m22 - m00 - m11) * 2f;
                qw = (m10 - m01) / s;
                qx = (m02 + m20) / s;
                qy = (m12 + m21) / s;
                qz = 0.25f * s;
            }

            float len = (float)Math.Sqrt(qx * qx + qy * qy + qz * qz + qw * qw);
            if (len > 1e-8f) { qx /= len; qy /= len; qz /= len; qw /= len; }
            return new Quaternion(qx, qy, qz, qw);
        }

        /// <summary>
        /// Bakes a SkinnedMeshRenderer into its RENDERER TRANSFORM'S LOCAL SPACE, at the
        /// current (posed) skeleton, returning a new Mesh the caller consumes and
        /// destroys. Returns null when the bake is not possible.
        ///
        /// WHY NOT BakeMesh + worldToLocalMatrix (the previous approach, which placed
        /// skinned parts wrongly and at the wrong scale): BakeMesh deforms the mesh by
        /// the FULL bone matrices -- boneWorld * bindPose^-1 -- which includes every
        /// ancestor scale of every bone ABOVE the renderer transform. KSP parts with
        /// radial attachments or deployable arms routinely carry bone scales far from 1
        /// (the drills: 0.1), so the baked vertices live in a bone-weighted space that
        /// is neither world nor local, and re-transforming them with worldToLocalMatrix
        /// compounded the error: shrunken, displaced, duplicated-looking geometry.
        ///
        /// THE FIX: bake relative to the renderer transform instead of the world. For
        /// each bone, replace its world matrix with (rendererWorld^-1 * boneWorld);
        /// every vertex then lands in the renderer transform's local frame with the
        /// skeleton's pose (and its bone scales) faithfully applied -- exactly what
        /// Unity renders on screen. A null/empty bone list falls back to plain BakeMesh
        /// with the old world->local conversion (the best available approximation).
        ///
        /// The node carrying this mesh gets the SAME world matrix as every regular node
        /// (H * localToWorldMatrix * H^-1), and the assembly pass derives its local
        /// matrix from world matrices like always. No special cases downstream.
        /// </summary>
        private static Mesh BakeSkinnedMeshLocal(SkinnedMeshRenderer smr)
        {
            if (smr == null || smr.sharedMesh == null)
                return null;

            try
            {
                Mesh source = smr.sharedMesh;
                int vertexCount = source.vertexCount;

                // Bake the posed geometry the way Unity defines it (bind-relative bone
                // matrices applied to the source mesh). We then CORRECT the space it
                // comes back in, below.
                Mesh baked = new Mesh();
                smr.BakeMesh(baked);

                Vector3[] verts = baked.vertices;
                Vector3[] norms = baked.normals;
                if (verts == null || verts.Length != vertexCount)
                    return baked; // nothing to correct; hand back what we got

                int boneCount = smr.bones != null ? smr.bones.Length : 0;
                if (boneCount == 0 || smr.localBounds.size.sqrMagnitude <= 0f)
                {
                    // No bone data: fall back to the old world->local conversion.
                    Matrix4x4 worldToLocal = smr.transform.worldToLocalMatrix;
                    for (int v = 0; v < verts.Length; v++)
                        verts[v] = worldToLocal.MultiplyPoint3x4(verts[v]);
                    if (norms != null && norms.Length == verts.Length)
                        for (int v = 0; v < norms.Length; v++)
                            norms[v] = worldToLocal.MultiplyVector(norms[v]).normalized;
                    baked.vertices = verts;
                    if (norms != null && norms.Length == verts.Length)
                        baked.normals = norms;
                    // Local-space bake: the node keeps the renderer's world matrix,
                    // which places it -- no extra offset needed.
                    return baked;
                }

                // ---- Per-bone recomputation ---------------------------------------------
                //
                // We do NOT trust BakeMesh's output space. Instead we recompute the
                // posed vertex ourselves, per vertex and per contributing bone:
                //
                //   v_local = SUM_i w_i * (rendererWorld^-1 * boneWorld_i * bindPose_i^-1)
                //                       * sourceVertex_i
                //
                // This is Unity's own skinning formula with the renderer transform's
                // inverse world matrix left-multiplied into every term, so the result
                // is EXACTLY the rendered geometry expressed in the renderer
                // transform's LOCAL frame -- pose and bone scales included, with no
                // dependence on what space BakeMesh happens to return on this Unity
                // version. (The previous BakeMesh + worldToLocalMatrix approach gave
                // shrunken, displaced drills: KSP's bone hierarchies carry scales far
                // from 1 and BakeMesh's output space is not a clean world frame for
                // them.)
                //
                // Cost is fine for KSP parts (a handful of bones, a few thousand
                // verts per renderer).
                //
                // BAKE SPACE = UNITY WORLD. KSP parks a part's skinned transforms at
                // arbitrary positions and scales (the RadialDrill's bits sit at
                // (13, -74.79, 0) with scale 0.1) and still render correctly, because
                // the BONES -- not the renderer transform -- place the geometry. The
                // renderer transform's matrix is therefore meaningless for placement,
                // and baking into it produces the "drills 75 m below the craft at 0.1
                // scale" symptom. The bones' WORLD matrices give the true rendered
                // positions, so:
                //
                //   v_world = SUM_i w_i * (boneWorld_i * bindPose_i^-1) * sourceVertex_i
                //
                // and the node carrying the mesh gets the IDENTITY world matrix (its
                // vertices are already absolute). The origin offset and craft
                // placement are applied downstream to every node uniformly.
                Vector3[] srcVerts = source.vertices;
                Vector3[] srcNormals = source.normals;

                // Unity 5.x API: the bind poses and per-vertex weights live on the MESH.
                Matrix4x4[] bindposes = source.bindposes;
                BoneWeight[] weights = source.boneWeights;
                if (bindposes == null || weights == null || weights.Length < vertexCount)
                    return baked; // incomplete skinning data; keep the baked mesh

                if (s_boneLocal.Length < boneCount)
                    s_boneLocal = new Matrix4x4[boneCount];
                if (s_bindInverse.Length < boneCount)
                    s_bindInverse = new Matrix4x4[boneCount];
                s_rendInverse = smr.transform.worldToLocalMatrix;

                // PLAIN BONE WORLD MATRIX (the 037 formula): right size and
                // orientation for every drill body part, but the pieces arrive
                // SCATTERED instead of assembled (user screenshot comparison).
                // Kept as the baseline for the diagnostic log, which compares this
                // output against Unity's own BakeMesh bounds per renderer -- that
                // comparison is what will settle the remaining per-part discrepancy
                // instead of another blind formula swap.
                for (int b = 0; b < boneCount; b++)
                {
                    Transform bt = smr.bones[b];
                    if (bt == null)
                    {
                        s_boneLocal[b] = Matrix4x4.identity;
                        s_bindInverse[b] = Matrix4x4.identity;
                        continue;
                    }
                    s_boneLocal[b] = bt.localToWorldMatrix;
                    Matrix4x4 bind = b < bindposes.Length ? bindposes[b] : Matrix4x4.identity;
                    s_bindInverse[b] = bind.inverse;
                }

                for (int v = 0; v < vertexCount; v++)
                {
                    BoneWeight bw = weights[v];
                    Vector3 p = Vector3.zero;
                    Vector3 n = Vector3.zero;
                    float wSum = 0f;

                    for (int k = 0; k < 4; k++)
                    {
                        int bone = GetBoneIndex(bw, k);
                        float w = GetBoneWeight(bw, k);
                        if (bone < 0 || bone >= boneCount || w <= 0f)
                            continue;

                        // contribution = (rendererWorld^-1 * boneWorld * bindPose^-1) *
                        // srcVert, in the RENDERER TRANSFORM'S LOCAL frame.
                        //
                        // WHY LOCAL and not world (the previous formula): the node
                        // carrying this mesh gets the renderer transform's WORLD matrix
                        // like every regular node, and the origin pass moves geometry by
                        // shifting NODE MATRICES. World-baked vertices with an identity
                        // node matrix are invisible to that pass: they stay pinned at
                        // their absolute position while the rest of the craft moves --
                        // the root part's skinned mesh (the drone core, parked at the
                        // world origin) sat exactly on the pivot in every export, which
                        // read as "the pivot is always the root part" no matter what the
                        // CoM resolver returned. Baking in the renderer's local frame
                        // puts the placement back on the node matrix, where it can be
                        // shifted, rotated and parented like any static mesh.
                        Matrix4x4 m = s_rendInverse * s_boneLocal[bone] * s_bindInverse[bone];
                        p += m.MultiplyPoint3x4(srcVerts[v]) * w;
                        if (srcNormals != null)
                            n += m.MultiplyVector(srcNormals[v]) * w;
                        wSum += w;
                    }

                    if (wSum > 0f)
                    {
                        // Weights normally sum to 1; normalize defensively so an
                        // un-normalized bind never shrinks the mesh.
                        if (Mathf.Abs(wSum - 1f) > 0.001f)
                        {
                            p /= wSum;
                            n /= wSum;
                        }
                        verts[v] = p;
                        if (norms != null && srcNormals != null)
                            norms[v] = n.sqrMagnitude > 1e-8f ? n.normalized : Vector3.up;
                    }
                    // Vertices with no bone influence keep their baked value.
                }

                baked.vertices = verts;
                if (norms != null && norms.Length == verts.Length)
                    baked.normals = norms;
                baked.RecalculateBounds();

                return baked;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[KerbalGlbExporter] Skinned mesh bake failed on " +
                    (smr != null ? smr.transform.name : "<null>") + ": " + e.Message);
                return null;
            }
        }

        // BoneWeight slot accessors. Unity 5.x's BoneWeight is a struct with public
        // FIELDS in some reference assemblies and properties in others; direct member
        // access works for both, so a tiny switch keeps this readable.
        private static int GetBoneIndex(BoneWeight bw, int slot)
        {
            switch (slot)
            {
                case 0: return bw.boneIndex0;
                case 1: return bw.boneIndex1;
                case 2: return bw.boneIndex2;
                default: return bw.boneIndex3;
            }
        }

        private static float GetBoneWeight(BoneWeight bw, int slot)
        {
            switch (slot)
            {
                case 0: return bw.weight0;
                case 1: return bw.weight1;
                case 2: return bw.weight2;
                default: return bw.weight3;
            }
        }

        /// <summary>
        /// Diagnostics for the "missing parts" bug: counts how many scene meshes are
        /// actually referenced by a node reachable from scene.Roots. Meshes built but
        /// never referenced are geometry the craft HAS but the export DROPS -- the exact
        /// symptom the user reported (parts missing from the GLB). Logged per export so
        /// the KSP.log shows it without needing to parse the binary.
        /// </summary>
        private static void LogOrphanedMeshes(VisualScene scene)
        {
            if (Log == null || scene == null)
                return;

            var referenced = new HashSet<int>();
            for (int i = 0; i < scene.Roots.Count; i++)
                CollectMeshRefs(scene.Roots[i], referenced);

            int orphaned = 0;
            for (int m = 0; m < scene.Meshes.Count; m++)
            {
                if (scene.Meshes[m] == null)
                    continue;
                if (!referenced.Contains(m))
                    orphaned++;
            }

            if (orphaned > 0)
            {
                // Name every orphan so the KSP.log identifies WHICH geometry was
                // dropped instead of just counting it.
                var orphanNames = new List<string>();
                for (int m = 0; m < scene.Meshes.Count; m++)
                {
                    if (scene.Meshes[m] == null) continue;
                    if (!referenced.Contains(m))
                        orphanNames.Add("#" + m + " '" + scene.Meshes[m].Name + "' ("
                            + scene.Meshes[m].Primitives.Count + " prim)");
                }
                Log.Warning("[KerbalGlbExporter] " + orphaned + " of " + scene.Meshes.Count +
                    " mesh(es) were built but NO node references them -- those parts' geometry " +
                    "is missing from the export. Orphans: " + string.Join("; ", orphanNames.ToArray()) +
                    ". This indicates a hierarchy-assembly bug.");
            }
        }

        private static void CollectMeshRefs(VisualNode node, HashSet<int> referenced)
        {
            if (node == null)
                return;
            if (node.MeshIndex >= 0)
                referenced.Add(node.MeshIndex);
            for (int i = 0; i < node.Children.Count; i++)
                CollectMeshRefs(node.Children[i], referenced);
        }

        /// <summary>
        /// Left-multiplies every node's WorldMatrix by the given glTF-space matrix
        /// (used for the origin offset: a world translation must reach every absolute
        /// matrix or the per-node local computation cancels it out -- see the Build
        /// call site).
        /// </summary>
        private static void ApplyWorldOffsetDeep(List<VisualNode> nodes, Matrix4x4 offset)
        {
            if (nodes == null) return;
            for (int i = 0; i < nodes.Count; i++)
                ApplyWorldOffsetNode(nodes[i], offset);
        }

        private static void ApplyWorldOffsetNode(VisualNode node, Matrix4x4 offset)
        {
            if (node == null) return;
            if (node.WorldMatrix != null && node.WorldMatrix.Length == 16)
                node.WorldMatrix = ToGltfMatrixArray(offset * ToMatrix4x4(node.WorldMatrix));
            ApplyWorldOffsetDeep(node.Children, offset);
        }

        /// <summary>
        /// Computes local matrices for all nodes in the hierarchy from their world matrices.
        /// local = parentWorldInverse * nodeWorld
        /// This is called after the full hierarchy is assembled.
        ///
        /// THE ROOT (craft hub) GETS THE IDENTITY MATRIX, NOT its world placement:
        /// the hub's origin IS the export pivot the 3D app shows (Blender rotates the
        /// selected object around its origin), and the origin offset has already been
        /// composed into every world matrix, so the pivot point sits at world (0,0,0)
        /// by construction. Writing the hub's (shifted) world matrix as its local --
        /// the previous behaviour -- parked the hub's origin at rootPartPos -
        /// originPoint: the root part's position relative to the CoM/ground point,
        /// i.e. the "pivot sits on the front wheel (the root part)" symptom.
        /// Its children then carry their FULL shifted world matrix as their local
        /// (parent frame = identity); deeper nodes keep the plain relative form,
        /// because the offset cancels in parentWorld^-1 * nodeWorld down the chain.
        /// </summary>
        private static void ComputeLocalMatricesFromWorld(List<VisualNode> roots)
        {
            for (int i = 0; i < roots.Count; i++)
            {
                VisualNode root = roots[i];
                if (root == null)
                    continue;
                root.Matrix = IdentityMatrix();
                for (int c = 0; c < root.Children.Count; c++)
                    ComputeLocalMatricesNode(root.Children[c], IdentityMatrix());
            }
        }

        private static void ComputeLocalMatricesNode(VisualNode node, float[] parentWorldMatrix)
        {
            if (node == null)
                return;

            // Compute local matrix: local = parentWorldInverse * nodeWorld
            if (node.WorldMatrix != null && node.WorldMatrix.Length == 16)
            {
                Matrix4x4 parentWorld = ToMatrix4x4(parentWorldMatrix);
                Matrix4x4 nodeWorld = ToMatrix4x4(node.WorldMatrix);
                Matrix4x4 local = parentWorld.inverse * nodeWorld;
                node.Matrix = ToGltfMatrixArray(local);
            }

            // Compute this node's world matrix for its children
            float[] thisWorldMatrix = node.WorldMatrix;
            if (thisWorldMatrix == null || thisWorldMatrix.Length != 16)
                thisWorldMatrix = IdentityMatrix();

            for (int i = 0; i < node.Children.Count; i++)
                ComputeLocalMatricesNode(node.Children[i], thisWorldMatrix);
        }

        /// <summary>
        /// Decomposes a column-major glTF local matrix (16 floats) into translation,
        /// rotation (quaternion x,y,z,w) and scale, stored on the node's Gltf* fields.
        /// Pure managed math -- no Unity Matrix4x4/Quaternion native calls, which throw
        /// outside the Unity player. Assumes a proper rotation (positive determinant),
        /// which holds for every transform this collector produces (the H conjugation
        /// of a proper rotation is proper; scale is positive for KSP parts).
        /// </summary>
        private static void DecomposeGltfMatrix(float[] m, VisualNode node)
        {
            if (m == null || m.Length != 16)
                return;

            // glTF matrices are column-major: column c is (m[c*4], m[c*4+1], m[c*4+2]).
            float tx = m[12], ty = m[13], tz = m[14];

            float c0x = m[0], c0y = m[1], c0z = m[2];
            float c1x = m[4], c1y = m[5], c1z = m[6];
            float c2x = m[8], c2y = m[9], c2z = m[10];

            float sx = (float)Math.Sqrt(c0x * c0x + c0y * c0y + c0z * c0z);
            float sy = (float)Math.Sqrt(c1x * c1x + c1y * c1y + c1z * c1z);
            float sz = (float)Math.Sqrt(c2x * c2x + c2y * c2y + c2z * c2z);

            // Degenerate (zero-scale) axis: keep the scale at 0 and leave that basis
            // vector zero; the quaternion below still comes out finite.
            if (sx > 1e-8f) { c0x /= sx; c0y /= sx; c0z /= sx; } else { c0x = c0y = c0z = 0f; sx = 0f; }
            if (sy > 1e-8f) { c1x /= sy; c1y /= sy; c1z /= sy; } else { c1x = c1y = c1z = 0f; sy = 0f; }
            if (sz > 1e-8f) { c2x /= sz; c2y /= sz; c2z /= sz; } else { c2x = c2y = c2z = 0f; sz = 0f; }

            // Orthonormalize the third axis against the first two (Gram-Schmidt) so a
            // slightly skewed recorded matrix still yields a valid quaternion.
            float dot = c0x * c1x + c0y * c1y + c0z * c1z;
            c2x -= dot * c0x; c2y -= dot * c0y; c2z -= dot * c0z;
            float len = (float)Math.Sqrt(c2x * c2x + c2y * c2y + c2z * c2z);
            if (len > 1e-8f) { c2x /= len; c2y /= len; c2z /= len; }

            // Rotation matrix (column vectors) -> quaternion, Shepperd's method.
            float m00 = c0x, m10 = c1x, m20 = c2x;
            float m01 = c0y, m11 = c1y, m21 = c2y;
            float m02 = c0z, m12 = c1z, m22 = c2z;
            float trace = m00 + m11 + m22;

            float qx, qy, qz, qw;
            if (trace > 0f)
            {
                float s = (float)Math.Sqrt(trace + 1f) * 2f;
                qw = 0.25f * s;
                qx = (m21 - m12) / s;
                qy = (m02 - m20) / s;
                qz = (m10 - m01) / s;
            }
            else if (m00 > m11 && m00 > m22)
            {
                float s = (float)Math.Sqrt(1f + m00 - m11 - m22) * 2f;
                qw = (m21 - m12) / s;
                qx = 0.25f * s;
                qy = (m01 + m10) / s;
                qz = (m02 + m20) / s;
            }
            else if (m11 > m22)
            {
                float s = (float)Math.Sqrt(1f + m11 - m00 - m22) * 2f;
                qw = (m02 - m20) / s;
                qx = (m01 + m10) / s;
                qy = 0.25f * s;
                qz = (m12 + m21) / s;
            }
            else
            {
                float s = (float)Math.Sqrt(1f + m22 - m00 - m11) * 2f;
                qw = (m10 - m01) / s;
                qx = (m02 + m20) / s;
                qy = (m12 + m21) / s;
                qz = 0.25f * s;
            }

            node.GltfTranslation = new[] { tx, ty, tz };
            node.GltfRotation = new[] { qx, qy, qz, qw };
            node.GltfScale = new[] { sx, sy, sz };
        }

        /// <summary>
        /// Deep-copies a recorded clip (channels, times, translation/rotation samples)
        /// so the scene owns an independent copy and the recorder's originals are never
        /// aliased into the document.
        /// </summary>
        private static VisualAnimationClip CloneClip(VisualAnimationClip src)
        {
            VisualAnimationClip dst = new VisualAnimationClip();
            dst.Name = src.Name;
            dst.Duration = src.Duration;

            for (int i = 0; i < src.Channels.Count; i++)
            {
                VisualAnimationChannel s = src.Channels[i];
                if (s == null)
                    continue;

                VisualAnimationChannel d = new VisualAnimationChannel();
                d.NodeIndex = s.NodeIndex;
                d.SourceTransform = s.SourceTransform;
                for (int t = 0; t < s.Times.Count; t++)
                    d.Times.Add(s.Times[t]);
                if (s.Translation != null)
                    d.Translation = new List<float>(s.Translation);
                if (s.Rotation != null)
                    d.Rotation = new List<float>(s.Rotation);
                if (s.RestLocalTranslation != null)
                    d.RestLocalTranslation = (float[])s.RestLocalTranslation.Clone();
                if (s.RestLocalRotation != null)
                    d.RestLocalRotation = (float[])s.RestLocalRotation.Clone();

                dst.Channels.Add(d);
            }
            return dst;
        }

        /// <summary>
        /// The world position of the craft's center of mass, for UseCenterOfMassAsOrigin.
        /// Delegates to CenterOfMassResolver, which tries KSP's own Vessel/Craft CoM
        /// members by reflection (names vary across KSP versions) and falls back to a
        /// mass-weighted part average. An export must never fail over this: any failure
        /// returns the root part position instead.
        /// </summary>
        private static Vector3 FindCenterOfMassPosition(List<Part> parts)
        {
            Vector3 fallback = FindCraftRootPosition(parts);

            Vector3? com = CenterOfMassResolver.TryGetCenterOfMass(parts);
            if (com.HasValue && com.Value != Vector3.zero)
                return com.Value;

            return fallback;
        }

        /// <summary>
        /// The world position of the craft's root part: the one part with no Unity parent.
        /// Falls back to the first part's position if none is found (shouldn't happen, but
        /// an export must never fail over this).
        /// </summary>
        private static Vector3 FindCraftRootPosition(List<Part> parts)
        {
            Part root = FindCraftRootPart(parts);
            return root != null ? root.transform.position : Vector3.zero;
        }

        /// <summary>
        /// Measures the ASSEMBLED scene's extreme point in Unity world space: the
        /// lowest rendered Y, reported together with the scene's XZ center, so the
        /// ground option can verify Y=0 and the CoM option can verify the XZ
        /// centering against the FINAL node matrices (not the inputs that produced
        /// them). Skinned-mesh nodes carry identity world matrices with world-baked
        /// vertices, so their bounds come from the baked mesh itself.
        /// Returns false when the scene holds no measurable geometry.
        /// </summary>
        private static bool TryMeasureSceneLowestPoint(VisualScene scene, out Vector3 result)
        {
            result = Vector3.zero;
            if (scene == null)
                return false;

            bool found = false;
            float minY = float.MaxValue;
            Vector3 bmin = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 bmax = new Vector3(float.MinValue, float.MinValue, float.MinValue);

            for (int i = 0; i < scene.Roots.Count; i++)
                MeasureNodeDeep(scene.Roots[i], scene.Meshes, ref minY, ref bmin, ref bmax, ref found);

            if (!found)
                return false;

            Vector3 center = (bmin + bmax) * 0.5f;
            result = new Vector3(center.x, minY, center.z);
            return true;
        }

        private static void MeasureNodeDeep(VisualNode node, List<VisualMesh> meshes, ref float minY, ref Vector3 bmin, ref Vector3 bmax, ref bool found)
        {
            if (node == null)
                return;

            // Geometry of this node, in Unity world space. Static meshes live in
            // their node's local frame (world = H * nodeWorld * H); skinned bakes
            // are world-baked with an identity node world matrix, so the same
            // formula gives world directly for them too.
            if (node.MeshIndex >= 0 && meshes != null && node.MeshIndex < meshes.Count)
            {
                VisualMesh mesh = meshes[node.MeshIndex];
                // Skinned bakes are EXCLUDED from the measurement (see
                // VisualMesh.IsSkinnedBake): their bake space is a known weak spot
                // and a floated panel must not move the pivot or the floor Y. They
                // are still exported; only this measurement skips them.
                if (mesh != null && !mesh.IsSkinnedBake)
                {
                    Matrix4x4 world = node.WorldMatrix != null && node.WorldMatrix.Length == 16
                        ? UnityToGltfInverse * ToMatrix4x4(node.WorldMatrix) * UnityToGltf
                        : Matrix4x4.identity;

                    for (int p = 0; p < mesh.Primitives.Count; p++)
                    {
                        VisualPrimitive prim = mesh.Primitives[p];
                        if (prim == null || prim.Vertices == null || prim.Vertices.Count == 0)
                            continue;

                        for (int v = 0; v < prim.Vertices.Count; v++)
                        {
                            VisualVertex vtx = prim.Vertices[v];
                            // Vertex storage is glTF-space (Z negated): back to Unity.
                            Vector3 pos = world.MultiplyPoint3x4(new Vector3(vtx.X, vtx.Y, -vtx.Z));
                            if (pos.y < minY) minY = pos.y;
                            bmin = Vector3.Min(bmin, pos);
                            bmax = Vector3.Max(bmax, pos);
                            found = true;
                        }
                    }
                }
            }

            for (int c = 0; c < node.Children.Count; c++)
                MeasureNodeDeep(node.Children[c], meshes, ref minY, ref bmin, ref bmax, ref found);
        }

        /// <summary>
        /// A world position for the "place on ground" export origin: Y is the craft's
        /// lowest point (minimum Y across all renderer bounds), X/Z the CENTER of the
        /// craft's overall world bounds. Centering on the full footprint (instead of
        /// the average of the renderers that happen to touch the ground) keeps the
        /// pivot over the middle of the craft: an earlier version averaged the lowest
        /// renderers only, and on a craft parked with just two wheels touching (the
        /// others 0.18 m higher) the pivot landed on those two wheels -- the "pivot
        /// sits on the front wheel" symptom. Falls back to the root part position
        /// when no renderers are found.
        /// </summary>
        private static Vector3 FindLowestPointPosition(List<Part> parts)
        {
            bool found = false;
            float minY = float.MaxValue;
            Vector3 bmin = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 bmax = new Vector3(float.MinValue, float.MinValue, float.MinValue);

            for (int i = 0; i < parts.Count; i++)
            {
                Part p = parts[i];
                if (p == null)
                    continue;
                
                Renderer[] renderers = p.GetComponentsInChildren<Renderer>(true);
                for (int r = 0; r < renderers.Length; r++)
                {
                    Renderer ren = renderers[r];
                    if (ren == null)
                        continue;
                    
                    Bounds bounds = ren.bounds;
                    if (bounds.min.y < minY)
                        minY = bounds.min.y;
                    bmin = Vector3.Min(bmin, bounds.min);
                    bmax = Vector3.Max(bmax, bounds.max);
                    found = true;
                }
            }
            
            if (found)
            {
                Vector3 center = (bmin + bmax) * 0.5f;
                return new Vector3(center.x, minY, center.z);
            }
            
            return FindCraftRootPosition(parts);
        }

        /// <summary>
        /// The craft's root PART: the one with no Unity parent (the part the whole craft
        /// is built around). Falls back to the first part with a transform when none is
        /// parentless (a malformed craft); returns null only when there are no parts at
        /// all. Used as the reference for part-root placement (RelativeToCraftMatrix) and
        /// for the default export origin.
        /// </summary>
        private static Part FindCraftRootPart(List<Part> parts)
        {
            if (parts == null || parts.Count == 0)
                return null;

            for (int i = 0; i < parts.Count; i++)
            {
                Part p = parts[i];
                if (p != null && p.parent == null && p.transform != null)
                    return p;
            }

            for (int i = 0; i < parts.Count; i++)
            {
                if (parts[i] != null && parts[i].transform != null)
                    return parts[i];
            }

            return null;
        }

        /// <summary>
        /// Placement of a transform RELATIVE TO THE CRAFT ROOT, as a column-major glTF
        /// matrix: craftRootWorld.inverse * transformWorld, then the origin subtraction
        /// and the Unity->glTF conjugation. This is what every PART ROOT node carries
        /// (see BuildNodeTree): it makes each part's placement independent of whatever
        /// Unity parent KSP gave it (a world-root container, an excluded part) and lands
        /// the whole craft around the glTF origin no matter where it was parked.
        ///
        /// The origin subtraction happens in Unity WORLD space before the conjugation,
        /// exactly like the old per-part WorldMatrix did -- the difference is the
        /// reference: the craft root's world transform instead of the raw world origin.
        /// </summary>
        private static float[] RelativeToCraftMatrix(Transform t, Transform craftRoot)
        {
            Matrix4x4 relative;
            if (craftRoot != null)
                relative = craftRoot.localToWorldMatrix.inverse * t.localToWorldMatrix;
            else
                relative = t.localToWorldMatrix;

            // Conjugate into glTF space (H is its own inverse; see LocalMatrix).
            Matrix4x4 gltf = UnityToGltf * relative * UnityToGltfInverse;

            float[] result = new float[16];
            for (int col = 0; col < 4; col++)
                for (int row = 0; row < 4; row++)
                    result[col * 4 + row] = gltf[row, col];

            return result;
        }

        private static float[] IdentityMatrix()
        {
            return new float[]
            {
                1f, 0f, 0f, 0f,
                0f, 1f, 0f, 0f,
                0f, 0f, 1f, 0f,
                0f, 0f, 0f, 1f
            };
        }

        /// <summary>
        /// True for a column-major glTF matrix that is exactly the identity (or null).
        /// Used to recognize skinned-bake nodes (identity = already world-baked) and
        /// never-written default matrices.
        /// </summary>
        private static bool IsIdentity(float[] m)
        {
            if (m == null || m.Length != 16)
                return false;
            return m[0] == 1f && m[5] == 1f && m[10] == 1f && m[15] == 1f &&
                   m[1] == 0f && m[2] == 0f && m[3] == 0f &&
                   m[4] == 0f && m[6] == 0f && m[7] == 0f &&
                   m[8] == 0f && m[9] == 0f && m[11] == 0f &&
                   m[12] == 0f && m[13] == 0f && m[14] == 0f;
        }

        private static float[] LocalMatrix(Transform t)
        {
            // glTF node matrices are relative to the parent node. Unity's equivalent is
            // parent.localToWorldMatrix.inverse * this.localToWorldMatrix. For a root node
            // (no parent) the local-to-world matrix IS the world matrix.
            //
            // localToWorldMatrix is used rather than composing TRS by hand because it is
            // the single source of truth Unity itself renders from -- hand-composed TRS
            // drifts from it under shear or non-uniform scale, and KSP parts do use both.
            Matrix4x4 relative;
            if (t.parent != null)
                relative = t.parent.localToWorldMatrix.inverse * t.localToWorldMatrix;
            else
                relative = t.localToWorldMatrix;

            // Change-of-basis conjugation converts the transform into glTF space:
            // gltf = H * relative * H^-1, and H (a Z negation) is its own inverse.
            //
            // NOTE the ORDER of the conjugation: this was written H * relative * H before,
            // which mixes the axes the wrong way round and scatters every part to an
            // incorrect position in the exported scene. Conjugation maps the linear part
            // (rotation) correctly and turns the translation column into glTF axes; the
            // reflection cancels on both sides, leaving a proper right-handed transform.
            Matrix4x4 gltf = UnityToGltf * relative * UnityToGltfInverse;

            // Unity's Matrix4x4 is indexed m[row, col]; glTF stores node matrices
            // column-major (column 0 first). So flat index col*4+row takes m[row, col].
            float[] result = new float[16];
            for (int col = 0; col < 4; col++)
            {
                for (int row = 0; row < 4; row++)
                    result[col * 4 + row] = gltf[row, col];
            }

            return result;
        }

        private static Dictionary<Part, bool> BuildEngineVisibilityMap(List<EngineShroudOption> engineOptions)
        {
            Dictionary<Part, bool> map = new Dictionary<Part, bool>();
            if (engineOptions == null)
                return map;

            for (int i = 0; i < engineOptions.Count; i++)
            {
                EngineShroudOption option = engineOptions[i];
                if (option == null || option.Part == null)
                    continue;

                map[option.Part] = option.ShowShroud;
            }

            return map;
        }

        /// <summary>
        /// Node names must be unique within a glTF document for the Blender outliner to be
        /// usable. Unity transform names repeat constantly ("Mesh_001" under every part),
        /// so part-qualified names are built and de-duplicated with a counter. The used-name
        /// set is per-build (passed in), never static -- see Build().
        /// </summary>
        private static string MakeUniqueNodeName(Transform t, HashSet<string> usedNodeNames)
        {
            string baseName = SanitizeNodeName(t.name);
            if (string.IsNullOrEmpty(baseName))
                baseName = "Node";

            // Part-qualify: walk up to the part root and prefix with its name.
            string partName = null;
            Transform cursor = t;
            while (cursor != null)
            {
                if (cursor.GetComponent<Part>() != null)
                {
                    partName = SanitizeNodeName(cursor.name);
                    break;
                }
                cursor = cursor.parent;
            }

            if (!string.IsNullOrEmpty(partName) && partName != baseName)
                baseName = partName + "_" + baseName;

            string candidate = baseName;
            int suffix = 2;
            while (usedNodeNames.Contains(candidate))
            {
                candidate = baseName + "_" + suffix.ToString();
                suffix++;
            }

            usedNodeNames.Add(candidate);
            return candidate;
        }

        private static string SanitizeNodeName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return string.Empty;

            StringBuilder sb = new StringBuilder(name.Length);
            foreach (char c in name)
            {
                if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
                    sb.Append(c);
                else
                    sb.Append('_');
            }

            return sb.ToString();
        }
    }
}