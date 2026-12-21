using ClickThroughFix;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

using static Kerbal_Glb_Exporter.KerbalGlbExporter_ToolbarRegistration;

namespace Kerbal_Glb_Exporter
{
    /// <summary>
    /// The export window. This fork exports GLB only -- a visual model (hierarchy, UVs,
    /// materials, embedded textures, lights) for Blender and other 3D modelling apps.
    /// The print-oriented options (STL/OBJ/3MF/STEP, scale, orientation, smoothing) were
    /// removed; the Kerbal-3D-Exporter original remains the mod for 3D printing.
    /// </summary>
    public class CraftPrintExporterWindow : MonoBehaviour
    {
        // The window is user-resizable (drag the grip in the bottom-right corner). The
        // constants are the DEFAULT size and the minimum; the output-folder path moved
        // into a popup (see DrawFolderPopup), so the default no longer has to be wide
        // enough to fit a full filesystem path inline.
        // 640 fits everything WITHOUT a horizontal scrollbar: the two option columns
        // (~290 + ~280) plus window padding, and even the long single-line labels
        // ("Place model on ground...", "Open with the default 3D app...") stay inside
        // the frame thanks to the scroll view's min width. The user can still resize
        // wider via the corner grip.
        private const int WINDOW_WIDTH = 640;

        // Fixed width of the two-column options block (left column + gap + right
        // column). The scroll view uses this to lay the columns out at a constant
        // width regardless of the window size -- the column split therefore always
        // sits in the middle of the window instead of sliding around with the width.
        private const float OptionsColumnLeftWidth = 290f;
        private const float OptionsColumnRightWidth = 280f;
        private const float OptionsColumnGap = 12f;
        private const float OptionsSectionWidth = OptionsColumnLeftWidth + OptionsColumnGap + OptionsColumnRightWidth;
        private const int WINDOW_HEIGHT = 620;
        private const int WINDOW_MIN_WIDTH = 460;
        private const int WINDOW_MIN_HEIGHT = 320;
        private const float RESIZE_GRIP = 18f;

        private Rect windowRect = new Rect(300, 80, WINDOW_WIDTH, WINDOW_HEIGHT);
        private bool resizing;

        // Output-folder editor popup. The path is long, so editing it inline stretched
        // the main window horizontally for a single field; it now lives in its own small
        // window opened by the "Folder..." button (see DrawFolderPopup).
        private bool showFolderPopup;
        private string folderPopupText = string.Empty;
        private Rect folderPopupRect = new Rect(0, 0, 460, 150);
        private bool showWindow;
        private bool exporting;
        private bool cancelRequested;

        private bool glbExportLights = true;
        private bool glbExportNearbyLights;
        private bool glbExportTransparentMaterials;
        private float glbEmissiveBoost = 2f;
        // Where Y=0 lands in the exported file. The pivot is ALWAYS the craft's
        // center of mass (user decision 2026-12-20); this only chooses the vertical
        // placement of the geometry. Cycled by one button instead of two toggles --
        // the old pair could express three states with two booleans and read as if
        // they were independent.
        private enum GroundMode { ComAtOrigin, OnFloor }
        private GroundMode groundMode = GroundMode.ComAtOrigin;
        private bool showShrouds = true;
        private bool excludeLaunchClamps = true;

        // Animation recording state. The recorder watches every transform of the craft
        // while the user triggers part actions in game; the captured clips ride along
        // with the next export. See VisualAnimationRecorder.
        private VisualAnimationRecorder animationRecorder;
        private List<VisualAnimationClip> recordedAnimations = new List<VisualAnimationClip>();
        private bool openViewerAfterExport = true;
        private bool openFolderAfterExport;
        private float exportProgress;

        private Vector2 statusScroll;
        private Vector2 contentScroll;
        private Vector2 engineScroll;
        private Vector2 rendererScroll;
        private readonly List<string> statusLines = new List<string>();
        private List<EngineShroudOption> engineOptions = new List<EngineShroudOption>();
        private List<RendererDiagnosticEntry> rendererDiagnostics = new List<RendererDiagnosticEntry>();
        private bool showRendererDiagnostics;
        private bool showEngineList;
        private string rendererFilterText = string.Empty;
        private readonly Dictionary<string, bool> rendererIncludeByKey = new Dictionary<string, bool>();

        // Renamed from slicerConfig: the "slicer" naming came from the original
        // print-oriented mod. See GlbExporterConfiguration.
        private GlbExporterConfiguration glbConfig;

        // The committed output folder. Editing happens in the folder popup (outputDirText
        // is only written when the popup is confirmed), so a cancelled edit never changes
        // the export target.
        private string outputDirText = string.Empty;

        public void Start()
        {
            // Load the saved configuration (output folder, debug mode). The 3D-app
            // executable settings that used to be read here were removed along with
            // the configuration UI -- exported models open with the OS default .glb
            // app (see ViewerLauncher).
            glbConfig = new GlbExporterConfiguration();
            glbConfig.LoadConfiguration();

            outputDirText = glbConfig.OutputDirectory;
            if (string.IsNullOrEmpty(outputDirText))
                outputDirText = Utils.GetDefaultOutputDirectory;
        }

        public void OnDestroy()
        {
            RendererHighlightUtility.ClearHighlight();
        }

        public void OnGUI()
        {
            GUI.skin = HighLogic.Skin;

            if (!HighLogic.LoadedSceneIsEditor && !HighLogic.LoadedSceneIsFlight)
                return;

            // The window grew when the output folder / debug options moved inline and
            // the animation section was added, so the fixed 620 px height started
            // running past the bottom of the screen (and, on lower resolutions or with
            // the debug panels open, off-screen entirely). Clamp the height to what
            // actually fits, and let the content scroll inside whatever remains: no
            // functionality is lost, the status list and options simply scroll.
            float availableHeight = Mathf.Max(300f, Screen.height - windowRect.y - 40f);
            if (windowRect.height > availableHeight)
                windowRect = new Rect(windowRect.x, windowRect.y, windowRect.width, availableHeight);

            // The separate configuration window is gone (its output-folder and debug
            // fields moved inline); GUI.enabled is therefore always true here.
            GUI.enabled = true;
            if (showWindow)
                windowRect = ClickThruBlocker.GUILayoutWindow(Utils.ExportWinID, windowRect, DrawWindow, "Kerbal GLB Exporter", Utils.solidWindowStyle);

            // User resize: a grip in the bottom-right corner. Handled AFTER the main
            // window so the grip rect is current.
            if (showWindow)
                HandleResizeGrip();

            // The folder editor is its own small window so the long path never stretches
            // the main window. Drawn after the main window so it stacks on top.
            if (showFolderPopup)
                DrawFolderPopup();

            GUI.enabled = true;
        }

