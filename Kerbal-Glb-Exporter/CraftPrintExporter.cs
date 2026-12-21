using System;
using System.Collections;
using System.IO;
using System.Collections.Generic;
using UnityEngine;

using static Kerbal_Glb_Exporter.KerbalGlbExporter_ToolbarRegistration;

namespace Kerbal_Glb_Exporter
{
    /// <summary>
    /// The GLB export pipeline. This fork is a COMPANION to the Kerbal-3D-Exporter
    /// original: it produces exactly one file, a .glb visual model (hierarchy, UVs,
    /// materials, embedded textures, lights) for Blender and other 3D modelling apps.
    /// Print-oriented formats were removed; anyone who wants print files uses the
    /// original mod. The GLB is written in meters at 1:1 scale, Y-up like the game.
    /// </summary>
    internal static class CraftPrintExporter
    {
        private const int TOTAL_PROGRESS_STEPS = 8;

        public static IEnumerator ExportCurrentCraft(
            bool glbExportLights,
            bool glbExportNearbyLights,
            float glbEmissiveBoost,
            bool glbExportTransparentMaterials,
            // Where Y=0 lands (CoM or lowest point). The pivot is always the CoM.
            bool placeLowestPointAtY0,
            List<VisualAnimationClip> recordedAnimations,
            bool showShrouds,
            bool excludeLaunchClamps,
            List<EngineShroudOption> engineShroudOptions,
            HashSet<string> disabledRendererKeys,
            HashSet<Renderer> disabledRenderers,
            HashSet<Transform> disabledRendererTransforms,
            string outputDir,
            bool openViewerAfterExport,
            bool openFolderAfterExport,
            Action<string> status,
            Action<float> progress,
            Func<bool> cancelRequested,
            Action complete)
        {
            ExportContext ctx = new ExportContext();
            ctx.GlbExportLights = glbExportLights;
            ctx.GlbExportNearbyLights = glbExportNearbyLights;
            ctx.GlbEmissiveBoost = glbEmissiveBoost;
            ctx.GlbExportTransparentMaterials = glbExportTransparentMaterials;
            ctx.PlaceLowestPointAtY0 = placeLowestPointAtY0;
            ctx.RecordedAnimations = recordedAnimations ?? new List<VisualAnimationClip>();
            ctx.ShowShrouds = showShrouds;
            ctx.ExcludeLaunchClamps = excludeLaunchClamps;
            ctx.EngineShroudOptions = engineShroudOptions ?? new List<EngineShroudOption>();
            ctx.DisabledRendererKeys = disabledRendererKeys ?? new HashSet<string>();
            ctx.DisabledRenderers = disabledRenderers ?? new HashSet<Renderer>();
            ctx.DisabledRendererTransforms = disabledRendererTransforms ?? new HashSet<Transform>();
            ctx.OutputDir = outputDir;
            ctx.OpenViewerAfterExport = openViewerAfterExport;
            ctx.OpenFolderAfterExport = openFolderAfterExport;
            ctx.Status = status;
            ctx.Progress = progress;
            ctx.CancelRequested = cancelRequested;
            ctx.Complete = complete;
            ctx.Stage = ExportStage.Validate;

            SetProgress(ctx, 0);

            while (ctx.Stage != ExportStage.Finished &&
                   ctx.Stage != ExportStage.Failed &&
                   ctx.Stage != ExportStage.Cancelled)
            {
                if (IsCancelRequested(ctx))
                {
                    Status(ctx, "Cancel requested. Restoring engine shroud/fairing visibility.");
                    SafeRestoreShrouds(ctx);
                    ctx.Stage = ExportStage.Cancelled;
                    break;
                }

                try
                {
                    RunStage(ctx);
                }
                catch (Exception ex)
                {
                    Log.Error("Export failed during stage " + ctx.Stage + ": " + ex);

                    Status(ctx, "Failed during stage: " + ctx.Stage + " -- " + ex.Message);

                    // Also write the full error next to where the model would have gone, so it
                    // can be read without digging through the multi-MB KSP.log.
                    try
                    {
                        string errorFile = (string.IsNullOrEmpty(ctx.OutputDir)
                            ? Utils.GetDefaultOutputDirectory
                            : ctx.OutputDir) + Path.DirectorySeparatorChar +
                            "LAST_EXPORT_ERROR.txt";
                        Directory.CreateDirectory(Path.GetDirectoryName(errorFile));
                        File.WriteAllText(errorFile,
                            "Export failed during stage: " + ctx.Stage + "\n" +
                            "Time: " + DateTime.Now + "\n\n" + ex.ToString());
                        Status(ctx, "Full error written to: " + errorFile);
                    }
                    catch
                    {
                        // If even the error file fails, the KSP.log entry above still stands.
                    }

                    ScreenMessages.PostScreenMessage("Export failed -- see status and LAST_EXPORT_ERROR.txt", 6f, ScreenMessageStyle.UPPER_CENTER);

                    SafeRestoreShrouds(ctx);
                    ctx.Stage = ExportStage.Failed;
                }

                yield return null;
            }

            if (ctx.Stage == ExportStage.Finished)
            {
                SetProgress(ctx, TOTAL_PROGRESS_STEPS);
                Status(ctx, "Export successful.");
                ScreenMessages.PostScreenMessage("Craft export complete", 5f, ScreenMessageStyle.UPPER_CENTER);
            }
            else if (ctx.Stage == ExportStage.Cancelled)
            {
                Status(ctx, "Export cancelled.");
                ScreenMessages.PostScreenMessage("Craft export cancelled", 5f, ScreenMessageStyle.UPPER_CENTER);
            }

            if (ctx.Complete != null)
                ctx.Complete();
        }

