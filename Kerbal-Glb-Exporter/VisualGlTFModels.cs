using System.Collections.Generic;

namespace Kerbal_Glb_Exporter
{
    using UnityEngine;
    // ---------------------------------------------------------------------
    // Data model for the visual (GLB) export.
    //
    // The print pipeline flattens everything into a List<Triangle> immediately, which is
    // exactly right for slicers and exactly wrong for Blender: it throws away UVs,
    // material assignment, the transform hierarchy, and part boundaries. This file defines
    // a small intermediate representation that keeps all of that, which VisualSceneCollector
    // fills and GlbWriter serializes.
    //
    // Conventions:
    //  - Positions and normals are already in glTF space: right-handed, Y-up, left-handed
    //    Z-forward Unity coordinates negated on Z (see VisualSceneCollector for why).
    //    The GLB writer does NO axis conversion of its own -- what is stored here is what
    //    goes in the buffer, byte for byte.
    //  - Indices are 32-bit only. 16-bit would halve the buffer for small meshes, but the
    //    65535-vertex ceiling per primitive is a trap on large KSP parts and the memory
    //    saving is irrelevant next to the texture payloads.
    // ---------------------------------------------------------------------

    /// <summary>One vertex of a mesh primitive, in glTF space.</summary>
    internal struct VisualVertex
    {
        public float X, Y, Z;

        /// <summary>UV in glTF convention (v already flipped for the top-left image origin).</summary>
        public float U, V;

        /// <summary>
        /// Normal in glTF space. Only meaningful when the owning primitive's HasNormals
        /// is true; zero otherwise. Meshes without normals are legal in glTF and come
        /// through flat -- the NORMAL accessor is omitted entirely in that case.
        /// </summary>
        public float NX, NY, NZ;
    }

    /// <summary>
    /// A renderable sub-mesh: a flat list of vertices plus a triangle index list, and the
    /// material that applies to it. One Unity Mesh with N submeshes becomes N of these.
    /// </summary>
    internal sealed class VisualPrimitive
    {
        public readonly List<VisualVertex> Vertices = new List<VisualVertex>();
        public readonly List<uint> Indices = new List<uint>();
        public int MaterialIndex = -1;

        // False when the source mesh had no UVs / no normals at all, in which case the
        // corresponding glTF accessor is omitted entirely rather than written as zeros.
        public bool HasUVs;
        public bool HasNormals;
    }

    /// <summary>
    /// A mesh made of one or more primitives, sharing one node transform. Maps to a glTF
    /// mesh object (which in turn holds glTF primitives).
    /// </summary>
    internal sealed class VisualMesh
    {
        public string Name;
        public readonly List<VisualPrimitive> Primitives = new List<VisualPrimitive>();

        /// <summary>
        /// True when the source mesh carried a usable UV channel (uv array matching the
        /// vertex count). Set by the collector for the WHOLE mesh, not per primitive,
        /// because the glTF writer uses it to sanitize textured materials: a material
        /// with a baseColorTexture assigned to a primitive of a UV-less mesh is illegal
        /// glTF (the texture binding needs TEXCOORD_0), and strict validators reject it.
        /// </summary>
        public bool HasUVs;

        /// <summary>
        /// True when the geometry was baked from a SkinnedMeshRenderer. Skinned bakes
        /// are EXCLUDED from the FINAL-GEOMETRY PASS measurement (pivot/floor target):
        /// their bake space is a known weak spot (the mis-placed 41 m antenna panel),
        /// and a single floated bake must not drag the CoM pivot or the "on the
        /// floor" Y off the real craft. They are still EXPORTED -- only the
        /// measurement ignores them.
        /// </summary>
        public bool IsSkinnedBake;
    }

    /// <summary>
    /// A node in the scene hierarchy. Part roots hang off the scene root; every Unity
    /// transform below a part root (animatable sub-objects, deployed panels, etc.) becomes
    /// a child node, so the exported hierarchy matches what moves in Blender.
    /// </summary>
    internal sealed class VisualNode
    {
        public string Name;

