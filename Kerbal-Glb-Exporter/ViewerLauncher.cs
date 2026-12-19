using System;
using System.Diagnostics;
using System.IO;

using static Kerbal_Glb_Exporter.KerbalGlbExporter_ToolbarRegistration;

namespace Kerbal_Glb_Exporter
{
    /// <summary>
    /// Opens the exported GLB with the OS default handler, or reveals it in Explorer.
    ///
    /// WHY THIS GOT SIMPLER
    /// ---------------------
    /// The original Kerbal-3D-Exporter let users configure a specific slicer/windower
    /// executable (with Start Menu search fallback). For a GLB visual model that whole
    /// configuration surface turned out to be the wrong shape: Windows already knows
    /// which app opens .glb (the user sets that once in the Settings app), and the
    /// "configured exe" path could never address Microsoft Store apps anyway (they
    /// have no .exe on disk). So the flow is now exactly two buttons:
    ///   1. "Open 3D app after export" -- Process.Start(file) with shell execute,
    ///      i.e. "open with the default app", which handles .glb handlers including
    ///      Store-registered ones because the OS resolves the file association.
    ///   2. "Open folder after export" -- reveals the .glb in Explorer with the file
    ///      selected, for anyone who prefers picking the app manually every time.
    /// </summary>
    internal static class ViewerLauncher
    {
        /// <summary>
        /// Opens the model with the OS default .glb application. Never throws: a
        /// failure is reported through status and the log, because losing an already
        /// completed export to a launcher error would be absurd.
        /// </summary>
        public static void OpenWithDefaultApp(string modelFile, Action<string> status)
        {
            try
            {
                if (string.IsNullOrEmpty(modelFile) || !File.Exists(modelFile))
                {
                    Status(status, "Model was not opened because the file does not exist.");
                    return;
                }

                Process.Start(modelFile);
                Status(status, "Opened the model with the default 3D app.");
            }
            catch (Exception ex)
            {
                Log.Error("Failed to open model with the default app: " + ex);
                Status(status, "Could not open the model automatically. Tip: set the default .glb app in Windows Settings, or use \"Open Folder\".");
            }
        }

        /// <summary>
        /// Reveals the exported file in Windows Explorer with it selected.
        /// </summary>
        public static void OpenFolder(string modelFile, Action<string> status)
        {
            try
            {
                if (string.IsNullOrEmpty(modelFile) || !File.Exists(modelFile))
                {
                    Status(status, "Folder was not opened because the file does not exist.");
                    return;
                }

                // /select,"path" opens the PARENT folder with the file highlighted.
                // explorer.exe always exists, so no association is involved here.
                Process.Start("explorer.exe", "/select,\"" + modelFile + "\"");
                Status(status, "Opened the output folder in Explorer.");
            }
            catch (Exception ex)
            {
                Log.Error("Failed to open the output folder: " + ex);
                Status(status, "Could not open the output folder. See KSP log.");
            }
        }

        private static void Status(Action<string> status, string message)
        {
            if (status != null)
                status(message);
        }
    }
}