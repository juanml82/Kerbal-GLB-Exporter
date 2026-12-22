using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEngine;

namespace Kerbal_Glb_Exporter
{
    /// <summary>
    /// Extracts textures from KSP materials for the GLB export.
    ///
    /// WHY THIS FILE LOADS TEXTURES FROM DISK INSTEAD OF READING GPU PIXELS
    /// ---------------------------------------------------------------------
    /// KSP part textures are imported with "Read/Write Enabled" OFF (the default for
    /// shipped games -- it halves texture memory). At runtime that means
    /// Texture2D.GetPixels32() throws for essentially every part texture. The first
    /// version of this exporter did exactly that and 49 out of 50 materials came out
    /// untextured -- the only texture that survived was one a runtime mod had replaced
    /// with a generated, readable texture.
    ///
    /// The fix is to go around the GPU entirely: every texture in a KSP install
    /// corresponds to a file on disk (.dds for stock parts, .png/.tga for mods), and
    /// the Texture2D.name Unity reports IS the asset path ("Squad/Parts/Aero/...").
    /// So we index the game directory once, match each texture to its file, decode the
    /// image ourselves (software DXT1/DXT5 decoder + minimal PNG/TGA loaders), and
    /// re-encode the pixels as PNG with the self-contained encoder below.
    ///
    /// WHY NOT Texture2D.EncodeToPNG / LoadImage
    /// -----------------------------------------
    /// Both live in UnityEngine.ImageConversionModule, which this KSP version compiles
    /// against netstandard 2.1 while the project references the 2.0 facade -- a CS1705
    /// version mismatch that cannot be resolved without dragging Span types into a
    /// .NET 4.8 / C# project. Writing the ~150 lines of PNG encoding and DXT decoding
    /// ourselves is smaller, dependency-free, and matches the rest of this exporter's
    /// no-external-dependencies philosophy.
    ///
    /// THE V FLIP IS NOT DONE HERE
    /// ---------------------------
    /// Unity textures have their origin at the BOTTOM-left; glTF's is TOP-left. The two
    /// conventions are bridged by flipping the UVs OR by flipping the image rows -- doing
    /// BOTH double-flips. The UV flip happens exactly once, in
    /// VisualSceneCollector.GetOrAddVertex. The PNG written here is in standard
    /// top-first row order (PNG's native order), which is exactly what glTF expects,
    /// and the collector's V flip compensates for the DDS/TGA bottom-first source
    /// orientation. (DDS stores rows top-first like PNG; TGA is bottom-first by default
    /// and is flipped here at decode time so every image reaching the PNG encoder is
    /// top-first.)
    ///
    /// COLOR SPACE
    /// ------------
    /// KSP part textures are sRGB-encoded. glTF declares base color textures as sRGB and
    /// lets the viewer decode them. The PNG is stored as-is, no gamma conversion.
    /// </summary>
    internal static class GlbTextureWriter
    {
        // Property names that commonly hold the base color map in KSP part shaders.
        // Checked in order; first non-null wins. _Emissive is included because several
        // stock part shaders keep their only visible map there.
        private static readonly string[] BaseColorPropertyNames =
        {
            "_MainTex",
            "_ColorTexture",
            "_DiffuseTexture",
            "_Decal",
            "_DecalTex",
            "_Emissive"
        };

        // On-disk extensions to index, in priority order. DDS first: stock KSP ships
        // its part textures as DXT-compressed .dds.
        private static readonly string[] DiskExtensions = { ".dds", ".png", ".tga", ".jpg" };

        // Cache of asset-path -> PNG bytes, so repeated exports in one session don't
        // re-decode the same files. Keyed by the lowercased asset path.
        private static readonly System.Collections.Generic.Dictionary<string, byte[]> PngCache =
            new System.Collections.Generic.Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        // One-time index of every image file under the KSP root, keyed by lowercased
        // FILENAME. Building it costs one directory walk; matching a texture to a file
        // is then a dictionary lookup instead of another walk.
        private static System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<string>> FileIndex;
        private static bool FileIndexBuilt;
        private static string IndexRoot;

        /// <summary>
        /// Result of extracting one texture.
        /// </summary>
        internal struct ExtractedTexture
        {
            public byte[] PngBytes;
            public string Name;

            /// <summary>
            /// Instance ID of the Unity Texture2D the pixels came from. Callers use it
            /// to deduplicate: the same Unity texture can back several material slots
            /// (base color of one material, emissive mask of another), and encoding it
            /// once per material would bloat the GLB with identical PNGs.
            /// </summary>
            public int SourceInstanceId;
        }

        /// <summary>
        /// Property names that can hold an EMISSIVE MASK in KSP shaders, checked in
        /// order. The KSP/Emissive* stock shaders and most mod glow shaders keep the
        /// glow mask here; glTF carries it as the material's emissiveTexture.
        /// Textures Unlimited keeps its emission map in _Emissive (see its shader
        /// docs: "_Emissive - RGB - Controls material emission amounts").
        /// </summary>
        private static readonly string[] EmissivePropertyNames =
        {
            "_Emissive",
            "_EmissiveMap",
            "_GlowTex"
        };