        /// <summary>Local transform relative to the parent node (column-major, glTF convention).</summary>
        public float[] Matrix = new float[16];

        /// <summary>
        /// Decomposed local TRS (Unity LOCAL space), kept ALONGSIDE Matrix. glTF nodes
        /// may carry either "matrix" or "translation"/"rotation"/"scale", but NOT both:
        /// an animation channel may only target the TRS properties of a node WITHOUT a
        /// matrix (the Khronos validator rejects it with
        /// ANIMATION_CHANNEL_TARGET_NODE_MATRIX). Part roots need the world placement in
        /// "matrix" (their glTF parent is the craft root, not their Unity parent), but a
        /// recorded animation channel targets exactly those nodes -- so for part roots
        /// the writer emits the local TRS here and the world placement is folded into
        /// the node's parent instead. Null for skinned-mesh nodes (world-baked, identity
        /// by construction) and for nodes that never move.
        /// </summary>
        public float[] LocalTranslation;
        public float[] LocalRotation; // x, y, z, w
        public float[] LocalScale;

        /// <summary>
        /// True when a recorded animation channel targets this node. Set by
        /// BindClipNodes after binding; the writer uses it to emit TRS instead of
        /// "matrix" on animated nodes (a node with "matrix" cannot be animated --
        /// ANIMATION_CHANNEL_TARGET_NODE_MATRIX).
        /// </summary>
        public bool Animated;

        /// <summary>
        /// Pre-converted glTF-space local TRS, used INSTEAD of the Unity-local
        /// fields when present. The collector's hierarchy-flattening step promotes
        /// children of empty wrapper nodes and re-parents them, absorbing the
        /// wrapper's transform into the child's local matrix -- which invalidates the
        /// Unity-local TRS captured at collection time. For ANIMATED promoted nodes
        /// the flattening decomposes the NEW combined glTF matrix into these fields,
        /// so the writer emits a TRS consistent with the node's actual parent.
        /// Null when the node was never re-parented (the normal case).
        /// </summary>
        public float[] GltfTranslation;
        public float[] GltfRotation; // x, y, z, w
        public float[] GltfScale;

        public List<VisualNode> Children = new List<VisualNode>();

        /// <summary>Index into the mesh list, or -1 for pure hierarchy nodes.</summary>
        public int MeshIndex = -1;

        /// <summary>Index into the lights list, or -1 when this node carries no light.</summary>
        public int LightIndex = -1;

        /// <summary>
        /// The Unity transform this node was built from, so recorded animation
        /// channels can be bound to it after the tree is collected (the tree
        /// collapses/re-parents nodes, so binding cannot be done by name or
        /// position afterwards). Null for synthetic nodes (craft root, light-only).
        /// </summary>
        public Transform SourceTransform;

        /// <summary>
        /// True for nodes whose geometry is BAKED into world space (skinned meshes:
        /// the vertices already carry absolute positions and the node matrix is
        /// identity). Such a node CANNOT be moved by the origin pass, which shifts
        /// node MATRICES -- the shift has to be written onto the node as a
        /// translation instead, or the mesh stays pinned to the scene origin while
        /// the rest of the craft moves (the "the pivot is always the root part" bug:
        /// the root part's skinned mesh sat at the origin, exactly where the pivot
        /// is, so it looked like the pivot WAS that part regardless of the CoM).
        /// </summary>
        public bool WorldBaked;

        /// <summary>
        /// World-space matrix (column-major glTF space) captured at collection time.
        /// Used to compute correct local matrices after hierarchy assembly.
        /// </summary>
        public float[] WorldMatrix;
    }

    /// <summary>
    /// One glTF animation clip: a named list of TRS channels, each driving one scene
    /// node over time. Filled by the optional in-game motion recorder (see
    /// VisualSceneCollector.CaptureClip): the mod has no access to KSP part action
    /// definitions, so the honest way to get "solar panels unfolding" into a GLB is to
    /// record what the user plays in the game and bake it.
    /// </summary>
    internal sealed class VisualAnimationClip
    {
        public string Name = "clip";

        /// <summary>Clip duration in seconds.</summary>
        public float Duration;

