using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace ReplayStudio
{
    public class ExportOptions
    {
        // Default kept as your selected "no_xcorr" behaviour
        public bool ApplyXCorrection { get; set; } = false;
        public bool CorrectionBeforeConverted { get; set; } = true;
        public bool NegateQuatXW { get; set; } = false;
        public bool UseOldNegateZPosition { get; set; } = false;
        public bool ApplyGlobalPlus90X { get; set; } = false;
        public string Suffix { get; set; } = "base";
    }

    public static class GltfAnimationWriter
    {
        private const uint GLB_MAGIC = 0x46546C67; // "glTF"
        private const uint CHUNK_JSON = 0x4E4F534A; // "JSON"
        private const uint CHUNK_BIN = 0x004E4942;  // "BIN\0"
        private const int COMPONENT_TYPE_FLOAT = 5126;

        public static void WriteAnimatedGlb(
            string inputGlbPath,
            string outputGlbPath,
            int fps,
            Dictionary<string, List<Quaternion>> rotationSamples,
            List<Vector3> rootPositions,
            string rootBoneName,
            Dictionary<string, List<Vector3>> localPositionSamples = null,
            Dictionary<string, List<Quaternion>> worldRotationSamples = null,
            Dictionary<string, List<Vector3>> worldPositionSamples = null,
            ExportOptions options = null)
        {
            options ??= new ExportOptions();

            (JObject root, byte[] binBytes) = ReadGlb(inputGlbPath);

            // --- bone name -> node index -------------------------------------------------
            var nodes = (JArray)root["nodes"];
            var nameToNodeIndex = new Dictionary<string, int>();
            for (int i = 0; i < nodes.Count; i++)
            {
                JToken nameToken = nodes[i]["name"];
                if (nameToken != null)
                    nameToNodeIndex[nameToken.Value<string>()] = i;
            }

            int frameCount = rotationSamples.Values.Select(v => v.Count).DefaultIfEmpty(0).Max();
            if (frameCount == 0)
                throw new InvalidOperationException("No frames were captured - nothing to export.");

            var buffers = (JArray)root["buffers"];
            var bufferViews = (JArray)(root["bufferViews"] ?? (root["bufferViews"] = new JArray()));
            var accessors = (JArray)(root["accessors"] ?? (root["accessors"] = new JArray()));
            var animations = (JArray)(root["animations"] ?? (root["animations"] = new JArray()));

            using var appendStream = new MemoryStream();
            using var bw = new BinaryWriter(appendStream);
            int cursor = binBytes.Length; // next write offset within the final buffer

            var channels = new JArray();
            var samplers = new JArray();

            // --- prepare parent/world info for the root node (used for reframing root world -> parent-local) ---
            int rootNodeIndex = -1;
            nameToNodeIndex.TryGetValue(rootBoneName, out rootNodeIndex);
            int[] parentOf = BuildParentIndex(nodes);
            int parentIndex = (rootNodeIndex >= 0) ? parentOf[rootNodeIndex] : -1;

            Quaternion parentWorldRotation = Quaternion.identity;
            Vector3 parentWorldPosition = Vector3.zero;
            if (parentIndex >= 0)
            {
                (parentWorldRotation, parentWorldPosition) = ResolveWorldTransform(nodes, parentOf, parentIndex);
            }

            // --- shared time accessor (seconds, one entry per frame) --------------------
            float[] times = Enumerable.Range(0, frameCount).Select(i => i / (float)fps).ToArray();
            byte[] timeBytes = FloatsToBytes(times);
            int timeAccessorIndex = AppendAccessor(
                bw, ref cursor, bufferViews, accessors,
                data: timeBytes, componentType: COMPONENT_TYPE_FLOAT, type: "SCALAR", count: frameCount,
                min: new[] { times.First() }, max: new[] { times.Last() });

            // --- one rotation channel per bone found in this glb -------------------------
            int samplerIndex = 0;
            int skipped = 0;
            foreach (KeyValuePair<string, List<Quaternion>> kvp in rotationSamples)
            {
                if (!nameToNodeIndex.TryGetValue(kvp.Key, out int nodeIndex)) { skipped++; continue; }

                List<Quaternion> quats = kvp.Value;

                // If this is the root bone and we have world rotations captured,
                // use the world rotation samples (reframed to the parent's local).
                List<Quaternion> worldQuats = new();
                bool useWorldForThisBone = kvp.Key == rootBoneName
                    && worldRotationSamples != null
                    && worldRotationSamples.TryGetValue(kvp.Key, out worldQuats)
                    && worldQuats.Count == frameCount;

                if (quats.Count != frameCount && !useWorldForThisBone) { skipped++; continue; }

                byte[] quatBytes = new byte[frameCount * 4 * sizeof(float)];
                for (int f = 0; f < frameCount; f++)
                {
                    Quaternion finalQ;
                    if (useWorldForThisBone)
                    {
                        // worldQuats are Unity world rotations; convert to glTF then
                        // reframe into the parent's local rotation for this node.
                        Quaternion worldQUnity = worldQuats[f];
                        Quaternion worldQGltf = UnityToGltf(worldQUnity, options);

                        // local = inv(parentWorldRotation) * world
                        finalQ = Quaternion.Inverse(parentWorldRotation) * worldQGltf;
                    }
                    else
                    {
                        Quaternion qLocalUnity = quats[f];
                        finalQ = UnityToGltf(qLocalUnity, options);
                    }

                    int off = f * 16;
                    BitConverter.GetBytes(finalQ.x).CopyTo(quatBytes, off);
                    BitConverter.GetBytes(finalQ.y).CopyTo(quatBytes, off + 4);
                    BitConverter.GetBytes(finalQ.z).CopyTo(quatBytes, off + 8);
                    BitConverter.GetBytes(finalQ.w).CopyTo(quatBytes, off + 12);
                }

                int rotAccessorIndex = AppendAccessor(
                    bw, ref cursor, bufferViews, accessors,
                    data: quatBytes, componentType: COMPONENT_TYPE_FLOAT, type: "VEC4", count: frameCount);

                samplers.Add(new JObject
                {
                    ["input"] = timeAccessorIndex,
                    ["output"] = rotAccessorIndex,
                    ["interpolation"] = "LINEAR"
                });
                channels.Add(new JObject
                {
                    ["sampler"] = samplerIndex,
                    ["target"] = new JObject { ["node"] = nodeIndex, ["path"] = "rotation" }
                });
                samplerIndex++;
            }

            // --- optional root translation, so the character moves through the scene ----
            if (rootPositions != null && rootPositions.Count == frameCount &&
                nameToNodeIndex.TryGetValue(rootBoneName, out int rootNodeIndex2))
            {
                // rootPositions passed in from ExportAs are the captured world
                // positions for the root; reframe into parent's local like rotations.
                byte[] posBytes = new byte[frameCount * 3 * sizeof(float)];
                for (int f = 0; f < frameCount; f++)
                {
                    Vector3 worldPosUnity = rootPositions[f];
                    Vector3 worldPosGltf = UnityToGltf(worldPosUnity, options);

                    Vector3 localPos = Quaternion.Inverse(parentWorldRotation) * (worldPosGltf - parentWorldPosition);

                    int off = f * 12;
                    BitConverter.GetBytes(localPos.x).CopyTo(posBytes, off);
                    BitConverter.GetBytes(localPos.y).CopyTo(posBytes, off + 4);
                    BitConverter.GetBytes(localPos.z).CopyTo(posBytes, off + 8);
                }

                int posAccessorIndex = AppendAccessor(
                    bw, ref cursor, bufferViews, accessors,
                    data: posBytes, componentType: COMPONENT_TYPE_FLOAT, type: "VEC3", count: frameCount);

                samplers.Add(new JObject
                {
                    ["input"] = timeAccessorIndex,
                    ["output"] = posAccessorIndex,
                    ["interpolation"] = "LINEAR"
                });
                channels.Add(new JObject
                {
                    ["sampler"] = samplerIndex,
                    ["target"] = new JObject { ["node"] = rootNodeIndex2, ["path"] = "translation" }
                });
                samplerIndex++;
            }

            if (skipped > 0)
                MelonLoader.MelonLogger.Warning(
                    $"GltfAnimationWriter: {skipped} captured bone(s) had no matching node name in the .glb and were skipped.");

            animations.Add(new JObject
            {
                ["name"] = "ReplayCapture",
                ["channels"] = channels,
                ["samplers"] = samplers
            });

            // --- stitch appended binary data onto the existing buffer --------------------
            byte[] appended = appendStream.ToArray();
            byte[] newBin = new byte[binBytes.Length + appended.Length];
            Buffer.BlockCopy(binBytes, 0, newBin, 0, binBytes.Length);
            Buffer.BlockCopy(appended, 0, newBin, binBytes.Length, appended.Length);

            buffers[0]["byteLength"] = newBin.Length;

            WriteGlb(outputGlbPath, root, newBin);
        }

        // Maps each node index to its parent's index (-1 if it's a scene root),
        // by scanning every node's "children" array once.
        private static int[] BuildParentIndex(JArray nodes)
        {
            int[] parentOf = Enumerable.Repeat(-1, nodes.Count).ToArray();
            for (int i = 0; i < nodes.Count; i++)
            {
                JToken childrenToken = nodes[i]["children"];
                if (childrenToken == null) continue;
                foreach (JToken child in (JArray)childrenToken)
                    parentOf[child.Value<int>()] = i;
            }
            return parentOf;
        }

        // Existing helpers (ReadRotation, ReadTranslation, ResolveWorldTransform, etc.)
        private static Quaternion ResolveWorldRotation(JArray nodes, int[] parentOf, int nodeIndex)
        {
            Quaternion localRotation = ReadRotation(nodes[nodeIndex]);
            int parentIndex = parentOf[nodeIndex];
            if (parentIndex < 0) return localRotation;
            return ResolveWorldRotation(nodes, parentOf, parentIndex) * localRotation;
        }

        private static Quaternion ReadRotation(JToken node)
        {
            JToken rotToken = node["rotation"];
            if (rotToken == null) return Quaternion.identity; // glTF default
            var r = (JArray)rotToken;
            return new Quaternion(r[0].Value<float>(), r[1].Value<float>(), r[2].Value<float>(), r[3].Value<float>());
        }

        private static (JObject root, byte[] bin) ReadGlb(string path)
        {
            byte[] file = File.ReadAllBytes(path);
            using var reader = new BinaryReader(new MemoryStream(file));

            uint magic = reader.ReadUInt32();
            if (magic != GLB_MAGIC)
                throw new InvalidDataException($"'{path}' is not a valid .glb file.");
            reader.ReadUInt32(); // version
            reader.ReadUInt32(); // total length (recomputed on write, ignored here)

            uint jsonLength = reader.ReadUInt32();
            reader.ReadUInt32(); // chunk type, expected CHUNK_JSON
            byte[] jsonBytes = reader.ReadBytes((int)jsonLength);
            var root = JObject.Parse(Encoding.UTF8.GetString(jsonBytes));

            byte[] bin = Array.Empty<byte>();
            if (reader.BaseStream.Position < reader.BaseStream.Length)
            {
                uint binLength = reader.ReadUInt32();
                reader.ReadUInt32(); // chunk type, expected CHUNK_BIN
                bin = reader.ReadBytes((int)binLength);
            }

            var buffers = root["buffers"] as JArray;
            if (buffers == null || buffers.Count != 1)
                throw new NotSupportedException(
                    "Expected exactly one buffer backed by the embedded BIN chunk. " +
                    "This writer doesn't handle multi-buffer or external-uri .glb/.gltf files.");

            return (root, bin);
        }

        private static int AppendAccessor(
            BinaryWriter bw, ref int cursor,
            JArray bufferViews, JArray accessors,
            byte[] data, int componentType, string type, int count,
            float[] min = null, float[] max = null)
        {
            int byteOffset = cursor;
            bw.Write(data);
            cursor += data.Length;

            int pad = (4 - (cursor % 4)) % 4;
            for (int i = 0; i < pad; i++) bw.Write((byte)0);
            cursor += pad;

            int bufferViewIndex = bufferViews.Count;
            bufferViews.Add(new JObject
            {
                ["buffer"] = 0,
                ["byteOffset"] = byteOffset,
                ["byteLength"] = data.Length
            });

            var accessor = new JObject
            {
                ["bufferView"] = bufferViewIndex,
                ["componentType"] = componentType,
                ["type"] = type,
                ["count"] = count
            };
            if (min != null) accessor["min"] = new JArray(min);
            if (max != null) accessor["max"] = new JArray(max);

            int accessorIndex = accessors.Count;
            accessors.Add(accessor);
            return accessorIndex;
        }

        private static byte[] FloatsToBytes(float[] values)
        {
            byte[] result = new byte[values.Length * sizeof(float)];
            Buffer.BlockCopy(values, 0, result, 0, result.Length);
            return result;
        }

        // Convert rotations and positions from Unity to glTF coordinate space.
        // Position: previously swapped Y/Z which caused Blender to move the pelvis into -Y.
        // Use the standard Unity->glTF position conversion: flip X for handedness, keep Y and Z.
        private static Vector3 UnityToGltf(Vector3 v, ExportOptions options)
        {
            if (options != null && options.UseOldNegateZPosition)
                return new Vector3(-v.x, v.y, -v.z);

            // Standard: negate X only to convert Unity(left-handed) -> glTF(right-handed).
            return new Vector3(-v.x, v.y, v.z);
        }

        // Rotation conversion: keep the simple handedness tweak (negate y,z).
        // No additional axis-swap quaternion corrections here; root world-to-local
        // reframing is handled in WriteAnimatedGlb.
        private static Quaternion UnityToGltf(Quaternion q, ExportOptions options)
        {
            var converted = new Quaternion(q.x, -q.y, -q.z, q.w);

            if (options != null && options.NegateQuatXW)
                converted = new Quaternion(-converted.x, converted.y, converted.z, -converted.w);

            return converted;
        }

        private static void WriteGlb(string path, JObject root, byte[] binChunk)
        {
            byte[] jsonBytes = Encoding.UTF8.GetBytes(root.ToString());
            int jsonPad = (4 - (jsonBytes.Length % 4)) % 4;
            int binPad = (4 - (binChunk.Length % 4)) % 4;

            uint jsonChunkLength = (uint)(jsonBytes.Length + jsonPad);
            uint binChunkLength = (uint)(binChunk.Length + binPad);
            uint totalLength = (uint)(12 + 8 + jsonChunkLength + 8 + binChunkLength);

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);

            bw.Write(GLB_MAGIC);
            bw.Write((uint)2);
            bw.Write(totalLength);

            bw.Write(jsonChunkLength);
            bw.Write(CHUNK_JSON);
            bw.Write(jsonBytes);
            for (int i = 0; i < jsonPad; i++) bw.Write((byte)0x20);

            bw.Write(binChunkLength);
            bw.Write(CHUNK_BIN);
            bw.Write(binChunk);
            for (int i = 0; i < binPad; i++) bw.Write((byte)0x00);

            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            File.WriteAllBytes(path, ms.ToArray());
        }

        // Compose authored world rotation & position for a node.
        private static (Quaternion rotation, Vector3 position) ResolveWorldTransform(JArray nodes, int[] parentOf, int nodeIndex)
        {
            Quaternion localRotation = ReadRotation(nodes[nodeIndex]);
            Vector3 localPosition = ReadTranslation(nodes[nodeIndex]);

            int parentIndex = parentOf[nodeIndex];
            if (parentIndex < 0)
                return (localRotation, localPosition);

            (Quaternion parentRot, Vector3 parentPos) = ResolveWorldTransform(nodes, parentOf, parentIndex);
            Quaternion worldRot = parentRot * localRotation;
            Vector3 worldPos = parentPos + parentRot * localPosition;
            return (worldRot, worldPos);
        }

        private static Vector3 ReadTranslation(JToken node)
        {
            JToken t = node["translation"];
            if (t == null) return Vector3.zero;
            var a = (JArray)t;
            return new Vector3(a[0].Value<float>(), a[1].Value<float>(), a[2].Value<float>());
        }
    }
}