        /// <summary>
        /// Bottom-right resize grip. Dragging it resizes the window (clamped to a minimum
        /// and to the screen). The grip is painted by DrawWindow; this tracks the drag and
        /// applies the new size to windowRect, which ClickThruBlocker picks up next frame.
        /// </summary>
        private void HandleResizeGrip()
        {
            Rect gripZone = new Rect(
                windowRect.xMax - RESIZE_GRIP,
                windowRect.yMax - RESIZE_GRIP,
                RESIZE_GRIP, RESIZE_GRIP);

            // Event.current.mousePosition is in GUI (top-left origin) coordinates already
            // inside OnGUI, so no Y flip is needed here. Unity's EventType has no
            // "left"-specific mouse events; the button is carried on Event.current.button
            // (0 = left).
            Event evt = Event.current;
            Vector2 mousePos = evt.mousePosition;
            bool leftButton = evt.button == 0;

            if (evt.type == EventType.MouseDown && leftButton && gripZone.Contains(mousePos))
            {
                resizing = true;
                evt.Use();
            }
            else if (evt.type == EventType.MouseUp && leftButton && resizing)
            {
                resizing = false;
                evt.Use();
            }
            else if (resizing && evt.type == EventType.MouseDrag && leftButton)
            {
                float newWidth = Mathf.Max(WINDOW_MIN_WIDTH, mousePos.x - windowRect.x);
                float newHeight = Mathf.Max(WINDOW_MIN_HEIGHT, mousePos.y - windowRect.y);
                newWidth = Mathf.Min(newWidth, Screen.width - windowRect.x - 8f);
                newHeight = Mathf.Min(newHeight, Screen.height - windowRect.y - 8f);
                windowRect = new Rect(windowRect.x, windowRect.y, newWidth, newHeight);
                evt.Use();
            }
        }