        public readonly List<VisualAnimationChannel> Channels = new List<VisualAnimationChannel>();
    }

    /// <summary>
    /// One animated channel: keyframed translation and/or rotation of one node.
    /// SCALE IS DELIBERATELY NOT RECORDED. KSP part animation is rigid-body motion:
    /// deployment actions translate and rotate hinges, struts and doors, they never
    /// scale a part (the only "scaling" in KSP is variant swaps and shroud stretch,
    /// which are discrete state changes, not animation). Recording scale would
    /// therefore add a third channel per transform that is constant in every real
    /// recording, bloating the GLB and cluttering Blender's NLA with a flat scale
    /// track per node. If a future KSP mod ever animates scale, the change belongs
    /// here: add a Scale list to this class, a sampler in GlbWriter, and a motion
    /// check in VisualAnimationRecorder.BuildClips.
    ///
    /// Times are in seconds, non-decreasing.
    /// Samples are Unity LOCAL values; the glTF writer converts them to glTF space.
    /// </summary>
    internal sealed class VisualAnimationChannel
    {
        /// <summary>Index of the animated node in the scene node list.</summary>
        public int NodeIndex = -1;

        /// <summary>The Unity transform this channel was recorded from (set by the recorder).</summary>
        public Transform SourceTransform;

        /// <summary>Sample times, seconds. At least 2 samples per recorded channel.</summary>
        public readonly List<float> Times = new List<float>();

        /// <summary>3 floats per sample (x, y, z). Null when the transform did not translate.</summary>
        public List<float> Translation;

        /// <summary>4 floats per sample (x, y, z, w), unit quaternion. Null when it did not rotate.</summary>
        public List<float> Rotation;

        /// <summary>
        /// The node's Unity WORLD pose at BIND time (collection moment), in Unity space:
        /// translation xyz, then rotation xyzw. BindClipsToFinalMatrices converts the
        /// recorded Unity-LOCAL samples to world poses and rebases them against this
        /// reference, so playback is the motion DELTA on top of the static pose and is
        /// independent of which glTF parent the node ended up under after flattening
        /// (the "radiator panels fly 7.7 meters away when the clip plays" symptom).
        /// Kept for diagnostics only -- the writer never reads them.
        /// </summary>
        public float[] ReferenceTranslation;
        public float[] ReferenceRotation; // x, y, z, w (Unity-world, bind time)

        /// <summary>
        /// The node's STATIC local pose in the frame its recorded samples are kept in
        /// (Unity-handed, relative to the node's glTF parent): translation xyz, then
        /// rotation xyzw. Set by BindClipsToFinalMatrices from the node's final local
        /// matrix, right before the samples are rebased.
        ///
        /// WHY IT EXISTS: the glTF player REPLACES a node's local TRS with the sampler
        /// output during playback, so the FIRST sample of every channel must equal the
        /// node's rest pose or the part SNAPS to a different orientation the moment the
        /// clip starts. Reconstructing that first sample by re-expressing the recorded
        /// motion through the parent frame (BakeBindPoseIntoSamples) is only exact when
        /// the recorded frame and the final glTF parent frame line up; when they do not
        /// (a parent carrying a "matrix" node, a re-parented node) the clip used to
        /// start 180 degrees away from the static pose -- the "airbrakes flip on the X
        /// axis from frame 0" bug. Storing the rest pose here lets the rebasing ANCHOR
        /// the first sample to it and carry the recorded motion as a delta, which is
        /// correct by construction whatever the parent frame turns out to be.
        /// </summary>
        public float[] RestLocalTranslation;
        public float[] RestLocalRotation; // x, y, z, w
    }

    /// <summary>A texture image embedded in the GLB.</summary>
    internal sealed class VisualTexture
    {
        public string Name;

        /// <summary>PNG file bytes. Embedded in the buffer view as image/png.</summary>
        public byte[] PngBytes;

        /// <summary>
        /// True when this texture's alpha channel carries real transparency (at
        /// least one pixel below 255) instead of a flat opaque fill. Used to emit
        /// alphaMode BLEND for Textures Unlimited transparent materials whose
        /// texture alpha IS the in-game transparency. Pure metadata; not written
        /// to the GLB itself.
        /// </summary>
        public bool HasMeaningfulAlpha = false;
    }

