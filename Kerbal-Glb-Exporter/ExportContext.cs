using System;
using System.Collections.Generic;
using UnityEngine;

namespace Kerbal_Glb_Exporter
{
    internal sealed class ExportContext
    {
        // Visual (GLB) export: full scene graph with materials, textures and lights, for
        // use in Blender and other 3D modelling apps. See VisualSceneCollector.
        public bool GlbExportLights = true;
        public bool GlbExportNearbyLights;
        public float GlbEmissiveBoost = 2f;

        /// <summary>
        /// Export glass/transparent materials (cockpit windows, KSP/Alpha/Cutoff
        /// cutouts, TU transparent variants) as alphaMode BLEND instead of forcing
        /// them opaque. See VisualExportOptions.ExportTransparentMaterials.
        /// </summary>
        public bool GlbExportTransparentMaterials;

        /// <summary>
        /// Where Y=0 lands in the exported file. The pivot is ALWAYS the craft's
        /// center of mass (the hub carries it); this flag only chooses whether the
        /// LOWEST point sits at Y=0 ("on the floor") or the CoM does (the craft is
        /// perfectly centered on the origin). See VisualSceneCollector's
        /// FINAL-GEOMETRY PASS.
        /// </summary>
        public bool PlaceLowestPointAtY0;

        /// <summary>
        /// Recorded animation clips, filled by the RecordAnimations stage (which runs
        /// the in-game motion recorder) and bound to scene nodes during collection.
        /// Empty when the user did not record anything.
        /// </summary>
        public List<VisualAnimationClip> RecordedAnimations = new List<VisualAnimationClip>();

        public bool ShowShrouds;
        public bool ExcludeLaunchClamps;

        // Post-export actions. The old configured-executable flow (ViewerExePath /
        // StartMenuSearch) was removed: the model is opened with the OS default .glb
        // app, and/or the output folder is revealed in Explorer.
        public bool OpenViewerAfterExport;
        public bool OpenFolderAfterExport;
        public List<EngineShroudOption> EngineShroudOptions = new List<EngineShroudOption>();
        public HashSet<string> DisabledRendererKeys = new HashSet<string>();
        public HashSet<Renderer> DisabledRenderers = new HashSet<Renderer>();
        public HashSet<Transform> DisabledRendererTransforms = new HashSet<Transform>();

        public string OutputDir;
        public string CraftName;
        public string GlbFile;

        // The collected visual scene, populated by the CollectVisualScene stage and
        // consumed by the WriteGlb stage.
        public VisualScene VisualScene;

        public List<Part> Parts;
        public string SceneDescription;
        public List<ShroudState> SavedShroudStates = new List<ShroudState>();

        // Transforms that should never be exported when their engine shroud option is disabled.
        public HashSet<Transform> ShroudTransformsToSkip = new HashSet<Transform>();

        // Parts that geometrically enclose other parts (fairings, structural tubes, engine
        // plates, service bays). Populated by EnclosureUtilities before the shroud stage.
        public Dictionary<Part, int> EnclosingParts = new Dictionary<Part, int>();

        // Human-readable "A encloses B" lines, written to the part diagnostics FILE and the
        // KSP log, not just the window's status pane.
        public List<string> EnclosureDiagnostics = new List<string>();

        // Transforms belonging to inactive/non-selected ModulePartVariants variants.
        public HashSet<Transform> InactiveVariantTransformsToSkip = new HashSet<Transform>();

        // Meshes on a part with a ModulePartVariants module that were ALREADY inactive
        // before this exporter touched anything. See VariantSnapshotUtilities.
        public HashSet<Transform> OriginallyHiddenVariantTransforms = new HashSet<Transform>();

        // Optional user-maintained exclusion rules.
#if EXPORT_EXCLUSION_RULE_DEFINED
        public List<ExportExclusionRule> ExclusionRules = new List<ExportExclusionRule>();
#endif
        public string PartDiagnosticFile;

        public ExportStage Stage;
        public Action<string> Status;
        public Action<float> Progress;
        public Func<bool> CancelRequested;
        public Action Complete;
    }
}