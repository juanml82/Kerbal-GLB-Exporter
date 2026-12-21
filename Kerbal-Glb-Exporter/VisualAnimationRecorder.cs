using System;
using System.Collections.Generic;
using UnityEngine;

using static Kerbal_Glb_Exporter.KerbalGlbExporter_ToolbarRegistration;

namespace Kerbal_Glb_Exporter
{
    /// <summary>
    /// Records in-game part motion and turns it into glTF animation clips.
    ///
    /// WHY RECORDING INSTEAD OF "EXPORTING ANIMATIONS"
    /// ------------------------------------------------
    /// KSP has no queryable list of "animations" a part can play: deployment of solar
    /// panels, radiators, booms, bays and legs is driven by part modules (ModuleDeployable
    /// *, ModuleLight, ModuleAnimatedDeployable, ...) reading live action state, and the
    /// set of movable parts is open-ended (any mod can add its own). There is therefore no
    /// honest way to enumerate them. What IS possible -- and what this recorder does -- is
    /// to watch the transforms of the exported craft while the user triggers the actions
    /// in game (right-click part > deploy, action groups, whatever the part supports),
    /// sampling every frame, and bake whatever moved into standard glTF animation clips.
    ///
    /// The result arrives in Blender as a normal animation: open the Dope Sheet / NLA
    /// editor, scrub, and the recorded deployment plays back.
    ///
    /// The recorder is a MonoBehaviour attached to the export window's GameObject; its
    /// Update() samples transforms, because KSP's main loop is the only place they
    /// update. It never mutates scene state except by reading transforms, so stopping
    /// it at any time is safe and returns whatever was captured so far.
    /// </summary>
    internal sealed class VisualAnimationRecorder : MonoBehaviour
    {
        // Sampling rate. KSP part animations run over 1-3 seconds; 30 Hz captures them
        // smoothly while keeping the clip small (a 10 s recording of 20 moving transforms
        // is a few hundred KB at most).
        private const float SAMPLE_INTERVAL = 1f / 30f;

        // Stop conditions. The recorder ends on an explicit stop, a hard timeout, or a
        // period of complete stillness (no sampled transform moved) long enough to be
        // confident the action finished.
        //
        // STILLNESS_TIMEOUT was 4 s; KSP part deployments often pause mid-action (a
        // door holds while its hinge settles, a two-stage deploy has a beat between
        // stages), and 4 s cut those recordings off after a fraction of a second of
        // motion -- the recorded clip ended up with a handful of keys mid-animation.
        // 10 s survives the pauses without making a manual-feeling recording drag.
        private const float STILLNESS_TIMEOUT = 10f;
        private const float HARD_TIMEOUT = 120f;

        // Minimum motion (meters / degrees) for a transform to count as "moving".
        private const float MIN_POSITION_DELTA = 0.0005f;
        private const float MIN_ROTATION_DEGREES = 0.03f;

        // How far a transform may drift between two recorded keys and still be
        // considered the same motion (guards against sampling jitter splitting a
        // channel into fragments).
        private const float MERGE_EPSILON = 0.0002f;

        public bool IsRecording { get; private set; }

        /// <summary>
        /// Clips captured so far. Valid after StopRecording() or after the recorder
        /// ends on its own (timeout/stillness); the export pipeline reads it there.
        /// </summary>
        public List<VisualAnimationClip> Clips { get; private set; }

        private class TrackedTransform
        {
            public Transform T;
            public string PartName;
            public Vector3 LastPosition;
            public Quaternion LastRotation;

            public readonly List<float> Times = new List<float>();
            public readonly List<Vector3> Positions = new List<Vector3>();
            public readonly List<Quaternion> Rotations = new List<Quaternion>();

            /// <summary>
            /// The transform's Unity LOCAL pose at the moment tracking began, BEFORE
            /// any motion -- the part's authored/rest state. This is the pose the
            /// static export should show and the pose the clip's frame 0 must match.
            ///
            /// WHY IT IS SNAPSHOTTED: a runtime module re-orients the subtree when the
            /// part activates (ModuleAnimationGroup's SurveyScanner moves its petals on
            /// deploy), so by EXPORT time the live transform -- and the node matrix
            /// derived from it -- reflects the DEPLOYED pose, not the rest pose. Using
            /// that as the static rest put the exported petals 109+ degrees off (the
            /// "static pose wrong at frame 0" bug). The record-time snapshot is taken
            /// while the part is still in its authored state, so it is the correct
            /// rest pose regardless of what the module does afterwards.
            /// </summary>
            public Vector3 TrackLocalPosition;
            public Quaternion TrackLocalRotation;
        }