    /// <summary>A glTF material: PBR metal/rough plus optional base color texture.</summary>
    internal sealed class VisualMaterial
    {
        public string Name;

        /// <summary>Base color (linear RGB + alpha). White when unknown.</summary>
        public float R = 1f, G = 1f, B = 1f, A = 1f;

        /// <summary>Perceptual roughness 0..1.</summary>
        public float Roughness = 0.6f;

        /// <summary>Metallic 0..1.</summary>
        public float Metallic = 0f;

        /// <summary>Emissive color (linear RGB).</summary>
        public float ER = 0f, EG = 0f, EB = 0f;

        /// <summary>
        /// Emissive strength multiplier. Values above 1 are written with the
        /// KHR_materials_emissive_strength extension; the core spec clamps to 1.
        /// </summary>
        public float EmissiveStrength = 1f;

        /// <summary>Index into the texture list, or -1.</summary>
        public int BaseColorTextureIndex = -1;

        /// <summary>
        /// Index into the texture list of the ROUGHNESS MAP, or -1. Packed as a
        /// glTF metallicRoughnessTexture (roughness in the GREEN channel, per spec);
        /// the material's roughnessFactor still multiplies it, so the scalar stays
        /// the fallback when no map could be extracted. Source varies by shader:
        /// stock KSP uses the alpha of _BumpSpecMap (Squad's gloss map), TU uses
        /// the alpha of _MaskTex (or of the diffuse in TU_STOCK_SPEC mode).
        /// </summary>
        public int RoughnessTextureIndex = -1;

        /// <summary>
        /// Index into the texture list of the NORMAL MAP, or -1. KSP part shaders
        /// store tangent-space normals in _BumpMap (the file IS already a normal
        /// map -- the shader just unpacks it), so the map is exported as-is with
        /// normalTexture scale 1.0; no conversion.
        /// </summary>
        public int NormalTextureIndex = -1;

        /// <summary>
        /// Index into the texture list of the EMISSIVE MASK (the map the in-game
        /// shader multiplies the emissive color by -- cockpit instrument glow, lamp
        /// panels), or -1. Emitted as the glTF material's emissiveTexture: the
        /// emissiveFactor then modulates it per-texel exactly like in game, instead
        /// of a uniform glow saturating the whole part.
        /// </summary>
        public int EmissiveTextureIndex = -1;

        /// <summary>
        /// True when the glass material's transparency is a CUTOUT MASK in the
        /// texture (KSP/Alpha/Cutoff _Cutoff in 0..1 -- stock windows punch holes
        /// through the hull texture). The writer keeps base alpha at 1 for these
        /// so only the texture's holes go transparent, instead of tinting the
        /// whole surface uniformly.
        /// </summary>
        public bool IsCutoutGlass = false;

        /// <summary>
        /// True when the material was detected as GLASS (Unity render queue above
        /// the opaque Geometry queue, or an alpha-test cutout mask). Always
        /// reflected in the material's name with a " [glass]" suffix; with the
        /// transparent-materials export option enabled it also exports as
        /// alphaMode BLEND.
        /// </summary>
        public bool IsGlass = false;

        /// <summary>
        /// True when the base color texture kept a non-trivial alpha channel at
        /// extraction (NOT force-flattened to opaque). Set for Textures Unlimited
        /// transparent materials (TU/Transparent/*), whose in-game alpha is
        /// _Opacity * _Color.a * textureAlpha -- the texture alpha IS the
        /// transparency -- and for opt-in glass materials (see IsGlass). The writer
        /// emits alphaMode BLEND for such materials even when baseColorFactor
        /// alpha is 1, or Blender would ignore the texture's alpha and render the
        /// part solid.
        /// </summary>
        public bool BaseColorTextureHasAlpha = false;

