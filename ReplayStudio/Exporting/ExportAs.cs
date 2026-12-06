using Il2CppRUMBLE.Players.Scaling;
using MelonLoader;
using ReplayMod.Replay;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace ReplayStudio
{
    public static class ExportAs
    {
        public static bool EXPORTING = false;

        public static float StartTime => Config.StartTime.EditedValue;
        public static float EndTime => Config.EndTime.EditedValue;
        public static int FPS = Config.FPS.EditedValue;
        public static string GltfPath => Config.GLTF_Path.EditedValue;

        private static int frameIndex = 0;
        private static int framesToExport = 0;
        private static object exportSetupRoutine;
        private static object exportRoutine;

        // local rotations captured per bone (default for non-root bones)
        private static Dictionary<string, List<Quaternion>> rotationSamples;

        // root positions are no longer used directly; we capture world positions per bone
        private static List<Vector3> rootPositions;

        public static string RootBoneName = "Bone_Pelvis";

        // bone name -> live Transform on the rig currently being played back
        private static Dictionary<string, Transform> boneTransforms;

        // per-bone lists reserved for alternatives (unused for most bones)
        private static Dictionary<string, List<Quaternion>> localRotationSamples;
        private static Dictionary<string, List<Quaternion>> worldRotationSamples;
        private static Dictionary<string, List<Vector3>> worldPositionSamples;

        // (other explanatory comments omitted for brevity)

        public static void Export()
        {
            if (!ReplayAPI.IsReplayActive) return;
            exportSetupRoutine = MelonCoroutines.Start(setup());

            IEnumerator setup()
            {
                ReplayAPI.TogglePlayback(false);
                ReplayAPI.Seek(StartTime);

                RigDefinition rig = ReplayMod.Core.Main.Playback
                    .PlaybackPlayers[Config.ReplayPlayerIndex.EditedValue]
                    .Controller.gameObject.GetComponentInChildren<RigDefinition>();

                BoneDefinition[] bones = rig.BoneDefinitions.ToArray();

                boneTransforms = new Dictionary<string, Transform>();
                foreach (BoneDefinition b in bones)
                {
                    string name = b.Transform.name;
                    Transform t = b.Transform;

                    if (t != null && !boneTransforms.ContainsKey(name))
                        boneTransforms[name] = t;
                }

                // prepare sample containers
                rotationSamples = boneTransforms.Keys.ToDictionary(n => n, n => new List<Quaternion>());
                worldRotationSamples = boneTransforms.Keys.ToDictionary(n => n, n => new List<Quaternion>());
                worldPositionSamples = boneTransforms.Keys.ToDictionary(n => n, n => new List<Vector3>());

                // legacy list kept only for call-site compatibility; we will pass
                // the root's world positions from worldPositionSamples instead.
                rootPositions = new List<Vector3>();

                framesToExport = (int)((EndTime - StartTime) * FPS);
                frameIndex = 0;

                Time.captureFramerate = FPS;

                yield return new WaitForSeconds(2f);

                EXPORTING = true;
                exportRoutine = MelonCoroutines.Start(capture());

                ReplayAPI.TogglePlayback(true);

                while (frameIndex <= framesToExport)
                {
                    yield return null;
                }

                StopExport();
            }

            IEnumerator capture()
            {
                while (true)
                {
                    if (!EXPORTING) yield break;
                    yield return new WaitForEndOfFrame();
                    HandleCapture();
                }
            }
        }

        private static void HandleCapture()
        {
            foreach (KeyValuePair<string, Transform> kvp in boneTransforms)
            {
                // Default: capture local rotation for each bone
                rotationSamples[kvp.Key].Add(kvp.Value.localRotation);

                // For the root bone, also capture world transform (position + rotation)
                if (kvp.Key == RootBoneName)
                {
                    worldRotationSamples[kvp.Key].Add(kvp.Value.rotation);   // world rotation
                    worldPositionSamples[kvp.Key].Add(kvp.Value.position);  // world position
                    // keep rootPositions for compatibility (not required by writer now)
                    rootPositions.Add(kvp.Value.position);
                }
            }

            frameIndex++;

            Core.Instance.LoggerInstance.Msg($"Captured frame {frameIndex}/{framesToExport}");
        }

        /// <summary>
        /// Export a single frame from the provided rig to a GLB.
        /// Captures all bones' local rotations and the root bone's world rotation/position
        /// and invokes the same writer used for animated exports with a single-frame dataset.
        /// Also captures per-bone local positions (useful for bones with offsets).
        /// </summary>
        /// <param name="rig">The RigDefinition to sample.</param>
        /// <param name="inputGlbPath">Path to the source GLB to use as the skin/mesh template.</param>
        /// <param name="outputGlbPath">Destination path for the exported single-frame GLB.</param>
        /// <param name="rootBoneName">Name of the root bone (defaults to Bone_Pelvis).</param>
        /// <param name="options">Optional export options.</param>
        /// <param name="fps">Frame rate used when writing the animation (single-frame, default 60).</param>
        public static void ExportSingleFrame(
            RigDefinition rig,
            string inputGlbPath,
            string outputGlbPath,
            string rootBoneName = "Bone_Pelvis",
            ExportOptions options = null,
            int fps = 60)
        {
            if (rig == null) throw new ArgumentNullException(nameof(rig));
            options ??= new ExportOptions();

            // Collect transforms from the rig
            BoneDefinition[] bones = rig.BoneDefinitions.ToArray();
            var transforms = new Dictionary<string, Transform>();
            foreach (var b in bones)
            {
                Transform t = b.Transform;
                if (t != null && !transforms.ContainsKey(t.name))
                    transforms[t.name] = t;
            }

            if (transforms.Count == 0)
                throw new InvalidOperationException("Rig contains no bone transforms to export.");

            // Build single-frame sample dictionaries
            var rotSamples = transforms.Keys.ToDictionary(n => n, n => new List<Quaternion> { transforms[n].localRotation });

            // Capture per-bone local positions (some bones have non-zero localPosition)
            var localPosSamples = transforms.Keys.ToDictionary(n => n, n => new List<Vector3> { transforms[n].localPosition });

            var worldRotSamples = new Dictionary<string, List<Quaternion>>();
            var worldPosSamples = new Dictionary<string, List<Vector3>>();

            foreach (var kvp in transforms)
            {
                worldRotSamples[kvp.Key] = new List<Quaternion> { kvp.Value.rotation };
                worldPosSamples[kvp.Key] = new List<Vector3> { kvp.Value.position };
            }

            // Provide rootPositions (legacy param) as the captured world position for the root bone if present.
            List<Vector3> rootPosList = worldPosSamples.ContainsKey(rootBoneName) ? worldPosSamples[rootBoneName] : null;

            try
            {
                GltfAnimationWriter.WriteAnimatedGlb(
                    inputGlbPath: inputGlbPath,
                    outputGlbPath: outputGlbPath,
                    fps: fps,
                    rotationSamples: rotSamples,
                    rootPositions: rootPosList,
                    rootBoneName: rootBoneName,
                    localPositionSamples: localPosSamples,
                    worldRotationSamples: worldRotSamples,
                    worldPositionSamples: worldPosSamples,
                    options: options);

                Core.Instance.LoggerInstance.Msg($"Single-frame GLB export complete: {outputGlbPath}");
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"Single-frame GLB export failed: {ex}");
                throw;
            }
        }

        public static void StopExport()
        {
            if (exportSetupRoutine != null) MelonCoroutines.Stop(exportSetupRoutine);
            exportSetupRoutine = null;
            if (exportRoutine != null) MelonCoroutines.Stop(exportRoutine);
            exportRoutine = null;
            EXPORTING = false;

            ReplayAPI.TogglePlayback(false);
            Time.captureFramerate = 0;

            try
            {
                string dir = Path.GetDirectoryName(GltfPath);
                string baseName = Path.GetFileNameWithoutExtension(GltfPath);

                string outputPath = Path.Combine(dir, $"{baseName}_animated.glb");

                // Pass both local rotationSamples and the captured worldRotation/worldPosition
                // dictionaries so the writer can use the pelvis' global transform and
                // reframe it into the .glb node hierarchy; other bones still use local rotationSamples.
                // We don't currently have per-bone localPositionSamples for the full export path,
                // so pass null for that parameter here.
                GltfAnimationWriter.WriteAnimatedGlb(
                    inputGlbPath: GltfPath,
                    outputGlbPath: outputPath,
                    fps: FPS,
                    rotationSamples: rotationSamples,
                    rootPositions: worldPositionSamples.ContainsKey(RootBoneName) ? worldPositionSamples[RootBoneName] : null,
                    rootBoneName: RootBoneName,
                    localPositionSamples: null,
                    worldRotationSamples: worldRotationSamples,
                    worldPositionSamples: worldPositionSamples);

                Core.Instance.LoggerInstance.Msg($"GLB export complete: {outputPath}");
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"GLTF export failed: {ex}");
            }
            finally
            {
                boneTransforms = null;
                rotationSamples = null;
                rootPositions = null;
                worldRotationSamples = null;
                worldPositionSamples = null;
            }
        }
    }
}