namespace Kerbal_Glb_Exporter
{
    /// <summary>
    /// The pipeline stages. This fork exports GLB only (a visual model for Blender and
    /// other 3D modelling apps); the print-oriented formats (STL/OBJ/3MF/STEP) were
    /// removed in favour of the Kerbal-3D-Exporter original, which stays the printing mod.
    /// </summary>
    internal enum ExportStage
    {
        Validate,
        PrepareOutput,
        RecordAnimations,
        RefreshEngineList,
        SetShroudVisibility,
        WritePartDiagnostics,
        CollectVisualScene,
        WriteGlb,
        RestoreShroudVisibility,
        OpenViewer,
        Finished,
        Failed,
        Cancelled
    }
}