        private readonly List<TrackedTransform> tracked = new List<TrackedTransform>();
        private float startTime;
        private float lastAnyMotionTime;
        private float lastSampleTime;

        /// <summary>
        /// Whether ANY transform has moved since recording started. The stillness auto-stop
        /// only arms after the first motion: without this, a recording that had not picked
        /// up any action yet (the user is still right-clicking a part) would auto-stop after
        /// a few seconds of nothing -- before the thing being recorded ever happened.
        /// </summary>
        private bool anyMotionEver;

        private Action<string> status;

        /// <summary>
        /// Starts watching every transform under the given parts. Returns false if a
        /// recording is already running or the part list is empty.
        /// </summary>
        public bool BeginRecording(List<Part> parts, Action<string> statusCallback)
        {
            if (IsRecording)
                return false;

            tracked.Clear();

            if (parts != null)
            {
                var seen = new HashSet<Transform>();
                for (int i = 0; i < parts.Count; i++)
                {
                    Part p = parts[i];
                    if (p == null || p.transform == null)
                        continue;

                    Transform[] all = p.transform.GetComponentsInChildren<Transform>(true);
                    for (int t = 0; t < all.Length; t++)
                    {
                        Transform tr = all[t];
                        if (tr == null || !seen.Add(tr))
                            continue;

                        // Skip the part ROOT itself: the craft root does not move in an
                        // editor ship, and in flight a moving root would record the whole
                        // vessel's flight path, which is never what an "animation" means.
                        if (tr == p.transform || tr.GetComponent<Part>() != null)
                            continue;

                        tracked.Add(new TrackedTransform
                        {
                            T = tr,
                            PartName = p.partName,
                            LastPosition = tr.localPosition,
                            LastRotation = tr.localRotation,
                            TrackLocalPosition = tr.localPosition,
                            TrackLocalRotation = tr.localRotation
                        });
                    }
                }
            }

            // NOTE: Clips is NOT cleared here. Recording sessions ACCUMULATE: the
            // window owns the session list and syncs from Clips whenever the recorder
            // ends, so clearing on Begin would make every new recording REPLACE the
            // previous one's clips (record the airbrakes, then record a modded part,
            // and only the second survives). StopRecording builds a fresh list from
            // the tracked transforms of THIS session and assigns it to Clips, which
            // is what the window picks up; BeginRecording only resets the tracking
            // state. The window's Update() sync keeps the session list as the union
            // of all sessions (see CraftPrintExporterWindow).
            startTime = Time.time;
            lastAnyMotionTime = startTime;
            lastSampleTime = 0f;
            anyMotionEver = false;
            IsRecording = true;

            // Logged, not just shown in the window status: when an export turns out to
            // have no animations, the KSP.log is where the reason has to be findable.
            if (Log != null)
                Log.Info("[KerbalGlbExporter] Animation recording started: " + tracked.Count +
                    " transforms watched.");

            if (status != null)
                status("Animation recording started (" + tracked.Count + " transforms watched). " +
                    "Trigger the part actions in game; recording stops when motion ends " +
                    "or you press Stop Recording.");

            return true;
        }

        /// <summary>
        /// Ends the recording and returns the captured clips. Safe to call at any time;
        /// returns whatever was captured so far (possibly an empty list).
        /// </summary>
        public List<VisualAnimationClip> StopRecording()
        {
            if (!IsRecording)
                return Clips ?? new List<VisualAnimationClip>();

            IsRecording = false;
            Clips = BuildClips();

            if (Log != null)
                Log.Info("[KerbalGlbExporter] Animation recording stopped: " + Clips.Count +
                    " clip(s), " + CountChannels(Clips) + " channel(s). Any motion seen: " +
                    anyMotionEver + ". Tracked transforms: " + tracked.Count);

            if (status != null)
                status(Clips.Count == 0
                    ? "Animation recording stopped: no motion was detected."
                    : "Animation recording stopped: " + Clips.Count + " clip(s), " +
                      CountChannels(Clips) + " animated transform(s).");

            return Clips;
        }

        private int CountChannels(List<VisualAnimationClip> clips)
        {
            int n = 0;
            for (int i = 0; i < clips.Count; i++)
                n += clips[i].Channels.Count;
            return n;
        }

