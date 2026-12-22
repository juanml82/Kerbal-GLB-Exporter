using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

namespace Kerbal_Glb_Exporter
{
    /// <summary>
    /// Writes a VisualScene as a binary glTF 2.0 file (.glb).
    ///
    /// Written from scratch against the glTF 2.0 specification rather than pulled from a
    /// library, for the same reason the rest of this exporter is dependency-free: KSP mods
    /// are deployed as a single DLL into someone else's game, and a third-party glTF library
    /// is one more thing to download, version-match, and keep in sync. The subset of glTF
    /// needed here -- nodes, meshes, PBR materials, embedded PNG textures, punctual lights --
    /// is small and fully specified, so a hand-rolled writer is both smaller and easier to
    /// audit than an integration.
    ///
    /// Layout of the file:
    ///   12-byte header (magic, version, length)
    ///   JSON chunk  (padded with spaces to 4 bytes)
    ///   BIN chunk   (padded with zero bytes to 4 bytes)
    ///
    /// Extensions used:
    ///   KHR_materials_emissive_strength  -- core glTF clamps emissiveFactor to 1.0, which
    ///       makes glowing engine disks and lit windows look dull. This extension lifts the
    ///       clamp for viewers that support it (Blender's glTF importer does).
    ///   KHR_lights_punctual              -- point/spot/directional lights.
    ///
    /// Coordinate convention: positions and normals stored in VisualVertex are ALREADY in
    /// glTF space (right-handed Y-up). This writer performs no axis conversion whatsoever;
    /// the collector's responsibility. glTF is right-handed and counter-clockwise-front-
    /// facing, and so is the data the collector produces, so winding is preserved by
    /// construction (the collector negates Unity's Z once, at the single point every vertex
    /// passes through -- see VisualSceneCollector).
    /// </summary>
    internal static class GlbWriter
    {
        private const uint GLB_MAGIC = 0x46546C67; // "glTF"
        private const uint GLB_VERSION = 2;

        // glTF bufferView targets
        private const int TARGET_ARRAY_BUFFER = 34962;
        private const int TARGET_ELEMENT_ARRAY_BUFFER = 34963;

        // Accessor component types (only the ones this writer emits)
        private const int COMPONENT_UNSIGNED_INT = 5125;
        private const int COMPONENT_FLOAT = 5126;

        // Accessor types
        private const string TYPE_SCALAR = "SCALAR";
        private const string TYPE_VEC2 = "VEC2";
        private const string TYPE_VEC3 = "VEC3";
        private const string TYPE_MAT4 = "MAT4";

        public static void Write(string file, VisualScene scene)
        {
            if (scene == null)
                throw new ArgumentNullException("scene");

            Document doc = new Document();
            BuildGltf(doc, scene);

            string json = doc.ToJson();
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            byte[] binBytes = doc.Buffer.ToArray();

            // Both chunks are padded to 4-byte alignment: the JSON chunk with 0x20 (space,
            // which is valid JSON whitespace), the BIN chunk with 0x00.
            int jsonPadded = Align4(jsonBytes.Length);
            int binPadded = Align4(binBytes.Length);

            using (FileStream fs = new FileStream(file, FileMode.Create, FileAccess.Write))
            using (BinaryWriter w = new BinaryWriter(fs))
            {
                // Header: magic, version, total length.
                // Note: BinaryWriter has no overloads for uint, so the magic/version
                // constants are written through their underlying 4-byte form.
                w.Write(BitConverter.GetBytes(GLB_MAGIC));
                w.Write(BitConverter.GetBytes(GLB_VERSION));
                w.Write(12 + 8 + jsonPadded + 8 + binPadded);

                // JSON chunk.
                w.Write(jsonPadded);
                w.Write((uint)0x4E4F534A); // "JSON"
                w.Write(jsonBytes);
                for (int i = jsonBytes.Length; i < jsonPadded; i++)
                    w.Write((byte)0x20);

                // BIN chunk.
                w.Write(binPadded);
                w.Write((uint)0x004E4942); // "BIN\0"
                w.Write(binBytes);
                for (int i = binBytes.Length; i < binPadded; i++)
                    w.Write((byte)0x00);
            }
        }

        private static int Align4(int n)
        {
            return (n + 3) & ~3;
        }

        private static float Clamp01(float v)
        {
            if (v < 0f) return 0f;
            if (v > 1f) return 1f;
            if (float.IsNaN(v)) return 0f;
            return v;
        }

        // -----------------------------------------------------------------
        // glTF document construction
        // -----------------------------------------------------------------

        private sealed class Document
        {
            public readonly MemoryStream Buffer = new MemoryStream();
            public readonly List<object> Buffers = new List<object>();
            public readonly List<object> BufferViews = new List<object>();
            public readonly List<object> Accessors = new List<object>();
            public readonly List<object> Images = new List<object>();
            // The root "samplers" array is exclusively for TEXTURE samplers
            // (magFilter/minFilter) per the glTF 2.0 spec. Animation samplers must NOT
            // go here -- they live inside each animation's own "samplers" array (see
            // BuildAnimations); the Khronos validator rejects animation sampler fields
            // in the root array.
            public readonly List<object> TextureSamplers = new List<object>();
            public readonly List<object> Textures = new List<object>();
            public readonly List<object> Materials = new List<object>();
            public readonly List<object> Meshes = new List<object>();
            public readonly List<object> Nodes = new List<object>();
            public readonly List<object> Lights = new List<object>();
            public readonly List<object> Animations = new List<object>();
            public readonly List<object> Scenes = new List<object>();
            public readonly List<object> ExtensionsUsed = new List<object>();

            /// <summary>
            /// Set by BuildMaterials when KHR_materials_emissive_strength is emitted on
            /// at least one material. extensionsUsed must only list extensions actually
            /// present in the document; some strict importers complain about declared-
            /// but-unused extensions.
            /// </summary>
            public bool EmissiveStrengthEmitted;

            public string ToJson()
            {
                StringBuilder sb = new StringBuilder(1 << 16);
                WriteObject(sb, BuildRoot(), 0);
                return sb.ToString();
            }

            private object BuildRoot()
            {
                var root = new Dictionary<string, object>();
                root["asset"] = new Dictionary<string, object>
                {
                    { "version", "2.0" },
                    { "generator", "Kerbal-Glb-Exporter" }
                };

                if (ExtensionsUsed.Count > 0)
                    root["extensionsUsed"] = ExtensionsUsed;

                if (Buffers.Count > 0) root["buffers"] = Buffers;
                if (BufferViews.Count > 0) root["bufferViews"] = BufferViews;
                if (Accessors.Count > 0) root["accessors"] = Accessors;
                if (Images.Count > 0) root["images"] = Images;
                if (TextureSamplers.Count > 0) root["samplers"] = TextureSamplers;
                if (Textures.Count > 0) root["textures"] = Textures;
                if (Materials.Count > 0) root["materials"] = Materials;
                if (Meshes.Count > 0) root["meshes"] = Meshes;
                if (Nodes.Count > 0) root["nodes"] = Nodes;

                // The lights extension is only emitted when the scene actually has lights.
                // An empty "lights": [] array plus an extensionsUsed entry would be legal
                // but pointless, and some strict importers complain about declared-but-
                // unused extensions.
                if (Lights.Count > 0)
                {
                    var extensionsDict = new Dictionary<string, object>();
                    extensionsDict["KHR_lights_punctual"] = new Dictionary<string, object>
                    {
                        { "lights", Lights }
                    };
                    root["extensions"] = extensionsDict;
                }

                if (Animations.Count > 0)
                    root["animations"] = Animations;