        private static void RunStage(ExportContext ctx)
        {
            switch (ctx.Stage)
            {
                case ExportStage.Validate:
                    StageValidate(ctx);
                    break;
                case ExportStage.PrepareOutput:
                    StagePrepareOutput(ctx);
                    break;
                case ExportStage.RecordAnimations:
                    // Recording happens in the export WINDOW (it owns the UI for starting/
                    // stopping the session); by the time this stage runs the clips are
                    // already in ctx.RecordedAnimations. The stage exists so the progress
                    // bar accounts for the step and so a future automatic recorder can
                    // hook in here without touching the pipeline again.
                    //
                    // Logged with the same prefix as the recorder lines so a whole
                    // record->export session can be traced in one KSP.log findstr.
                    if (Log != null)
                        Log.Info("[KerbalGlbExporter] Export stage RecordAnimations: " +
                            ctx.RecordedAnimations.Count + " clip(s) carried into the export.");

                    if (ctx.RecordedAnimations.Count > 0)
                        Status(ctx, "Using " + ctx.RecordedAnimations.Count + " recorded animation clip(s).");
                    else
                        Status(ctx, "No animation clips recorded; exporting a static model. " +
                            "(Use Record Animations, trigger a part action in game, THEN export.)");
                    ctx.Stage = ExportStage.RefreshEngineList;
                    SetProgress(ctx, 3);
                    break;
                case ExportStage.RefreshEngineList:
                    StageRefreshEngineList(ctx);
                    break;
                case ExportStage.SetShroudVisibility:
                    StageSetShroudVisibility(ctx);
                    break;
                case ExportStage.WritePartDiagnostics:
                    StageWritePartDiagnostics(ctx);
                    break;
                case ExportStage.CollectVisualScene:
                    StageCollectVisualScene(ctx);
                    break;
                case ExportStage.WriteGlb:
                    StageWriteGlb(ctx);
                    break;
                case ExportStage.RestoreShroudVisibility:
                    StageRestoreShroudVisibility(ctx);
                    break;
                case ExportStage.OpenViewer:
                    StageOpenViewer(ctx);
                    break;
            }
        }