        /// <summary>
        /// True when the material's glow comes from a deliberate full-bright color
        /// (Textures Unlimited's _EmissiveColor with nonzero alpha, i.e. the shader
        /// computes emission = _Emissive * _EmissiveColor * alpha). The writer
        /// exempts such materials from the textured-no-mask emissive attenuation,
        /// which exists only to tame RESIDUAL glow on stock parts.
        /// </summary>
        public bool FullBrightEmissive = false;
    }

    /// <summary>
    /// A punctual light: point, spot, or directional. All three are covered by the
    /// KHR_lights_punctual extension; area/rectangle lights are not representable in
    /// glTF and are filtered out by the collector.
    /// </summary>
    internal enum VisualLightType
    {
        Point,
        Spot,
        Directional
    }

    internal sealed class VisualLight
    {
        public string Name;
        public VisualLightType Type;

        /// <summary>Linear RGB in 0..1 (values above 1 are legal and mean "bright").</summary>
        public float R = 1f, G = 1f, B = 1f;

        /// <summary>Luminous intensity in candela (point/spot) or lux (directional).</summary>
        public float Intensity = 1f;

        /// <summary>Spot inner cone angle in radians (full angle), Spot type only.</summary>
        public float SpotInnerAngle = 0.5236f; // 30 deg

        /// <summary>Spot outer cone angle in radians (full angle), Spot type only.</summary>
        public float SpotOuterAngle = 0.7854f; // 45 deg

        /// <summary>Range in meters (point/spot). 0 = unlimited.</summary>
        public float Range = 0f;
    }

    /// <summary>Everything the GLB writer needs, collected in one pass.</summary>
    internal sealed class VisualScene
    {
        public string CraftName = "craft";

        /// <summary>
        /// Placement of the whole craft in glTF space, applied ONCE on the synthetic
        /// craft root node the writer emits above every part. Column-major glTF local
        /// matrix (origin subtraction + Unity->glTF conjugation already folded in).
        /// Null/identity when there is nothing to apply (no parts collected). This
        /// replaced the old scheme that baked the WORLD transform into every part root:
        /// part roots now carry plain LOCAL matrices and hang under their KSP parent's
        /// node, so the craft node is the single place the world placement lives.
        /// </summary>
        public float[] CraftRootMatrix;

        /// <summary>
        /// The glTF-space translation applied to every node's world matrix for the
        /// export origin options (CoM / ground), as a 16-element column-major matrix,
        /// or null when no origin option shifted the craft. The animation binding
        /// needs it to UNDO the shift when rebasing recorded samples: the samples
        /// live in the pre-offset frames, the scene nodes carry the post-offset ones.
        /// </summary>
        public float[] HubOffsetGltfMatrix;

        public readonly List<VisualNode> Roots = new List<VisualNode>();
        public readonly List<VisualMesh> Meshes = new List<VisualMesh>();
        public readonly List<VisualMaterial> Materials = new List<VisualMaterial>();
        public readonly List<VisualTexture> Textures = new List<VisualTexture>();
        public readonly List<VisualLight> Lights = new List<VisualLight>();

        /// <summary>
        /// Maps recorded Unity transforms to the scene node built from them, filled
        /// during collection. Used to bind animation channels to nodes after the tree
        /// is collected (the node tree collapses/re-parents nodes, so the binding
        /// cannot be done by name or position afterwards).
        /// </summary>
        public readonly Dictionary<Transform, VisualNode> NodeByTransform =
            new Dictionary<Transform, VisualNode>();

        /// <summary>
        /// Clips recorded by the optional in-game motion recorder. Emitted as glTF
        /// animations; a node references the clip that animates it via its own
        /// AnimatedClip field, so this list is only the clip pool, not a tree.
        /// </summary>
        public readonly List<VisualAnimationClip> Animations = new List<VisualAnimationClip>();

        public int MeshCount { get { return Meshes.Count; } }

        public int NodeCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < Roots.Count; i++)
                    n += CountNodes(Roots[i]);
                return n;
            }
        }

        private static int CountNodes(VisualNode node)
        {
            int n = 1;
            for (int i = 0; i < node.Children.Count; i++)
                n += CountNodes(node.Children[i]);
            return n;
        }
    }
}