                if (Scenes.Count > 0) root["scenes"] = Scenes;
                root["scene"] = 0;

                return root;
            }

            // ---- minimal JSON writer ------------------------------------
            // Hand-rolled rather than pulled in from a JSON library: the document shape
            // is fixed and simple, and KSP runs on .NET 3.5 where the built-in JSON
            // serializers are awkward. Values accepted: string, bool, int, float,
            // Dictionary<string,object>, List<object>.

            private void WriteObject(StringBuilder sb, object value, int indent)
            {
                if (value is Dictionary<string, object>)
                {
                    WriteDictionary(sb, (Dictionary<string, object>)value, indent);
                }
                else if (value is List<object>)
                {
                    WriteList(sb, (List<object>)value, indent);
                }
                else if (value is string)
                {
                    WriteString(sb, (string)value);
                }
                else if (value is char)
                {
                    // A lone char arrives boxed as object. Serialize it as a 1-char
                    // JSON string rather than failing.
                    WriteString(sb, ((char)value).ToString());
                }
                else if (value is int || value is float || value is double ||
                         value is bool || value == null)
                {
                    WriteValue(sb, value);
                }
                else if (value is System.Collections.IEnumerable)
                {
                    // Any other list/array type (e.g. List<int> for node indices and
                    // accessor min/max arrays). C# generics are invariant, so List<int>
                    // is NOT a List<object>. IMPORTANT: strings and chars are
                    // IEnumerable<char>, so they MUST be handled above this branch or
                    // they would be shredded into per-character arrays.
                    var items = new List<object>();
                    foreach (object item in (System.Collections.IEnumerable)value)
                        items.Add(item);
                    WriteList(sb, items, indent);
                }
                else
                {
                    WriteValue(sb, value);
                }
            }

            private void WriteDictionary(StringBuilder sb, Dictionary<string, object> dict, int indent)
            {
                sb.Append('{');
                bool first = true;
                foreach (KeyValuePair<string, object> kv in dict)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    AppendNewline(sb, indent + 1);
                    WriteString(sb, kv.Key);
                    sb.Append(':');
                    sb.Append(' ');
                    WriteObject(sb, kv.Value, indent + 1);
                }
                AppendNewline(sb, indent);
                sb.Append('}');
            }

            private void WriteList(StringBuilder sb, List<object> list, int indent)
            {
                sb.Append('[');
                bool first = true;
                foreach (object item in list)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    AppendNewline(sb, indent + 1);
                    WriteObject(sb, item, indent + 1);
                }
                AppendNewline(sb, indent);
                sb.Append(']');
            }

            private void AppendNewline(StringBuilder sb, int indent)
            {
                sb.Append('\n');
                for (int i = 0; i < indent; i++)
                    sb.Append("  ");
            }

            private void WriteValue(StringBuilder sb, object value)
            {
                if (value is bool)
                {
                    sb.Append((bool)value ? "true" : "false");
                }
                else if (value is double)
                {
                    double d = (double)value;
                    if (double.IsNaN(d) || double.IsInfinity(d))
                        d = 0d;
                    sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
                }
                else if (value is int || value is long || value is short || value is byte ||
                         value is uint || value is ushort || value is sbyte)
                {
                    // Any integral type: JSON numbers have no integral subtype.
                    sb.Append(Convert.ToInt64(value, CultureInfo.InvariantCulture)
                        .ToString(CultureInfo.InvariantCulture));
                }
                else if (value is float)
                {
                    float f = (float)value;
                    if (float.IsNaN(f) || float.IsInfinity(f))
                        f = 0f;
                    // glTF numbers: no exponent form needed at our precision, and round-
                    // tripping through "R" keeps floats exact without trailing noise.
                    sb.Append(f.ToString("R", CultureInfo.InvariantCulture));
                }
                else if (value == null)
                {
                    sb.Append("null");
                }
                else
                {
                    throw new NotSupportedException("Unsupported JSON value type: " + value.GetType());
                }
            }

