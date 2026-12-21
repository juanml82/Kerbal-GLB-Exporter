using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

using static Kerbal_Glb_Exporter.KerbalGlbExporter_ToolbarRegistration;

namespace Kerbal_Glb_Exporter
{
    /// <summary>
    /// Resolves the craft's center of mass for the "origin at CoM" export option.
    ///
    /// WHY REFLECTION
    /// --------------
    /// KSP's Vessel/Craft center-of-mass members have moved and been renamed across
    /// game versions (WCoM, currentCoM, craft.coM, ...), and this mod compiles against
    /// one KSP version but runs against many. Binding to a hard-typed member would
    /// either fail to compile here or throw MissingMemberException on other installs.
    /// Reflection over a list of known candidate names, plus a mass-weighted fallback
    /// computed from the parts themselves, means the option works everywhere and can
    /// never break an export: worst case the origin falls back to the root part.
    /// </summary>
    internal static class CenterOfMassResolver
    {
        // Member names observed across KSP versions and scenes, tried IN ORDER.
        // Each name's coordinate frame is known (worldFrameName at the call site):
        // WCoM/world*/GetWCoM are WORLD; currentCoM/craftCoM/coM/CoM/localCoM are
        // SHIP-LOCAL and get transformed by the vessel/ship-actor transform once.
        //
        // SANITY: a value that fails IsPlausibleCoM (see below) is SKIPPED, not
        // returned. A Vessel on the launch pad was observed carrying a stale 7.9e17
        // CoM member -- an offset that flung the exported craft into a different
        // galaxy. The mass-weighted part average is always the safe fallback.
        //
        // KSP RETOOLED (Unity 6 port) verified against its Assembly-CSharp.dll:
        // Vessel keeps "CoM" (world), "CoMD" (dry) and "localCoM" (ship-local),
        // and Part keeps "CoMOffset" -- the renamed cmVector. BUT the ship
        // construct (editor) exposes NO aggregated CoM at all, so in the editor
        // the candidates can only answer from flight vessels; the editor relies
        // on the part-level fallback, now fed by the real per-part offsets.
        private static readonly string[] CandidateNames = new[]
        {
            "WCoM", "currentCoM", "craftCoM", "coM", "CoM",
            "worldCoM", "WorldCoM", "centerOfMass", "CentreOfMass", "localCoM"
        };

        // Method names whose zero-arg call returns a Vector3. Added because KSP
        // Retooled (Unity 6 port) dropped the reflected FIELD/PROPERTY members with
        // no log answer, but the game must still compute a CoM for physics -- so
        // the value likely moved behind a METHOD. These are the classic Vessel API
        // names across versions.
        private static readonly string[] CandidateMethodNames = new[]
        {
            "GetWCoM", "FindCoM", "GetCoM", "GetCenterOfMass",
            "WorldCenterOfMass", "worldCenterOfMass"
        };

