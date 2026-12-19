using System;
using System.IO;

using static Kerbal_Glb_Exporter.KerbalGlbExporter_ToolbarRegistration;

namespace Kerbal_Glb_Exporter
{
    /// <summary>
    /// Persisted exporter settings (output folder, debug mode).
    ///
    /// RENAMED FROM "SlicerConfiguration"
    /// ----------------------------------
    /// This class carried the "slicer" name from the original Kerbal-3D-Exporter,
    /// where the configuration was mostly about picking a slicer executable.
    /// This fork exports GLB visual models and opens them with the OS default
    /// .glb app, so there is no viewer/slicer selection left: all that remains
    /// here is the output folder and the debug toggle. The on-disk config file
    /// and node were renamed along with the class; an old SlicerConfiguration.cfg
    /// is migrated once (see MigrateLegacyConfig) so saved settings survive.
    /// </summary>
    public class GlbExporterConfiguration
    {
        private const string CONFIG_NODE = "GlbExporterConfiguration";
        private const string LEGACY_CONFIG_NODE = "SlicerConfiguration";

        private static readonly string ConfigFile = Utils.GetConfigFilePath;

        public bool DebugMode { get; set; }

        public string OutputDirectory { get; set; } = "";

        /// <summary>
        /// Save the configuration to PluginData.
        /// </summary>
        public void SaveConfiguration()
        {
            Log.Info("Saving exporter configuration");

            ConfigNode root = new ConfigNode();
            ConfigNode node = root.AddNode(CONFIG_NODE);

            node.AddValue(nameof(DebugMode), DebugMode);
            node.AddValue(nameof(OutputDirectory), OutputDirectory);

            Directory.CreateDirectory(Path.GetDirectoryName(ConfigFile));

            root.Save(ConfigFile);
        }

        /// <summary>
        /// Load the configuration from PluginData. Falls back to the legacy
        /// SlicerConfiguration.cfg for users updating from an older build.
        /// </summary>
        public void LoadConfiguration()
        {
            Log.Info("Loading exporter configuration");

            ConfigNode node = ReadConfigNode(ConfigFile);

            if (node == null)
            {
                // One-time migration: pick up the old file if the new one doesn't exist yet.
                string legacyFile = Utils.GetLegacyConfigFilePath;
                node = ReadConfigNode(legacyFile);
                if (node != null)
                {
                    Log.Info("Migrating legacy SlicerConfiguration.cfg");
                    SaveConfiguration();
                }
            }

            if (node == null)
            {
                OutputDirectory = Utils.GetDefaultOutputDirectory;
                return;
            }

            DebugMode = bool.TryParse(node.GetValue(nameof(DebugMode)), out bool debugMode) && debugMode;

            OutputDirectory = node.GetValue(nameof(OutputDirectory)) ?? "";
            if (string.IsNullOrEmpty(OutputDirectory))
                OutputDirectory = Utils.GetDefaultOutputDirectory;
        }

        private static ConfigNode ReadConfigNode(string file)
        {
            if (!File.Exists(file))
                return null;

            ConfigNode root = ConfigNode.Load(file);
            if (root == null)
                return null;

            // Try the current node name first, then the legacy one.
            ConfigNode node = root.GetNode(CONFIG_NODE) ?? root.GetNode(LEGACY_CONFIG_NODE);
            return node;
        }

        /// <summary>
        /// Reset to defaults and remove the config file.
        /// </summary>
        public void Clear()
        {
            DebugMode = false;
            OutputDirectory = Utils.GetDefaultOutputDirectory;

            if (File.Exists(ConfigFile))
                File.Delete(ConfigFile);
        }
    }
}