        private void DrawWindow(int id)
        {
            // The whole content scrolls inside the (possibly height-clamped) window:
            // the options section grew with the inline output folder / debug fields and
            // the animation recorder, and on shorter screens the fixed window height
            // pushed the Export/Close buttons off-screen. One outer scroll view keeps
            // everything reachable without removing any control.
            //
            // HORIZONTAL: the scroll view has a FIXED minimum content width (column
            // widths + padding) instead of tracking the window width, so the column
            // layout is identical at every window size and a horizontal scrollbar
            // never appears -- the long toggle labels wrap inside the columns. The
            // vertical scrollbar stays as usual when the content outgrows the height.
            using (new GUILayout.VerticalScope())
            {
                // No horizontal scrollbar: content never grows wider than the view
                // because every long text is split into short explicit lines by hand
                // (DrawWrappedLabel / DrawWrappedToggle -- GUIStyle.wordWrap collapses
                // layout to one character per line under Unity 6000 / KSP Retooled)
                // and the option columns have a fixed width.
                contentScroll = GUILayout.BeginScrollView(contentScroll);

                GUI.enabled = !exporting;

                // Header: what this mod does and what it deliberately does NOT do.
                //
                // The label carries explicit newlines: the default label style is NOT
                // word-wrapping, so without them a long sentence just runs past the
                // window edge (the "Export current craft..." line overflowing its
                // column). Break the sentence where it reads naturally.
                GUILayout.Label("<b>Export the current craft as a GLB model</b> -- parts as separate meshes,\n" +
                    "with UVs, materials, textures and lights. For Blender and other 3D modelling apps.",
                    Utils.labelRichTextStyle);
                GUILayout.Label("GLB: meters, 1:1 scale, Y-up (as in game). For 3D printing, use the Kerbal-3D-Exporter mod instead.", Utils.labelYellowBoldStyle);

                DrawHorizontalLine(4);

                using (new GUILayout.HorizontalScope())
                {
                    // Center the fixed-width options block: the scroll content has a fixed
                    // width, so the block sits in the middle of the window at any size
                    // instead of hugging the left edge when the window is widened. The
                    // mirrored trailing spacer (end of the right column block) keeps it
                    // centered even when the window is narrower than the block.
                    GUILayout.FlexibleSpace();

                    // Both columns get an EXPLICIT, constant width (the OptionsColumn*
                    // constants): without one, GUILayout lets the long hint labels collapse
                    // to near-zero width and wrap one character per line, and the two
                    // columns collide. Long option labels rely on the toggle's built-in
                    // word wrap instead of stretching the window -- that is what keeps the
                    // horizontal scrollbar away at the default size.
                    using (new GUILayout.VerticalScope(GUILayout.Width(OptionsColumnLeftWidth)))
                    {
                        GUILayout.Label("GLB export options:");

                        GUILayout.Space(4);
                        glbExportLights = DrawWrappedToggle(glbExportLights, new[]
                        {
                            "Export craft lights as glTF lights"
                        });

                        GUILayout.Space(4);
                        glbExportNearbyLights = DrawWrappedToggle(glbExportNearbyLights, new[]
                        {
                            "Include nearby environment lights",
                            "(VAB/SPH)"
                        });

                        GUILayout.Space(4);
                        glbExportTransparentMaterials = DrawWrappedToggle(glbExportTransparentMaterials, new[]
                        {
                            "Make glass materials transparent",
                            "(cockpit windows)"
                        });
                        DrawWrappedLabel(new[]
                        {
                            "Glass materials are always named",
                            "... [glass] in the file, even when",
                            "opaque: cockpit interiors are never",
                            "exported, so transparent windows would",
                            "only show the hull's inner shell."
                        });

                        GUILayout.Space(8);
                        using (new GUILayout.HorizontalScope())
                        {
                            GUILayout.Label("Emissive glow boost:");
                            string boostText = GUILayout.TextField(glbEmissiveBoost.ToString("0.##", CultureInfo.InvariantCulture), GUILayout.Width(50));
                            float parsedBoost;
                            if (float.TryParse(boostText, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedBoost) && parsedBoost >= 0f)
                                glbEmissiveBoost = Mathf.Min(parsedBoost, 64f);
                        }
                        // The hint moved from beside the number field (its fixed width
                        // there was what stretched the left column) to BELOW it, split
                        // into explicit lines (wordWrap is broken under Unity 6000).
                        DrawWrappedLabel(new[]
                        {
                            "How bright glowing parts appear",
                            "in the 3D app."
                        });

                        // ONE button cycling the two placements, replacing the old
                        // pair of toggles: the pivot is always the center of mass,
                        // and the only question is where Y=0 lands (the CoM itself,
                        // or the lowest point "on the floor"). A cycle button cannot
                        // express an invalid combination.
                        GUILayout.Space(8);
                        GUILayout.Label("Vertical placement (pivot is always the CoM):");
                        if (GUILayout.Button(groundMode == GroundMode.ComAtOrigin
                                ? "Y=0 at the center of mass (click: put on floor)"
                                : "On the floor: lowest point at Y=0 (click: CoM at Y=0)",
                                GUILayout.ExpandWidth(true)))
                        {
                            groundMode = groundMode == GroundMode.ComAtOrigin
                                ? GroundMode.OnFloor
                                : GroundMode.ComAtOrigin;
                        }

                        GUILayout.Space(8);
                        // The animation recording UI is drawn BELOW the two columns (see
                        // DrawAnimationRecordingSection after this block): its hint text
                        // is long, and confined to the left column it wrapped into a tall
                        // narrow slab while the right half of the window sat empty. Full
                        // width keeps the same information in a third of the height.
                    }

                    GUILayout.Space(OptionsColumnGap);

                    using (new GUILayout.VerticalScope(GUILayout.Width(OptionsColumnRightWidth)))
                    {
                        openViewerAfterExport = DrawWrappedToggle(openViewerAfterExport, new[]
                        {
                            "Open with the default 3D app",
                            "after export"
                        });
                        DrawWrappedLabel(new[]
                        {
                            "Uses whatever Windows has set as the",
                            "default .glb app (Settings > Default apps).",
                            "Uncheck to only save the file."
                        });
                        openFolderAfterExport = DrawWrappedToggle(openFolderAfterExport, new[]
                        {
                            "Open the output folder after export"
                        });
                        bool newShowShrouds = DrawWrappedToggle(showShrouds, new[]
                        {
                            "Show engine shrouds / fairings",
                            "by default"
                        });
                        if (newShowShrouds != showShrouds)
                        {
                            showShrouds = newShowShrouds;
                            SetAllEngineShroudToggles(showShrouds);
                        }

                        excludeLaunchClamps = DrawWrappedToggle(excludeLaunchClamps, new[]
                        {
                            "Exclude launch clamps"
                        });

                        // Output folder + debug mode. The path is edited in a small popup
                        // (DrawFolderPopup) rather than an inline text field: a full
                        // filesystem path is long, and an inline field stretched the whole
                        // window horizontally for a single control. The button shows a
                        // truncated path and opens the editor.
                        GUILayout.Space(8);
                        using (new GUILayout.HorizontalScope())
                        {
                            GUILayout.Label("Output folder:", GUILayout.Width(95));
                            if (GUILayout.Button(ShortenPath(outputDirText), GUILayout.ExpandWidth(true)))
                            {
                                folderPopupText = outputDirText ?? string.Empty;
                                // Position the popup near the main window so it feels attached.
                                folderPopupRect = new Rect(
                                    Mathf.Min(windowRect.xMax + 8f, Screen.width - 470f),
                                    Mathf.Max(40f, windowRect.y),
                                    460f, 150f);
                                showFolderPopup = true;
                            }
                        }

                        GUILayout.Space(4);
                        bool newDebug = DrawWrappedToggle(glbConfig != null && glbConfig.DebugMode, new[]
                        {
                            "Debug Mode (shroud list /",
                            "renderer diagnostics)"
                        });
                        if (glbConfig != null && newDebug != glbConfig.DebugMode)
                        {
                            glbConfig.DebugMode = newDebug;
                            // Resize the window: the debug panels change its shape.
                            windowRect = new Rect(300, 80, WINDOW_WIDTH, WINDOW_HEIGHT);
                        }

                        // Mirror of the leading spacer: keeps the fixed-width block
                        // centered when there is spare width to distribute.
                        GUILayout.FlexibleSpace();
                    }
                }

                DrawHorizontalLine(4);

                // Animation recording, full window width (see the left column above).
                DrawAnimationRecordingSection();

                if (glbConfig.DebugMode)
                {
                    using (new GUILayout.HorizontalScope())
                    {
                        // Fixed, narrower widths: the default auto-size made these three
                        // buttons fill the whole window width, and with the long
                        // "Hide Renderer Diagnostics" label the row overflowed the window
                        // (the third button got cut off). Sized to their text plus a
                        // margin; FlexibleSpace so they stay left-aligned.
                        if (GUILayout.Button(showEngineList ? "Hide Shroud List" : "Show Shroud List", GUILayout.Width(150)))
                        {
                            showEngineList = !showEngineList;
                            if (!showEngineList)
                                windowRect = new Rect(300, 80, WINDOW_WIDTH, WINDOW_HEIGHT);
                        }
                        if (GUILayout.Button(showRendererDiagnostics ? "Hide Renderer Diagnostics" : "Show Renderer Diagnostics", GUILayout.Width(210)))
                        {
                            showRendererDiagnostics = !showRendererDiagnostics;
                            if (showRendererDiagnostics)
                                RefreshRendererDiagnostics(true);
                            else
                            {
                                windowRect = new Rect(300, 80, WINDOW_WIDTH, WINDOW_HEIGHT);
                                RendererHighlightUtility.ClearHighlight();
                            }
                        }

                        if (GUILayout.Button("Refresh Renderers", GUILayout.Width(150)))
                            RefreshRendererDiagnostics(true);

                        GUILayout.FlexibleSpace();
                    }
                    if (showEngineList)
                    {
                        GUILayout.Label(HighLogic.LoadedSceneIsFlight ? "Shrouds in active vessel:" : "Shrouds in vessel:");
                        GUILayout.Label("Toggle each engine to include or exclude its shroud/fairing from the export.");

                        engineScroll = GUILayout.BeginScrollView(engineScroll, GUILayout.Height(145));
                        if (engineOptions.Count == 0)
                        {
                            GUILayout.Label("No engines, fairings or enclosing parts found, or craft not scanned yet.");
                        }
                        else
                        {
                            for (int i = 0; i < engineOptions.Count; i++)
                            {
                                EngineShroudOption option = engineOptions[i];
                                if (option == null)
                                    continue;

                                using (new GUILayout.HorizontalScope())
                                {
                                    option.ShowShroud = GUILayout.Toggle(option.ShowShroud, "", GUILayout.Width(115));
                                    GUILayout.Label(option.DisplayName);
                                }
                            }
                        }
                        GUILayout.EndScrollView();

                        using (new GUILayout.HorizontalScope())
                        {
                            if (GUILayout.Button("Refresh Shroud List"))
                                RefreshEngineList(true);

                            if (GUILayout.Button("All Shrouds On"))
                                SetAllEngineShroudToggles(true);

                            if (GUILayout.Button("All Shrouds Off"))
                                SetAllEngineShroudToggles(false);
                        }
                    }

                    GUILayout.Space(8);

                    if (showRendererDiagnostics)
                        DrawRendererDiagnostics();
                }
                GUILayout.Space(8);
                using (new GUILayout.HorizontalScope())
                {
                    // Left-aligned: the right side of the window is only used for the
                    // output-folder control, so centering the primary action pushed it
                    // away from the options it acts on.
                    if (GUILayout.Button("Export GLB", GUILayout.Width(120)))
                    {
                        RefreshRendererDiagnostics(true);
                        StartExport();
                    }
                    GUILayout.FlexibleSpace();
                }

                GUI.enabled = true;

                DrawProgressBar();

                if (exporting)
                {
                    GUILayout.Label("Export in progress... input disabled until complete.");
                    if (GUILayout.Button("Cancel Export"))
                    {
                        cancelRequested = true;
                        AddStatus("Cancel requested. Waiting for current stage to finish.");
                    }
                }
                else
                {
                    GUILayout.Label("Status:");
                }

                statusScroll = GUILayout.BeginScrollView(statusScroll, GUILayout.Height(150));
                foreach (string line in statusLines)
                    GUILayout.Label(line);
                GUILayout.EndScrollView();
                GUILayout.FlexibleSpace();
                using (new GUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Close", GUILayout.Width(120)))
                        Close();
                    GUILayout.FlexibleSpace();
                }
                GUILayout.Space(10);

                GUILayout.EndScrollView();

                // Resize grip: three diagonal lines in the bottom-right corner, the
                // conventional affordance for "drag to resize". HandleResizeGrip (called
                // from OnGUI after this window) does the actual resizing.
                DrawResizeGrip();
            }
            if (!exporting)
                GUI.DragWindow();
        }

