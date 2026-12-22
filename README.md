# Kerbal GLB Exporter

Export your Kerbal Space Program craft as a **GLB (glTF 2.0 binary)** model, ready for
**Blender** and other 3D applications **and then make videos or images in ways which are just not possible by using the game for recording. With this mod, the full features of 3D animation software, as well as potential AI workflows, are at your disposal.**
Every part is a separate mesh with UV maps and PBR materials with embedded textures, emissive glow, lights, and animations you record in-game, before exporting.

This mod is a fork of **[Kerbal 3D Exporter](https://github.com/linuxgurugamer/Kerbal-3D-Exporter)** by
linuxgurugamer, reoriented from 3D printing to visual 3D export. The print-oriented formats
(STL/OBJ/3MF/STEP) were removed from this fork; if you want printable models, use the original
mod alongside this one -- both can be installed at the same time (different GameData folders).

> **[▶ Watch the demo video (MP4)](GLB-Exporter.mp4)** — export a craft in-game and open the result in Blender.

![The exporter window](Captura%20de%20pantalla%202026-12-21%20003724%20(1).png)

## What you get in the .glb

- **Scene graph with one node per part** under a single root node named after the craft.
  Parts are siblings (no hierarchy between parts); each part keeps its internal transform
  hierarchy, so solar panels, radiators, landing legs, cargo bays and similar arrive as
  separate, movable nodes in their **current pose** (deployed panels export deployed,
  stowed exports stowed).
- **UV mapping** carried through from the game meshes.
- **Materials and textures**: base color maps extracted from KSP shaders and embedded as
  PNG inside the .glb (no external files to manage), plus roughness/metallic hints and
  `_MainColor` tinting.
- **Roughness and normal maps**: per-pixel roughness from KSP's gloss masks (stock
  `_BumpSpecMap` alpha, or the Textures Unlimited mask alpha) packed into glTF
  `metallicRoughnessTexture`, and tangent-space normal maps (`_BumpMap`) exported as-is
  into `normalTexture`, so parts keep their surface detail and per-pixel shine variation
  in Blender instead of a flat scalar. If a part's normal-map lighting looks inverted,
  flip the green channel of that map in Blender (the DirectX/OpenGL convention is not
  auto-detected).
- **Textures Unlimited support**: when a material is driven by TU, its effective opacity,
  emissive and recoloring are baked into the exported texture instead of the raw shader
  input, so TU camos and transparent panels export with what you actually see in game.
  This includes support for TURD, Lazy Painter and Reforged Redux - all three were tested.
- **Emissive glow** from KSP's glow/emissive material properties, lifted above the glTF core
  clamp with `KHR_materials_emissive_strength` so lit parts actually look lit, with an
  adjustable boost factor.