        private static void StageValidate(ExportContext ctx)
        {
            SetProgress(ctx, 0);
            Status(ctx, HighLogic.LoadedSceneIsFlight ? "Validating active flight vessel." : "Validating editor craft.");

            string sourceName;
            string sceneDescription;
            if (!ScenePartUtilities.TryGetCurrentParts(out ctx.Parts, out sourceName, out sceneDescription))
                throw new InvalidOperationException("No editor craft or active flight vessel loaded.");

            ctx.CraftName = SanitizeFileName(sourceName);
            if (string.IsNullOrEmpty(ctx.CraftName))
                ctx.CraftName = HighLogic.LoadedSceneIsFlight ? "ActiveVessel" : "UnnamedCraft";

            ctx.SceneDescription = sceneDescription;

            Status(ctx, sceneDescription + " validated. Parts: " + ctx.Parts.Count);

            // Must happen here, before any shroud/visibility mutation runs anywhere in the
            // pipeline, so the snapshot reflects KSP's own already-applied variant state.
            HashSet<Part> variantParts = VariantSnapshotUtilities.BuildPartsWithVariantModules(ctx.Parts);
            ctx.OriginallyHiddenVariantTransforms = VariantSnapshotUtilities.SnapshotOriginallyHiddenTransforms(
                ctx.Parts, variantParts, ctx.Status);

            ctx.Stage = ExportStage.PrepareOutput;
            SetProgress(ctx, 1);
        }

        private static void StagePrepareOutput(ExportContext ctx)
        {
            Status(ctx, "Preparing output folder.");

            if (string.IsNullOrEmpty(ctx.OutputDir))
                ctx.OutputDir = Utils.GetDefaultOutputDirectory;

            Directory.CreateDirectory(ctx.OutputDir);

            // File naming: craft name + a three-digit counter, e.g. SaturnV-000.glb.
            // The first export of a craft is -000; each further export increments, so
            // repeated exports of the same craft never overwrite each other. In Flight
            // the craft name is "current", so flight exports become current-000, etc.
            string flightSuffix = HighLogic.LoadedSceneIsFlight ? "_flight_current" : "";
            string baseName = ctx.CraftName + flightSuffix;
            string outputDir = ctx.OutputDir;

            string glbFile = null;
            for (int n = 0; n < 1000; n++)
            {
                string candidate = Path.Combine(outputDir,
                    baseName + "-" + n.ToString("D3") + ".glb");
                if (!File.Exists(candidate))
                {
                    glbFile = candidate;
                    break;
                }
            }

            if (glbFile == null)
                throw new InvalidOperationException(
                    "Could not find a free file name for " + baseName +
                    " (all -000..-999 taken). Clean up the output folder.");

            ctx.GlbFile = glbFile;

            Status(ctx, "Output folder ready: " + outputDir);

            ctx.PartDiagnosticFile = Path.Combine(outputDir, baseName + "_part_diagnostics.txt");

            ctx.Stage = ExportStage.RecordAnimations;
            SetProgress(ctx, 2);
        }

        private static void StageRefreshEngineList(ExportContext ctx)
        {
            Status(ctx, "Scanning engines, fairings and enclosing parts.");

            // Detect parts that geometrically enclose other parts BEFORE building the option
            // list, so fairings, structural tubes and engine plates can appear in it.
            ctx.EnclosureDiagnostics = new List<string>();
            ctx.EnclosingParts = EnclosureUtilities.FindEnclosingParts(ctx.Parts, ctx.EnclosureDiagnostics);

            // Three destinations on purpose. The window pane scrolls and is destroyed with the
            // window, so it is the WORST place for the one thing you would want to re-read after
            // a bad export. KSP.log survives the session and can be attached to a bug report; the
            // part diagnostics file lands next to the exported model.
            for (int i = 0; i < ctx.EnclosureDiagnostics.Count; i++)
                Log.Info("[KerbalGlbExporter] " + ctx.EnclosureDiagnostics[i]);

            if (ctx.EnclosingParts.Count > 0)
            {
                const int MAX_STATUS_LINES = 5;

                int shown = Math.Min(ctx.EnclosureDiagnostics.Count, MAX_STATUS_LINES);
                for (int i = 0; i < shown; i++)
                    Status(ctx, ctx.EnclosureDiagnostics[i]);

                if (ctx.EnclosureDiagnostics.Count > shown)
                {
                    Status(ctx, "... and " + (ctx.EnclosureDiagnostics.Count - shown) +
                        " more. Full list in the part diagnostics file and KSP.log.");
                }

                Status(ctx, "Parts enclosing other parts: " + ctx.EnclosingParts.Count +
                    ". Untick one in the shroud list to keep it in the export.");
            }

            // Always reconcile against the parts actually on the craft right now, rather than
            // trusting whatever list the window last built.
            ctx.EngineShroudOptions = EngineUtilities.ReconcileEngineOptions(
                ctx.Parts,
                ctx.EngineShroudOptions,
                ctx.ShowShrouds,
                ctx.EnclosingParts);

            Status(ctx, "Engines found: " + ctx.EngineShroudOptions.Count);

            ctx.Stage = ExportStage.SetShroudVisibility;
            SetProgress(ctx, 3);
        }