        /// <summary>
        /// Paints the bottom-right resize grip (diagonal hatch lines) at the window corner.
        /// </summary>
        private void DrawResizeGrip()
        {
            // The grip sits at the window's bottom-right corner (anchored to windowRect,
            // not the content rect, for a true corner).
            Rect r = new Rect(windowRect.xMax - RESIZE_GRIP, windowRect.yMax - RESIZE_GRIP, RESIZE_GRIP, RESIZE_GRIP);

            Color prev = GUI.color;
            GUI.color = new Color(1f, 1f, 1f, 0.45f);
            for (int i = 1; i <= 3; i++)
            {
                float offset = i * (RESIZE_GRIP / 4f);
                GUI.Box(new Rect(r.xMax - offset, r.yMax - 2f, 2f, offset), string.Empty);
            }
            GUI.color = prev;
        }

        /// <summary>
        /// Truncates a long path for the compact "Output folder" button, keeping the head
        /// and tail visible (the tail is what distinguishes sibling folders). The full
        /// path is shown in the editor popup and as the button tooltip.
        /// </summary>
        private static string ShortenPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return "(not set)";
            const int maxLength = 34;
            if (path.Length <= maxLength)
                return path;
            return path.Substring(0, 18) + "..." + path.Substring(path.Length - 13);
        }

        /// <summary>
        /// The output-folder editor popup: a small window with the full editable path, a
        /// "Use Default Folder" shortcut, and OK / Cancel. Kept separate from the main
        /// window so the long path never stretches it. Edits are committed to outputDirText
        /// only on OK; Cancel discards them.
        /// </summary>
        private void DrawFolderPopup()
        {
            folderPopupRect = ClickThruBlocker.GUILayoutWindow(
                Utils.FolderWinID, folderPopupRect, DrawFolderPopupContent, "Output Folder", Utils.solidWindowStyle);
        }

        private void DrawFolderPopupContent(int id)
        {
            GUILayout.Label("Folder where the exported GLB files are saved:");
            GUILayout.Space(4);

            folderPopupText = GUILayout.TextField(folderPopupText ?? string.Empty);

            GUILayout.Space(6);
            using (new GUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Use Default Folder", GUILayout.Width(160)))
                    folderPopupText = Utils.GetDefaultOutputDirectory;
                GUILayout.FlexibleSpace();
            }

            GUILayout.Space(8);
            using (new GUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("OK", GUILayout.Width(90)))
                {
                    if (!string.IsNullOrWhiteSpace(folderPopupText))
                        outputDirText = folderPopupText.Trim();
                    showFolderPopup = false;
                }
                GUILayout.Space(8);
                if (GUILayout.Button("Cancel", GUILayout.Width(90)))
                    showFolderPopup = false;
                GUILayout.FlexibleSpace();
            }

