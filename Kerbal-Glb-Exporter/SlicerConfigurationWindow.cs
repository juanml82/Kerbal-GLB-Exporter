using ClickThroughFix;
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Kerbal_Glb_Exporter
{
    public class SlicerConfigurationWindow : MonoBehaviour
    {
        private Rect windowRect = new Rect(Screen.width / 2 - 300, Screen.height / 2 - 250, 600, 550);
        public static bool showWindow;
        private SlicerConfiguration config;
        private List<SlicerLocator.FoundSlicerInfo> installedSlicers;
        private SlicerLocator.FoundSlicerInfo selectedSlicer;
        private Vector2 slicerScrollPosition;

        bool changed = false;

        public void OnEnable()
        {
            config = new SlicerConfiguration();
            config.LoadConfiguration();
            RefreshSlicers();
        }

        public void OnGUI()
        {
            GUI.skin = HighLogic.Skin;

            if (!HighLogic.LoadedSceneIsEditor && !HighLogic.LoadedSceneIsFlight)
                return;

            if (showWindow)
            {
                windowRect = ClickThruBlocker.GUILayoutWindow(Utils.ConfigWinID, windowRect, DrawWindow, "Kerbal GLB Exporter - 3D App Configuration", Utils.solidWindowStyle);
                GUI.BringWindowToFront(Utils.ConfigWinID);
            }
        }

        private void DrawWindow(int id)
        {
            using (new GUILayout.VerticalScope())
            {
                GUILayout.Label("Available 3D Apps", new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold });
                GUILayout.Label("<color=orange>• Green = Installed | Gray = Not Found</color>",
                    Utils.labelRichTextFont11Style);
                GUILayout.Space(8);
                // Display all supported 3D apps
                var allSlicers = SlicerLocator.GetAllSupportedSlicers();
                if (allSlicers.Length == 0)
                {
                    GUILayout.Label("No 3D apps found in database.");
                }
                else
                {
                    slicerScrollPosition = GUILayout.BeginScrollView(slicerScrollPosition, GUILayout.Height(240));

                    foreach (var slicerInfo in allSlicers)
                    {
                        var isInstalled = installedSlicers.Any(s => s.Name == slicerInfo.name);
                        DrawSlicerButton(slicerInfo, isInstalled);
                    }

                    GUILayout.EndScrollView();
                }

                GUILayout.Space(8);

                // Display selected slicer info
                if (selectedSlicer != null)
                {
                    var isInstalled = installedSlicers.Any(s => s.Name == selectedSlicer.Name);

                    GUILayout.Box("");
                    GUILayout.Label($"<b>Selected:</b> {selectedSlicer.Name}",
                        Utils.labelRichTextStyle);

                    if (isInstalled)
                    {
                        GUILayout.Label($"<color=lime>Status: INSTALLED</color>",
                            Utils.labelRichTextFont11Style);
                    }
                    else
                    {
                        GUILayout.Label($"<color=red>Status: NOT INSTALLED</color>",
                            Utils.labelRedBoldStyle);
                        GUILayout.Label("Click website link below to download.");
                    }

                    GUILayout.FlexibleSpace();

                    GUILayout.Space(10);
                }

                // NOTE: the "3D App Executable" section (path / Start Menu search /
                // AUMID) was REMOVED from this window. For a GLB visual model the
                // right behavior is the OS file association: exported models open
                // with whatever Windows has registered as the default .glb app,
                // which covers Store apps that have no .exe to configure. See
                // ViewerLauncher. This window now only holds the output folder and
                // debug options.
                GUILayout.Label("Output Folder");
                config.OutputDirectory = GUILayout.TextField(config.OutputDirectory);
                using (new GUILayout.HorizontalScope())
                {
                    if (Utils.GetDefaultOutputDirectory != config.OutputDirectory)
                        changed = true;
                    GUI.enabled = Utils.GetDefaultOutputDirectory != config.OutputDirectory;

                    using (new GUILayout.HorizontalScope())
                    {
                        GUILayout.FlexibleSpace();
                        if (GUILayout.Button("Use Default Folder"))
                        {
                            config.OutputDirectory = Utils.GetDefaultOutputDirectory;
                            changed = true;
                        }
                        GUILayout.FlexibleSpace();
                    }
                    GUI.enabled = true;
                }

                GUILayout.Space(10);
                config.DebugMode = GUILayout.Toggle(config.DebugMode, "Debug Mode");

                GUILayout.Space(10);
                if (changed)
                {
                    using (new GUILayout.HorizontalScope())
                    {
                        GUILayout.FlexibleSpace();
                        bool visible = (int)(Time.realtimeSinceStartup % 3) == 0;
                        if (visible)
                            GUILayout.Label("Current Configuration NOT SAVED", Utils.labelYellowBoldStyle);
                        else
                            GUILayout.Label(" ");
                        GUILayout.FlexibleSpace();
                    }
                }
                // Buttons
                using (new GUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Refresh", GUILayout.Width(100)))
                    {
                        RefreshSlicers();
                    }
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("Visit Website", GUILayout.Width(120)))
                    {
                        OpenUrl(selectedSlicer.HomeUrl);
                    }

                    GUILayout.FlexibleSpace();

                    // Save is always allowed now: this window only configures the
                    // output folder and debug mode. (The app list selection no longer
                    // gates saving, because the executable configuration is gone.)
                    if (GUILayout.Button("Save", GUILayout.Width(100)))
                    {
                        SaveAndClose();
                    }

                    if (GUILayout.Button(changed ? "Cancel" : "Close", GUILayout.Width(100)))
                    {
                        if (changed)
                            config.LoadConfiguration();
                        Close();
                    }
                }

                GUILayout.Space(5);
            }

            if (GUI.enabled)
                GUI.DragWindow();
        }

        private void DrawSlicerButton(SlicerHomeInfo slicerInfo, bool isInstalled)
        {
            var isSelected = selectedSlicer?.Name == slicerInfo.name;

            using (new GUILayout.HorizontalScope(GUI.skin.box))
            {
                // Status indicator
                var statusColor = isInstalled ? "<color=lime>●</color>" : "<color=gray>●</color>";
                GUILayout.Label(statusColor, Utils.labelRichTextStyle, GUILayout.Width(20));

                // Button to select slicer
                var displayText = isSelected ? $"{slicerInfo.name} ✓" : slicerInfo.name;
                var buttonStyle = isSelected ? new GUIStyle(GUI.skin.button)
                { normal = { background = GUI.skin.button.active.background } }
                    : new GUIStyle(GUI.skin.button);

                if (GUILayout.Button(displayText, buttonStyle))
                {
                    SelectSlicer(slicerInfo);
                }
            }
        }

        private void SelectSlicer(SlicerHomeInfo slicerInfo)
        {
            // Find if installed
            var installed = installedSlicers.FirstOrDefault(s => s.Name == slicerInfo.name);

            if (installed != null)
            {
                selectedSlicer = installed;
            }
            else
            {
                // Create a temporary FoundSlicerInfo for uninstalled slicers
                selectedSlicer = new SlicerLocator.FoundSlicerInfo
                {
                    Name = slicerInfo.name,
                    Path = "", // Empty path for uninstalled
                    StartMenuSearchName = "",
                    UseStartMenuSearch = false,
                    HomeUrl = slicerInfo.homeUrl,
                    IsFound = false
                };
            }

            config.SelectedSlicerName = slicerInfo.name;
            config.SelectedSlicerPath = installed?.Path ?? "";
            config.SelectedSlicerStartMenuSearch = installed?.StartMenuSearchName ?? "";
            config.UseStartMenuSearchForSlicer = installed?.UseStartMenuSearch ?? false;

            changed = true;
        }

        private void RefreshSlicers()
        {
            installedSlicers = SlicerLocator.FindInstalledSlicers();

            // Re-select the current slicer if it's still installed
            if (!string.IsNullOrEmpty(config.SelectedSlicerName))
            {
                var stillInstalled = installedSlicers.FirstOrDefault(s => s.Name == config.SelectedSlicerName);
                if (stillInstalled != null)
                {
                    selectedSlicer = stillInstalled;
                }
                else
                {
                    selectedSlicer = null;
                }
            }
        }

        private void SaveAndClose()
        {
            // The app-list selection is no longer part of what this window configures
            // (the 3D-app executable section was removed -- see ViewerLauncher), so
            // saving is unconditional: output folder + debug mode.
            config.SaveConfiguration();
            ScreenMessages.PostScreenMessage("Configuration saved", 5f, ScreenMessageStyle.UPPER_CENTER);
            Close();
        }

        public void Open()
        {
            RefreshSlicers();
            showWindow = true;
        }

        public static void Close()
        {
            showWindow = false;
            SlicerConfigurationWindow win = FindObjectOfType<SlicerConfigurationWindow>();
            if (win != null)
                Destroy(win);

        }

        public bool IsOpen()
        {
            return showWindow;
        }

        private void OpenUrl(string url)
        {
            if (!string.IsNullOrEmpty(url))
            {
                Application.OpenURL(url);
            }
        }

        public SlicerConfiguration GetConfiguration()
        {
            return config;
        }
    }
}