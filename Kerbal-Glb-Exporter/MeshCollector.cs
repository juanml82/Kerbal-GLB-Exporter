using System;
using System.Collections.Generic;
using UnityEngine;

namespace Kerbal_Glb_Exporter
{
    /// <summary>
    /// Shared skip-detection logic for the GLB export.
    ///
    /// The visual (GLB) export must agree with the rest of the exporter about WHAT is in
    /// the scene, so all of that logic -- shrouds, variants, user-disabled renderers,
    /// exclusion rules -- lives here and is used by VisualSceneCollector. The
    /// print-oriented triangle-soup collection (BuildTriangleList and friends) was removed
    /// along with the STL/OBJ/3MF/STEP export; this file keeps only what the GLB path
    /// needs.
    /// </summary>
    internal static class MeshCollector
    {
        private const bool EXPORT_DISABLED_RENDERERS = false;

        // Internal (not private) so the GLB visual exporter can reuse the exact same skip
        // logic -- shrouds, variants, user-disabled renderers, exclusion rules -- instead of
        // forking it.
        internal static string GetSkipReason(
            Part part,
            Transform transform,
            Renderer renderer,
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
            HashSet<Transform> disabledRendererTransforms)
        {
            if (RendererIsUserDisabled(part, transform, renderer, disabledRendererKeys, disabledRenderers, disabledRendererTransforms))
                return "disabled in renderer diagnostics window";

            if (TransformIsInSkipSet(transform, inactiveVariantTransformsToSkip))
                return "inactive part variant transform";

            // Reflection-free backstop for the check above: this mesh was already hidden by KSP
            // (before this exporter touched anything) on a part that has a variants module. See
            // VariantSnapshotUtilities.
            if (TransformIsInSkipSet(transform, originallyHiddenVariantTransforms))
                return "originally hidden mesh on a part-variant part; kept hidden";

            // Enforce shroud skipping before normal renderer activity checks.
            if (hideEngineShroud && TransformIsInSkipSet(transform, shroudTransformsToSkip))
                return "marked shroud/fairing transform; shrouds disabled";

            // The name heuristic never needed a Renderer: AncestorNameHasShroudToken walks the
            // transform's own name and its ancestors. The Renderer only adds material names, so
            // it is used when present and simply not required.
            // Not applied to enclosure parts. Their geometry is governed entirely by the per-part
            // toggle, and running the name heuristic on top of that would strip a TICKED fairing's
            // own panels -- a fairing part is full of legitimately fairing-named meshes.
            if (hideEngineShroud && !isEnclosurePart && LooksLikeShroud(transform, renderer))
                return "name/material/path looks like shroud/fairing; shrouds disabled";

#if EXPORT_EXCLUSION_RULE_DEFINED
            // shroud-exclusions.txt applies only when shrouds/fairings are being hidden for that
            // part/engine -- it is a refinement to the shroud-matching heuristics above, not a
            // general-purpose always-exclude list. Keep this gated.
            if (hideEngineShroud && renderer != null && MatchesUserExclusion(part, renderer, exclusionRules))
                return "matched shroud-exclusions.txt; shrouds disabled";
#endif

            // Stock-style engine shrouds are only visible in KSP when another part is attached to
            // the bottom attach node. If the bottom node exists but is empty, skip likely shroud
            // renderers even when shrouds are enabled, because the in-game vessel would not show
            // them.
            if (bottomNodeHasNoAttachment && !isEnclosurePart && LooksLikeShroud(transform, renderer))
                return "bottom attach node is empty; KSP would hide this shroud/fairing";

            if (bottomNodeHasNoAttachment && TransformIsInSkipSet(transform, shroudTransformsToSkip))
                return "bottom attach node is empty; marked shroud/fairing transform";

            if (!EXPORT_DISABLED_RENDERERS)
            {
                if (renderer != null && (!renderer.enabled || !renderer.gameObject.activeInHierarchy))
                    return "disabled renderer or inactive hierarchy";

                // A mesh with no Renderer still lives on a GameObject that KSP may have switched
                // off.
                if (renderer == null && transform != null && !transform.gameObject.activeInHierarchy)
                    return "inactive hierarchy (mesh has no renderer)";
            }

            return null;
        }