- **Lights** from the craft as `KHR_lights_punctual` (point/spot/directional), intensity
  converted from KSP's legacy Unity light units to glTF candela, plus an optional toggle
  for nearby VAB/SPH environment lights. Note: glTF lights only render in **Rendered**
  shading (Blender's Material Preview/Rendered viewport modes, or F12) -- Solid shading
  never shows them.
- **Recorded animations**: press Record in game, trigger the part actions (deploy panels,
  extend booms, open bays), and the movement is baked into the .glb as standard glTF
  animation clips -- one clip per moving part, named after it. See
  [Animation recording](#animation-recording) below.
- **Meters at 1:1 scale, Y-up, right-handed** (glTF and Blender convention). The craft
  arrives upright in Flight too: in the editor and on the pad the vessel keeps its in-game
  orientation; in flight the craft is rotated upright around its center of mass.
- **Origin/pivot at the center of mass**, with a vertical placement toggle: put the CoM at
  Y=0 (default, good for orbiting ships and free-floating scenes) or put the lowest point
  "on the floor" at Y=0 (good for landed craft and turntables).
- Shroud/fairing visibility, part variants, launch clamp exclusion, and the Renderer
  Diagnostics exclusions all apply to the GLB exactly as they do in the original mod --
  the same skip logic is shared, so what you see in the diagnostics is what exports.

## Known limitations

### Skinned-mesh parts (drills, solar panels, DMagic's laser experiment and, critically, **Kerbals**)

Parts whose meshes are skinned to a hidden bone hierarchy export at the correct size and orientation, near
the craft, but their individual pieces may not be assembled into the folded pose the game
shows; in Blender they can appear scattered around the attachment point.

Why: KSP parks those parts' renderer transforms at arbitrary positions/scales and the
geometry is placed by bones that do not follow the transform hierarchy in a way recoverable
from the public API. The exporter bakes each skinned mesh with Unity's own skinning math
(`boneWorld * bindPose^-1`), which is correct per piece but cannot reconstruct the
inter-piece assembly for these parts. Everything else (static meshes, materials, lights,
recorded animations) is unaffected.

To keep the export well-behaved, skinned bakes are excluded from the pivot/floor measurement
-- a mis-baked panel can never drag the craft's origin somewhere far away.

Workaround in Blender: the pieces arrive as separate sibling nodes under the part group --
select them and reassemble yourself. The KSP.log
lists every skinned renderer baked per export (`Skinned bake:` lines) so the affected nodes
are identifiable.
Not all parts may be recoverable/easily edited in Blender. Dmagic's surface laser experiment exports its probes as a giant torus that's probably best deleted. Parts of the solar panels may straight up be missing.
#### Kerbals
The top of the head, the parachute and the EVA jetpack export properly. Everything else does not. As internals aren't exported, kerbals inside a ship simply aren't exported, so that's not a concern. But those outside, in an external seat, or just captured on EVA, don't produce an usable mesh. I recommend just deleting them and replacing them with kerbal models you may find in sketchfab or other 3d model sharing sites. Another benefit of getting them there is that you're likely to find them already rigged.



### Cockpit interiors

Cockpit interiors (instrument panels, seats, kerbals) are NOT exported: they live in KSP's
separate "internal" scene, which only exists while you are physically inside the cockpit --
the flight scene the exporter reads contains only the exterior model.

Adding them is in the To-Do list.

### Other

- Textures on non-readable runtime textures are skipped (Unity gives no way to recover
  their pixels); the part still exports, untextured.
- In-game shader-driven effects (engine glow animations, propellant lines) are approximated
  by emissive materials, not animations.
- Engine plumes are not exported, you'll need to recreate them in Blender or your 3D app of choice.

## Animation recording

There is no automatic animation export: KSP has no queryable list of "animations" a part
can play (part motion is driven by live action state, and any mod can add movable parts),
so there is nothing to enumerate. What IS supported is **recording**: the "Record Animations"
button watches every transform of the craft while you trigger the part actions in game, and
the movement is baked into the GLB as standard glTF animation clips. In Blender they arrive
as normal animations -- open the Dope Sheet / NLA Editor and scrub.

How it works, and why it is robust to parts that move on their own: at the moment you press
Record, every watched transform's LOCAL pose is snapshotted as its rest pose, BEFORE any
motion. That snapshot -- not the transform's live state at export time -- is what the
clip's frame 0 is anchored to, and what the node's static rest pose is set from. This
matters for parts whose animation module re-orients or re-parents the subtree when the part
activates (for example the stock M700 Survey Scanner's `ModuleAnimationGroup`, which moves
its petals on deploy): by export time the live transform reflects the deployed pose, so
anchoring to it would put the clip's first frame -- and the static node -- in the wrong
place. The recorded samples are the node's local rotations/positions over time and are
written through as recorded (with the Unity-to-glTF handedness conversion), so a hinge
replays around its true axis. Recorded clips accumulate across recording sessions until you
press Discard, so you can record several parts and export them together.

Practical notes:

- Trigger the action DURING the recording. The recorder stops on its own ~10 s after motion
  ends, or on a 120 s hard timeout, or when you press Stop Recording.
- A part that never moves during the session produces no clip for it.
- Recording works in the editor and in flight.

## Secondary motion phases (solar-panel sun tracking)

A recording captures whatever motion happens while it is running. Some parts have a SECOND
motion phase driven separately from the deploy action -- the stock large solar panels
(OX-STATIV), for example, first extend along their hinge and then, once deployed, rotate
about their own axis to track the sun. If you only trigger the deploy during the recording,
the clip contains the extension but not the sun-tracking rotation; add that second rotation
by hand in Blender, or trigger both phases during one recording session.

### Tested modules

ModuleAnimateGeneric and ModuleAnimationGroup where both tested in a few parts. ModuleB9AnimateBase was not tested at all.
Don't count on animations capture to be fully reliable - it's not.

## Installation

Install into your KSP installation:

```
GameData/
  Kerbal-Glb-Exporter/
    Plugins/
      KerbalGlbExporter.dll
    PluginData/
      Icons/
        toolbar-icon.png  (+ sizes)
    LICENSE.md
    Changelog.cfg
```

**Dependencies:**

- [ToolbarControl](https://github.com/linuxgurugamer/ToolbarControl)
- [ClickThroughBlocker](https://github.com/linuxgurugamer/ClickThroughBlocker)

Tested against KSP 1.12 (including KSP Retooled / Unity 6).

## Usage

1. Start Kerbal Space Program; enter the VAB, SPH, or Flight.
2. Open the exporter window from the toolbar button (stock toolbar or Blizzy's Toolbar).
3. Optionally: record animations (Record, trigger the part actions in game, let it stop).
4. Set the GLB options (see below) and click **Export**.
5. The file is written to `GameData/Kerbal-Glb-Exporter/Models/` as
   `<CraftName>-NNN.glb` (a counter prevents overwriting). With "Open with the default
   3D app" enabled, it launches whatever Windows has set as the default .glb application.

### GLB export options

| Option | What it does |
|--------|--------------|
| Export craft lights as glTF lights | Writes the craft's lights as `KHR_lights_punctual` nodes. |
| Include nearby environment lights | Also captures VAB/SPH lighting close to the craft. |
| Emissive glow boost | Multiplier for how bright glowing parts appear in the 3D app (0..64). |
| Vertical placement | Cycles between "Y=0 at the center of mass" (default) and "On the floor: lowest point at Y=0". The pivot is the center of mass either way. |
| Open with the default 3D app after export | Launches the OS default .glb app on the exported file. |
| Open models folder | Reveals the export folder. |

The Shroud List, Exclude Launch Clamps, and Renderer & Collider Diagnostics sections work
exactly as in the original Kerbal-3D-Exporter and control what geometry is included.

## Building from source

The project targets .NET Framework 4.8 against the stock KSP 1.12 reference assemblies.
Open `Kerbal-Glb-Exporter.sln` in Visual Studio and build Release, or with MSBuild from a
Developer command prompt. Two build events matter:

- A pre-build step runs the `AssemblyVersion.tt` T4 transform (via `texttransform.exe`)
  to stamp the version from `Kerbal-Glb-Exporter.version`.
- The post-build step deploys the DLL into the local `GameData` folder and, on Release,
  runs `buildRelease.bat` to produce a release zip. It expects a `KSPDIR` environment
  variable pointing at your KSP installation.

Note: the DLL is compiled against the stock 1.12 assemblies and loads fine under
KSP Retooled (Unity 6); no special build is needed for it.

## Credits and license

- Fork of [Kerbal-3D-Exporter](https://github.com/linuxgurugamer/Kerbal-3D-Exporter)
  by linuxgurugamer; the print export pipeline it is based on is his work.
- Licensed under **GPLv3** (see LICENSE.md), same as the original.
- Kerbal Space Program is © Squad / Private Division.

Vibecoded (I'm no developer) using Qwen 4 35B A3B running locally

## Support

If you find this useful, consider buying me a coffee ☕

<a href="https://ko-fi.com/juanml82"> <img src="https://ko-fi.com/img/githubbutton_sm.svg" alt="Buy me a coffee on Ko-fi" /> </a>