        private static void StageSetShroudVisibility(ExportContext ctx)
        {
            Status(ctx, ctx.ShowShrouds ? "Showing engine shrouds/fairings." : "Hiding engine shrouds/fairings.");
            ShroudUtilities.SetShroudVisibility(
                ctx.Parts,
                ctx.ShowShrouds,
                ctx.EngineShroudOptions,
                ctx.SavedShroudStates,
                ctx.ShroudTransformsToSkip,
                new HashSet<Part>(ctx.EnclosingParts.Keys));
            Status(ctx, "Shroud/fairing states changed: " + ctx.SavedShroudStates.Count);
            Status(ctx, "Shroud transforms marked for skipping: " + ctx.ShroudTransformsToSkip.Count);

            // Non-selected variant meshes must never appear in the export.
            ctx.InactiveVariantTransformsToSkip = ActiveVariantUtilities.BuildInactiveVariantTransformSet(ctx.Parts, ctx.Status);

            ctx.Stage = ExportStage.WritePartDiagnostics;
            SetProgress(ctx, 4);
        }

        private static void StageWritePartDiagnostics(ExportContext ctx)
        {
            Status(ctx, "Writing part diagnostics.");
            PartDiagnosticsWriter.Write(ctx.PartDiagnosticFile, ctx.Parts, ctx.SceneDescription, ctx.EnclosureDiagnostics);
            Status(ctx, "Part diagnostics written: " + ctx.PartDiagnosticFile);
            ctx.Stage = ExportStage.CollectVisualScene;
            SetProgress(ctx, 5);
        }

        // -----------------------------------------------------------------
        // GLB visual export stages
        //
        // The visual scene is collected straight from the live Unity scene graph
        // (nodes, materials, textures, lights), using the same skip logic as the
        // rest of the exporter (MeshCollector.GetSkipReason) so the export always
        // agrees with the rest of the mod on what is in the craft.
        // -----------------------------------------------------------------

        private static void StageCollectVisualScene(ExportContext ctx)
        {
            Status(ctx, "Collecting visual scene (nodes, materials, textures, lights).");

            VisualExportOptions options = new VisualExportOptions();
            options.ExportLights = ctx.GlbExportLights;
            options.ExportNearbyLights = ctx.GlbExportNearbyLights;
            options.EmissiveBoost = ctx.GlbEmissiveBoost;
            options.ExportTransparentMaterials = ctx.GlbExportTransparentMaterials;
            options.UseLowestPointAsOrigin = ctx.PlaceLowestPointAtY0;

            // Enclosing parts whose toggle is off are removed whole.
            HashSet<Part> hiddenEnclosures = BuildHiddenEnclosureSet(ctx);

            ctx.VisualScene = VisualSceneCollector.Build(
                ctx.Parts,
                options,
                ctx.ShowShrouds,
                ctx.ExcludeLaunchClamps,
                ctx.EngineShroudOptions,
                ctx.ShroudTransformsToSkip,
                ctx.InactiveVariantTransformsToSkip,
                ctx.OriginallyHiddenVariantTransforms,
#if EXPORT_EXCLUSION_RULE_DEFINED
                ctx.ExclusionRules,
#endif
                ctx.DisabledRendererKeys,
                ctx.DisabledRenderers,
                ctx.DisabledRendererTransforms,
                hiddenEnclosures,
                ctx.CraftName,
                ctx.Status,
                ctx.RecordedAnimations);

            ctx.Stage = ExportStage.WriteGlb;
            SetProgress(ctx, 6);
        }

