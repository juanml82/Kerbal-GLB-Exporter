using System.IO;

using static Kerbal_Glb_Exporter.KerbalGlbExporter_ToolbarRegistration;

namespace Kerbal_Glb_Exporter
{
    /// <summary>
    /// Writes the small companion text file that explains the GLB export. The GLB is the
    /// ONLY format this mod produces: it is a visual model for Blender and other 3D
    /// modelling apps, not a 3D-printing pipeline (the Kerbal-3D-Exporter original covers
    /// printing). The text is intentionally short.
    /// </summary>
    internal static class InstructionWriter
    {
        public static void Write(string file, string modelFile)
        {
            using (StreamWriter sw = new StreamWriter(file))
            {
                sw.WriteLine("Kerbal GLB Exporter - Next Steps");
                sw.WriteLine("================================");
                sw.WriteLine();
                sw.WriteLine("Model file:");
                sw.WriteLine(modelFile);
                sw.WriteLine();
                sw.WriteLine("Units:");
                sw.WriteLine("The GLB export is written in METERS, KSP's native unit, at 1:1 scale.");
                sw.WriteLine("In Blender, 1 scene unit = 1 meter, so a 30 m rocket is 30 units tall.");
                sw.WriteLine("Most other 3D modelling apps import glTF/glB in the same way.");
                sw.WriteLine();
                sw.WriteLine("Recommended next steps:");
                sw.WriteLine("1. In Blender: File > Import > glTF 2.0 (.glb/.gltf) and select this file.");
                sw.WriteLine("   Most other 3D apps (MeshLab, 3ds Max, Maya, etc.) import .glb natively too.");
                sw.WriteLine("2. The craft arrives under a single node named after the craft: grab that node to");
                sw.WriteLine("   move/rotate the whole vessel. Every part is a sibling node directly under it,");
                sw.WriteLine("   with sub-nodes for animated pieces (solar panels, radiators, legs, bays) in their");
                sw.WriteLine("   CURRENT pose.");
                sw.WriteLine("   If animations were recorded in game, they are included as standard glTF");
                sw.WriteLine("   animation clips: in Blender open the Dope Sheet / NLA Editor and scrub.");
                sw.WriteLine("3. Materials carry base color textures, roughness/metallic hints, and emissive glow.");
                sw.WriteLine("   Textures are embedded in the .glb, so the single file is all you need.");
                sw.WriteLine("4. Lights from the craft (if enabled) import as point/spot/directional lights;");
                sw.WriteLine("   Blender's Eevee or Cycles will show them. Add an HDRI or sun for full realism.");
                sw.WriteLine("5. To re-pose animated parts, rotate their nodes in the outliner/viewport gizmo.");
                sw.WriteLine();
                sw.WriteLine("Notes:");
                sw.WriteLine("This is a VISUAL model. It is not cleaned for watertight 3D printing;");
                sw.WriteLine("for print-ready exports, use the Kerbal-3D-Exporter mod.");
            }

            Log.Info("Wrote instructions: " + file);
        }
    }
}