            GUI.DragWindow();
        }

        private void DrawProgressBar()
        {
            GUILayout.Label("Progress: " + Mathf.RoundToInt(exportProgress * 100f) + "%");

            Rect r = GUILayoutUtility.GetRect(100f, 18f, GUILayout.ExpandWidth(true));
            GUI.Box(r, string.Empty);

            Rect fill = new Rect(r.x + 2f, r.y + 2f, Mathf.Max(0f, (r.width - 4f) * Mathf.Clamp01(exportProgress)), r.height - 4f);
            if (fill.width > 0f)
                GUI.Box(fill, string.Empty);
        }

        private void DrawRendererDiagnostics()
        {
            using (new GUILayout.VerticalScope(GUI.skin.box))
            {
                GUILayout.Label("Renderer Diagnostics");
                GUILayout.Label("Hover a renderer row to highlight it (colliders have nothing visible to highlight). Uncheck Export to exclude a row from the model.");

                GUILayout.BeginHorizontal();
                GUILayout.Label("Filter:", GUILayout.Width(50));
                rendererFilterText = GUILayout.TextField(rendererFilterText);
                GUILayout.EndHorizontal();

                GUILayout.Label("Renderers & colliders: " + rendererDiagnostics.Count);

                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Disable colliders without a material"))
                    SetIncludeForCollidersWithoutMaterial(false);
                if (GUILayout.Button("Re-enable all colliders"))
                    SetIncludeForCollidersWithoutMaterial(true);
                GUILayout.EndHorizontal();

                string filter = rendererFilterText != null ? rendererFilterText.Trim().ToLowerInvariant() : string.Empty;
                List<RendererDiagnosticEntry> visibleEntries = new List<RendererDiagnosticEntry>();

                for (int i = 0; i < rendererDiagnostics.Count; i++)
                {
                    RendererDiagnosticEntry entry = rendererDiagnostics[i];
                    if (entry == null)
                        continue;

                    string search = (entry.PartName + " " + entry.PartTitle + " " + entry.ActiveVariant + " " +
                        entry.RendererName + " " + entry.RendererType + " " + entry.Path + " " +
                        entry.MeshName + " " + entry.Materials + " " + entry.RendererActiveInHierarchy).ToLowerInvariant();

                    if (filter.Length > 0 && !search.Contains(filter))
                        continue;

                    ApplyRendererIncludeState(entry);
                    visibleEntries.Add(entry);
                }

                Renderer hoveredRenderer = null;
                RendererDiagnosticEntry hoveredEntry = null;

                const float rowHeight = 22f;
                const float headerHeight = 24f;
                const float listHeight = 220f;

                const float colExport = 60f;
                const float colPart = 210f;
                const float colVariant = 130f;
                const float colRenderer = 190f;
                const float colMesh = 210f;
                const float colType = 115f;
                const float colActive = 80f;
                const float colPath = 700f;
                const float colMaterials = 360f;

                float contentWidth = colExport + colPart + colVariant + colRenderer + colMesh +
                    colType + colActive + colPath + colMaterials + 20f;
                float contentHeight = Mathf.Max(1f, visibleEntries.Count * rowHeight);

                // Header viewport.  It uses the same horizontal offset as the scrollable body,
                // so columns stay aligned while the renderer table is scrolled sideways.
                Rect headerViewport = GUILayoutUtility.GetRect(1f, headerHeight, GUILayout.ExpandWidth(true));
                GUI.Box(headerViewport, string.Empty);
                GUI.BeginGroup(headerViewport);
                DrawRendererHeaderRow(new Rect(-rendererScroll.x, 0f, contentWidth, headerHeight),
                    colExport, colPart, colVariant, colRenderer, colMesh, colType, colActive, colPath, colMaterials);
                GUI.EndGroup();

                Rect viewportRect = GUILayoutUtility.GetRect(1f, listHeight, GUILayout.ExpandWidth(true));
                Rect contentRect = new Rect(0f, 0f, Mathf.Max(contentWidth, viewportRect.width - 20f), contentHeight);

                Event evt = Event.current;
                Vector2 mouse = evt != null ? evt.mousePosition : Vector2.zero;
                bool mouseInsideViewport = viewportRect.Contains(mouse);
                int hoveredIndex = -1;

                if (mouseInsideViewport)
                {
                    float contentY = mouse.y - viewportRect.y + rendererScroll.y;
                    if (contentY >= 0f && contentY < visibleEntries.Count * rowHeight)
                        hoveredIndex = Mathf.FloorToInt(contentY / rowHeight);
                }

                rendererScroll = GUI.BeginScrollView(viewportRect, rendererScroll, contentRect, true, true);

                for (int i = 0; i < visibleEntries.Count; i++)
                {
                    RendererDiagnosticEntry entry = visibleEntries[i];
                    Rect row = new Rect(0f, i * rowHeight, contentRect.width, rowHeight);

                    bool hover = i == hoveredIndex;
                    if (hover)
                    {
                        hoveredRenderer = entry.Renderer;
                        hoveredEntry = entry;
                        GUI.Box(row, string.Empty);
                    }

                    DrawRendererTableRow(row, entry,
                        colExport, colPart, colVariant, colRenderer, colMesh, colType, colActive, colPath, colMaterials);
                }

                GUI.EndScrollView();

                RendererHighlightUtility.SetHoveredRenderer(hoveredRenderer);

                GUILayout.Space(4);
                DrawHoveredRendererDetailsPane(hoveredEntry);

            }
        }

        private void DrawRendererHeaderRow(
            Rect row,
            float colExport,
            float colPart,
            float colVariant,
            float colRenderer,
            float colMesh,
            float colType,
            float colActive,
            float colPath,
            float colMaterials)
        {
            float x = row.x + 4f;
            DrawHeaderCell(new Rect(x, row.y + 3f, colExport, row.height - 6f), "Export");
            x += colExport;
            DrawHeaderCell(new Rect(x, row.y + 3f, colPart, row.height - 6f), "Part");
            x += colPart;
            DrawHeaderCell(new Rect(x, row.y + 3f, colVariant, row.height - 6f), "Variant");
            x += colVariant;
            DrawHeaderCell(new Rect(x, row.y + 3f, colRenderer, row.height - 6f), "Renderer");
            x += colRenderer;
            DrawHeaderCell(new Rect(x, row.y + 3f, colMesh, row.height - 6f), "Mesh");
            x += colMesh;
            DrawHeaderCell(new Rect(x, row.y + 3f, colType, row.height - 6f), "Type");
            x += colType;
            DrawHeaderCell(new Rect(x, row.y + 3f, colActive, row.height - 6f), "Active");
            x += colActive;
            DrawHeaderCell(new Rect(x, row.y + 3f, colPath, row.height - 6f), "Path");
            x += colPath;
            DrawHeaderCell(new Rect(x, row.y + 3f, colMaterials, row.height - 6f), "Materials");
        }

        private void DrawRendererTableRow(
            Rect row,
            RendererDiagnosticEntry entry,
            float colExport,
            float colPart,
            float colVariant,
            float colRenderer,
            float colMesh,
            float colType,
            float colActive,
            float colPath,
            float colMaterials)
        {
            float x = row.x + 4f;
            Rect toggleRect = new Rect(x + 16f, row.y + 2f, 20f, row.height - 4f);
            bool include = GUI.Toggle(toggleRect, entry.IncludeInExport, string.Empty);
            if (include != entry.IncludeInExport)
            {
                entry.IncludeInExport = include;
                if (!string.IsNullOrEmpty(entry.Key))
                    rendererIncludeByKey[entry.Key] = include;
            }

            x += colExport;
            DrawCell(new Rect(x, row.y + 2f, colPart - 4f, row.height - 4f), entry.PartTitle + " [" + entry.PartName + "]");
            x += colPart;
            DrawCell(new Rect(x, row.y + 2f, colVariant - 4f, row.height - 4f), entry.ActiveVariant);
            x += colVariant;
            DrawCell(new Rect(x, row.y + 2f, colRenderer - 4f, row.height - 4f), entry.RendererName);
            x += colRenderer;
            DrawCell(new Rect(x, row.y + 2f, colMesh - 4f, row.height - 4f), entry.MeshName);
            x += colMesh;
            DrawCell(new Rect(x, row.y + 2f, colType - 4f, row.height - 4f), entry.RendererType);
            x += colType;
            DrawCell(new Rect(x, row.y + 2f, colActive - 4f, row.height - 4f), entry.InactiveVariant ? "VariantOff" : (entry.RendererActiveInHierarchy ? "Yes" : "No"));
            x += colActive;
            DrawCell(new Rect(x, row.y + 2f, colPath - 4f, row.height - 4f), entry.Path);
            x += colPath;
            DrawCell(new Rect(x, row.y + 2f, colMaterials - 4f, row.height - 4f), entry.Materials);
        }

        private static void DrawHeaderCell(Rect rect, string text)
        {
            DrawClippedLabel(rect, text, GUI.skin.label);
        }

        private static void DrawCell(Rect rect, string text)
        {
            DrawClippedLabel(rect, text ?? string.Empty, GUI.skin.label);
        }

        private static void DrawClippedLabel(Rect rect, string text, GUIStyle sourceStyle)
        {
            if (rect.width <= 0f || rect.height <= 0f)
                return;

            GUI.BeginGroup(rect);

            GUIStyle clippedStyle = new GUIStyle(sourceStyle);
            clippedStyle.clipping = TextClipping.Clip;
            clippedStyle.wordWrap = false;
            clippedStyle.alignment = TextAnchor.MiddleLeft;

            GUI.Label(new Rect(0f, 0f, rect.width, rect.height), text ?? string.Empty, clippedStyle);

            GUI.EndGroup();
        }

        private void DrawHoveredRendererDetailsPane(RendererDiagnosticEntry hoveredEntry)
        {
            const float detailsHeight = 118f;
            Rect outer = GUILayoutUtility.GetRect(1f, detailsHeight, GUILayout.ExpandWidth(true));

            GUI.Box(outer, string.Empty);

            // Clip everything to the details pane so it cannot be painted outside the pane.
            GUI.BeginGroup(outer);

            Rect inner = new Rect(6f, 4f, Mathf.Max(10f, outer.width - 12f), outer.height - 8f);
            float y = inner.y;
            float lineHeight = 18f;

            GUI.Label(new Rect(inner.x, y, inner.width, lineHeight), "Hovered renderer details:");
            y += lineHeight;

            if (hoveredEntry != null)
            {
                GUI.Label(new Rect(inner.x, y, inner.width, lineHeight),
                    "Part GO: " + hoveredEntry.PartGameObjectName +
                    " | ActiveSelf=" + hoveredEntry.PartActiveSelf +
                    " | ActiveInHierarchy=" + hoveredEntry.PartActiveInHierarchy);
                y += lineHeight;

                GUI.Label(new Rect(inner.x, y, inner.width, lineHeight),
                    "Path: " + hoveredEntry.Path);
                y += lineHeight;

                GUI.Label(new Rect(inner.x, y, inner.width, lineHeight),
                    "Renderer: " + hoveredEntry.RendererType +
                    " | Enabled=" + hoveredEntry.RendererEnabled +
                    " | ActiveSelf=" + hoveredEntry.RendererActiveSelf +
                    " | ActiveInHierarchy=" + hoveredEntry.RendererActiveInHierarchy);
                y += lineHeight;

                GUI.Label(new Rect(inner.x, y, inner.width, lineHeight),
                    "Mesh: " + hoveredEntry.MeshName);
                y += lineHeight;

                GUI.Label(new Rect(inner.x, y, inner.width, lineHeight),
                    "Materials: " + hoveredEntry.Materials);
            }
            else
            {
                GUI.Label(new Rect(inner.x, y, inner.width, lineHeight),
                    "Hover over a renderer row to show details.");
            }

            GUI.EndGroup();
        }

        private void StartExport()
        {
            string outputDir = ResolveOutputDirectory(outputDirText);
            if (string.IsNullOrEmpty(outputDir))
            {
                AddStatus("Output folder is empty or invalid.");
                return;
            }

            if (glbConfig != null)
                glbConfig.OutputDirectory = outputDir;

            if (engineOptions.Count == 0)
                RefreshEngineList(false);

            // The disabled-renderer/collider sets built below come from rendererDiagnostics, which
            // is otherwise only populated when the user opens "Show Renderer Diagnostics" or clicks
            // "Refresh Renderers". Without this, an export run before ever opening that panel would
            // see an empty list and skip every diagnostics-based exclusion -- including the default
            // "colliders without a material are excluded" behavior. Always refresh here.
            RefreshRendererDiagnostics(false);

            statusLines.Clear();
            exporting = true;
            cancelRequested = false;
            exportProgress = 0f;

            StartCoroutine(CraftPrintExporter.ExportCurrentCraft(
                glbExportLights,
                glbExportNearbyLights,
                glbEmissiveBoost,
                glbExportTransparentMaterials,
                groundMode == GroundMode.OnFloor,
                recordedAnimations,
                showShrouds,
                excludeLaunchClamps,
                CloneEngineOptions(),
                BuildDisabledRendererKeySet(),
                BuildDisabledRendererObjectSet(),
                BuildDisabledRendererTransformSet(),
                outputDir,
                openViewerAfterExport,
                openFolderAfterExport,
                AddStatus,
                SetProgress,
                IsCancelRequested,
                OnExportComplete));
        }

        // -----------------------------------------------------------------
        // Animation recording UI
        // -----------------------------------------------------------------

        private void DrawAnimationRecordingSection()
        {
            // Full-width section (called below the two option columns, not inside the
            // left one): the hint text is long and reads across the whole window.
            // The hint is split into explicit lines: GUIStyle.wordWrap collapses
            // layout to one character under Unity 6000 (KSP Retooled), so wrapping
            // is done by hand (see DrawWrappedLabel).
            GUILayout.Label("<b>Animations</b>", Utils.labelRichTextStyle);
            // PLAIN TEXT lines: the gray is the style's textColor, not <color>
            // markup. DrawWrappedLabel draws one label per line, so a tag opened on
            // line 1 never closes on line 4 (raw markup showed through), and runtime
            // copies of a rich-text style do not parse tags at all under KSP
            // Retooled (every line showed its literal "<color=gray>" prefix).
            DrawWrappedLabel(new[]
            {
                "KSP has no exportable \"animation list\" -- part motion is driven by live action state.",
                "Record it instead: start recording, trigger the part actions in game",
                "(deploy panels, extend booms, open bays), and the movement is baked",
                "into the GLB as standard glTF animations."
            });

            if (animationRecorder == null)
                animationRecorder = gameObject.AddComponent<VisualAnimationRecorder>();

            using (new GUILayout.HorizontalScope())
            {
                if (animationRecorder.IsRecording)
                {
                    GUI.contentColor = Color.red;
                    if (GUILayout.Button("Stop Recording", GUILayout.Width(140)))
                    {
                        List<VisualAnimationClip> clips = animationRecorder.StopRecording();
                        // ACCUMULATE, never replace: consecutive recordings (airbrakes
                        // first, a modded part second) must all ride the next export.
                        // Replace-on-stop was the "my first recording disappeared" bug.
                        if (clips != null && clips.Count > 0)
                        {
                            recordedAnimations = new List<VisualAnimationClip>(recordedAnimations);
                            recordedAnimations.AddRange(clips);
                        }
                        AddStatus("Animation recording stopped manually.");
                    }
                    GUI.contentColor = Color.white;

                    // No mention of an automatic stop: the recording ends when the user
                    // presses Stop (or hits the safety timeouts), and promising a motion
                    // detector in the text set the wrong expectation.
                    GUILayout.Label("Recording... trigger part actions in game now, then press Stop Recording.");
                }
                else
                {
                    GUI.enabled = !exporting;
                    if (GUILayout.Button("Record Animations", GUILayout.Width(140)))
                    {
                        List<Part> parts;
                        string sourceName;
                        string sceneDescription;
                        if (ScenePartUtilities.TryGetCurrentParts(out parts, out sourceName, out sceneDescription))
                        {
                            // NOTE: recordedAnimations is deliberately NOT cleared here.
                            // Pressing "Record Animations" starts a NEW session; the clips
                            // from previous sessions must stay in the list so they ride the
                            // next export together. Clearing on Begin wiped every earlier
                            // recording -- record the airbrakes, then a modded part, and
                            // only the second survived. Use the Discard button to clear
                            // the list explicitly.
                            if (animationRecorder.BeginRecording(parts, AddStatus))
                                AddStatus("Recording session started; previously recorded clips are kept.");
                            else
                                AddStatus("Could not start animation recording.");
                        }
                        else
                        {
                            AddStatus("No craft/vessel loaded; cannot record animations.");
                        }
                    }
                    GUI.enabled = true;

                    if (recordedAnimations.Count > 0)
                    {
                        int channels = 0;
                        for (int i = 0; i < recordedAnimations.Count; i++)
                            channels += recordedAnimations[i].Channels.Count;
                        // Split lines: wordWrap collapses under Unity 6000 (see
                        // DrawWrappedLabel), so the sentence is broken by hand.
                        // Drawn with the plain style (the label style below carries
                        // the lime color instead of a <color> tag).
                        GUIStyle limeStyle = GetHintLimeStyle();
                        GUILayout.Label(recordedAnimations.Count + " clip(s), " + channels +
                            " animated transform(s) ready. They will be",
                            limeStyle);
                        GUILayout.Label("included in the next export.", limeStyle);

                        if (GUILayout.Button("Discard", GUILayout.Width(80)))
                        {
                            recordedAnimations = new List<VisualAnimationClip>();
                            // Clip names are unique per recorder instance; forgetting them
                            // here keeps the next recording session's clips named from the
                            // base name again instead of climbing the numeric suffix.
                            VisualAnimationRecorder.ResetClipNames();
                            AddStatus("Recorded animations discarded.");
                        }
                    }
                    else
                    {
                        GUILayout.Label("No clips recorded yet.");
                    }
                }
            }
        }

        private bool IsCancelRequested()
        {
            return cancelRequested;
        }

        private void SetProgress(float progress)
        {
            exportProgress = Mathf.Clamp01(progress);
        }

        private void ApplyRendererIncludeState(RendererDiagnosticEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Key))
                return;

            bool include;
            if (rendererIncludeByKey.TryGetValue(entry.Key, out include))
                entry.IncludeInExport = include;
            else
                rendererIncludeByKey[entry.Key] = entry.IncludeInExport;
        }

        // Bulk action: every collider entry with no material gets its Export checkbox set in
        // one click, instead of unchecking each one by hand.
        private void SetIncludeForCollidersWithoutMaterial(bool include)
        {
            for (int i = 0; i < rendererDiagnostics.Count; i++)
            {
                RendererDiagnosticEntry entry = rendererDiagnostics[i];
                if (entry == null || !entry.IsColliderOnly || entry.HasMaterial)
                    continue;

                entry.IncludeInExport = include;
                if (!string.IsNullOrEmpty(entry.Key))
                    rendererIncludeByKey[entry.Key] = include;
            }
        }

        private HashSet<Renderer> BuildDisabledRendererObjectSet()
        {
            HashSet<Renderer> disabled = new HashSet<Renderer>();

            for (int i = 0; i < rendererDiagnostics.Count; i++)
            {
                RendererDiagnosticEntry entry = rendererDiagnostics[i];
                if (entry == null || entry.Renderer == null)
                    continue;

                ApplyRendererIncludeState(entry);
                if (!entry.IncludeInExport)
                    disabled.Add(entry.Renderer);
            }

            return disabled;
        }

        private HashSet<Transform> BuildDisabledRendererTransformSet()
        {
            HashSet<Transform> disabled = new HashSet<Transform>();

            for (int i = 0; i < rendererDiagnostics.Count; i++)
            {
                RendererDiagnosticEntry entry = rendererDiagnostics[i];
                if (entry == null)
                    continue;

                Transform t = entry.Renderer != null ? entry.Renderer.transform
                    : (entry.ColliderMeshFilter != null ? entry.ColliderMeshFilter.transform : null);

                if (t == null)
                    continue;

                ApplyRendererIncludeState(entry);
                if (!entry.IncludeInExport)
                    disabled.Add(t);
            }

            return disabled;
        }

        private HashSet<string> BuildDisabledRendererKeySet()
        {
            HashSet<string> disabled = new HashSet<string>();

            for (int i = 0; i < rendererDiagnostics.Count; i++)
            {
                RendererDiagnosticEntry entry = rendererDiagnostics[i];
                if (entry == null || string.IsNullOrEmpty(entry.Key))
                    continue;

                ApplyRendererIncludeState(entry);
                if (!entry.IncludeInExport)
                    RendererDiagnosticsUtilities.AddRendererKeys(disabled, entry.Part, entry.Renderer);
            }

            foreach (KeyValuePair<string, bool> kvp in rendererIncludeByKey)
            {
                if (!kvp.Value && !string.IsNullOrEmpty(kvp.Key))
                    disabled.Add(kvp.Key.ToLowerInvariant());
            }

            return disabled;
        }

        private void RefreshRendererDiagnostics(bool reportStatus)
        {
            RendererHighlightUtility.ClearHighlight();
            List<Part> parts;
            string sourceName;
            string sceneDescription;
            if (ScenePartUtilities.TryGetCurrentParts(out parts, out sourceName, out sceneDescription))
                rendererDiagnostics = RendererDiagnosticsUtilities.BuildEntries(parts);
            else
                rendererDiagnostics = new List<RendererDiagnosticEntry>();

            if (reportStatus)
                AddStatus("Renderer diagnostics refreshed. Renderers: " + rendererDiagnostics.Count);
        }

        private void RefreshEngineList(bool reportStatus)
        {
            engineOptions = EngineUtilities.GetEngineOptions(showShrouds);

            if (!reportStatus)
                return;

            if (engineOptions.Count == 0)
                AddStatus("No engines found.");
            else
                AddStatus("Engines found: " + engineOptions.Count);
        }

        private void SetAllEngineShroudToggles(bool enabled)
        {
            for (int i = 0; i < engineOptions.Count; i++)
            {
                if (engineOptions[i] != null)
                    engineOptions[i].ShowShroud = enabled;
            }
        }

        private List<EngineShroudOption> CloneEngineOptions()
        {
            List<EngineShroudOption> copy = new List<EngineShroudOption>();

            for (int i = 0; i < engineOptions.Count; i++)
            {
                EngineShroudOption option = engineOptions[i];
                if (option == null)
                    continue;

                // IsEnclosure must be carried across, or enclosing parts silently
                // stop being hidden.
                copy.Add(new EngineShroudOption(
                    option.Part, option.DisplayName, option.ShowShroud, option.IsEnclosure));
            }

            return copy;
        }

        private void AddStatus(string text)
        {
            statusLines.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + text);
            statusScroll.y = 999999f;
        }

        private void OnExportComplete()
        {
            exporting = false;
            cancelRequested = false;
            RefreshEngineList(false);
            AddStatus("Process complete.");
        }

        public void Update()
        {
            // Sync recorded clips when the recorder ends ON ITS OWN (stillness timeout /
            // hard timeout). The manual "Stop Recording" button picks the clips up in its
            // click handler, but an auto-stopped recording used to be silently dropped:
            // the recorder captured everything (the log says "N clip(s), M channel(s)")
            // and the export then reported "0 clip(s) carried into the export".
            //
            // ACCUMULATION: the recorder's Clips is the LAST session only (StopRecording
            // rebuilds it from that session's tracked transforms). Syncing by wholesale
            // replacement made every new recording erase the previous ones -- record the
            // airbrakes, then a modded part, and only the second survived to the export.
            // Instead, sessions already represented in the list are skipped by identity
            // and only NEW session lists are appended, so the export carries the union
            // of every recording made since the last Discard.
            if (animationRecorder != null &&
                !animationRecorder.IsRecording &&
                animationRecorder.Clips != null &&
                !SessionAlreadyRecorded(recordedAnimations, animationRecorder.Clips))
            {
                List<VisualAnimationClip> merged = new List<VisualAnimationClip>();
                for (int i = 0; i < recordedAnimations.Count; i++)
                    merged.Add(recordedAnimations[i]);
                for (int i = 0; i < animationRecorder.Clips.Count; i++)
                    merged.Add(animationRecorder.Clips[i]);
                recordedAnimations = merged;
            }
        }

        /// <summary>
        /// True when the session list (the recorder's Clips for the recording that just
        /// ended) is ALREADY represented in the accumulated list -- i.e. its clips are
        /// all present, in order. Used to avoid appending the same recording session
        /// twice (the manual Stop handler adds its clips directly; the auto-stop sync
        /// must not add them again).
        /// </summary>
        private static bool SessionAlreadyRecorded(List<VisualAnimationClip> accumulated, List<VisualAnimationClip> session)
        {
            if (ReferenceEquals(accumulated, session))
                return true;
            if (accumulated == null || session == null || session.Count == 0)
                return false;

            // The session clips must appear consecutively in the accumulated list.
            for (int start = 0; start + session.Count <= accumulated.Count; start++)
            {
                bool match = true;
                for (int i = 0; i < session.Count; i++)
                {
                    if (!ReferenceEquals(accumulated[start + i], session[i]))
                    {
                        match = false;
                        break;
                    }
                }
                if (match)
                    return true;
            }
            return false;
        }

        public void Open()
        {
            glbConfig = new GlbExporterConfiguration();
            glbConfig.LoadConfiguration();

            showWindow = true;

            if (string.IsNullOrEmpty(glbConfig.OutputDirectory))
                glbConfig.OutputDirectory = Utils.GetDefaultOutputDirectory;
            outputDirText = glbConfig.OutputDirectory;

            RefreshEngineList(false);
            if (showRendererDiagnostics)
                RefreshRendererDiagnostics(false);
        }

        public void Close()
        {
            showWindow = false;

            // Persist the output folder / debug mode edits (the fields that used to be
            // saved through the separate configuration window).
            if (glbConfig != null)
            {
                if (!string.IsNullOrEmpty(outputDirText))
                    glbConfig.OutputDirectory = outputDirText;
                glbConfig.SaveConfiguration();
            }

            KerbalGlbExporter_ToolbarButton.NotifyWindowClosed();
            Destroy(this);
        }

        public static void OpenWindow()
        {
            CraftPrintExporterWindow win = FindObjectOfType<CraftPrintExporterWindow>();
            if (win != null)
                win.Open();
        }

        public static void CloseWindow()
        {
            CraftPrintExporterWindow win = FindObjectOfType<CraftPrintExporterWindow>();
            if (win != null)
                win.Close();
        }

        private static string ResolveOutputDirectory(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            string trimmed = text.Trim();
            if (trimmed.Length == 0)
                return string.Empty;

            if (Path.IsPathRooted(trimmed))
                return trimmed;

            return Path.Combine(KSPUtil.ApplicationRootPath, trimmed);
        }

        // ---------------------------------------------------------------------
        // WORD WRAPPING, done WITHOUT GUIStyle.wordWrap
        //
        // WHY: on KSP Retooled (Unity 6000) a copied GUIStyle with wordWrap = true
        // collapses its layout width to a single character -- every wrapped label
        // rendered one character per line and a horizontal scrollbar appeared (see
        // the screenshot from 2026-12-18). Official KSP (Unity 2019) wraps fine.
        // Rather than fighting a per-Unity-version GUILayout bug, the wrapping is
        // done explicitly:
        //   * long option texts are pre-split into short lines that fit the column;
        //   * DrawWrappedLabel draws each line as its own non-wrapping label,
        //     stacked vertically (rich-text safe: no <color> tags inside a line).
        // A plain GUIStyle copy WITHOUT wordWrap is known to work in both Unity
        // versions in this mod (Utils.InitStyles does exactly that), so this is
        // the safe common denominator.
        // ---------------------------------------------------------------------

        private GUIStyle wrappedLabelStyle;
        private GUIStyle wrappedToggleStyle;
        private GUIStyle hintLabelStyle;

        // Style for the multi-line hint blocks (DrawWrappedLabel): plain text colored
        // GRAY through the style's textColor, NOT through <color> markup.
        //
        // WHY NOT rich text: under KSP Retooled (Unity 6000) a copied GUIStyle does
        // not parse rich-text tags even with richText=true re-assigned explicitly on
        // the instance -- every hint showed its literal "<color=gray>..." markup
        // (the user's screenshot of 2026-12-19 23:29, taken with the DLL that already
        // set the flag). The title labels drawn with Utils.labelRichTextStyle DO
        // parse their <b> tag, so rich text works on styles built in InitStyles but
        // not on runtime copies -- whatever the mechanism, coloring via textColor is
        // version-proof. Non-rigid sizing (wordWrap false, no stretch) keeps each
        // pre-split line at its full text width instead of collapsing under Unity
        // 6000's layout bug.
        private GUIStyle GetHintLabelStyle()
        {
            if (hintLabelStyle == null)
            {
                hintLabelStyle = new GUIStyle(GUI.skin.label)
                {
                    wordWrap = false,
                    stretchWidth = false,
                    stretchHeight = false,
                    richText = false
                };
                hintLabelStyle.normal.textColor = new Color(0.6f, 0.6f, 0.6f);
            }
            return hintLabelStyle;
        }

        // Kept for the indented toggle continuation lines (plain text, no markup).
        private GUIStyle GetWrappedLabelStyle()
        {
            if (wrappedLabelStyle == null)
            {
                wrappedLabelStyle = new GUIStyle(Utils.labelRichTextStyle)
                {
                    wordWrap = false,
                    stretchWidth = false,
                    stretchHeight = false,
                    richText = true
                };
            }
            return wrappedLabelStyle;
        }

        private GUIStyle hintLimeStyle;

        // Lime variant of the hint style for the "N clip(s) ready" status line.
        // Color via textColor, same reason as GetHintLabelStyle: no markup.
        private GUIStyle GetHintLimeStyle()
        {
            if (hintLimeStyle == null)
            {
                hintLimeStyle = new GUIStyle(GetHintLabelStyle());
                hintLimeStyle.normal.textColor = new Color(0.5f, 1f, 0.5f);
            }
            return hintLimeStyle;
        }

        private GUIStyle GetWrappedToggleStyle()
        {
            if (wrappedToggleStyle == null)
            {
                wrappedToggleStyle = new GUIStyle(GUI.skin.toggle);
                wrappedToggleStyle.alignment = TextAnchor.UpperLeft;
            }
            return wrappedToggleStyle;
        }

        /// <summary>
        /// Draws pre-split lines as stacked non-wrapping gray labels. The lines are
        /// PLAIN TEXT: the gray comes from the style's textColor, never from
        /// <color> markup (which runtime-copied styles do not parse under KSP
        /// Retooled -- see GetHintLabelStyle).
        /// </summary>
        private void DrawWrappedLabel(string[] lines)
        {
            GUIStyle style = GetHintLabelStyle();
            for (int i = 0; i < lines.Length; i++)
                GUILayout.Label(lines[i], style);
        }

        /// <summary>
        /// A toggle whose label is drawn as stacked wrapped lines: checkbox+first
        /// line on one row, continuation lines indented under the label text.
        /// Returns the new toggle state; the checkbox is the only interactive part.
        /// </summary>
        private bool DrawWrappedToggle(bool value, string[] lines)
        {
            GUILayout.BeginHorizontal();
            bool newValue = GUILayout.Toggle(value, lines.Length > 0 ? lines[0] : string.Empty, GetWrappedToggleStyle());
            GUILayout.EndHorizontal();
            // Continuation lines: indent ~= checkbox width + padding so the text
            // lines up under the first line's label.
            for (int i = 1; i < lines.Length; i++)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("      ", GetWrappedLabelStyle(), GUILayout.Width(20f));
                GUILayout.Label(lines[i], GetWrappedLabelStyle());
                GUILayout.EndHorizontal();
            }
            return newValue;
        }

        private GUIStyle horizontalLineStyle = null;

        private void InitializeStyles()
        {
            horizontalLineStyle = new GUIStyle
            {
                normal =
                {
                    background = Texture2D.whiteTexture
                },
                margin = new RectOffset(0, 0, 5, 5),
                fixedHeight = 1
            };
        }
        private void DrawHorizontalLine(float space, float thickness = 1f)
        {
            if (horizontalLineStyle == null)
                InitializeStyles();
            Color previousColor = GUI.color;

            GUI.color = new Color(0.5f, 0.5f, 0.5f, 1f);
            GUILayout.Space(space);
            GUILayout.Box(
                GUIContent.none,
                horizontalLineStyle,
                GUILayout.ExpandWidth(true),
                GUILayout.Height(thickness)
            );
            GUILayout.Space(space);

            GUI.color = previousColor;
        }
    }
}