        private static void StageWriteGlb(ExportContext ctx)
        {
            Status(ctx, "Writing GLB.");

            if (ctx.VisualScene == null)
                throw new InvalidOperationException("Visual scene was not collected before GLB write.");

            GlbWriter.Write(ctx.GlbFile, ctx.VisualScene);
            Status(ctx, "GLB written: " + ctx.GlbFile);

            // Short companion note for 3D modelling apps, next to the model.
            string instructionsFile = Path.ChangeExtension(ctx.GlbFile, "_instructions.txt");
            InstructionWriter.Write(instructionsFile, ctx.GlbFile);
            Status(ctx, "Instructions written.");

            ctx.Stage = ExportStage.RestoreShroudVisibility;
            SetProgress(ctx, 7);
        }

        private static void StageRestoreShroudVisibility(ExportContext ctx)
        {
            Status(ctx, "Restoring engine shroud/fairing visibility.");
            ShroudUtilities.RestoreShroudVisibility(ctx.SavedShroudStates);
            Status(ctx, "Engine shroud/fairing visibility restored.");
            ctx.Stage = ExportStage.OpenViewer;
            SetProgress(ctx, 7);
        }

        private static void StageOpenViewer(ExportContext ctx)
        {
            // Two independent post-export actions, both optional and both safe to skip:
            // open the model with the OS default .glb app, and/or reveal it in the
            // output folder. The old "configured 3D app executable" flow was removed:
            // Windows file associations already pick the right app (including Store
            // apps), and configuring a path could never address those anyway.
            if (string.IsNullOrEmpty(ctx.GlbFile) || !File.Exists(ctx.GlbFile))
            {
                if (ctx.OpenViewerAfterExport || ctx.OpenFolderAfterExport)
                    Status(ctx, "Post-export actions skipped: the exported model file was not found.");
                ctx.Stage = ExportStage.Finished;
                SetProgress(ctx, TOTAL_PROGRESS_STEPS);
                return;
            }

            if (ctx.OpenViewerAfterExport)
            {
                Log.Info("StageOpenViewer: Opening model with the default app: " + ctx.GlbFile);
                ViewerLauncher.OpenWithDefaultApp(ctx.GlbFile, ctx.Status);
            }

            if (ctx.OpenFolderAfterExport)
            {
                Log.Info("StageOpenViewer: Opening output folder: " + ctx.GlbFile);
                ViewerLauncher.OpenFolder(ctx.GlbFile, ctx.Status);
            }

            ctx.Stage = ExportStage.Finished;
            SetProgress(ctx, TOTAL_PROGRESS_STEPS);
        }

        /// <summary>
        /// Enclosing parts whose toggle is OFF, i.e. the ones whose geometry must not be
        /// exported. An enclosing part the user left ticked stays in the export as normal.
        /// </summary>
        private static HashSet<Part> BuildHiddenEnclosureSet(ExportContext ctx)
        {
            HashSet<Part> hidden = new HashSet<Part>();

            if (ctx.EngineShroudOptions == null)
                return hidden;

            for (int i = 0; i < ctx.EngineShroudOptions.Count; i++)
            {
                EngineShroudOption option = ctx.EngineShroudOptions[i];
                if (option == null || option.Part == null || !option.IsEnclosure)
                    continue;

                if (!(ctx.ShowShrouds && option.ShowShroud))
                    hidden.Add(option.Part);
            }

            return hidden;
        }

        private static void SafeRestoreShrouds(ExportContext ctx)
        {
            try
            {
                ShroudUtilities.RestoreShroudVisibility(ctx.SavedShroudStates);
            }
            catch (Exception restoreEx)
            {
                Log.Error("Failed restoring shrouds: " + restoreEx);
            }
        }

        private static bool IsCancelRequested(ExportContext ctx)
        {
            return ctx.CancelRequested != null && ctx.CancelRequested();
        }

        private static void Status(ExportContext ctx, string msg)
        {
            if (ctx.Status != null)
                ctx.Status(msg);
        }

        private static void SetProgress(ExportContext ctx, int completedSteps)
        {
            if (ctx.Progress != null)
            {
                ctx.Progress(Mathf.Clamp01((float)completedSteps / (float)TOTAL_PROGRESS_STEPS));
            }
        }

        private static string SanitizeFileName(string s)
        {
            if (string.IsNullOrEmpty(s))
                return "UnnamedCraft";

            foreach (char c in Path.GetInvalidFileNameChars())
                s = s.Replace(c, '_');

            return s.Replace(" ", "_");
        }
    }
}