            private void WriteString(StringBuilder sb, string s)
            {
                sb.Append('"');
                foreach (char c in s)
                {
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\b': sb.Append("\\b"); break;
                        case '\f': sb.Append("\\f"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < 0x20)
                            {
                                sb.Append("\\u");
                                sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                            }
                            else
                            {
                                sb.Append(c);
                            }
                            break;
                    }
                }
                sb.Append('"');
            }
        }

        // -----------------------------------------------------------------
        // Buffer helpers
        // -----------------------------------------------------------------

        private sealed class BufferWrite
        {
            public readonly Document Doc;
            private readonly long StartOffset;

            public BufferWrite(Document doc)
            {
                Doc = doc;
                StartOffset = doc.Buffer.Length;
            }

            public long Length
            {
                get { return Doc.Buffer.Length - StartOffset; }
            }

            /// <summary>
            /// Appends bytes and returns the bufferView index, padded to 4 bytes.
            /// </summary>
            public int AddBufferView(byte[] data, int target)
            {
                // glTF requires every bufferView to start at a 4-byte aligned offset.
                PadTo4();
                long offset = Doc.Buffer.Length;
                Doc.Buffer.Write(data, 0, data.Length);
                PadTo4();

                var view = new Dictionary<string, object>
                {
                    { "buffer", 0 },
                    { "byteOffset", (int)offset },
                    { "byteLength", data.Length }
                };
                if (target != 0)
                    view["target"] = target;

                Doc.BufferViews.Add(view);
                return Doc.BufferViews.Count - 1;
            }

            private void PadTo4()
            {
                long pad = (4 - (Doc.Buffer.Length % 4)) % 4;
                for (int i = 0; i < pad; i++)
                    Doc.Buffer.WriteByte(0);
            }
        }

        // -----------------------------------------------------------------
        // Main build
        // -----------------------------------------------------------------

        private static void BuildGltf(Document doc, VisualScene scene)
        {
            BufferWrite bw = new BufferWrite(doc);

            // A single buffer holding everything. glTF allows multiple buffers; one is
            // simpler and the GLB container requires the BIN chunk to be a single blob
            // anyway once embedded.
            doc.Buffers.Add(new Dictionary<string, object> { { "byteLength", 0 } }); // patched below

            BuildTextures(doc, bw, scene);

            // Sanitize BEFORE materials are emitted: a material whose baseColorTexture
            // is assigned to a primitive of a UV-less mesh is illegal glTF (the texture
            // binding needs TEXCOORD_0), and strict validators reject it with
            // MESH_PRIMITIVE_TOO_FEW_TEXCOORDS. Some KSP effect/placeholder meshes have
            // no UVs at all; for those the texture is dropped and the material keeps its
            // flat color, which renders fine.
            SanitizeTexturedMaterials(scene);

            BuildMaterials(doc, scene);
            BuildMeshes(doc, bw, scene);
            List<int> sceneNodeIndices = BuildNodes(doc, bw, scene);
            BuildLights(doc, scene);
            BuildAnimations(doc, bw, scene);

            doc.Scenes.Add(new Dictionary<string, object>
            {
                { "name", scene.CraftName },
                { "nodes", sceneNodeIndices }
            });

            // Patch the buffer byteLength now that everything has been written.
            var bufferDict = (Dictionary<string, object>)doc.Buffers[0];
            bufferDict["byteLength"] = (int)bw.Length;

            // extensionsUsed must only list extensions actually present in the document.
            // Emissive strength is emitted only on materials that need it; the writer
            // tracks that with this flag rather than guessing from the scene, because a
            // material's boost can be clamped away (see BuildMaterials).
            if (doc.EmissiveStrengthEmitted)
                doc.ExtensionsUsed.Add("KHR_materials_emissive_strength");
            if (scene.Lights.Count > 0)
                doc.ExtensionsUsed.Add("KHR_lights_punctual");
        }

        /// <summary>
        /// Keeps UV-less primitives legal: glTF requires every texture binding to have
        /// a matching TEXCOORD_0 attribute on the primitive, and strict validators
        /// reject a textured material on a UV-less mesh (MESH_PRIMITIVE_TOO_FEW_TEXCOORDS).
        ///
        /// This used to STRIP the texture bindings from the whole material -- which
        /// destroyed textured meshes that merely SHARE the material with a UV-less one
        /// (the MK2 cockpit: its hull and its IndicatorLights lamp clones shared one
        /// material, so the hull exported as a flat white shell). It now SPLITS: only
        /// the UV-less primitives are re-pointed at a texture-free clone, and the
        /// textured original stays for everyone else.
        /// </summary>
        private static void SanitizeTexturedMaterials(VisualScene scene)
        {
            // SPLIT instead of strip: a material shared between a UV-carrying mesh
            // and a UV-less one (the MK2 cockpit: hull + UV-less IndicatorLights
            // lamp clones) used to lose its textures ENTIRELY, rendering the hull
            // as a flat shell. Now only the UV-less primitives are re-pointed at a
            // texture-free CLONE of the material; the textured original stays for
            // everyone else. The clone is appended to scene.Materials, whose index
            // is exactly its glTF material index (BuildMaterials emits one glTF
            // material per scene material, in order).
            for (int m = 0; m < scene.Meshes.Count; m++)
            {
                VisualMesh mesh = scene.Meshes[m];
                if (mesh == null || mesh.HasUVs)
                    continue;

                for (int p = 0; p < mesh.Primitives.Count; p++)
                {
                    VisualPrimitive prim = mesh.Primitives[p];
                    if (prim == null || prim.MaterialIndex < 0 || prim.MaterialIndex >= scene.Materials.Count)
                        continue;

                    VisualMaterial src = scene.Materials[prim.MaterialIndex];
                    if (src == null)
                        continue;

                    // Already texture-free (or never textured): nothing to split.
                    if (src.BaseColorTextureIndex < 0 && src.EmissiveTextureIndex < 0 &&
                        src.RoughnessTextureIndex < 0 && src.NormalTextureIndex < 0)
                        continue;

                    VisualMaterial clone = new VisualMaterial();
                    clone.Name = src.Name;
                    clone.R = src.R; clone.G = src.G; clone.B = src.B; clone.A = src.A;
                    clone.Roughness = src.Roughness;
                    clone.Metallic = src.Metallic;
                    clone.ER = src.ER; clone.EG = src.EG; clone.EB = src.EB;
                    clone.EmissiveStrength = src.EmissiveStrength;
                    clone.FullBrightEmissive = src.FullBrightEmissive;
                    clone.IsGlass = src.IsGlass;
                    clone.IsCutoutGlass = src.IsCutoutGlass;
                    // All texture bindings deliberately NOT copied: a UV-less
                    // primitive must not carry any (MESH_PRIMITIVE_TOO_FEW_TEXCOORDS).

                    scene.Materials.Add(clone);
                    prim.MaterialIndex = scene.Materials.Count - 1;

                    Debug.Log("[KerbalGlbExporter] Split UV-less primitive off material '" +
                        src.Name + "' into a texture-free clone (mesh '" + mesh.Name + "').");
                }
            }
        }
        // ---- textures ----------------------------------------------------

        private static void BuildTextures(Document doc, BufferWrite bw, VisualScene scene)
        {
            // One sampler shared by all textures: linear filtering with mipmaps. KSP UVs
            // are in 0..1 and wrap semantics are the viewer's business; the default
            // (REPEAT) is left unset rather than forcing CLAMP_TO_EDGE, because some KSP
            // part textures legitimately tile.
            //
            // NOTE: minFilter LINEAR_MIPMAP_LINEAR requires mipmap completion. PNG has no
            // mipmaps, so the viewer generates them at import; Blender's glTF importer
            // does this, and so do the common runtimes. If a strict viewer complains,
            // dropping minFilter to LINEAR (9728) is the one-line fallback.
            doc.TextureSamplers.Add(new Dictionary<string, object>
            {
                { "magFilter", 9729 }, // LINEAR
                { "minFilter", 9987 }  // LINEAR_MIPMAP_LINEAR
            });

            // scene.Textures indices MUST stay in sync with doc.Textures indices, because
            // materials reference textures by scene index. A texture that fails to embed
            // (null/empty PNG) is therefore still given a slot -- pointing at a 1x1
            // transparent placeholder image -- so every material's index remains valid.
            // Skipping the slot entirely would shift every later texture and silently
            // re-map materials to the wrong images.
            for (int i = 0; i < scene.Textures.Count; i++)
            {
                VisualTexture tex = scene.Textures[i];

                int imageIndex;
                if (tex != null && tex.PngBytes != null && tex.PngBytes.Length > 0)
                {
                    int viewIndex = bw.AddBufferView(tex.PngBytes, 0);

                    var image = new Dictionary<string, object>
                    {
                        { "bufferView", viewIndex },
                        { "mimeType", "image/png" }
                    };
                    if (!string.IsNullOrEmpty(tex.Name))
                        image["name"] = tex.Name;

                    doc.Images.Add(image);
                    imageIndex = doc.Images.Count - 1;
                }
                else
                {
                    // Placeholder: a single transparent pixel. Legal PNG, tiny, and it
                    // keeps the texture/material index mapping intact.
                    doc.Images.Add(new Dictionary<string, object>
                    {
                        { "bufferView", AddTransparentPixelView(bw) },
                        { "mimeType", "image/png" },
                        { "name", "placeholder" }
                    });
                    imageIndex = doc.Images.Count - 1;
                }

                doc.Textures.Add(new Dictionary<string, object>
                {
                    { "sampler", 0 },
                    { "source", imageIndex }
                });
            }
        }

        // 68-byte 1x1 transparent PNG (signature + IHDR + IDAT + IEND), used as the
        // placeholder image when a texture fails to embed. Hand-built rather than
        // assembled at runtime from zlib output, because the IDAT for a single transparent
        // pixel is a fixed, known byte sequence and hard-coding it avoids pulling in a
        // compression dependency for one tiny image. CRCs verified against a reference
        // PNG encoder.
        private static readonly byte[] TransparentPixelPng = new byte[]
        {
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, // PNG signature
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52, // IHDR length + "IHDR"
            0x00, 0x00, 0x00, 0x01, // width  = 1
            0x00, 0x00, 0x00, 0x01, // height = 1
            0x08, 0x06, 0x00, 0x00, 0x00, // 8-bit RGBA, no interlace
            0x1F, 0x15, 0xC4, 0x89, // IHDR CRC
            0x00, 0x00, 0x00, 0x0B, 0x49, 0x44, 0x41, 0x54, // IDAT length (11) + "IDAT"
            0x78, 0xDA, 0x63, 0x60, 0x00, 0x02, 0x00, 0x00, 0x05, 0x00, 0x01, // zlib: single transparent pixel
            0xE9, 0xFA, 0xDC, 0xD8, // IDAT CRC
            0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, // IEND length + "IEND"
            0xAE, 0x42, 0x60, 0x82  // IEND CRC
        };

        private static int AddTransparentPixelView(BufferWrite bw)
        {
            return bw.AddBufferView(TransparentPixelPng, 0);
        }

        // ---- materials ---------------------------------------------------

        private static void BuildMaterials(Document doc, VisualScene scene)
        {
            for (int i = 0; i < scene.Materials.Count; i++)
            {
                VisualMaterial mat = scene.Materials[i];
                if (mat == null)
                    mat = new VisualMaterial();

                // Glass, TRANSPARENT mode only (opt-in): with the toggle on the
                // collector preserved the texture's real alpha. Materials whose
                // alpha is a CUTOUT MASK (KSP/Alpha/Cutoff _Cutoff -- stock windows)
                // keep base alpha 1: the texture's own holes do the transparency
                // and BLEND respects them. Queue-based glass (no cutout mask)
                // gets a moderate uniform alpha so it reads as glass in Blender's
                // default look. With the toggle OFF everything stays opaque (the
                // faithful default: cockpit interiors are not exported) and only
                // carries the " [glass]" name marker above.
                if (mat.IsGlass && mat.A >= 1f && mat.BaseColorTextureHasAlpha && !mat.IsCutoutGlass)
                    mat.A = 0.35f;

                var pbr = new Dictionary<string, object>
                {
                    { "baseColorFactor", new List<object> { mat.R, mat.G, mat.B, mat.A } },
                    { "metallicFactor", mat.Metallic },
                    { "roughnessFactor", mat.Roughness }
                };

                var material = new Dictionary<string, object>();
                if (!string.IsNullOrEmpty(mat.Name))
                    material["name"] = mat.Name;

                // Glass marker: glass materials (detected by Unity render queue in
                // the collector) always carry a " [glass]" suffix, whether or not
                // they export transparent. Cockpit interiors are never exported,
                // so opaque windows are the faithful default -- the suffix exists
                // so the user can find every glass material in Blender's material
                // list at a glance and retint / make reflective / delete it.
                if (mat.IsGlass)
                    material["name"] = material.ContainsKey("name")
                        ? (string)material["name"] + " [glass]"
                        : "glass";

                // Emissive handling, with two validator constraints in mind:
                //  1. emissiveFactor must live at the MATERIAL level, not inside
                //     pbrMetallicRoughness (the Khronos validator flags the nested
                //     form as an unexpected property).
                //  2. KHR_materials_emissive_strength with a zero/absent emissive
                //     factor is pointless (warns), and factors above 1.0 are clamped
                //     by core glTF -- so the boost only makes sense together with a
                //     non-zero factor.
                //
                // KSP's glow materials (indicator lamps, cockpit instrument panels)
                // often have a STRONG emissive color but no emissive TEXTURE: the
                // glow lives in the color alone. Emitting such a material WITHOUT
                // its emissiveFactor made it render flat white in viewers that
                // ignore the invalid nested placement used by older builds -- the
                // emissiveFactor must always be emitted when non-zero.
                //
                // The in-game shaders MASK the emissive with a texture (only the
                // instrument cluster glows), and the collector exports that mask as
                // the material's emissiveTexture. glTF then multiplies
                // emissiveFactor * emissiveTexture per texel -- exactly the in-game
                // behavior -- so the full-strength factor is CORRECT when the mask
                // is present. WITHOUT a mask (plain glow materials: indicator lamps,
                // lamp clones whose glow is a flat color), a full-strength uniform
                // emissive saturates the whole part in Blender -- the "white
                // cockpit" symptom. Those keep the KHR strength boost (they are tiny
                // light sources, full glow is the point); textured parts without a
                // mask get a slight attenuation so any residual uniform glow does
                // not wash out the albedo.
                bool hasEmissiveMask = mat.EmissiveTextureIndex >= 0 &&
                    mat.EmissiveTextureIndex < doc.Textures.Count;

                float er = Clamp01(mat.ER);
                float eg = Clamp01(mat.EG);
                float eb = Clamp01(mat.EB);
                bool hasEmissive = er > 0f || eg > 0f || eb > 0f;

                if (hasEmissive && !hasEmissiveMask && mat.BaseColorTextureIndex >= 0)
                {
                    // Textured part with NO emissive mask: attenuate the uniform glow.
                    // Materials that arrived with a full-bright emissive color (TU's
                    // _EmissiveColor with nonzero alpha) are exempt: their glow IS
                    // the material's in-game identity (lit strips, lamps), and the
                    // attenuation was a heuristic for RESIDUAL glow on stock parts.
                    const float TEXTURED_EMISSIVE_ATTENUATION = 0.15f;
                    if (!mat.FullBrightEmissive)
                    {
                        er *= TEXTURED_EMISSIVE_ATTENUATION;
                        eg *= TEXTURED_EMISSIVE_ATTENUATION;
                        eb *= TEXTURED_EMISSIVE_ATTENUATION;
                    }
                }

                if (hasEmissive)
                {
                    material["emissiveFactor"] = new List<object> { er, eg, eb };
                }

                // Emissive mask (glTF emissiveTexture). Modulated by emissiveFactor
                // above, like the in-game shader does with _Emissive.
                if (hasEmissiveMask)
                {
                    material["emissiveTexture"] = new Dictionary<string, object>
                    {
                        { "index", mat.EmissiveTextureIndex }
                    };
                }

                // Base color texture. glTF convention: the texture modulates baseColorFactor,
                // so when a texture is present the factor is set to white -- otherwise every
                // textured part would come out tinted by the material color on top of the
                // texture, which is never what the in-game material meant.
                if (mat.BaseColorTextureIndex >= 0 && mat.BaseColorTextureIndex < doc.Textures.Count)
                {
                    pbr["baseColorFactor"] = new List<object> { 1f, 1f, 1f, mat.A };
                    pbr["baseColorTexture"] = new Dictionary<string, object>
                    {
                        { "index", mat.BaseColorTextureIndex }
                    };
                }

                material["pbrMetallicRoughness"] = pbr;

                // Roughness map (glTF metallicRoughnessTexture). The spec packs
                // roughness in the GREEN channel, metallic in BLUE; the collector
                // built that image from the KSP gloss map's alpha (raw, inverted).
                // The roughnessFactor above MULTIPLIES the texture, so it stays a
                // sane fallback (e.g. the TU _Smoothness scalar) rather than 1.0.
                if (mat.RoughnessTextureIndex >= 0 && mat.RoughnessTextureIndex < doc.Textures.Count)
                {
                    pbr["metallicRoughnessTexture"] = new Dictionary<string, object>
                    {
                        { "index", mat.RoughnessTextureIndex }
                    };
                }

                // Normal map. KSP's _BumpMap is already a tangent-space normal
                // map, so it is referenced as-is with scale 1.0. greenChannel is
                // deliberately NOT set: the spec default is true (OpenGL/+Y),
                // which matches Unity's own import default for bump maps, and a
                // wrong guess would silently invert lighting on every part.
                if (mat.NormalTextureIndex >= 0 && mat.NormalTextureIndex < doc.Textures.Count)
                {
                    material["normalTexture"] = new Dictionary<string, object>
                    {
                        { "index", mat.NormalTextureIndex },
                        { "scale", 1.0 }
                    };
                }

                // Double-sided: KSP parts are frequently single-sided meshes (fairings,
                // radiators, solar panels) that would show holes from behind. glTF's
                // default is already doubleSided=false, so this must be set explicitly.
                material["doubleSided"] = true;

                // Alpha mode: KSP transparency (canopy glass, procedural panel alpha) is
                // carried in the base color alpha. BLEND is the correct mode for it;
                // the default OPAQUE would render transparent parts solid.
                //
                // BLEND is also set whenever the base color texture itself carries an
                // alpha channel that survived extraction -- Textures Unlimited's
                // TU/Transparent shaders multiply the DIFFUSE texture alpha into the
                // surface (o.Alpha = _Opacity * _Color.a * color.a), and the collector
                // preserves those pixels instead of forcing them opaque. Without this,
                // a TU transparent part with a fully opaque _Color would export as
                // alphaMode OPAQUE and Blender would ignore the texture alpha entirely.
                // Opaque parts are safe here: for them the collector forces every
                // texture pixel's alpha to 255, so the flag is only ever set for
                // materials that genuinely blend.
                if (mat.A < 1f || mat.BaseColorTextureHasAlpha)
                    material["alphaMode"] = "BLEND";

                // The strength boost only makes sense WITHOUT an emissive mask: with
                // a mask the in-game look is already reproduced by factor * texture,
                // and boosting on top would over-glow the masked areas.
                if (hasEmissive && !hasEmissiveMask && mat.EmissiveStrength > 1f)
                {
                    material["extensions"] = new Dictionary<string, object>
                    {
                        {
                            "KHR_materials_emissive_strength",
                            new Dictionary<string, object> { { "emissiveStrength", mat.EmissiveStrength } }
                        }
                    };
                }

                // Track whether the extension was ACTUALLY emitted on at least one
                // material, so extensionsUsed never declares it when nothing uses it.
                if (material.ContainsKey("extensions"))
                    doc.EmissiveStrengthEmitted = true;

                doc.Materials.Add(material);
            }
        }

        // ---- meshes ------------------------------------------------------

        private static void BuildMeshes(Document doc, BufferWrite bw, VisualScene scene)
        {
            // scene.Meshes indices must stay in sync with doc.Meshes indices, because nodes
            // reference meshes by scene index. A mesh whose primitives are ALL empty still
            // gets a slot (an empty meshes entry is legal glTF and importers handle it),
            // so a node's mesh index never silently points at a different mesh.
            for (int m = 0; m < scene.Meshes.Count; m++)
            {
                VisualMesh mesh = scene.Meshes[m];
                var primitives = new List<object>();

                for (int p = 0; p < mesh.Primitives.Count; p++)
                {
                    VisualPrimitive prim = mesh.Primitives[p];
                    if (prim.Vertices.Count == 0 || prim.Indices.Count < 3)
                        continue;

                    var primDict = new Dictionary<string, object>();
                    if (prim.MaterialIndex >= 0)
                        primDict["material"] = prim.MaterialIndex;

                    // POSITION. min/max are REQUIRED by the glTF spec for POSITION
                    // accessors; computing them here in the same pass as the buffer write
                    // keeps this to one traversal.
                    var posData = new float[prim.Vertices.Count * 3];
                    var min = new[] { float.MaxValue, float.MaxValue, float.MaxValue };
                    var max = new[] { float.MinValue, float.MinValue, float.MinValue };
                    for (int v = 0; v < prim.Vertices.Count; v++)
                    {
                        VisualVertex vtx = prim.Vertices[v];
                        posData[v * 3] = vtx.X;
                        posData[v * 3 + 1] = vtx.Y;
                        posData[v * 3 + 2] = vtx.Z;
                        if (vtx.X < min[0]) min[0] = vtx.X;
                        if (vtx.Y < min[1]) min[1] = vtx.Y;
                        if (vtx.Z < min[2]) min[2] = vtx.Z;
                        if (vtx.X > max[0]) max[0] = vtx.X;
                        if (vtx.Y > max[1]) max[1] = vtx.Y;
                        if (vtx.Z > max[2]) max[2] = vtx.Z;
                    }

                    // Degenerate bounds (an all-zero mesh, say) would write min > max or
                    // min == max == 0 with NaNs folded in above; clamp to a valid pair.
                    for (int i = 0; i < 3; i++)
                    {
                        if (float.IsInfinity(min[i]) || float.IsNaN(min[i])) min[i] = 0f;
                        if (float.IsInfinity(max[i]) || float.IsNaN(max[i])) max[i] = 0f;
                        if (min[i] > max[i]) { float t = min[i]; min[i] = max[i]; max[i] = t; }
                    }

                    int posView = WriteFloatView(bw, posData);
                    var posAccessor = new Dictionary<string, object>
                    {
                        { "bufferView", posView },
                        { "componentType", COMPONENT_FLOAT },
                        { "count", prim.Vertices.Count },
                        { "type", TYPE_VEC3 },
                        { "min", new List<object> { min[0], min[1], min[2] } },
                        { "max", new List<object> { max[0], max[1], max[2] } }
                    };
                    primDict["attributes"] = new Dictionary<string, object> { { "POSITION", doc.Accessors.Count } };
                    doc.Accessors.Add(posAccessor);

                    // TEXCOORD_0
                    if (prim.HasUVs)
                    {
                        var uvData = new float[prim.Vertices.Count * 2];
                        for (int v = 0; v < prim.Vertices.Count; v++)
                        {
                            uvData[v * 2] = prim.Vertices[v].U;
                            uvData[v * 2 + 1] = prim.Vertices[v].V;
                        }

                        int uvView = WriteFloatView(bw, uvData);
                        doc.Accessors.Add(new Dictionary<string, object>
                        {
                            { "bufferView", uvView },
                            { "componentType", COMPONENT_FLOAT },
                            { "count", prim.Vertices.Count },
                            { "type", TYPE_VEC2 }
                        });
                        ((Dictionary<string, object>)primDict["attributes"])["TEXCOORD_0"] = doc.Accessors.Count - 1;
                    }

                    // NORMAL
                    if (prim.HasNormals)
                    {
                        var normalData = new float[prim.Vertices.Count * 3];
                        for (int v = 0; v < prim.Vertices.Count; v++)
                        {
                            VisualVertex vtx = prim.Vertices[v];
                            float nx = vtx.NX;
                            float ny = vtx.NY;
                            float nz = vtx.NZ;

                            // NORMALIZE ON WRITE. The glTF spec requires NORMAL vectors
                            // to be unit length; the Khronos validator flags anything
                            // else as ACCESSOR_VECTOR3_NON_UNIT (an ERROR, thousands of
                            // instances on KSP parts whose vertex normals carry a
                            // non-unit scale -- magnitude 0.1 was common in the exported
                            // craft), and strict importers can reject the whole file.
                            // KSP's mesh normals are frequently NOT unit (shader-side
                            // normalization hides it in game), so the fix belongs here,
                            // at the single point every normal passes through.
                            // Degenerate (zero) normals keep their zero vector rather
                            // than becoming NaN: a zero normal renders flat but stays
                            // legal-ish, a NaN breaks viewers.
                            float len = (float)Math.Sqrt(nx * nx + ny * ny + nz * nz);
                            if (len > 1e-8f)
                            {
                                nx /= len; ny /= len; nz /= len;
                            }
                            else
                            {
                                nx = 0f; ny = 0f; nz = 0f;
                            }

                            normalData[v * 3] = nx;
                            normalData[v * 3 + 1] = ny;
                            normalData[v * 3 + 2] = nz;
                        }

                        int normalView = WriteFloatView(bw, normalData);
                        doc.Accessors.Add(new Dictionary<string, object>
                        {
                            { "bufferView", normalView },
                            { "componentType", COMPONENT_FLOAT },
                            { "count", prim.Vertices.Count },
                            { "type", TYPE_VEC3 }
                        });
                        ((Dictionary<string, object>)primDict["attributes"])["NORMAL"] = doc.Accessors.Count - 1;
                    }

                    // INDICES
                    var indexData = new byte[prim.Indices.Count * 4];
                    for (int i = 0; i < prim.Indices.Count; i++)
                    {
                        byte[] b = BitConverter.GetBytes(prim.Indices[i]);
                        Array.Copy(b, 0, indexData, i * 4, 4);
                    }

                    int indexView = bw.AddBufferView(indexData, TARGET_ELEMENT_ARRAY_BUFFER);
                    doc.Accessors.Add(new Dictionary<string, object>
                    {
                        { "bufferView", indexView },
                        { "componentType", COMPONENT_UNSIGNED_INT },
                        { "count", prim.Indices.Count },
                        { "type", TYPE_SCALAR }
                    });
                    primDict["indices"] = doc.Accessors.Count - 1;

                    primitives.Add(primDict);
                }

                // NOTE: no early-out for meshes with zero valid primitives. Every
                // scene.Meshes entry must produce exactly one doc.Meshes entry, or node
                // mesh indices shift and point at the wrong mesh. An empty primitives
                // array is legal glTF and renders as nothing.
                var meshDict = new Dictionary<string, object> { { "primitives", primitives } };
                if (!string.IsNullOrEmpty(mesh.Name))
                    meshDict["name"] = mesh.Name;
                doc.Meshes.Add(meshDict);
            }
        }

        private static int WriteFloatView(BufferWrite bw, float[] data)
        {
            byte[] bytes = new byte[data.Length * 4];
            for (int i = 0; i < data.Length; i++)
            {
                byte[] b = BitConverter.GetBytes(data[i]);
                bytes[i * 4] = b[0];
                bytes[i * 4 + 1] = b[1];
                bytes[i * 4 + 2] = b[2];
                bytes[i * 4 + 3] = b[3];
            }
            return bw.AddBufferView(bytes, TARGET_ARRAY_BUFFER);
        }

        // ---- nodes -------------------------------------------------------

        private static List<int> BuildNodes(Document doc, BufferWrite bw, VisualScene scene)
        {
            // The craft hub IS the single scene root and already carries everything:
            // its name, its placement matrix (the pivot at the center of mass) and
            // its children. It is written ONCE, as-is.
            //
            // The extra "craft-level wrapper" this method used to add on top was a
            // DUPLICATE of the hub: AddNode already emitted the hub node (matrix and
            // all), and the wrapper re-parented that same hub under a second node
            // carrying CraftRootMatrix -- which the collector keeps at IDENTITY. The
            // wrapper therefore contributed nothing but an extra level, and because
            // the hub's own matrix ended up applied under it, the pivot landed at
            // the WRONG place in the written file (the hub reported a pivot of
            // (0, 9.95, -12.27) instead of the CoM at the origin -- the "the options
            // do nothing" symptom that survived every collector-side fix). With one
            // root there is nothing to wrap: the scene root list IS the hierarchy.
            if (scene.Roots.Count == 1)
                return new List<int> { AddNode(doc, bw, scene.Roots[0]) };

            // Defensive fallback: several scene roots (only possible if a future
            // feature adds one) still need a single selectable parent for Blender.
            var partRootIndices = new List<int>();
            for (int i = 0; i < scene.Roots.Count; i++)
                partRootIndices.Add(AddNode(doc, bw, scene.Roots[i]));

            var craftNode = new Dictionary<string, object>
            {
                { "name", string.IsNullOrEmpty(scene.CraftName) ? "Craft" : scene.CraftName },
                { "children", partRootIndices }
            };
            if (scene.CraftRootMatrix != null && !IsIdentity(scene.CraftRootMatrix))
            {
                var matrixList = new List<object>(16);
                for (int i = 0; i < 16; i++)
                    matrixList.Add(scene.CraftRootMatrix[i]);
                craftNode["matrix"] = matrixList;
            }
            doc.Nodes.Add(craftNode);

            return new List<int> { doc.Nodes.Count - 1 };
        }

        private static int AddNode(Document doc, BufferWrite bw, VisualNode node)
        {
            var nodeDict = new Dictionary<string, object>();
            if (!string.IsNullOrEmpty(node.Name))
                nodeDict["name"] = node.Name;

            // ANIMATED NODES MUST NOT CARRY "matrix". The glTF spec allows a node to
            // have EITHER "matrix" OR "translation"/"rotation"/"scale", and an
            // animation channel may only target the TRS properties of a node WITHOUT
            // a matrix -- the Khronos validator rejects the combination with
            // ANIMATION_CHANNEL_TARGET_NODE_MATRIX, and Blender's importer drops the
            // channel. Part roots are the nodes that carry recorded channels, and they
            // need their WORLD placement (their glTF parent is the craft root, not
            // their Unity parent). The collector therefore also stores the node's
            // Unity LOCAL TRS; when a node is animated, this writer emits the local
            // TRS (converted to glTF space) and the world-vs-local difference is
            // folded into a wrapper parent by BuildNodes.
            bool animated = node.Animated;

            // Matrix is optional in glTF; the identity matrix is the default. Writing it
            // only when non-identity keeps the JSON smaller for the common static case.
            //
            // IMPORTANT: the glTF spec requires node.matrix to be an INLINE ARRAY of 16
            // numbers (column-major). It is NOT an accessor index -- that indirection only
            // exists for mesh attribute data, and viewers reject an integer here.
            if (!animated && !IsIdentity(node.Matrix))
            {
                var matrixList = new List<object>(16);
                for (int i = 0; i < 16; i++)
                    matrixList.Add(node.Matrix[i]);
                nodeDict["matrix"] = matrixList;
            }
            else if (animated)
            {
                // Animated nodes emit TRS, never "matrix". Two sources, in priority:
                //  1. GltfTranslation/Rotation/Scale -- pre-converted glTF-space TRS,
                //     set by the collector when the node was RE-PARENTED (hierarchy
                //     flattening promoted it out of an empty wrapper). These are already
                //     in glTF space and relative to the node's actual parent, so they
                //     are emitted verbatim.
                //  2. LocalTranslation/Rotation/Scale -- the Unity LOCAL TRS captured at
                //     collection time, for nodes that were never re-parented. Converted
                //     here via the same H conjugation the animation samples receive.
                if (node.GltfTranslation != null)
                {
                    nodeDict["translation"] = new List<object>
                    {
                        node.GltfTranslation[0],
                        node.GltfTranslation[1],
                        node.GltfTranslation[2]
                    };
                    if (node.GltfRotation != null)
                        nodeDict["rotation"] = new List<object>
                        {
                            node.GltfRotation[0],
                            node.GltfRotation[1],
                            node.GltfRotation[2],
                            node.GltfRotation[3]
                        };
                    if (node.GltfScale != null)
                        nodeDict["scale"] = new List<object>
                        {
                            node.GltfScale[0],
                            node.GltfScale[1],
                            node.GltfScale[2]
                        };
                }
                else if (node.LocalTranslation != null)
                {
                    // Unity LOCAL translation -> glTF: negate Z (H conjugation).
                    nodeDict["translation"] = new List<object>
                    {
                        node.LocalTranslation[0],
                        node.LocalTranslation[1],
                        -node.LocalTranslation[2]
                    };

                    if (node.LocalRotation != null)
                    {
                        // Unity LOCAL rotation -> glTF: (x, y, -z, -w), normalized (the
                        // same H conjugation the animation samples receive in
                        // AddRotationSampler, so static pose and animated motion agree).
                        float x = node.LocalRotation[0];
                        float y = node.LocalRotation[1];
                        float z = -node.LocalRotation[2];
                        float w = -node.LocalRotation[3];
                        float len = (float)Math.Sqrt(x * x + y * y + z * z + w * w);
                        if (len > 0f) { x /= len; y /= len; z /= len; w /= len; }
                        nodeDict["rotation"] = new List<object> { x, y, z, w };
                    }

                    if (node.LocalScale != null)
                    {
                        // Scale is axis magnitudes; the handedness flip does not affect
                        // magnitudes, so it passes through unchanged.
                        nodeDict["scale"] = new List<object>
                        {
                            node.LocalScale[0],
                            node.LocalScale[1],
                            node.LocalScale[2]
                        };
                    }
                }
            }

            if (node.MeshIndex >= 0)
                nodeDict["mesh"] = node.MeshIndex;

            if (node.LightIndex >= 0)
            {
                nodeDict["extensions"] = new Dictionary<string, object>
                {
                    {
                        "KHR_lights_punctual",
                        new Dictionary<string, object> { { "light", node.LightIndex } }
                    }
                };
            }

            if (node.Children.Count > 0)
            {
                var childIndices = new List<int>();
                for (int i = 0; i < node.Children.Count; i++)
                    childIndices.Add(AddNode(doc, bw, node.Children[i]));
                nodeDict["children"] = childIndices;
            }

            doc.Nodes.Add(nodeDict);
            return doc.Nodes.Count - 1;
        }

        private static bool IsIdentity(float[] m)
        {
            if (m == null || m.Length != 16)
                return false;

            // Column-major: columns are (m0..m3), (m4..m7), (m8..m11), (m12..m15).
            return m[0] == 1f && m[5] == 1f && m[10] == 1f && m[15] == 1f &&
                   m[1] == 0f && m[2] == 0f && m[3] == 0f &&
                   m[4] == 0f && m[6] == 0f && m[7] == 0f &&
                   m[8] == 0f && m[9] == 0f && m[11] == 0f &&
                   m[12] == 0f && m[13] == 0f && m[14] == 0f;
        }

        // ---- animations --------------------------------------------------

        // glTF animation interpolation emitted by this writer. LINEAR on quaternions
        // is glTF's stated slerp behavior, which is exactly right for recorded part
        // motion; STEP is unused but kept as the documented alternative.
        private const string INTERP_LINEAR = "LINEAR";
        private const string INTERP_STEP = "STEP";

        /// <summary>
        /// Emits the recorded clips as glTF animations.
        //
        /// Structure per clip:
        ///   animations[i] = { name, samplers[], channels[] }
        /// Each channel drives one node's translation and/or rotation with LINEAR
        /// interpolation. A channel whose node is not in the document (its transform
        /// was skipped by shroud/variant/exclusion settings) is dropped -- a glTF
        /// animation may only target nodes that exist.
        ///
        /// SAMPLER LAYOUT. Per the glTF 2.0 spec (Animation object), each animation
        /// carries its OWN "samplers" array, and a channel's "sampler" field is an
        /// index INTO THAT PER-CLIP ARRAY. The top-level root "samplers" array is
        /// reserved for TEXTURE samplers (magFilter/minFilter); putting animation
        /// samplers there is exactly what the Khronos validator rejects:
        ///   ERROR: /animations/0 - Property 'samplers' must be defined
        ///   WARNING: /samplers/1..6 - Unexpected property: input/interpolation/output
        /// So samplers are collected per clip and each clip dictionary gets
        /// { name, samplers, channels }, with channels indexing the per-clip list.
        ///
        /// SAMPLE SPACE. The recorder captured Unity LOCAL transforms. A node's glTF
        /// local transform is H * unityLocal * H (H = Z-negation), so:
        ///   - translation glTF = (x, y, -z)
        ///   - rotation glTF quaternion = (x, y, -z, -w), normalized
        /// which is the same H conjugation the static node matrices receive, so
        /// animated nodes stay in sync with static ones.
        /// </summary>
        private static void BuildAnimations(Document doc, BufferWrite bw, VisualScene scene)
        {
            if (scene.Animations == null || scene.Animations.Count == 0)
                return;

            // Map every emitted node dictionary to the VisualNode it came from, so a
            // clip channel can be resolved to a doc node index. AddNode appended the
            // dictionaries in exactly the order BuildNodes walks the trees (roots in
            // order, each subtree depth-first), followed by the synthetic craft parent,
            // so re-walking scene.Roots in the same order and consuming doc.Nodes
            // sequentially lines the two up exactly.
            var nodeDictByVisual = new Dictionary<VisualNode, Dictionary<string, object>>();
            int cursor = 0;
            for (int i = 0; i < scene.Roots.Count; i++)
                cursor = WalkNodeDicts(scene.Roots[i], doc.Nodes, cursor, nodeDictByVisual);

            for (int c = 0; c < scene.Animations.Count; c++)
            {
                VisualAnimationClip clip = scene.Animations[c];
                if (clip == null || clip.Channels.Count == 0)
                    continue;

                var samplers = new List<object>();
                var channels = new List<object>();

                for (int ch = 0; ch < clip.Channels.Count; ch++)
                {
                    VisualAnimationChannel channel = clip.Channels[ch];
                    if (channel == null || channel.Times.Count < 2)
                        continue;
                    if (channel.Translation == null && channel.Rotation == null)
                        continue;

                    VisualNode visualNode;
                    Dictionary<string, object> nodeDict;
                    if (channel.SourceTransform == null ||
                        !scene.NodeByTransform.TryGetValue(channel.SourceTransform, out visualNode) ||
                        !nodeDictByVisual.TryGetValue(visualNode, out nodeDict))
                        continue;

                    int nodeIndex = doc.Nodes.IndexOf(nodeDict);
                    if (nodeIndex < 0)
                        continue;

                    // One time accessor shared by the translation and rotation outputs
                    // of this channel (both use the same key times).
                    int timeAccessor = AddTimeAccessor(doc, bw, channel.Times);

                    if (channel.Translation != null)
                    {
                        int transSampler = AddTranslationSampler(doc, bw, channel, timeAccessor, samplers);
                        channels.Add(new Dictionary<string, object>
                        {
                            { "sampler", transSampler },
                            { "target", new Dictionary<string, object>
                                {
                                    { "node", nodeIndex },
                                    { "path", "translation" }
                                }
                            }
                        });
                    }

                    if (channel.Rotation != null)
                    {
                        int rotSampler = AddRotationSampler(doc, bw, channel, timeAccessor, samplers);
                        channels.Add(new Dictionary<string, object>
                        {
                            { "sampler", rotSampler },
                            { "target", new Dictionary<string, object>
                                {
                                    { "node", nodeIndex },
                                    { "path", "rotation" }
                                }
                            }
                        });
                    }
                }

                if (channels.Count == 0)
                    continue;

                // "samplers" is REQUIRED by the spec for every animation object;
                // channels index into this clip's own samplers list.
                var clipDict = new Dictionary<string, object>
                {
                    { "name", string.IsNullOrEmpty(clip.Name) ? "clip" : clip.Name },
                    { "samplers", samplers },
                    { "channels", channels }
                };
                doc.Animations.Add(clipDict);
            }
        }

        /// <summary>
        /// Walks the scene node tree consuming doc.Nodes in AddNode's emission order and
        /// maps each VisualNode to its dictionary. Returns the next unconsumed index.
        ///
        /// ORDER MATTERS: AddNode appends a node's dictionary AFTER recursing into its
        /// children (post-order), so this walk must consume children first and map the
        /// node itself last -- otherwise every mapping would point at the wrong node.
        /// </summary>
        private static int WalkNodeDicts(VisualNode node,
            List<object> nodes, int cursor, Dictionary<VisualNode, Dictionary<string, object>> map)
        {
            if (node == null || cursor >= nodes.Count)
                return cursor;

            for (int i = 0; i < node.Children.Count; i++)
                cursor = WalkNodeDicts(node.Children[i], nodes, cursor, map);

            if (cursor < nodes.Count)
            {
                var dict = nodes[cursor] as Dictionary<string, object>;
                if (dict != null)
                    map[node] = dict;
                cursor++;
            }

            return cursor;
        }

        /// <summary>
        /// Adds the time accessor for a channel's key times and returns its index in
        /// doc.Accessors. There is deliberately NO sampler object here: an earlier
        /// version created a "time sampler" dictionary and passed it to the output
        /// samplers as their "input", which nested a sampler dictionary inside
        /// another sampler's "input" field ("input": { "input": 418, ... }). The
        /// spec requires "input" to be an INTEGER accessor index; the nested form
        /// made the whole GLB invalid for strict importers. The output samplers now
        /// reference the time ACCESSOR index directly, exactly like every other
        /// accessor reference in this writer.
        /// </summary>
        private static int AddTimeAccessor(Document doc, BufferWrite bw, List<float> times)
        {
            float[] timeData = new float[times.Count];
            for (int i = 0; i < times.Count; i++)
                timeData[i] = times[i];

            float min = timeData[0];
            float max = timeData[0];
            for (int i = 1; i < timeData.Length; i++)
            {
                if (timeData[i] < min) min = timeData[i];
                if (timeData[i] > max) max = timeData[i];
            }

            int timeView = WriteFloatView(bw, timeData);
            doc.Accessors.Add(new Dictionary<string, object>
            {
                { "bufferView", timeView },
                { "componentType", COMPONENT_FLOAT },
                { "count", times.Count },
                { "type", TYPE_SCALAR },
                { "min", new List<object> { min } },
                { "max", new List<object> { max } }
            });
            return doc.Accessors.Count - 1;
        }

        /// <summary>
        /// Adds a translation output sampler to the CLIP's samplers list and returns
        /// its index within that list (channels index the per-clip list, not a global
        /// one). The samples are COMPLETE Unity-local poses converted by
        /// BakeBindPoseIntoSamples into the node's glTF parent frame -- here they
        /// only need the Unity->glTF H conjugation (negate Z).
        /// </summary>
        private static int AddTranslationSampler(Document doc, BufferWrite bw,
            VisualAnimationChannel channel, int timeAccessor, List<object> samplers)
        {
            int count = channel.Times.Count;
            float[] data = new float[count * 3];
            var min = new[] { float.MaxValue, float.MaxValue, float.MaxValue };
            var max = new[] { float.MinValue, float.MinValue, float.MinValue };

            for (int i = 0; i < count; i++)
            {
                float x = channel.Translation[i * 3];
                float y = channel.Translation[i * 3 + 1];
                float z = -channel.Translation[i * 3 + 2];
                data[i * 3] = x;
                data[i * 3 + 1] = y;
                data[i * 3 + 2] = z;
                if (x < min[0]) min[0] = x;
                if (y < min[1]) min[1] = y;
                if (z < min[2]) min[2] = z;
                if (x > max[0]) max[0] = x;
                if (y > max[1]) max[1] = y;
                if (z > max[2]) max[2] = z;
            }

            int view = WriteFloatView(bw, data);
            doc.Accessors.Add(new Dictionary<string, object>
            {
                { "bufferView", view },
                { "componentType", COMPONENT_FLOAT },
                { "count", count },
                { "type", TYPE_VEC3 },
                { "min", new List<object> { min[0], min[1], min[2] } },
                { "max", new List<object> { max[0], max[1], max[2] } }
            });

            var sampler = new Dictionary<string, object>
            {
                { "input", timeAccessor },
                { "interpolation", INTERP_LINEAR },
                { "output", doc.Accessors.Count - 1 }
            };
            samplers.Add(sampler);
            return samplers.Count - 1;
        }

        /// <summary>
        /// Adds a rotation output sampler to the CLIP's samplers list and returns its
        /// index within that list. The samples are COMPLETE Unity-local poses converted
        /// by BakeBindPoseIntoSamples into the node's glTF parent frame -- here they
        /// only need the Unity->glTF H conjugation, i.e. (x, y, -z, -w), keeping
        /// animated rotations consistent with the H-conjugated static node matrices
        /// everywhere else in this writer.
        /// </summary>
        private static int AddRotationSampler(Document doc, BufferWrite bw,
            VisualAnimationChannel channel, int timeAccessor, List<object> samplers)
        {
            int count = channel.Times.Count;
            float[] data = new float[count * 4];

            for (int i = 0; i < count; i++)
            {
                float x = channel.Rotation[i * 4];
                float y = channel.Rotation[i * 4 + 1];
                float z = -channel.Rotation[i * 4 + 2];
                float w = -channel.Rotation[i * 4 + 3];

                // Normalize defensively: recorded quaternions are unit by construction,
                // but a strict validator rejects a non-unit quaternion and the cost of
                // normalizing here is negligible.
                float len = (float)Math.Sqrt(x * x + y * y + z * z + w * w);
                if (len > 0f)
                {
                    x /= len; y /= len; z /= len; w /= len;
                }

                data[i * 4] = x;
                data[i * 4 + 1] = y;
                data[i * 4 + 2] = z;
                data[i * 4 + 3] = w;
            }

            int view = WriteFloatView(bw, data);
            doc.Accessors.Add(new Dictionary<string, object>
            {
                { "bufferView", view },
                { "componentType", COMPONENT_FLOAT },
                { "count", count },
                { "type", "VEC4" }
            });

            var sampler = new Dictionary<string, object>
            {
                { "input", timeAccessor },
                { "interpolation", INTERP_LINEAR },
                { "output", doc.Accessors.Count - 1 }
            };
            samplers.Add(sampler);
            return samplers.Count - 1;
        }

        // ---- lights ------------------------------------------------------

        private static void BuildLights(Document doc, VisualScene scene)
        {
            // scene.Lights indices must stay in sync with doc.Lights indices, because nodes
            // reference lights by scene index. A null light still gets a slot (a minimal
            // default point light), so a node's light index never points at the wrong light.
            for (int i = 0; i < scene.Lights.Count; i++)
            {
                VisualLight light = scene.Lights[i];
                if (light == null)
                    light = new VisualLight();

                var dict = new Dictionary<string, object>();
                if (!string.IsNullOrEmpty(light.Name))
                    dict["name"] = light.Name;

                switch (light.Type)
                {
                    case VisualLightType.Directional:
                        dict["type"] = "directional";
                        break;
                    case VisualLightType.Spot:
                        dict["type"] = "spot";

                        // glTF REQUIRES 0 <= innerConeAngle <= outerConeAngle <= pi/2
                        // (a 90-degree half-angle). Unity spotAngle is a FULL angle in
                        // degrees and can exceed 180, which doubled becomes > pi/2 and
                        // the Khronos validator rejects it (VALUE_NOT_IN_RANGE).
                        // Clamp both, keeping inner <= outer.
                        const float MAX_CONE = 1.5707963f; // pi/2
                        float outer = light.SpotOuterAngle;
                        float inner = light.SpotInnerAngle;
                        if (outer > MAX_CONE) outer = MAX_CONE;
                        if (inner > outer) inner = outer;
                        if (outer < 0f) outer = 0f;
                        if (inner < 0f) inner = 0f;

                        dict["spot"] = new Dictionary<string, object>
                        {
                            { "innerConeAngle", inner },
                            { "outerConeAngle", outer }
                        };
                        if (light.Range > 0f)
                            dict["range"] = light.Range;
                        break;
                    case VisualLightType.Point:
                    default:
                        dict["type"] = "point";
                        if (light.Range > 0f)
                            dict["range"] = light.Range;
                        break;
                }

                // glTF light color is linear sRGB in 0..1; values above 1 are allowed by
                // the spec and are the standard way to express bright lights.
                dict["color"] = new List<object> { light.R, light.G, light.B };
                dict["intensity"] = light.Intensity;

                doc.Lights.Add(dict);
            }
        }
    }
}