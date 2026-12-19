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
        // Property/method names observed across KSP versions, most likely first.
        // Vessel (flight): WCoM / currentCoM style properties; Craft (editor): coM.
        private static readonly string[] CandidateNames = new[]
        {
            "WCoM", "currentCoM", "craftCoM", "coM", "CoM",
            "worldCoM", "WorldCoM", "centerOfMass", "CentreOfMass"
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
                    Nullable<Vector3> com = ReadCoMFromObject(target);
                    if (com.HasValue)
                        return com.Value;
                }
            }
            catch (Exception e)
            {
                Log.Warn("[KerbalGlbExporter] CoM reflection lookup failed: " + e.Message);
            }

            // 2. Fallback: mass-weighted average of part positions. Not KSP's exact
            //    CoM (which accounts for part CoM offsets and rotation), but close
            //    enough for an export origin and always available.
            try
            {
                return ComputeMassWeightedCenter(parts);
            }
            catch (Exception e)
            {
                Log.Warn("[KerbalGlbExporter] CoM mass-weighted fallback failed: " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// Reads a Vector3 center-of-mass member off a Vessel/Craft object by trying
        /// the known candidate names as properties first, then as fields.
        /// </summary>
        private static Nullable<Vector3> ReadCoMFromObject(object target)
        {
            Type type = target.GetType();

            for (int i = 0; i < CandidateNames.Length; i++)
            {
                string name = CandidateNames[i];

                PropertyInfo prop = null;
                try { prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance); }
                catch { }

                if (prop != null && prop.PropertyType == typeof(Vector3))
                {
                    object value = prop.GetValue(target, null);
                    if (value is Vector3 v && v != Vector3.zero)
                        return v;
                    continue;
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
            }

            return null;
        }

        /// <summary>
        /// Mass-weighted average of part transform positions. Uses each part's mass
        /// when available (Part.Mass or partMass field via reflection) and falls back
        /// to a plain average when masses are unavailable.
        /// </summary>
        private static Nullable<Vector3> ComputeMassWeightedCenter(List<Part> parts)
        {
            if (parts == null || parts.Count == 0)
                return null;

            Vector3 sum = Vector3.zero;
            float totalMass = 0f;
            int counted = 0;

            for (int i = 0; i < parts.Count; i++)
            {
                Part p = parts[i];
                if (p == null || p.transform == null)
                    continue;

                float mass = GetPartMass(p);
                if (mass <= 0f)
                    mass = 1f; // unweighted contribution when mass is unknown

                sum += p.transform.position * mass;
                totalMass += mass;
                counted++;
            }

            if (counted == 0 || totalMass <= 0f)
                return null;

            return sum / totalMass;
        }

        private static float GetPartMass(Part part)
        {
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