        /// <summary>
        /// Reports whether a PNG produced by this writer carries REAL transparency:
        /// at least one pixel whose alpha is below 255. Only ever called on images
        /// extracted WITHOUT forceOpaqueAlpha (Textures Unlimited transparent
        /// materials), where the diffuse alpha is genuine surface transparency --
        /// the collector uses this to emit alphaMode BLEND for such materials even
        /// when the material's own color alpha is 1.
        ///
        /// The check decodes the PNG back through the same inflate path used for
        /// reading, then scans the alpha bytes. Textures are small enough that the
        /// extra pass is negligible next to the export as a whole.
        /// </summary>
        internal static bool HasNonOpaqueAlpha(byte[] pngBytes)
        {
            if (pngBytes == null || pngBytes.Length < 8)
                return false;

            try
            {
                Color32[] pixels;
                int width;
                int height;
                if (!DecodePngToRgba(pngBytes, out pixels, out width, out height))
                    return false;

                for (int i = 0; i < pixels.Length; i++)
                {
                    if (pixels[i].a < 255)
                        return true;
                }
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Extracts the base color texture from a Unity material, if it has one and if
        /// its pixels can be recovered (from disk, or from a readable in-memory texture).
        /// Returns null when no texture or no recoverable pixels.
        /// </summary>
        public static ExtractedTexture? TryExtract(Material material, string cacheKey)
        {
            return TryExtract(material, cacheKey, false);
        }

        /// <summary>
        /// Overload with the forceOpaqueAlpha flag: when true, every pixel's alpha is
        /// forced to 255 before encoding. Used for base color textures of OPAQUE
        /// materials: KSP part DDS files often carry an alpha channel that is a mask
        /// (large fully-transparent regions), and glTF multiplies the base color
        /// texture's alpha into the surface -- Blender would render the whole part
        /// transparent even though the material is opaque in game. Genuine
        /// transparency (canopies, glass) comes from the MATERIAL's color alpha
        /// (mat.A < 1 -> alphaMode BLEND), never from the texture's alpha channel.
        /// </summary>
        public static ExtractedTexture? TryExtract(Material material, string cacheKey, bool forceOpaqueAlpha)
        {
            if (material == null)
                return null;

            return ExtractTexture(FindBaseColorTexture(material), cacheKey, forceOpaqueAlpha);
        }

        /// <summary>
        /// Composites a Textures Unlimited recolored albedo on the CPU, reproducing
        /// the recolorStandard() formula from TU-Include-Functions.cginc per pixel:
        ///
        ///   mixFactor = saturate(1 - (mask.r + mask.g + mask.b))
        ///   userColor = mask.r*C1 + mask.g*C2 + mask.b*C3
        ///   detail    = (Luminance(diffuse) - norm[channel]) * (1 - mixFactor)
        ///   albedo    = saturate(userColor * detail * detailMult[channel] + userColor)
        ///               + mixFactor * diffuse
        ///
        /// The mask is resampled to the diffuse resolution with bilinear filtering
        /// (masks are authored at the same resolution in practice; this only matters
        /// for tiling/rounding). Output alpha is 255 everywhere: TU opaque parts are
        /// opaque in game, and the caller only bakes opaque materials. Returns null
        /// when either input cannot be decoded, so the caller can fall back.
        /// </summary>
        internal static byte[] BakeRecolorAlbedo(
            byte[] diffusePng,
            byte[] maskPng,
            Color[] userColors,
            Vector3 diffuseNorm,
            Vector3 detailMult)
        {
            if (diffusePng == null || maskPng == null || userColors == null || userColors.Length < 3)
                return null;

            Color32[] diffuse;
            int dw;
            int dh;
            if (!DecodePngToRgba(diffusePng, out diffuse, out dw, out dh) || dw <= 0 || dh <= 0)
                return null;

            Color32[] mask;
            int mw;
            int mh;
            if (!DecodePngToRgba(maskPng, out mask, out mw, out mh) || mw <= 0 || mh <= 0)
                return null;

            // COLOR SPACE: the recoloring formula runs in LINEAR space. Unity's
            // fixed-function tex2D() samples sRGB-encoded textures and converts to
            // linear automatically, the _DiffuseNorm values were authored against
            // that linear luminance, and the user's _MaskColor is uploaded linear.
            // Reading raw sRGB bytes here instead inverts the sign of the detail
            // term over mid-tone textures (the "painted zones come out white"
            // symptom): a 0.5 sRGB gray has linear luminance ~0.21, far below the
            // ~0.65-0.74 normalization, so detail goes strongly negative and
            // saturate() erases the user color. So: decode diffuse AND mask to
            // linear before the math, and encode the linear result back to sRGB
            // for the PNG (glTF base color textures are sRGB).
            float[] cr = new float[3];
            float[] cg = new float[3];
            float[] cb = new float[3];
            for (int c = 0; c < 3; c++)
            {
                cr[c] = SrgbToLinear(userColors[c].r);
                cg[c] = SrgbToLinear(userColors[c].g);
                cb[c] = SrgbToLinear(userColors[c].b);
            }

            float normR = diffuseNorm.x, normG = diffuseNorm.y, normB = diffuseNorm.z;
            float detR = detailMult.x, detG = detailMult.y, detB = detailMult.z;

            Color32[] output = new Color32[dw * dh];

            // Mask texel -> diffuse pixel mapping. Both are top-first; sample with
            // bilinear filtering so a slightly different mask resolution still
            // produces smooth edges instead of blocky steps.
            float scaleX = (float)mw / dw;
            float scaleY = (float)mh / dh;

            for (int y = 0; y < dh; y++)
            {
                float my = (y + 0.5f) * scaleY - 0.5f;
                int my0 = (int)Math.Floor(my);
                float fy = my - my0;
                int my1 = my0 + 1;
                if (my0 < 0) { my0 = 0; fy = 0f; }
                if (my1 > mh - 1) { my1 = mh - 1; fy = my0 == my1 ? 0f : 1f; }

                for (int x = 0; x < dw; x++)
                {
                    float mx = (x + 0.5f) * scaleX - 0.5f;
                    int mx0 = (int)Math.Floor(mx);
                    float fx = mx - mx0;
                    int mx1 = mx0 + 1;
                    if (mx0 < 0) { mx0 = 0; fx = 0f; }
                    if (mx1 > mw - 1) { mx1 = mw - 1; fx = mx0 == mx1 ? 0f : 1f; }

                    // Bilinear sample of the mask (RGB only; its alpha is luminance
                    // normalization data handled separately, see below).
                    Color32 m00 = mask[my0 * mw + mx0];
                    Color32 m10 = mask[my0 * mw + mx1];
                    Color32 m01 = mask[my1 * mw + mx0];
                    Color32 m11 = mask[my1 * mw + mx1];

                    // Mask channels are weights (0..1); keep them as-is -- the mask
                    // is a saturated selection map, not a color to gamma-correct.
                    float mr = Bilerp(m00.r, m10.r, m01.r, m11.r, fx, fy) / 255f;
                    float mg = Bilerp(m00.g, m10.g, m01.g, m11.g, fx, fy) / 255f;
                    float mb = Bilerp(m00.b, m10.b, m01.b, m11.b, fx, fy) / 255f;

                    Color32 d = diffuse[y * dw + x];

                    // Diffuse to LINEAR (see the color space note above).
                    float dr = SrgbToLinear(d.r / 255f);
                    float dg = SrgbToLinear(d.g / 255f);
                    float db = SrgbToLinear(d.b / 255f);

                    float mixFactor = 1f - (mr + mg + mb);
                    if (mixFactor < 0f) mixFactor = 0f;
                    if (mixFactor > 1f) mixFactor = 1f;
                    float userMix = 1f - mixFactor;

                    float ur = mr * cr[0] + mg * cr[1] + mb * cr[2];
                    float ug = mr * cg[0] + mg * cg[1] + mb * cg[2];
                    float ub = mr * cb[0] + mg * cb[1] + mb * cb[2];

                    // Luminance of the LINEAR diffuse (same coefficients as the
                    // shader's Luminance(): dot with (0.22, 0.707, 0.071)).
                    float luminance = dr * 0.22f + dg * 0.707f + db * 0.071f;

                    float detailR = (luminance - normR) * userMix;
                    float detailG = (luminance - normG) * userMix;
                    float detailB = (luminance - normB) * userMix;

                    // All math in linear; encode the result back to sRGB for the PNG.
                    float or_ = ur * detailR * detR + ur + mixFactor * dr;
                    float og_ = ug * detailG * detG + ug + mixFactor * dg;
                    float ob_ = ub * detailB * detB + ub + mixFactor * db;

                    output[y * dw + x] = new Color32(
                        (byte)(LinearToSrgb(Clamp01(or_)) * 255f + 0.5f),
                        (byte)(LinearToSrgb(Clamp01(og_)) * 255f + 0.5f),
                        (byte)(LinearToSrgb(Clamp01(ob_)) * 255f + 0.5f),
                        255);
                }
            }

            return EncodePng(output, dw, dh, true);
        }

        private static float Bilerp(float a, float b, float c, float d, float fx, float fy)
        {
            float top = a + (b - a) * fx;
            float bot = c + (d - c) * fx;
            return top + (bot - top) * fy;
        }

        // sRGB <-> linear conversions (the standard piecewise curve; the exact
        // polynomial tail vs the 2.4 power makes no visible difference here).
        private static float SrgbToLinear(float v)
        {
            return v <= 0.04045f ? v / 12.92f : Mathf.Pow((v + 0.055f) / 1.055f, 2.4f);
        }

        private static float LinearToSrgb(float v)
        {
            return v <= 0.0031308f ? v * 12.92f : 1.055f * Mathf.Pow(v, 1f / 2.4f) - 0.055f;
        }

        private static float Clamp01(float v)
        {
            return v < 0f ? 0f : (v > 1f ? 1f : v);
        }

        /// <summary>
        /// Extracts a texture by shader property name (e.g. TU's _MaskTex), using the
        /// same recovery pipeline as the base color path. Returns null when the
        /// property is missing or its pixels cannot be recovered.
        /// </summary>
        public static ExtractedTexture? TryExtractProperty(Material material, string propertyName, string cacheKey)
        {
            return ExtractProperty(material, propertyName, cacheKey);
        }

        /// <summary>
        /// Internal extraction by property name, shared by TryExtractProperty and
        /// the roughness/normal helpers above.
        /// </summary>
        private static ExtractedTexture? ExtractProperty(Material material, string propertyName, string cacheKey)
        {
            if (material == null || string.IsNullOrEmpty(propertyName))
                return null;

            Texture2D tex;
            try
            {
                tex = material.GetTexture(propertyName) as Texture2D;
            }
            catch (Exception)
            {
                return null;
            }

            if (tex == null)
                return null;

            return ExtractTexture(tex, cacheKey, false);
        }

        /// <summary>
        /// The _Cutoff value of KSP's alpha-test shaders (KSP/Alpha/Cutoff and
        /// friends -- the stock cockpit WINDOW material is one of them). Returns
        /// -1 when the property is missing or unreadable. A value strictly
        /// between 0 and 1 means the shader alpha-TESTS its main texture: the
        /// texture's alpha channel is a CUTOUT MASK (holes), which is exactly how
        /// stock windows punch through the hull texture.
        /// </summary>
        internal static bool TryGetCutoff(Material material, out float cutoff)
        {
            cutoff = -1f;
            if (material == null)
                return false;
            try
            {
                if (material.HasProperty("_Cutoff"))
                {
                    cutoff = material.GetFloat("_Cutoff");
                    return true;
                }
            }
            catch (Exception)
            {
                cutoff = -1f;
            }
            return false;
        }

        /// <summary>
        /// Extracts the EMISSIVE MASK texture from a Unity material (the map the
        /// in-game shader multiplies the emissive color by -- e.g. a cockpit's
        /// instrument glow). Returns null when the material has no such map or its
        /// pixels cannot be recovered.
        /// </summary>
        public static ExtractedTexture? TryExtractEmissive(Material material, string cacheKey)
        {
            if (material == null)
                return null;

            for (int i = 0; i < EmissivePropertyNames.Length; i++)
            {
                Texture2D tex;
                try
                {
                    tex = material.GetTexture(EmissivePropertyNames[i]) as Texture2D;
                }
                catch (Exception)
                {
                    continue;
                }

                if (tex != null)
                    return ExtractTexture(tex, cacheKey, false);
            }

            return null;
        }

        /// <summary>
        /// Extracts the ROUGHNESS MAP from a Unity material, or null when the
        /// material has no gloss source or its pixels cannot be recovered.
        ///
        /// Where KSP keeps per-pixel gloss varies by shader family:
        ///   - Textures Unlimited: SMOOTHNESS lives in the alpha of _MaskTex,
        ///     multiplied by the _Smoothness scalar (handled by the caller).
        ///     With the TU_STOCK_SPEC keyword the shader reads smoothness from
        ///     the DIFFUSE alpha instead, so _MainTex is tried first there.
        ///   - Stock KSP (Squad convention): the gloss map is _BumpSpecMap --
        ///     RGB specular tint, ALPHA gloss. Some mod shaders use the more
        ///     explicit _SpecGlossMap name for the same layout.
        /// The extracted PNG keeps all four channels: the caller packs the
        /// alpha into a proper metallicRoughness image afterwards.
        ///
        /// The TU_STOCK_SPEC branch does NOT apply to TU/Transparent materials:
        /// their diffuse alpha is genuine TRANSPARENCY (o.Alpha multiplies it),
        /// so their smoothness still comes from the _MaskTex alpha like any
        /// other TU opaque variant. The caller passes tuStockSpec=false for them.
        /// </summary>
        public static ExtractedTexture? TryExtractRoughness(Material material, bool tuStockSpec, string cacheKey)
        {
            if (material == null)
                return null;

            if (tuStockSpec)
            {
                // TU_STOCK_SPEC: smoothness is sampled from the diffuse alpha.
                ExtractedTexture? diffuseAlpha = ExtractProperty(material, "_MainTex", cacheKey + "|diffuse");
                if (diffuseAlpha.HasValue)
                    return diffuseAlpha;
            }

            string[] candidates = tuStockSpec
                ? new[] { "_MaskTex" }
                : new[] { "_BumpSpecMap", "_SpecGlossMap", "_MaskTex" };

            for (int i = 0; i < candidates.Length; i++)
            {
                ExtractedTexture? tex = ExtractProperty(material, candidates[i], cacheKey + "|" + candidates[i]);
                if (tex.HasValue)
                    return tex.Value;
            }
            return null;
        }

        /// <summary>
        /// Extracts the NORMAL MAP from a Unity material (_BumpMap in KSP part
        /// shaders), or null. KSP's bump textures are already tangent-space
        /// normal maps (the shader just unpacks them), so the pixels are
        /// exported as-is; the caller only embeds them.
        /// </summary>
        public static ExtractedTexture? TryExtractNormal(Material material, string cacheKey)
        {
            return ExtractProperty(material, "_BumpMap", cacheKey + "|_BumpMap");
        }

        /// <summary>
        /// Packs a gloss-source PNG into a glTF metallicRoughness image:
        /// roughness = 1 - sourceAlpha in the GREEN channel (per spec),
        /// metallic = the given scalar in BLUE, occlusion/red left at 255
        /// (glTF multiplies the red channel by occlusion; 255 = no occlusion).
        /// The source is re-encoded from its already-decoded pixels at its own
        /// resolution -- no resampling, no filtering (raw signal, user filters
        /// in Blender if they want).
        /// </summary>
        internal static byte[] PackMetallicRoughness(byte[] sourcePng, float metallicScalar)
        {
            if (sourcePng == null)
                return null;

            Color32[] src;
            int w;
            int h;
            if (!DecodePngToRgba(sourcePng, out src, out w, out h) || w <= 0 || h <= 0)
                return null;

            // Metallic scalar as a raw data byte (no sRGB involvement).
            byte metal = (byte)(Clamp01(metallicScalar) * 255f + 0.5f);

            Color32[] output = new Color32[w * h];
            for (int i = 0; i < output.Length; i++)
            {
                // gloss alpha 255 = perfectly smooth -> roughness 0.
                byte rough = (byte)(255 - src[i].a);
                output[i] = new Color32(255, rough, metal, 255);
            }

            return EncodePng(output, w, h);
        }

        /// <summary>
        /// Core extraction shared by the base-color and emissive paths: recover the
        /// texture's pixels (in-memory read, GPU round-trip, or disk load) and encode
        /// them as PNG. Returns null when nothing recoverable is found.
        /// </summary>
        private static ExtractedTexture? ExtractTexture(Texture2D tex, string cacheKey, bool forceOpaqueAlpha)
        {
            if (tex == null)
                return null;

            byte[] png = null;

            // Strategy 1: the texture is readable in memory (runtime-generated textures,
            // some mod textures). Encode directly -- but ONLY when the pixels are not
            // all identical AND the texture is a plausible size: KSP Retooled
            // (Unity 6+) can report isReadable on placeholder textures whose backing
            // storage was never uploaded, and GetPixels32() then SUCCEEDS with a
            // uniform fill (observed: a 4x4 flat patch passed off as a part's bump
            // map, a 2x2 flat patch as its base color). Both failure shapes --
            // uniform pixels, or an implausibly tiny "texture" -- are exactly what
            // the GPU round-trip / disk fallbacks exist for, so treat them as "not
            // recoverable here" and keep trying instead of returning the
            // placeholder. 8x8 is far below any real KSP part map (smallest stock
            // maps are 64x64) while still allowing genuine runtime textures.
            //
            // NOTE: the size floor alone is NOT sufficient -- KSP Retooled (Unity 6+)
            // also serves 4x4 "textures" that ARE readable and DO have real (if
            // degenerate) pixel storage; the guard above only catches the never-uploaded
            // kind. The remaining defense is the content filter in the collector:
            // TryExtractNormal/TryExtractRoughness reject uniform or flat maps there,
            // because a constant map carries zero information and only risks the
            // tangent-space framing of every mesh that shares the material.
            if (tex.isReadable && tex.width >= 8 && tex.height >= 8)
            {
                try
                {
                    Color32[] px = tex.GetPixels32();
                    if (px != null && px.Length == tex.width * tex.height &&
                        !IsUniform(px))
                        png = EncodePng(px, tex.width, tex.height, forceOpaqueAlpha);
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[KerbalGlbExporter] Readable encode failed for " +
                        SafeName(tex) + ": " + e.Message);
                }
            }

            // Strategy 2: GPU round-trip. The texture is NOT readable, but Unity can
            // still decode it (the driver/GPU does the DDS decompression): blit it to
            // a readable RenderTexture and ReadPixels. This uses the game's own
            // installed Unity to do the conversion -- no software decoder involved.
            if (png == null)
                png = TryGpuRoundTrip(tex, forceOpaqueAlpha);

            // Strategy 3 (fallback): load the source file from disk by asset path.
            if (png == null)
                png = TryLoadFromDisk(tex.name, forceOpaqueAlpha);

            if (png == null || png.Length == 0)
                return null;

            ExtractedTexture result;
            result.PngBytes = png;
            result.Name = cacheKey ?? SafeName(tex);
            result.SourceInstanceId = tex.GetInstanceID();
            return result;
        }

        /// <summary>
        /// True when a PNG is UNIFORM: every pixel identical. Decodes the image and
        /// scans it. Used by the collector to reject placeholder maps (a flat
        /// _BumpMap dummy in KSP Retooled survives every extraction strategy and
        /// must NOT be bound as a normalTexture). Returns false when the image
        /// cannot be decoded, so an undecodable map is kept rather than dropped.
        /// </summary>
        internal static bool IsPngUniform(byte[] pngBytes)
        {
            if (pngBytes == null || pngBytes.Length < 8)
                return true;
            try
            {
                Color32[] px;
                int w;
                int h;
                if (!DecodePngToRgba(pngBytes, out px, out w, out h))
                    return false;
                return IsUniform(px);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// True when every pixel equals the first one. Used to reject placeholder reads
        /// (see Strategy 1 in ExtractTexture): a real texture is essentially never
        /// perfectly uniform, while an unbacked readable texture reads back as a flat
        /// fill no matter what size it claims.
        /// </summary>
        private static bool IsUniform(Color32[] px)
        {
            if (px == null || px.Length < 2)
                return true;
            Color32 first = px[0];
            for (int i = 1; i < px.Length; i++)
            {
                if (!px[i].Equals(first))
                    return false;
            }
            return true;
        }

        // Caches for the GPU round-trip: one shared RenderTexture (resized as needed)
        // and one pixel buffer, keyed by source texture size.
        private static RenderTexture RtPool;
        private static Texture2D RtReadBuffer;

        /// <summary>
        /// Copies a non-readable texture through the GPU into a readable
        /// RenderTexture and reads the pixels back. Requires the main thread.
        /// Returns PNG bytes, or null when unavailable (off-thread, error).
        /// </summary>
        private static byte[] TryGpuRoundTrip(Texture2D tex, bool forceOpaqueAlpha)
        {
            if (!ThreadSafetyChecksOnMainThread())
                return null;

            try
            {
                int w = tex.width;
                int h = tex.height;
                if (w <= 0 || h <= 0 || w > 4096 || h > 4096)
                    return null;

                if (RtPool == null || RtPool.width != w || RtPool.height != h)
                {
                    if (RtPool != null)
                    {
                        RtPool.Release();
                        UnityEngine.Object.DestroyImmediate(RtPool);
                    }
                    // LINEAR read/write: KSP part textures are sRGB-encoded and glTF
                    // wants the same bytes. Blitting sRGB texture -> sRGB RT would
                    // convert linear->sRGB on write (washing the colors out); with a
                    // linear RT the copy is a raw 1:1 byte transfer.
                    RtPool = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32,
                        RenderTextureReadWrite.Linear);
                    RtPool.filterMode = FilterMode.Point;
                    RtPool.wrapMode = TextureWrapMode.Clamp;
                    RtPool.Create();
                }

                if (RtReadBuffer == null || RtReadBuffer.width != w || RtReadBuffer.height != h)
                {
                    if (RtReadBuffer != null)
                        UnityEngine.Object.DestroyImmediate(RtReadBuffer);
                    RtReadBuffer = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
                    RtReadBuffer.hideFlags = HideFlags.HideAndDontSave;
                }

                RenderTexture prev = RenderTexture.active;
                try
                {
                    Graphics.Blit(tex, RtPool);
                    RenderTexture.active = RtPool;
                    RtReadBuffer.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                }
                finally
                {
                    RenderTexture.active = prev;
                }

                Color32[] px = RtReadBuffer.GetPixels32();
                if (px == null || px.Length != w * h)
                    return null;

                // ReadPixels returns rows BOTTOM-first (OpenGL/Unity convention),
                // while the disk-decode path produces top-first images. The collector
                // applies the single V flip for top-first PNGs, so flip the rows here
                // to keep both paths consistent -- otherwise the texture comes out
                // vertically mirrored with an offset in the UV mapping.
                Color32[] flipped = new Color32[px.Length];
                int stride = w;
                for (int y = 0; y < h; y++)
                    Array.Copy(px, y * stride, flipped, (h - 1 - y) * stride, stride);

                return EncodePng(flipped, w, h, forceOpaqueAlpha);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[KerbalGlbExporter] GPU round-trip failed for " +
                    SafeName(tex) + ": " + e.Message);
                return null;
            }
        }

        private static bool ThreadSafetyChecksOnMainThread()
        {
            try
            {
                return System.Threading.Thread.CurrentThread == MainThread;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static readonly System.Threading.Thread MainThread =
            System.Threading.Thread.CurrentThread;

        private static Texture2D FindBaseColorTexture(Material material)
        {
            // Note: we deliberately do NOT use ShaderUtil.PropertyExists here. It lives in
            // UnityEditor.dll, which is not installed with KSP and not available at runtime.
            for (int i = 0; i < BaseColorPropertyNames.Length; i++)
            {
                string prop = BaseColorPropertyNames[i];
                Texture2D tex;
                try
                {
                    tex = material.GetTexture(prop) as Texture2D;
                }
                catch (Exception)
                {
                    continue;
                }

                if (tex != null)
                    return tex;
            }

            return material.mainTexture as Texture2D;
        }

        // -----------------------------------------------------------------
        // Disk loading
        // -----------------------------------------------------------------

        /// <summary>
        /// Loads a texture from disk by its Unity asset-path name. Unity texture names
        /// are asset paths like "Squad/Parts/Aero/airplaneFins/AirplaneFins"; on disk the
        /// same path exists with a file extension appended (stock: GameData\Squad\...\X.dds).
        /// </summary>
        private static byte[] TryLoadFromDisk(string assetPathName, bool forceOpaqueAlpha)
        {
            if (string.IsNullOrEmpty(assetPathName))
                return null;

            string cacheKey = assetPathName.ToLowerInvariant();
            byte[] cached;
            if (PngCache.TryGetValue(cacheKey, out cached))
                return cached;

            byte[] png = null;

            // Runtime-generated / placeholder textures have synthetic names that will
            // never match a file. Skip the disk search for them.
            bool synthetic = assetPathName.StartsWith("TUTexture") ||
                             assetPathName.StartsWith("__") ||
                             assetPathName.StartsWith("System.") ||
                             assetPathName.Length < 4;

            if (!synthetic)
            {
                string ksp = KSPUtil.ApplicationRootPath ?? "";
                if (!string.IsNullOrEmpty(ksp))
                {
                    BuildFileIndex(ksp);

                    string needle = assetPathName.Replace('\\', '/').TrimStart('/');
                    string file = FindFileByName(needle);
                    if (file != null)
                        png = DecodeFileToPng(file, forceOpaqueAlpha);
                }
            }

            PngCache[cacheKey] = png; // null is cached too: don't re-search every export
            return png;
        }

        /// <summary>
        /// Builds (once) an index of every image file under the KSP root, keyed by
        /// lowercased filename. Skips heavy non-texture trees to keep the walk fast.
        /// </summary>
        private static void BuildFileIndex(string root)
        {
            if (FileIndexBuilt && IndexRoot == root)
                return;

            FileIndex = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<string>>(StringComparer.OrdinalIgnoreCase);
            IndexRoot = root;
            FileIndexBuilt = true;

            try
            {
                int budget = 500000;
                foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    if (--budget < 0)
                        break;

                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    bool knownExt = false;
                    foreach (string ke in DiskExtensions)
                        if (ext == ke) { knownExt = true; break; }
                    if (!knownExt)
                        continue;

                    // Skip obvious non-content trees: saves, screenshots, logs, music.
                    string lower = file.ToLowerInvariant();
                    if (lower.Contains("\\saves\\") || lower.Contains("\\screenshots\\") ||
                        lower.Contains("\\logs\\") || lower.Contains("\\music\\") ||
                        lower.Contains("\\thumbs\\") || lower.Contains("\\@thumbs\\"))
                        continue;

                    string name = Path.GetFileName(file).ToLowerInvariant();
                    System.Collections.Generic.List<string> list;
                    if (!FileIndex.TryGetValue(name, out list))
                    {
                        list = new System.Collections.Generic.List<string>();
                        FileIndex[name] = list;
                    }
                    list.Add(file);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[KerbalGlbExporter] Texture file index build failed: " + e.Message);
            }
        }

        /// <summary>
        /// Finds the file for a texture. Strategy, in order:
        ///   1. A file whose path ends with the asset path (exact Unity layout,
        ///      e.g. GameData\Squad\Parts\...\X.dds).
        ///   2. A .dds file named after the asset's leaf, located in a directory that
        ///      also contains a .mu (mesh) file -- i.e. the part's own folder. The
        ///      mod that owns the part almost always ships the texture next to its
        ///      model. NOTE: KSP's real DDS header is 140 bytes (pf.size=32 plus a
        ///      trailing dwReserved), so Unity's real texture bytes are often bigger
        ///      than the nominal header + pixel data. A DDS with extra bytes is
        ///      therefore a STRONGER candidate than one whose size matches exactly.
        ///   3. Any other file named after the leaf (last resort).
        /// The old code returned the first arbitrary same-named file (even from
        /// unrelated mod icon folders), which produced wrong, undecodable textures.
        /// </summary>
        private static string FindFileByName(string needle)
        {
            if (FileIndex == null)
                return null;

            string needleLower = needle.ToLowerInvariant();

            string leaf = needleLower;
            int slash = needleLower.LastIndexOf('/');
            if (slash >= 0 && slash + 1 < needleLower.Length)
                leaf = needleLower.Substring(slash + 1);

            // Collect candidates: leaf with each known extension, preferring .dds.
            System.Collections.Generic.List<string> candidates =
                new System.Collections.Generic.List<string>();
            foreach (string ext in DiskExtensions)
            {
                System.Collections.Generic.List<string> found;
                if (FileIndex.TryGetValue(leaf + ext, out found))
                    candidates.AddRange(found);
            }
            if (candidates.Count == 0)
                return null;

            // Pass 1: exact path suffix match (Unity's own layout).
            foreach (string file in candidates)
            {
                string fl = file.Replace('\\', '/').ToLowerInvariant();
                if (fl.EndsWith("/" + needleLower, StringComparison.Ordinal) ||
                    fl.EndsWith("\\" + needleLower, StringComparison.Ordinal))
                    return file;
            }

            // Pass 2: a DDS sitting next to a .mu model file = the owning part's folder.
            foreach (string file in candidates)
            {
                if (!file.ToLowerInvariant().EndsWith(".dds", StringComparison.Ordinal))
                    continue;
                try
                {
                    string dir = Path.GetDirectoryName(file);
                    if (string.IsNullOrEmpty(dir))
                        continue;
                    foreach (string sibling in Directory.EnumerateFiles(dir, "*.mu"))
                        if (sibling.Length > 0)
                            return file;
                }
                catch (Exception)
                {
                    // Unreadable directory; ignore this candidate.
                }
            }

            // Pass 3: any candidate whose file size is consistent with a real DDS
            // (at least header + minimal pixel data). Extra bytes are fine -- Unity
            // DDS files commonly carry 12-16 bytes of trailing header padding.
            foreach (string file in candidates)
            {
                try
                {
                    FileInfo fi = new FileInfo(file);
                    if (fi.Length >= 140)
                        return file;
                }
                catch (Exception)
                {
                }
            }

            return candidates[0];
        }

        /// <summary>
        /// Decodes an image file on disk (DDS / PNG / TGA) to PNG bytes.
        /// </summary>
        private static byte[] DecodeFileToPng(string file, bool forceOpaqueAlpha)
        {
            try
            {
                byte[] raw = File.ReadAllBytes(file);
                string ext = Path.GetExtension(file).ToLowerInvariant();

                Color32[] px;
                int w, h;

                if (ext == ".dds")
                {
                    if (!DecodeDds(raw, out px, out w, out h))
                        return null;
                }
                else if (ext == ".tga")
                {
                    if (!DecodeTga(raw, out px, out w, out h))
                        return null;
                }
                else if (ext == ".png")
                {
                    if (!DecodePngToRgba(raw, out px, out w, out h))
                        return null;
                }
                else
                {
                    // .jpg and anything else: not worth a software JPEG decoder; KSP
                    // mods that ship .jpg part textures are rare and the material will
                    // simply come through untextured.
                    return null;
                }

                if (px == null || px.Length != w * h || w <= 0 || h <= 0)
                    return null;

                return EncodePng(px, w, h, forceOpaqueAlpha);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[KerbalGlbExporter] Texture decode failed for " +
                    file + ": " + e.Message);
                return null;
            }
        }

        // -----------------------------------------------------------------
        // DDS decoding (software DXT1/DXT3/DXT5 + uncompressed)
        // -----------------------------------------------------------------

        private static bool DecodeDds(byte[] dds, out Color32[] pixels, out int width, out int height)
        {
            pixels = null;
            width = 0;
            height = 0;

            // DDS file: 4-byte magic "DDS ", then a 124-byte header. Layout:
            //   0 magic, 4 size(124), 8 flags, 12 height, 16 width,
            //   76 pixel-format block: 76 size, 80 pfFlags, 84 fourCC, 88 rgbBitCount.
            if (dds == null || dds.Length < 128)
                return false;
            if (!(dds[0] == (byte)'D' && dds[1] == (byte)'D' && dds[2] == (byte)'S' && dds[3] == (byte)' '))
                return false;

            height = BitConverter.ToInt32(dds, 12);
            width = BitConverter.ToInt32(dds, 16);
            uint headerFlags = BitConverter.ToUInt32(dds, 8);
            const uint DDSD_PIXELFORMAT = 0x00001000;
            if ((headerFlags & DDSD_PIXELFORMAT) == 0 || width <= 0 || height <= 0)
                return false;

            uint pfFlags = BitConverter.ToUInt32(dds, 80);
            const uint DDPF_FOURCC = 0x4;
            const uint DDPF_RGB = 0x40;
            const uint DDPF_ALPHAPIXELS = 0x1;

            if ((pfFlags & DDPF_FOURCC) != 0)
            {
                string cc = Encoding.ASCII.GetString(dds, 84, 4);

                if (cc == "DX10")
                    return DecodeDdsDX10(dds, out pixels, out width, out height);

                int blockSize;
                bool isDxt1;
                if (cc == "DXT1") { blockSize = 8; isDxt1 = true; }
                else if (cc == "DXT3" || cc == "DXT5" || cc == "ATCI") { blockSize = 16; isDxt1 = false; }
                else
                {
                    Debug.LogWarning("[KerbalGlbExporter] Unsupported DDS fourCC '" + cc + "'");
                    return false;
                }

                int headerSize = FindPixelDataOffset(dds, width, height, blockSize);
                if (headerSize < 0)
                {
                    Debug.LogWarning("[KerbalGlbExporter] Could not locate pixel data (fourCC " +
                        cc + ", " + width + "x" + height + ", file " + dds.Length + " bytes)");
                    return false;
                }

                int blocksX = (width + 3) / 4;
                int blocksY = (height + 3) / 4;
                int dataLen = blocksX * blocksY * blockSize;
                if (headerSize + dataLen > dds.Length)
                    return false;

                pixels = new Color32[width * height];
                byte[] data = new byte[dataLen];
                Array.Copy(dds, headerSize, data, 0, dataLen);
                DecodeBlocks(data, blocksX, blocksY, isDxt1, pixels, width, height);
                return true;
            }
            else if ((pfFlags & DDPF_RGB) != 0)
            {
                bool hasAlpha = (pfFlags & DDPF_ALPHAPIXELS) != 0;
                int rgbBitCount = BitConverter.ToInt32(dds, 88) & 0xFFFF;
                int bpp = rgbBitCount / 8;
                // Uncompressed pixel data: header + w*h*bpp, with the same
                // size-sniffing Unity padding handling as the compressed path.
                int headerSize = FindUncompressedOffset(dds, width, height, bpp);
                if (headerSize < 0)
                    return false;
                if (bpp == 4)
                {
                    int dataLen = width * height * 4;
                    if (headerSize + dataLen > dds.Length)
                        return false;
                    pixels = new Color32[width * height];
                    for (int i = 0; i < width * height; i++)
                    {
                        int o = headerSize + i * 4;
                        // DDS stores BGRA for 32-bit uncompressed.
                        pixels[i] = new Color32(dds[o + 2], dds[o + 1], dds[o],
                            hasAlpha ? dds[o + 3] : (byte)255);
                    }
                    return true;
                }
                else if (bpp == 3)
                {
                    int dataLen = width * height * 3;
                    if (headerSize + dataLen > dds.Length)
                        return false;
                    pixels = new Color32[width * height];
                    for (int i = 0; i < width * height; i++)
                    {
                        int o = headerSize + i * 3;
                        pixels[i] = new Color32(dds[o + 2], dds[o + 1], dds[o], 255);
                    }
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// DX10-header DDS (pixel data at offset 144, DXGI format at offset 92).
        /// BC1 -> DXT1 path, BC2/BC3 -> DXT5 path; BC4/BC5/BC6/BC7 fall back to DXT5
        /// decoding of the RGB payload where layout-compatible, else are skipped.
        /// </summary>
        private static bool DecodeDdsDX10(byte[] dds, out Color32[] pixels, out int width, out int height)
        {
            pixels = null;
            width = 0;
            height = 0;

            if (dds.Length < 144)
                return false;

            uint dxgiFormat = BitConverter.ToUInt32(dds, 92);
            int headerSize = 144;

            bool isDxt1;
            int blockSize;
            switch (dxgiFormat)
            {
                case 71:  // BC4: single channel; treat as DXT5 with the RGB payload ignored
                case 74:  // BC5
                case 80:
                case 87:
                    isDxt1 = false; blockSize = 16; break;
                case 83:  // BC1/DXT1
                    isDxt1 = true; blockSize = 8; break;
                case 77:  // BC2/DXT3
                case 78:  // BC3/DXT5
                case 95:  // BC7
                case 96:  // BC6H
                case 98:
                    isDxt1 = false; blockSize = 16; break;
                default:
                    Debug.LogWarning("[KerbalGlbExporter] Unsupported DX10 DXGI format " + dxgiFormat);
                    return false;
            }

            // BC7/BC6 have a different block layout than DXT5; decoding them as DXT5
            // would produce garbage. They are rare in KSP; skip rather than corrupt.
            if (dxgiFormat == 95 || dxgiFormat == 96 || dxgiFormat == 98)
                return false;

            int blocksX = (width + 3) / 4;
            int blocksY = (height + 3) / 4;
            int dataLen = blocksX * blocksY * blockSize;
            if (headerSize + dataLen > dds.Length)
                return false;

            width = BitConverter.ToInt32(dds, 16);
            height = BitConverter.ToInt32(dds, 12);
            blocksX = (width + 3) / 4;
            blocksY = (height + 3) / 4;
            dataLen = blocksX * blocksY * blockSize;
            if (headerSize + dataLen > dds.Length)
                return false;

            pixels = new Color32[width * height];
            byte[] data = new byte[dataLen];
            Array.Copy(dds, headerSize, data, 0, dataLen);
            DecodeBlocks(data, blocksX, blocksY, isDxt1, pixels, width, height);
            return true;
        }

        /// <summary>
        /// Locates the start of the pixel data inside a classic DDS file.
        ///
        /// Unity/KSP write the standard 128-byte DDS header (124-byte header +
        /// 4 bytes reserved). The pixel data -- base mip level first, optionally
        /// followed by the rest of the mipmap chain -- always starts at 128.
        ///
        /// An earlier version sniffed for the offset with the "smallest leftover",
        /// which silently picked 144 for files whose size happens to fit better
        /// there (e.g. mipmap chains), shifting every block read and producing
        /// garbage textures. The offset is now fixed at 128, with a sanity check
        /// that the file is at least large enough to hold the base level.
        /// </summary>
        private static int FindPixelDataOffset(byte[] dds, int width, int height, int blockSize)
        {
            long pixelsLen = (long)((width + 3) / 4) * ((height + 3) / 4) * blockSize;
            if (dds.Length < 128 + pixelsLen)
                return -1;
            return 128;
        }

        /// <summary>
        /// Same for uncompressed DDS (w*h*bpp bytes of pixel data).
        /// </summary>
        private static int FindUncompressedOffset(byte[] dds, int width, int height, int bytesPerPixel)
        {
            long pixelsLen = (long)width * height * bytesPerPixel;
            if (dds.Length < 128 + pixelsLen)
                return -1;
            return 128;
        }

        /// <summary>
        /// Software DXT1/DXT5 block decoder. Standard implementation; produces RGBA8888.
        ///
        /// Block layouts (both store 16 pixels as 16 2-bit indices = 32 bits = 4 bytes,
        /// read pair-by-pair LSB-first):
        ///   DXT1: [c0:2][c1:2][rgbIndices:4]                    = 8 bytes
        ///   DXT5: [a0:1][a1:1][alphaSelectors:6][rgbIndices:4]  = 16 bytes
        /// Bug fixed here: the RGB indices of a DXT5 block start at byte 14, AFTER
        /// the 6-byte alpha-selector field. Reading them from byte 8 made every
        /// pixel sample alpha/endpoint bytes as indices: the flat gray-band garbage
        /// textures. Also, the DXT5 alpha selectors are 3 bits each, packed
        /// continuously across bytes 10-15 (not 4-bit nibbles).
        /// </summary>
        private static void DecodeBlocks(byte[] data, int blocksX, int blocksY, bool isDxt1,
                                         Color32[] output, int width, int height)
        {
            int dataLen = data.Length;

            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    int blockOffset = (by * blocksX + bx) * (isDxt1 ? 8 : 16);
                    if (blockOffset + (isDxt1 ? 8 : 16) > dataLen)
                        break;

                    ushort c0 = (ushort)(data[blockOffset] | data[blockOffset + 1] << 8);
                    ushort c1 = (ushort)(data[blockOffset + 2] | data[blockOffset + 3] << 8);

                    byte r0 = (byte)((c0 >> 11) << 3);
                    byte g0 = (byte)(((c0 >> 5) & 0x3F) << 2);
                    byte b0 = (byte)((c0 & 0x1F) << 3);
                    byte r1 = (byte)((c1 >> 11) << 3);
                    byte g1 = (byte)(((c1 >> 5) & 0x3F) << 2);
                    byte b1 = (byte)((c1 & 0x1F) << 3);

                    // Build the 4-color RGB palette.
                    byte[] pr = new byte[4], pg = new byte[4], pb = new byte[4];
                    pr[0] = r0; pg[0] = g0; pb[0] = b0;
                    pr[1] = r1; pg[1] = g1; pb[1] = b1;
                    if (c0 > c1)
                    {
                        pr[2] = (byte)((2 * r0 + r1 + 1) / 3);
                        pg[2] = (byte)((2 * g0 + g1 + 1) / 3);
                        pb[2] = (byte)((2 * b0 + b1 + 1) / 3);
                        pr[3] = (byte)((r0 + 2 * r1 + 1) / 3);
                        pg[3] = (byte)((g0 + 2 * g1 + 1) / 3);
                        pb[3] = (byte)((b0 + 2 * b1 + 1) / 3);
                    }
                    else
                    {
                        pr[2] = (byte)((r0 + r1) / 2);
                        pg[2] = (byte)((g0 + g1) / 2);
                        pb[2] = (byte)((b0 + b1) / 2);
                        pr[3] = 0; pg[3] = 0; pb[3] = 0;
                    }

                    // DXT1 mode-1 palette alpha: index 3 is transparent when c0 <= c1.
                    // DXT5 alpha comes from the interpolated alpha block below.
                    byte[] pa = new byte[4];
                    pa[0] = 255; pa[1] = 255; pa[2] = 255; pa[3] = 255;
                    if (isDxt1 && c0 <= c1)
                        pa[3] = 0;

                    byte[] blockAlpha = new byte[16];
                    int indexStart;

                    if (isDxt1)
                    {
                        // DXT1 alpha is carried by the 2-bit indices themselves.
                        // RGB indices start at byte 4.
                        indexStart = blockOffset + 4;
                    }
                    else
                    {
                        // DXT5: alpha endpoints a0/a1 at bytes 8-9, then 16 3-bit
                        // selectors packed continuously across bytes 10-15.
                        byte a0 = data[blockOffset + 8];
                        byte a1 = data[blockOffset + 9];
                        for (int i = 0; i < 16; i++)
                        {
                            if (a0 == a1)
                            {
                                blockAlpha[i] = a0;
                                continue;
                            }
                            int bit = i * 3;
                            int byteIdx = 10 + (bit >> 3);
                            int selector = (data[byteIdx] >> (bit & 7)) & 0x7;
                            if ((bit & 7) > 4 && byteIdx + 1 < dataLen)
                                selector |= (data[byteIdx + 1] << 8) & 0x7;
                            blockAlpha[i] = InterpAlpha(a0, a1, selector);
                        }
                        // RGB indices start at byte 14.
                        indexStart = blockOffset + 14;
                    }

                    for (int i = 0; i < 16; i++)
                    {
                        int px = bx * 4 + (i & 3);
                        int py = by * 4 + (i >> 2);
                        if (px >= width || py >= height)
                            continue;

                        // 16 2-bit indices, LSB-first pair-by-pair: pixel i lives
                        // in byte i/2, bits (i%2)*2..(i%2)*2+1 (standard DXT layout).
                        int idxOffset = indexStart + (i >> 1);
                        if (idxOffset >= dataLen)
                            continue;
                        int idx = (data[idxOffset] >> ((i & 1) * 2)) & 0x3;

                        byte alpha = isDxt1 ? pa[idx] : blockAlpha[i];
                        output[py * width + px] = new Color32(pr[idx], pg[idx], pb[idx], alpha);
                    }
                }
            }
        }

        private static byte InterpAlpha(byte a0, byte a1, int selector)
        {
            if (selector == 0) return a0;
            if (selector == 1) return a1;
            if (a0 > a1)
            {
                // 7-step interpolation between a0 (top) and a1
                if (selector < 9)
                    return (byte)(((9 - selector) * a0 + (selector - 1) * a1 + 4) / 8);
                return 0;
            }
            else
            {
                if (selector < 7)
                    return (byte)(((7 - selector) * a0 + selector * a1 + 3) / 6);
                return 255;
            }
        }

        // -----------------------------------------------------------------
        // TGA decoding (uncompressed 24/32-bit, the only variant KSP mods ship)
        // -----------------------------------------------------------------

        private static bool DecodeTga(byte[] tga, out Color32[] pixels, out int width, out int height)
        {
            pixels = null;
            width = 0;
            height = 0;

            if (tga == null || tga.Length < 18)
                return false;

            int tgaWidth = tga[12] | tga[13] << 8;
            int tgaHeight = tga[14] | tga[15] << 8;
            byte bpp = tga[16];
            byte descriptor = tga[17];
            if (tgaWidth <= 0 || tgaHeight <= 0 || (bpp != 24 && bpp != 32))
                return false;

            int headerLen = 18 + tga[0]; // + image ID field
            // Align to pixel boundary
            int dataStart = headerLen;
            if (dataStart + tgaWidth * tgaHeight * (bpp / 8) > tga.Length)
                return false;

            pixels = new Color32[tgaWidth * tgaHeight];
            bool bottomFirst = (descriptor & 0x20) == 0; // bit 5 clear = bottom-up

            int bytesPerPixel = bpp / 8;
            for (int y = 0; y < tgaHeight; y++)
            {
                int srcY = bottomFirst ? tgaHeight - 1 - y : y;
                for (int x = 0; x < tgaWidth; x++)
                {
                    int o = dataStart + (srcY * tgaWidth + x) * bytesPerPixel;
                    byte b = tga[o], g = tga[o + 1], r = tga[o + 2];
                    byte a = bytesPerPixel == 4 ? tga[o + 3] : (byte)255;
                    pixels[y * tgaWidth + x] = new Color32(r, g, b, a);
                }
            }

            width = tgaWidth;
            height = tgaHeight;
            return true;
        }

        // -----------------------------------------------------------------
        // PNG decoding (minimal: 8-bit RGB/RGBA, non-interlaced, filters 0-4)
        // -----------------------------------------------------------------

        private static bool DecodePngToRgba(byte[] png, out Color32[] pixels, out int width, out int height)
        {
            pixels = null;
            width = 0;
            height = 0;

            // Signature
            if (png == null || png.Length < 8)
                return false;
            if (!(png[0] == 0x89 && png[1] == 'P' && png[2] == 'N' && png[3] == 'G'))
                return false;

            int pos = 8;
            int w = 0, h = 0;
            byte bitDepth = 0, colorType = 0;
            MemoryStream idat = new MemoryStream();

            while (pos + 8 <= png.Length)
            {
                uint len = (uint)(png[pos] << 24 | png[pos + 1] << 16 | png[pos + 2] << 8 | png[pos + 3]);
                string type = Encoding.ASCII.GetString(png, pos + 4, 4);
                int dataStart = pos + 8;
                if (dataStart + len > png.Length)
                    return false;

                if (type == "IHDR")
                {
                    w = png[dataStart] << 24 | png[dataStart + 1] << 16 | png[dataStart + 2] << 8 | png[dataStart + 3];
                    h = png[dataStart + 4] << 24 | png[dataStart + 5] << 16 | png[dataStart + 6] << 8 | png[dataStart + 7];
                    bitDepth = png[dataStart + 8];
                    colorType = png[dataStart + 9];
                    byte interlace = png[dataStart + 12];
                    if (interlace != 0)
                        return false; // interlaced PNGs are not worth supporting here
                }
                else if (type == "IDAT")
                {
                    idat.Write(png, dataStart, (int)len);
                }
                else if (type == "IEND")
                {
                    break;
                }

                pos = dataStart + (int)len + 4; // skip CRC
            }

            if (w <= 0 || h <= 0 || bitDepth != 8 || (colorType != 2 && colorType != 6))
                return false;

            int channels = colorType == 6 ? 4 : 3;
            byte[] raw = idat.ToArray();
            byte[] scanned = Inflate(raw);
            if (scanned == null)
                return false;

            int stride = w * channels;
            if (scanned.Length < (stride + 1) * h)
                return false;

            pixels = new Color32[w * h];
            byte[] prev = new byte[stride];
            byte[] cur = new byte[stride];

            for (int y = 0; y < h; y++)
            {
                int rowStart = y * (stride + 1);
                byte filter = scanned[rowStart];
                Array.Copy(scanned, rowStart + 1, cur, 0, stride);

                // Undo the filter.
                for (int x = 0; x < stride; x++)
                {
                    int a = x >= channels ? cur[x - channels] : 0;
                    int b = prev[x];
                    int c = x >= channels ? prev[x - channels] : 0;
                    int value = cur[x];
                    switch (filter)
                    {
                        case 0: break;
                        case 1: value += a; break;
                        case 2: value += b; break;
                        case 3: value += (a + b) / 2; break;
                        case 4:
                            int p = a + b - c;
                            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                            int pred = (pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c);
                            value += pred;
                            break;
                    }
                    cur[x] = (byte)value;
                }

                for (int x = 0; x < w; x++)
                {
                    byte r = cur[x * channels];
                    byte g = cur[x * channels + 1];
                    byte b = cur[x * channels + 2];
                    byte a = channels == 4 ? cur[x * channels + 3] : (byte)255;
                    pixels[y * w + x] = new Color32(r, g, b, a);
                }

                byte[] tmp = prev;
                prev = cur;
                cur = tmp;
            }

            width = w;
            height = h;
            return true;
        }

        /// <summary>
        /// Inflates a zlib stream (2-byte header + raw deflate + 4-byte Adler-32) using
        /// the framework's DeflateStream. PNG's IDAT is raw deflate, which is exactly
        /// what DeflateStream consumes; only the zlib wrapper is stripped here.
        /// </summary>
        private static byte[] Inflate(byte[] data)
        {
            try
            {
                if (data == null || data.Length < 6)
                    return null;

                // zlib header is 2 bytes; if the FDICT bit (0x20 in FLG) is set there
                // are 4 extra dictionary-id bytes.
                int headerLen = 2;
                if ((data[1] & 0x20) != 0)
                    headerLen += 4;

                using (MemoryStream input = new MemoryStream(data, headerLen, data.Length - headerLen - 4))
                using (DeflateStream ds = new DeflateStream(input, CompressionMode.Decompress))
                using (MemoryStream output = new MemoryStream())
                {
                    byte[] buffer = new byte[1 << 16];
                    int read;
                    while ((read = ds.Read(buffer, 0, buffer.Length)) > 0)
                        output.Write(buffer, 0, read);
                    return output.ToArray();
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        // -----------------------------------------------------------------
        // PNG encoding (self-contained; no ImageConversionModule)
        // -----------------------------------------------------------------

        /// <summary>
        /// Encodes RGBA8888 pixels to a PNG file's bytes. Rows are written top-first
        /// (PNG native). Uses zlib "stored" (uncompressed) deflate blocks -- larger than
        /// a real deflate but perfectly valid, dependency-free, and the GLB is already
        /// carrying the geometry; texture size is a secondary concern.
        /// </summary>
        private static byte[] EncodePng(Color32[] pixels, int width, int height)
        {
            return EncodePng(pixels, width, height, false);
        }

        /// <summary>
        /// forceOpaqueAlpha: write every pixel's alpha as 255 regardless of the source
        /// pixel. KSP part DDS files often carry an alpha channel that is a shader mask
        /// (large fully-transparent regions); glTF multiplies the base color texture's
        /// alpha into the surface, so an opaque part whose DDS happens to have mask
        /// alpha would render transparent in Blender. Genuine transparency is carried
        /// by the material's color alpha (alphaMode BLEND), not the texture.
        /// </summary>
        private static byte[] EncodePng(Color32[] pixels, int width, int height, bool forceOpaqueAlpha)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                // PNG signature
                ms.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);

                // IHDR
                byte[] ihdr = new byte[13];
                WriteBEU32(ihdr, 0, (uint)width);
                WriteBEU32(ihdr, 4, (uint)height);
                ihdr[8] = 8;  // bit depth
                ihdr[9] = 6;  // color type RGBA
                ihdr[10] = 0; // compression
                ihdr[11] = 0; // filter
                ihdr[12] = 0; // interlace
                WriteChunk(ms, "IHDR", ihdr);

                // IDAT: zlib stream of filtered scanlines, stored blocks.
                int stride = width * 4;
                int rawLen = (stride + 1) * height;
                byte[] raw = new byte[rawLen];
                for (int y = 0; y < height; y++)
                {
                    int rowStart = y * (stride + 1);
                    raw[rowStart] = 0; // filter: none
                    for (int x = 0; x < width; x++)
                    {
                        Color32 c = pixels[y * width + x];
                        int o = rowStart + 1 + x * 4;
                        raw[o] = c.r;
                        raw[o + 1] = c.g;
                        raw[o + 2] = c.b;
                        raw[o + 3] = forceOpaqueAlpha ? (byte)255 : c.a;
                    }
                }

                byte[] zlib = WrapZlib(raw);
                WriteChunk(ms, "IDAT", zlib);

                // IEND
                WriteChunk(ms, "IEND", new byte[0]);

                return ms.ToArray();
            }
        }

        /// <summary>
        /// Wraps raw bytes in a zlib stream (2-byte header + deflate + Adler-32) using
        /// the framework's DeflateStream. Real compression, no dependencies.
        /// </summary>
        private static byte[] WrapZlib(byte[] raw)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                // zlib header: CM=8 (deflate), CINFO=7 (32K window), FCHECK so that
                // (CMF*256 + FLG) % 31 == 0.
                byte cmf = 0x78;
                byte flg = 0x00;
                int check = (cmf * 256 + flg) % 31;
                if (check != 0)
                    flg = (byte)(flg + (31 - check));
                ms.WriteByte(cmf);
                ms.WriteByte(flg);

                using (DeflateStream ds = new DeflateStream(ms, CompressionMode.Compress, true))
                {
                    ds.Write(raw, 0, raw.Length);
                } // leaveOpen=true keeps ms usable

                // Adler-32 checksum of the uncompressed data, big-endian.
                uint a = 1, b = 0;
                for (int i = 0; i < raw.Length; i++)
                {
                    a = (a + raw[i]) % 65521;
                    b = (b + a) % 65521;
                }
                uint adler = (b << 16) | a;
                ms.WriteByte((byte)(adler >> 24));
                ms.WriteByte((byte)(adler >> 16));
                ms.WriteByte((byte)(adler >> 8));
                ms.WriteByte((byte)adler);

                return ms.ToArray();
            }
        }

        private static void WriteChunk(MemoryStream ms, string type, byte[] data)
        {
            byte[] len = new byte[4];
            WriteBEU32(len, 0, (uint)data.Length);
            ms.Write(len, 0, 4);

            byte[] typeBytes = Encoding.ASCII.GetBytes(type);
            ms.Write(typeBytes, 0, 4);
            ms.Write(data, 0, data.Length);

            uint crc = Crc32(typeBytes, data);
            byte[] crcBytes = new byte[4];
            WriteBEU32(crcBytes, 0, crc);
            ms.Write(crcBytes, 0, 4);
        }

        private static void WriteBEU32(byte[] buf, int offset, uint value)
        {
            buf[offset] = (byte)(value >> 24);
            buf[offset + 1] = (byte)(value >> 16);
            buf[offset + 2] = (byte)(value >> 8);
            buf[offset + 3] = (byte)value;
        }

        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            uint[] table = new uint[256];
            for (int i = 0; i < 256; i++)
            {
                uint c = (uint)i;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                table[i] = c;
            }
            return table;
        }

        private static uint Crc32(byte[] a, byte[] b)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < a.Length; i++)
                crc = CrcTable[(crc ^ a[i]) & 0xFF] ^ (crc >> 8);
            for (int i = 0; i < b.Length; i++)
                crc = CrcTable[(crc ^ b[i]) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFFu;
        }

        /// <summary>
        /// Best-effort human-readable name for a texture or material, for diagnostics.
        /// </summary>
        private static string SafeName(UnityEngine.Object obj)
        {
            try
            {
                return obj != null ? obj.name : "<null>";
            }
            catch (Exception)
            {
                return "<unknown>";
            }
        }
    }
}