        /// <summary>
        /// Returns the craft's center of mass in world coordinates, or null when it
        /// could not be determined (caller falls back to the root part position).
        /// </summary>
        public static Nullable<Vector3> TryGetCenterOfMass(List<Part> parts)
        {
            // 1. Ask the game objects directly, by reflection over known names.
            try
            {
                object target = null;

                if (HighLogic.LoadedSceneIsFlight && FlightGlobals.ActiveVessel != null)
                    target = FlightGlobals.ActiveVessel;
                else if (HighLogic.LoadedSceneIsEditor && EditorLogic.fetch != null && EditorLogic.fetch.ship != null)
                    target = EditorLogic.fetch.ship;

                if (target != null)
                {
                    // CO-M SPACE: the KSP Vessel CoM members disagree about frame --
                    // WCoM is world, currentCoM/craftCoM/coM are ship-local. The old
                    // code blindly transformed whatever it found by the actor, which
                    // DOUBLE-transformed WCoM in flight (vessel.transform * WCoM):
                    // the exported craft sat tens of metres below the pad (the
                    // "Surveyor probe core 40 m underground" symptom). The fix is to
                    // try the members in KNOWN-FRAME order: world-frame names first,
                    // used verbatim; local-frame names transformed by the vessel
                    // transform exactly once. Every candidate must also pass the
                    // plausibility check (see IsPlausibleCoM) or it is skipped.
                    //
                    // RETOOLED wrinkle, flight verified against the dump: the
                    // members are NOT what their names suggest. On a pad-parked
                    // Surveyor the dump shows CoM == CurrentCoM == (2.05, 0.03,
                    // -1.40) while localCoM == (0.00, -2.44, 0.00) and vesselSize
                    // == (7.19, 2.49, 5.50). localCoM is the ONLY value consistent
                    // with the vessel's own bounding box (X/Z centered, Y inside
                    // the half-size); CoM/CurrentCoM sit 2+ m to the SIDE of the
                    // craft in every flight export observed -- they are some other
                    // physics anchor, NOT the center of mass (the "CoM is outside
                    // the ship, off to the side" report).
                    //
                    // CORRECTION (build 87 log): CoM/CurrentCoM ARE the real world
                    // CoM after all -- the dump shows CoM == rootPart.TransformPoint
                    // (localCoM) to the millimetre on every flight export observed.
                    // They only LOOKED off to the side because they live in the
                    // rigidbody's ROTATED frame on Retooled. Nothing is skipped in
                    // flight any more; the order below decides everything.
                    foreach (string name in CandidateNames)
                    {
                        Nullable<Vector3> raw = ReadCoMMember(target, name);
                        if (!raw.HasValue)
                            continue;

                        // Frame per (member, scene): world names verbatim, the rest
                        // transformed by the vessel exactly once. On classic KSP
                        // WCoM is the world member and wins first.
                        //
                        // "CoM"/"currentCoM" are WORLD in flight on BOTH versions:
                        // classic KSP's Vessel.CoM/CoMD are world fields, and the
                        // Retooled dump confirms it a second way -- CoM equals
                        // rootPart.TransformPoint(localCoM) to the millimetre (build
                        // 87 log), i.e. it is already the placed world position.
                        // Treating them as local double-transformed them and put the
                        // pivot off the craft (builds 87/88).
                        bool worldFrameName = name == "WCoM" ||
                            name == "worldCoM" || name == "WorldCoM" ||
                            name == "centerOfMass" || name == "CentreOfMass" ||
                            (HighLogic.LoadedSceneIsFlight &&
                             (name == "CoM" || name == "currentCoM"));

                        Vector3 candidate = raw.Value;
                        if (!worldFrameName)
                        {
                            // RETOOLED flight trap (verified in the log): the vessel
                            // ACTOR transform is IDENTITY -- TransformPoint through it
                            // returned the raw value unchanged (localCoM raw=(0,-2.29,
                            // 0.004) -> world=(-2.289, 0.015, 1.591), the same vector
                            // with flipped signs: no placement applied). The vessel's
                            // world placement in the port lives on the PART transforms,
                            // not on the vessel GameObject. Transforming through the
                            // actor left the CoM in the rigidbody's rotated frame --
                            // outside the upright craft (the "pivot off to the side"
                            // report). The fix: transform through the ROOT PART's
                            // transform, the frame the collector reads the parts from,
                            // which always carries the real placement.
                            Transform actor = FindVesselPlacementTransform(parts);
                            if (actor == null)
                                continue; // local-frame value, no way to place it: skip
                            candidate = actor.TransformPoint(candidate);
                        }

                        if (IsPlausibleCoM(candidate, parts))
                            return candidate;

                        Log.Warn("[KerbalGlbExporter] CoM candidate '" + name + "' = " +
                            candidate.ToString("E3") + " rejected as implausible; trying the next source.");
                    }

                    // 1b. METHODS: on Retooled the fields/properties above answer
                    //     nothing, but the CoM presumably still exists behind a call
                    //     (the game needs it for physics). Try the known method names.
                    foreach (string name in CandidateMethodNames)
                    {
                        Nullable<Vector3> raw = InvokeCoMMethod(target, name);
                        if (!raw.HasValue)
                            continue;

                        // Method-frame guess: GetWCoM/WorldCenterOfMass/worldCenterOfMass
                        // read as WORLD (the W/World naming); the others as ship-local.
                        // A wrong guess shows up in the log as an implausible value,
                        // which IsPlausibleCoM rejects.
                        bool worldFrameName = name == "GetWCoM" ||
                            name == "WorldCenterOfMass" || name == "worldCenterOfMass";

                        Vector3 candidate = raw.Value;
                        if (!worldFrameName)
                        {
                            Transform actor = FindVesselPlacementTransform(parts);
                            if (actor == null)
                                continue; // local-frame value, no way to place it: skip
                            candidate = actor.TransformPoint(candidate);
                        }

                        if (IsPlausibleCoM(candidate, parts))
                            return candidate;

                        Log.Warn("[KerbalGlbExporter] CoM method '" + name + "' = " +
                            candidate.ToString("E3") + " rejected as implausible; trying the next source.");
                    }
                }
            }
            catch (Exception e)
            {
                Log.Warn("[KerbalGlbExporter] CoM reflection lookup failed: " + e.Message);
            }

            // 2. Fallback: mass-weighted average of part positions. Not KSP's exact
            //    CoM (which accounts for part CoM offsets and rotation), but close
            //    enough for an export origin and always available. Logged as a
            //    WARNING: an export that lands here did NOT get KSP's CoM.
            try
            {
                Nullable<Vector3> weighted = ComputeMassWeightedCenter(parts);
                if (weighted.HasValue)
                    Log.Warn("[KerbalGlbExporter] CoM: no KSP member answered; using the " +
                        "mass-weighted part average " + weighted.Value.ToString("F3") +
                        " (approximate, not KSP's CoM).");
                return weighted;
            }
            catch (Exception e)
            {
                Log.Warn("[KerbalGlbExporter] CoM mass-weighted fallback failed: " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// The world transform that places the ship's LOCAL-FRAME CoM values into
        /// the world: the SPH/VAB ship actor in the editor, and in FLIGHT the root
        /// part's transform.
        ///
        /// WHY the root part in flight and not the vessel actor: on KSP Retooled
        /// the vessel GameObject's transform is IDENTITY (verified in the log --
        /// TransformPoint through it returned the input unchanged), while the part
        /// transforms carry the real world placement. The root part is the frame
        /// the collector reads every part from, so transforming through it lands
        /// the CoM exactly where the exported geometry is.
        /// </summary>
        private static Transform FindVesselPlacementTransform(List<Part> parts)
        {
            try
            {
                if (HighLogic.LoadedSceneIsEditor && EditorLogic.fetch != null)
                {
                    // EditorShip.shipActor is the internal Unity actor carrying the
                    // ship's placement in the scene. Reflection only: the member is
                    // internal and its name has moved across KSP versions.
                    object editorShip = EditorLogic.fetch.ship;
                    if (editorShip != null)
                    {
                        FieldInfo fi = editorShip.GetType().GetField("shipActor",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (fi != null && fi.GetValue(editorShip) is Transform t)
                            return t;
                    }
                }

                if (HighLogic.LoadedSceneIsFlight)
                {
                    // The parentless part: its transform carries the vessel's world
                    // placement on every KSP version (and on Retooled, where the
                    // vessel actor itself is identity).
                    if (parts != null)
                    {
                        for (int i = 0; i < parts.Count; i++)
                        {
                            Part p = parts[i];
                            if (p == null || p.transform == null || p.parent != null ||
                                p.potentialParent != null)
                                continue;
                            return p.transform;
                        }
                        // No parentless part found: any part with a transform is
                        // better than nothing -- the CoM is within craft scale of
                        // all of them, and the plausibility check guards the rest.
                        for (int i = 0; i < parts.Count; i++)
                            if (parts[i] != null && parts[i].transform != null)
                                return parts[i].transform;
                    }

                    if (FlightGlobals.ActiveVessel != null &&
                        FlightGlobals.ActiveVessel.GetTransform() != null)
                        return FlightGlobals.ActiveVessel.GetTransform();
                }
            }
            catch (Exception e)
            {
                Log.Warn("[KerbalGlbExporter] CoM placement transform lookup failed: " + e.Message);
            }
            return null;
        }

        /// <summary>
        /// Reads ONE Vector3 center-of-mass member off a Vessel/Craft object by
        /// trying the name as a property first, then as a field.
        /// </summary>
        private static Nullable<Vector3> ReadCoMMember(object target, string name)
        {
            Type type = target.GetType();

            PropertyInfo prop = null;
            try { prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance); }
            catch { }

            if (prop != null && prop.PropertyType == typeof(Vector3))
            {
                object value = prop.GetValue(target, null);
                if (value is Vector3 v && v != Vector3.zero)
                    return v;
                return null;
            }

            FieldInfo field = null;
            try { field = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance); }
            catch { }

            if (field != null && field.FieldType == typeof(Vector3))
            {
                object value = field.GetValue(target);
                if (value is Vector3 v && v != Vector3.zero)
                    return v;
            }

            return null;
        }

        /// <summary>
        /// Calls a zero-arg method on a Vessel/Craft by name when it returns a
        /// Vector3, via reflection -- the member name may exist only in some KSP
        /// versions (or in the Retooled port), so nothing is bound at compile time.
        /// </summary>
        private static Nullable<Vector3> InvokeCoMMethod(object target, string name)
        {
            try
            {
                Type type = target.GetType();
                MethodInfo mi = type.GetMethod(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                if (mi != null && mi.ReturnType == typeof(Vector3))
                    return (Vector3)mi.Invoke(target, null);
            }
            catch (Exception e)
            {
                // The member exists but threw when invoked (a Retooled quirk seen
                // before): treat it as unavailable and keep trying the next name.
                Log.Warn("[KerbalGlbExporter] CoM method '" + name + "' threw: " +
                    (e.InnerException != null ? e.InnerException.Message : e.Message));
            }
            return null;
        }

        /// <summary>
        /// Rejects CoM values that cannot be a craft-scale world position. KSP's
        /// own physics limit is 2.4 km of craft size, and the candidate is compared
        /// against a PART position (so a valid CoM is at most craft-size away from
        /// it): any candidate more than 2400 m away -- or NaN/inf -- is a stale or
        /// uninitialized member, NOT a real CoM. Observed in the wild: 7.9e17 on
        /// the launch pad, which moved the exported craft 7.9e17 metres up -- the
        /// "geometry exists but is nowhere to be seen" symptom.
        /// </summary>
        private static bool IsPlausibleCoM(Vector3 candidate, List<Part> parts)
        {
            if (float.IsNaN(candidate.x) || float.IsInfinity(candidate.x) ||
                float.IsNaN(candidate.y) || float.IsInfinity(candidate.y) ||
                float.IsNaN(candidate.z) || float.IsInfinity(candidate.z))
                return false;

            // Cheap reference point: the first part's position is craft-scale by
            // construction, and the check only needs an order-of-magnitude anchor.
            if (parts != null)
            {
                for (int i = 0; i < parts.Count; i++)
                {
                    Part p = parts[i];
                    if (p == null || p.transform == null)
                        continue;

                    Vector3 refPos = p.transform.position;
                    Vector3 delta = candidate - refPos;
                    if (delta.sqrMagnitude > 2400f * 2400f) // KSP's 2.4 km craft-size limit
                        return false;
                    break;
                }
            }
            return true;
        }

        /// <summary>
        /// The craft's center of mass, computed the way KSP itself computes it:
        /// the mass-weighted average of the PARTS' OWN centers of mass
        /// (Part.cmVector -- the per-part CoM offset from the part's origin that
        /// the game's physics uses), NOT the average of part positions. The
        /// difference is what the user saw: averaging part POSITIONS put the
        /// pivot on the root part for any craft whose mass sits away from it.
        ///
        /// RETOOLED REALITY (verified in the log, 2026-12-20): Part.mass DOES
        /// answer with real values, but cmVector does not exist at all
        /// (withCoMVector=0/29) and no Vessel/Craft member of any known name
        /// carries the aggregated CoM (the ShipConstruct dump shows only
        /// shipSize). So on Retooled the per-part CoM falls back to the
        /// GEOMETRIC center of the part's own meshes: strictly better than
        /// part positions -- it accounts for meshes offset from the part
        /// origin -- though not KSP's physics-accurate CoM.
        /// </summary>
        private static Nullable<Vector3> ComputeMassWeightedCenter(List<Part> parts)
        {
            if (parts == null || parts.Count == 0)
                return null;

            // Ownership map for the geometry fallback: in the EDITOR the part
            // GameObjects are NESTED (every part hangs under its attach parent),
            // so GetComponentsInChildren from one part would collect the meshes
            // of every part below it -- the root part would "see" the whole ship
            // and the weighted average would be dragged around by double counts.
            // The ownership check below keeps each part to its OWN meshes.
            HashSet<Transform> partTransforms = new HashSet<Transform>();
            for (int i = 0; i < parts.Count; i++)
                if (parts[i] != null && parts[i].transform != null)
                    partTransforms.Add(parts[i].transform);

            Vector3 sum = Vector3.zero;
            float totalMass = 0f;
            int counted = 0;

            for (int i = 0; i < parts.Count; i++)
            {
                Part p = parts[i];
                if (p == null || p.transform == null)
                    continue;

                // RCSBuildAid's approach (the proven way to get the editor CoM):
                // total mass = dry mass + the mass of the part's RESOURCES
                // (amount x density). Dry-only mass ignores the fuel, which on a
                // tank-heavy craft moves the CoM metres -- exactly the error that
                // left the pivot on the root part. ResourceMass on Part already
                // aggregates this in every version; part.resources is the
                // fallback when it is missing (reflection keeps cross-version
                // safety).
                float mass = GetPartMass(p) + GetPartResourceMass(p);
                if (mass <= 0f)
                    mass = 1f; // unweighted contribution when mass is unknown

                // The part's OWN center of mass in world space. Preferred: the
                // per-part CoM offset, local frame -- "cmVector" on classic KSP,
                // "CoMOffset" on KSP Retooled (verified in its Assembly-CSharp
                // dump; RCSBuildAid computes the editor CoM exactly this way:
                // partTransform.position + rotation * CoMOffset).
                //
                // The offset is a LOCAL vector: it is applied as rotation only
                // (position + rotation * offset), NEVER TransformPoint. On
                // Retooled part transforms carry non-uniform scale (the mk2
                // fuselage stretches), and TransformPoint would scale the offset
                // too, landing the part CoM in the wrong place -- observed as
                // only 11/29 parts answering and the result drifting metres from
                // the SPH's CoM sphere. When no offset answers, the GEOMETRIC
                // center of the part's meshes is used. Last resort: part origin.
                Vector3 partCoM = p.transform.position;
                Nullable<Vector3> localCoM = ReadPartCoM(p, "cmVector");
                if (!localCoM.HasValue)
                    localCoM = ReadPartCoM(p, "CoMOffset");
                if (localCoM.HasValue && localCoM.Value.sqrMagnitude > 1e-12f)
                {
                    partCoM = p.transform.position +
                        p.transform.rotation * localCoM.Value;
                }
                else
                {
                    Nullable<Vector3> geoCoM = ComputePartGeometryCenter(p, partTransforms);
                    if (geoCoM.HasValue)
                        partCoM = geoCoM.Value;
                }

                sum += partCoM * mass;
                totalMass += mass;
                counted++;
            }

            if (counted == 0 || totalMass <= 0f)
                return null;

            return sum / totalMass;
        }

        /// <summary>
        /// The total mass of a part's resources (amount x density), tonnes.
        /// Part.ResourceMass when present (every KSP version, and confirmed in
        /// the Retooled Assembly-CSharp dump); otherwise computed by reflection
        /// over part.resources. Zero when neither is available -- the caller
        /// then just uses the dry mass.
        /// </summary>
        private static float GetPartResourceMass(Part part)
        {
            try
            {
                PropertyInfo rmProp = part.GetType().GetProperty("ResourceMass",
                    BindingFlags.Public | BindingFlags.Instance);
                if (rmProp != null && rmProp.PropertyType == typeof(float))
                    return (float)rmProp.GetValue(part, null);
            }
            catch { }

            try
            {
                PropertyInfo resProp = part.GetType().GetProperty("resources",
                    BindingFlags.Public | BindingFlags.Instance);
                object list = resProp != null ? resProp.GetValue(part, null) : null;
                if (list is System.Collections.IEnumerable enumerable)
                {
                    float total = 0f;
                    foreach (object res in enumerable)
                    {
                        if (res == null) continue;
                        Type rt = res.GetType();
                        try
                        {
                            float amount = Convert.ToSingle(rt.GetProperty("amount").GetValue(res, null));
                            object info = rt.GetProperty("info").GetValue(res, null);
                            float density = Convert.ToSingle(info.GetType().GetProperty("density").GetValue(info, null));
                            if (density > 0f)
                                total += amount * density;
                        }
                        catch { }
                    }
                    return total;
                }
            }
            catch { }

            return 0f;
        }

        /// <summary>
        /// The geometric center of a part's rendered meshes, in WORLD space:
        /// each MeshFilter/SkinnedMeshRenderer mesh's bounds center mapped
        /// through its transform, averaged weighted by vertex count (bigger
        /// mesh = more mass, approximately). Returns null when the part has no
        /// meshes at all. This is the Retooled fallback for the vanished
        /// cmVector: not physics-accurate, but it places the pivot inside the
        /// physical mass of the craft instead of on the root part origin.
        /// </summary>
        private static Nullable<Vector3> ComputePartGeometryCenter(Part part, HashSet<Transform> partTransforms)
        {
            try
            {
                Vector3 sum = Vector3.zero;
                float totalWeight = 0f;

                MeshFilter[] filters = part.GetComponentsInChildren<MeshFilter>(true);
                for (int i = 0; i < filters.Length; i++)
                {
                    Mesh m = filters[i] != null ? filters[i].sharedMesh : null;
                    if (m == null || filters[i].transform == null) continue;
                    if (!OwnedByPart(filters[i].transform, part, partTransforms)) continue;
                    float w = Mathf.Max(1, m.vertexCount);
                    sum += filters[i].transform.TransformPoint(m.bounds.center) * w;
                    totalWeight += w;
                }

                SkinnedMeshRenderer[] skinned = part.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                for (int i = 0; i < skinned.Length; i++)
                {
                    Mesh m = skinned[i] != null ? skinned[i].sharedMesh : null;
                    if (m == null || skinned[i].transform == null) continue;
                    if (!OwnedByPart(skinned[i].transform, part, partTransforms)) continue;
                    float w = Mathf.Max(1, m.vertexCount);
                    sum += skinned[i].transform.TransformPoint(m.bounds.center) * w;
                    totalWeight += w;
                }

                if (totalWeight <= 0f)
                    return null;
                return sum / totalWeight;
            }
            catch (Exception e)
            {
                Log.Warn("[KerbalGlbExporter] CoM geometry center failed for a part: " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// True when the NEAREST part transform on the way up from a mesh's
        /// transform is `part` itself. In the editor every part is nested under
        /// its attach parent, so a mesh found under a part can belong to a CHILD
        /// part instead; those must not count toward the parent's CoM.
        /// </summary>
        private static bool OwnedByPart(Transform meshTransform, Part part, HashSet<Transform> partTransforms)
        {
            Transform cur = meshTransform;
            while (cur != null)
            {
                if (partTransforms.Contains(cur))
                    return cur == part.transform;
                cur = cur.parent;
            }
            return false;
        }

        /// <summary>
        /// Reads a Vector3 center-of-mass member off a Part by name (property or
        /// field), via reflection -- the reference assemblies in use do not expose
        /// the member directly, but it exists on every KSP version that has ever
        /// shipped (cmVector on Part).
        /// </summary>
        private static Nullable<Vector3> ReadPartCoM(Part part, string name)
        {
            try
            {
                Type type = part.GetType();

                PropertyInfo prop = null;
                try { prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance); }
                catch { }
                if (prop != null && prop.PropertyType == typeof(Vector3))
                {
                    object value = prop.GetValue(part, null);
                    if (value is Vector3 v)
                        return v;
                    return null;
                }

                FieldInfo field = null;
                try { field = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance); }
                catch { }
                if (field != null && field.FieldType == typeof(Vector3))
                {
                    object value = field.GetValue(part);
                    if (value is Vector3 v)
                        return v;
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// The part's mass. KSP exposes Part.mass as a public FIELD (float, tonnes);
        /// the old code looked for a "Mass" PROPERTY returning double and found
        /// nothing, so every part silently contributed mass 1 and the average
        /// degenerated toward the plain position average -- part of why the
        /// fallback looked like the root part. The field is tried first, then a
        /// double-returning property for safety across versions.
        /// </summary>
        private static float GetPartMass(Part part)
        {
            try
            {
                // Part.mass: public float field, present since KSP 1.0.
                FieldInfo field = part.GetType().GetField("mass",
                    BindingFlags.Public | BindingFlags.Instance);
                if (field != null && field.FieldType == typeof(float))
                    return (float)field.GetValue(part);
            }
            catch { }

            try
            {
                PropertyInfo prop = part.GetType().GetProperty("Mass",
                    BindingFlags.Public | BindingFlags.Instance);
                if (prop != null && prop.PropertyType == typeof(double))
                    return (float)(double)prop.GetValue(part, null);
            }
            catch { }

            return 0f;
        }
    }
}