        private static bool RendererIsUserDisabled(Part part, Transform transform, Renderer renderer, HashSet<string> disabledRendererKeys, HashSet<Renderer> disabledRenderers, HashSet<Transform> disabledRendererTransforms)
        {
            if (renderer != null && disabledRenderers != null && disabledRenderers.Contains(renderer))
                return true;

            // Transform-based matching works whether or not there's a Renderer -- this is what lets
            // collider-only meshes (no MeshRenderer at all) be individually disabled from the
            // Renderer Diagnostics window, the same way normal renderers can be.
            if (disabledRendererTransforms != null)
            {
                Transform t = transform;
                while (t != null)
                {
                    if (disabledRendererTransforms.Contains(t))
                        return true;
                    t = t.parent;
                }
            }

            // Everything below is key-string matching built from Renderer-specific data.
            if (renderer == null)
                return false;

            if (disabledRendererKeys == null || disabledRendererKeys.Count == 0)
                return false;

            string key = RendererDiagnosticsUtilities.BuildRendererObjectKey(renderer);
            if (!string.IsNullOrEmpty(key) && disabledRendererKeys.Contains(key))
                return true;

            key = RendererDiagnosticsUtilities.BuildRendererTransformObjectKey(renderer);
            if (!string.IsNullOrEmpty(key) && disabledRendererKeys.Contains(key))
                return true;

            key = RendererDiagnosticsUtilities.BuildRendererKey(part, renderer);
            if (!string.IsNullOrEmpty(key) && disabledRendererKeys.Contains(key))
                return true;

            key = RendererDiagnosticsUtilities.BuildRendererPathKey(part, renderer);
            if (!string.IsNullOrEmpty(key) && disabledRendererKeys.Contains(key))
                return true;

            key = RendererDiagnosticsUtilities.BuildRendererNameKey(part, renderer);
            if (!string.IsNullOrEmpty(key) && disabledRendererKeys.Contains(key))
                return true;

            key = RendererDiagnosticsUtilities.BuildRendererMeshKey(part, renderer);
            return !string.IsNullOrEmpty(key) && disabledRendererKeys.Contains(key);
        }

#if EXPORT_EXCLUSION_RULE_DEFINED
        private static bool MatchesUserExclusion(Part part, Renderer renderer, List<ExportExclusionRule> rules)
        {
            if (renderer == null || rules == null || rules.Count == 0)
                return false;

            string partName = GetPartName(part);
            string haystack = BuildRendererSearchText(renderer);

            for (int i = 0; i < rules.Count; i++)
            {
                ExportExclusionRule rule = rules[i];
                if (rule == null || string.IsNullOrEmpty(rule.Token))
                    continue;

                if (!rule.MatchesPart(partName))
                    continue;

                if (haystack.Contains(rule.Token))
                    return true;
            }

            return false;
        }
#endif

        private static string BuildRendererSearchText(Renderer renderer)
        {
            string text = string.Empty;

            if (renderer == null)
                return text;

            text += " " + renderer.name;
            if (renderer.gameObject != null)
                text += " " + renderer.gameObject.name;

            text += " " + GetTransformPath(renderer.transform);

            Material[] mats = renderer.sharedMaterials;
            if (mats != null)
            {
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] != null)
                        text += " " + mats[i].name;
                }
            }

            return text.ToLowerInvariant();
        }

        internal static Vector3 GetRootPartPosition(List<Part> parts)
        {
            if (parts == null || parts.Count == 0)
                return Vector3.zero;

            for (int i = 0; i < parts.Count; i++)
            {
                Part p = parts[i];
                if (p != null && p.parent == null && p.transform != null)
                    return p.transform.position;
            }

            for (int i = 0; i < parts.Count; i++)
            {
                if (parts[i] != null && parts[i].transform != null)
                    return parts[i].transform.position;
            }

            return Vector3.zero;
        }

        internal static string GetPartName(Part part)
        {
            if (part == null)
                return string.Empty;
            if (!string.IsNullOrEmpty(part.partName))
                return part.partName;
            return part.name ?? string.Empty;
        }

        internal static string GetTransformPath(Transform transform)
        {
            if (transform == null)
                return string.Empty;

            string path = transform.name;
            Transform t = transform.parent;
            while (t != null)
            {
                path = t.name + "/" + path;
                t = t.parent;
            }
            return path;
        }

        /// <summary>
        /// Matches by walking UP the parents, so that marking a shroud object also covers the
        /// meshes beneath it. Bounded at the part root: without the bound, a single stray entry
        /// belonging to a part higher in the stack silently claims every mesh of everything
        /// below it.
        /// </summary>
        private static bool TransformIsInSkipSet(Transform transform, HashSet<Transform> skipSet)
        {
            if (transform == null || skipSet == null || skipSet.Count == 0)
                return false;

            Transform t = transform;
            while (t != null)
            {
                if (skipSet.Contains(t))
                    return true;

                // Stop after testing the part's own root: anything above it belongs to a
                // different part and must not be able to claim this mesh.
                if (t.GetComponent<Part>() != null)
                    return false;

                t = t.parent;
            }

            return false;
        }

        /// <summary>
        /// Shroud name heuristic that works with or without a Renderer.
        /// </summary>
        private static bool LooksLikeShroud(Transform transform, Renderer renderer)
        {
            if (renderer != null && RendererLooksLikeShroud(renderer))
                return true;

            return AncestorNameHasShroudToken(transform);
        }

        /// <summary>
        /// Walk from a mesh transform up towards its part root, testing names for shroud tokens,
        /// and STOP at the first transform carrying a Part component. KSP parents child parts
        /// underneath their parent part's transform, so an unbounded walk would start reading the
        /// names of parts ABOVE the one that owns the mesh (stock fairings are literally named
        /// 'fairingSize1/2/3'), which once made every part below a fairing look like a shroud.
        /// </summary>
        private static bool AncestorNameHasShroudToken(Transform transform)
        {
            Transform t = transform;
            while (t != null)
            {
                if (t.GetComponent<Part>() != null)
                    return false;

                if (NameHasShroudToken(t.name))
                    return true;

                t = t.parent;
            }

            return false;
        }

        private static bool RendererLooksLikeShroud(Renderer renderer)
        {
            if (renderer == null)
                return false;

            if (NameHasShroudToken(renderer.name))
                return true;

            if (renderer.gameObject != null && NameHasShroudToken(renderer.gameObject.name))
                return true;

            // Bounded at the part root -- see AncestorNameHasShroudToken.
            if (AncestorNameHasShroudToken(renderer.transform))
                return true;

            Material[] mats = renderer.sharedMaterials;
            if (mats != null)
            {
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] != null && NameHasShroudToken(mats[i].name))
                        return true;
                }
            }

            return false;
        }

        private static bool NameHasShroudToken(string name)
        {
            return ShroudNameTokens.NameHasShroudToken(name);
        }
    }
}