        private void Update()
        {
            if (!IsRecording)
                return;

            float now = Time.time;
            if (now - lastSampleTime < SAMPLE_INTERVAL)
                return;
            lastSampleTime = now;

            bool anyMotion = false;

            for (int i = 0; i < tracked.Count; i++)
            {
                TrackedTransform tt = tracked[i];
                if (tt.T == null)
                    continue;

                Vector3 pos = tt.T.localPosition;
                Quaternion rot = tt.T.localRotation;

                bool moved =
                    (pos - tt.LastPosition).sqrMagnitude > MIN_POSITION_DELTA * MIN_POSITION_DELTA ||
                    Quaternion.Angle(rot, tt.LastRotation) > MIN_ROTATION_DEGREES;

                if (!moved)
                    continue;

                anyMotion = true;
                tt.LastPosition = pos;
                tt.LastRotation = rot;

                // Drop a sample that barely differs from the previous one (sampling
                // jitter on a static transform, or the tail of a settling animation).
                int count = tt.Times.Count;
                if (count > 0 && now - startTime - tt.Times[count - 1] < SAMPLE_INTERVAL * 0.5f)
                {
                    // Replace the last sample with the newer pose: keeps the channel
                    // dense without storing near-identical keys.
                    tt.Times[count - 1] = now - startTime;
                    tt.Positions[count - 1] = pos;
                    tt.Rotations[count - 1] = rot;
                    continue;
                }

                tt.Times.Add(now - startTime);
                tt.Positions.Add(pos);
                tt.Rotations.Add(rot);
            }

            if (anyMotion)
            {
                lastAnyMotionTime = now;
                anyMotionEver = true;
            }

            // End conditions:
            //  - hard timeout, always;
            //  - stillness: ONLY after motion has been seen at least once. Before the
            //    first motion the recorder waits patiently (up to HARD_TIMEOUT) for the
            //    user to trigger something -- an earlier version auto-stopped on
            //    stillness from the very beginning, which ended recordings seconds in,
            //    before the user could even open a part's right-click menu, and the
            //    export came out with zero animation clips.
            if (now - startTime > HARD_TIMEOUT ||
                (anyMotionEver && now - lastAnyMotionTime > STILLNESS_TIMEOUT))
            {
                StopRecording();
            }
        }

        // -----------------------------------------------------------------
        // Clip building
        // -----------------------------------------------------------------

        private List<VisualAnimationClip> BuildClips()
        {
            var clips = new List<VisualAnimationClip>();

            // One clip per part that moved: naming clips after the part keeps the
            // Blender NLA editor readable. Parts whose groups moved at different times
            // still land in one clip; that is fine, glTF channels are independently
            // timed.
            //
            // Clip names must be UNIQUE in a glTF document for tooling to behave: Blender
            // imports several clips named "Part" indistinguishably and strips the suffix
            // ("Part", "Part.001", ...), and the NLA editor becomes a stack of identical
            // strips. Names are therefore built from the PART title (what the user sees
            // in the right-click menu / PartDatabase, not the internal partName, which
            // is always a bare "Part") plus the first transform that moved in that part.
            // Duplicates get a numeric suffix so every clip is identifiable on import.
            Dictionary<string, VisualAnimationClip> clipByPart =
                new Dictionary<string, VisualAnimationClip>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < tracked.Count; i++)
            {
                TrackedTransform tt = tracked[i];
                if (tt.Times.Count < 2)
                    continue;

                string partKey = string.IsNullOrEmpty(tt.PartName) ? "Craft" : tt.PartName;
                VisualAnimationClip clip;
                if (!clipByPart.TryGetValue(partKey, out clip))
                {
                    clip = new VisualAnimationClip { Name = MakeClipName(tt, partKey) };
                    clipByPart[partKey] = clip;
                    clips.Add(clip);
                }

                if (tt.Times[tt.Times.Count - 1] > clip.Duration)
                    clip.Duration = tt.Times[tt.Times.Count - 1];

                var channel = new VisualAnimationChannel
                {
                    SourceTransform = tt.T
                };
                channel.Times.AddRange(tt.Times);

                // The parent's world rotation at track time: the frame the recorded
                // local deltas live in. The collector rotates each delta by
                // parentNow^-1 * this so the motion replays in the frame the user saw
                // it, even when a runtime module re-orients the subtree afterwards
                // (ModuleAnimationGroup's SurveyScanner). Identity in the normal case.

                // Only record a translation track if the transform actually translated,
                // and a rotation track if it actually rotated: two glTF channels per
                // node when only one moved would be wasted buffer and confusing NLA.
                bool translated = false;
                bool rotated = false;
                for (int s = 1; s < tt.Positions.Count; s++)
                {
                    if ((tt.Positions[s] - tt.Positions[s - 1]).sqrMagnitude > MERGE_EPSILON * MERGE_EPSILON)
                    {
                        translated = true;
                        break;
                    }
                }
                for (int s = 1; s < tt.Rotations.Count; s++)
                {
                    if (Quaternion.Angle(tt.Rotations[s], tt.Rotations[s - 1]) > 0.02f)
                    {
                        rotated = true;
                        break;
                    }
                }

                if (translated)
                {
                    channel.Translation = new List<float>(tt.Positions.Count * 3);
                    for (int s = 0; s < tt.Positions.Count; s++)
                    {
                        channel.Translation.Add(tt.Positions[s].x);
                        channel.Translation.Add(tt.Positions[s].y);
                        channel.Translation.Add(tt.Positions[s].z);
                    }
                }

                if (rotated)
                {
                    channel.Rotation = new List<float>(tt.Rotations.Count * 4);
                    for (int s = 0; s < tt.Rotations.Count; s++)
                    {
                        Quaternion q = tt.Rotations[s];
                        channel.Rotation.Add(q.x);
                        channel.Rotation.Add(q.y);
                        channel.Rotation.Add(q.z);
                        channel.Rotation.Add(q.w);
                    }
                }

                // The record-time LOCAL rest pose: the part's authored state before any
                // motion. The collector uses this (not the live transform, which a
                // runtime module may have re-oriented by export time) as the static
                // rest pose for the node and as the clip's frame-0 anchor.
                channel.RestLocalTranslation = new[]
                {
                    tt.TrackLocalPosition.x, tt.TrackLocalPosition.y, tt.TrackLocalPosition.z
                };
                channel.RestLocalRotation = new[]
                {
                    tt.TrackLocalRotation.x, tt.TrackLocalRotation.y,
                    tt.TrackLocalRotation.z, tt.TrackLocalRotation.w
                };

                // The node the channel animates is resolved later, by
                // VisualSceneCollector.BindClipNodes, which knows the final glTF node
                // tree and drops channels whose nodes were skipped from the export.
                clip.Channels.Add(channel);
            }

            return clips;
        }

        // Names used when there is nothing better to build one from. Kept distinct from
        // each other so two parts without usable names still get unique clips.
        private const string FALLBACK_CLIP_NAME = "Animation";
        private const string CRAFT_CLIP_NAME = "Craft";

        /// <summary>
        /// Builds a readable, unique clip name for a part: "<part title> - <first moving
        /// transform>", sanitized for glTF/Blender. The part title comes from the Part
        /// database (e.g. "Universal Storage: Cylindrical Fairing (2.5m)") because the
        /// internal partName is a generic "Part" and tells the user nothing about WHICH
        /// part moved. The transform name identifies WHAT moved inside the part (the bay
        /// door, the landing leg clamp), which is the detail that makes a stack of clips
        /// in Blender's NLA editor tellable apart at a glance.
        ///
        /// Uniqueness is guaranteed here (not left to the importer): several parts of the
        /// same type (four landing legs) produce the same base name, so a numeric suffix
        /// is appended from the second occurrence on. "Animation"/"Craft" fallbacks also
        /// go through the same counter, so even a fully anonymous recording yields
        /// "Animation", "Animation 2", ... instead of a pile of identical names.
        /// </summary>
        private static string MakeClipName(TrackedTransform tt, string partKey)
        {
            string title = null;
            Part part = tt.T != null ? tt.T.GetComponent<Part>() : null;
            if (part != null && !string.IsNullOrEmpty(part.partInfo != null ? part.partInfo.title : null))
                title = part.partInfo.title;

            if (string.IsNullOrEmpty(title))
                title = partKey == "Craft" ? CRAFT_CLIP_NAME : FALLBACK_CLIP_NAME;

            string baseName = SanitizeClipName(title);
            if (!string.IsNullOrEmpty(tt.T != null ? tt.T.name : null))
                baseName += " - " + SanitizeClipName(tt.T.name);

            string candidate = baseName;
            int suffix = 2;
            while (UsedClipNames.Contains(candidate))
            {
                candidate = baseName + " " + suffix;
                suffix++;
            }
            UsedClipNames.Add(candidate);
            return candidate;
        }

        // Clip names claimed so far across every recording session of this recorder
        // instance. Cleared when a session list is discarded (see the window's Discard
        // button via ResetClipNames), so re-recording after a discard does not climb the
        // suffix counter forever.
        private static readonly HashSet<string> UsedClipNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Forgets the claimed clip names. Called when the user discards the recorded
        /// clips: the next recording session should start naming from "... - ..." again,
        /// not "... - ... 5".
        /// </summary>
        public static void ResetClipNames()
        {
            UsedClipNames.Clear();
        }

        private static string SanitizeClipName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return string.Empty;

            var sb = new System.Text.StringBuilder(name.Length);
            foreach (char c in name)
            {
                // glTF names are free-form UTF-8, but Blender and some viewers treat
                // certain punctuation oddly in NLA strip names; keep it conservative.
                if (char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == ' ' || c == '(' || c == ')' || c == '.')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            return sb.ToString().Trim();
        }
    }
}