using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEngine;

internal static class GtaSaDffModelBuilder
{
    private sealed class ReferenceBoneOrientation
    {
        internal Quaternion Rotation;
    }

    private static readonly Vector3 ReferenceRootPosition = new Vector3(0f, 0f, 1f);
    private static readonly Dictionary<string, ReferenceBoneOrientation> ReferenceBoneOrientations =
        BuildReferenceBoneOrientations();
    private static readonly Dictionary<string, float> ReferenceBoneRolls = BuildReferenceBoneRolls();
    private static readonly string[] ReferenceBoneOrder =
    {
        "Root", " Pelvis", " Spine", " Spine1", " Neck", " Head", "Jaw", "L Brow", "R Brow",
        "Bip01 L Clavicle", " L UpperArm", " L ForeArm", " L Hand", " L Finger", "L Finger01",
        "Bip01 R Clavicle", " R UpperArm", " R ForeArm", " R Hand", " R Finger", "R Finger01",
        "L breast", "R breast", "Belly", " L Thigh", " L Calf", " L Foot", " L Toe0",
        " R Thigh", " R Calf", " R Foot", " R Toe0"
    };
    private static readonly Dictionary<string, string> ReferenceBoneParents = BuildReferenceBoneParents();

    internal static void Export(UmaContainer container, string dffPath)
    {
        if (!string.Equals(Path.GetExtension(dffPath), ".dff", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("GTA SA output path must use the .dff extension.");
        DirectoryInfo projectRoot = Directory.GetParent(Application.dataPath);
        if (projectRoot == null) throw new InvalidOperationException("Could not locate the Unity project root.");
        string metadataDff = Path.Combine(projectRoot.FullName, "male01.dff");
        GtaSaDffTemplate template = GtaSaDffTemplate.Read(metadataDff);
        Transform root = container.transform;
        var sourceBones = new Dictionary<string, Transform>(StringComparer.Ordinal);
        foreach (Transform transform in root.GetComponentsInChildren<Transform>(true))
            if (!sourceBones.ContainsKey(transform.name)) sourceBones.Add(transform.name, transform);
        bool flipHorizontal = HasMirroredUmaHorizontalAxis(root, sourceBones);
        Dictionary<string, string> sourceToGta = BuildSourceMapping();

        var frames = template.Frames.Select(frame => new GtaSaRenderWareWriter.Frame
        {
            Name = frame.Name,
            ParentIndex = frame.ParentIndex,
            Position = frame.Position,
            Rotation = frame.Rotation,
            BoneId = frame.BoneId,
            BoneType = frame.BoneType
        }).ToList();
        frames = OrderFramesUsingReference(frames);
        int atomicFrame = frames.FindIndex(frame => frame.ParentIndex < 0 && frame.BoneId < 0);
        if (atomicFrame < 0) atomicFrame = 0;
        var boneIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);
        int boneIndex = 0;
        foreach (var frame in frames)
            if (frame.BoneId >= 0) boneIndexByName[frame.Name] = boneIndex++;
        if (boneIndex == 0) throw new InvalidOperationException("The embedded GTA skeleton has no skinned bones.");

        var sourceForTarget = BuildTargetSources(frames, root, sourceBones, flipHorizontal);
        PlaceMappedFrames(frames, sourceForTarget);
        Matrix4x4[] matrices = BuildInverseBindMatrices(frames, boneIndexByName,
            atomicFrame, out Matrix4x4 worldToAtomic);
        var textures = new List<GtaSaRenderWareWriter.TextureData>();
        var textureNames = new Dictionary<int, string>();
        var geometries = new List<GtaSaRenderWareWriter.GeometryData>();
        foreach (SkinnedMeshRenderer renderer in container.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (!renderer.enabled || renderer.sharedMesh == null || ShouldSkipRenderer(renderer) ||
                !HasExportableSubmesh(renderer)) continue;
            GtaSaRenderWareWriter.GeometryData geometry = BuildGeometry(renderer, root, worldToAtomic,
                boneIndexByName, sourceToGta, flipHorizontal, matrices, template, dffPath, textures,
                textureNames);
            if (geometry != null) geometries.Add(geometry);
        }
        if (geometries.Count == 0) throw new InvalidOperationException("No skinned meshes were found to export.");
        string txdPath = Path.ChangeExtension(dffPath, ".txd");
        GtaSaRenderWareWriter.Write(dffPath, txdPath, frames,
            new[] { CombineGeometry(geometries) }, textures, atomicFrame);
    }

    private static List<GtaSaRenderWareWriter.Frame> OrderFramesUsingReference(
        IList<GtaSaRenderWareWriter.Frame> sourceFrames)
    {
        var framesByName = new Dictionary<string, GtaSaRenderWareWriter.Frame>(StringComparer.Ordinal);
        var originalParents = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < sourceFrames.Count; i++)
        {
            GtaSaRenderWareWriter.Frame frame = sourceFrames[i];
            if (framesByName.ContainsKey(frame.Name))
                throw new InvalidDataException("GTA template has duplicate frame names: " + frame.Name);
            framesByName.Add(frame.Name, frame);
            if (frame.ParentIndex < -1 || frame.ParentIndex >= sourceFrames.Count)
                throw new InvalidDataException("GTA template has an invalid parent for frame: " + frame.Name);
            originalParents.Add(frame.Name,
                frame.ParentIndex >= 0 ? sourceFrames[frame.ParentIndex].Name : null);
        }

        List<GtaSaRenderWareWriter.Frame> roots = sourceFrames
            .Where(frame => frame.ParentIndex < 0 && frame.BoneId < 0).ToList();
        if (roots.Count != 1)
            throw new InvalidDataException("GTA template must have exactly one non-bone root frame.");
        var orderedFrames = new List<GtaSaRenderWareWriter.Frame>(sourceFrames.Count) { roots[0] };
        var included = new HashSet<string>(StringComparer.Ordinal) { roots[0].Name };
        foreach (string name in ReferenceBoneOrder)
        {
            if (!framesByName.TryGetValue(name, out GtaSaRenderWareWriter.Frame frame) ||
                frame.BoneId < 0)
                throw new InvalidDataException("GTA template is missing reference bone frame: " + name);
            orderedFrames.Add(frame);
            included.Add(name);
        }
        foreach (GtaSaRenderWareWriter.Frame frame in sourceFrames)
            if (included.Add(frame.Name)) orderedFrames.Add(frame);

        var newIndexByName = orderedFrames.Select((frame, index) => new { frame.Name, index })
            .ToDictionary(item => item.Name, item => item.index, StringComparer.Ordinal);
        foreach (GtaSaRenderWareWriter.Frame frame in orderedFrames)
        {
            string parentName;
            if (ReferenceBoneParents.TryGetValue(frame.Name, out string referenceParent))
                parentName = referenceParent.Length == 0 ? roots[0].Name : referenceParent;
            else
                parentName = originalParents[frame.Name];
            if (parentName == null)
            {
                frame.ParentIndex = -1;
            }
            else if (!newIndexByName.TryGetValue(parentName, out int parentIndex))
            {
                throw new InvalidDataException("GTA frame parent is missing: " + parentName);
            }
            else frame.ParentIndex = parentIndex;
            if (frame.ParentIndex >= newIndexByName[frame.Name])
                throw new InvalidDataException("Reference GTA hierarchy is not parent-first: " + frame.Name);
        }
        return orderedFrames;
    }

    private static Dictionary<string, string> BuildReferenceBoneParents()
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Root"] = "",
            [" Pelvis"] = "Root",
            [" Spine"] = " Pelvis",
            [" Spine1"] = " Spine",
            [" Neck"] = " Spine1",
            [" Head"] = " Neck",
            ["Jaw"] = " Head", ["L Brow"] = " Head", ["R Brow"] = " Head",
            ["Bip01 L Clavicle"] = " Neck",
            [" L UpperArm"] = "Bip01 L Clavicle",
            [" L ForeArm"] = " L UpperArm",
            [" L Hand"] = " L ForeArm",
            [" L Finger"] = " L Hand",
            ["L Finger01"] = " L Finger",
            ["Bip01 R Clavicle"] = " Neck",
            [" R UpperArm"] = "Bip01 R Clavicle",
            [" R ForeArm"] = " R UpperArm",
            [" R Hand"] = " R ForeArm",
            [" R Finger"] = " R Hand",
            ["R Finger01"] = " R Finger",
            ["L breast"] = " Spine1", ["R breast"] = " Spine1",
            ["Belly"] = " Spine",
            [" L Thigh"] = " Pelvis", [" L Calf"] = " L Thigh",
            [" L Foot"] = " L Calf", [" L Toe0"] = " L Foot",
            [" R Thigh"] = " Pelvis", [" R Calf"] = " R Thigh",
            [" R Foot"] = " R Calf", [" R Toe0"] = " R Foot"
        };
    }

    private static bool ShouldSkipRenderer(SkinnedMeshRenderer renderer)
    {
        return HasExcludedMeshName(renderer.name) || HasExcludedMeshName(renderer.sharedMesh.name);
    }

    private static bool HasExcludedMeshName(string name)
    {
        return !string.IsNullOrEmpty(name) &&
            (name.IndexOf("cheek", StringComparison.OrdinalIgnoreCase) >= 0 ||
             name.IndexOf("tear", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    private static bool HasExportableSubmesh(SkinnedMeshRenderer renderer)
    {
        Material[] materials = renderer.sharedMaterials;
        if (materials == null || materials.Length == 0) return true;
        for (int submesh = 0; submesh < renderer.sharedMesh.subMeshCount; submesh++)
        {
            Material material = materials[Math.Min(submesh, materials.Length - 1)];
            if (material == null || !HasExcludedMeshName(material.name)) return true;
        }
        return false;
    }

    internal static void ApplyGtaSaTPose(UmaContainerCharacter character)
    {
        if (character == null) throw new ArgumentNullException(nameof(character));
        if (character.InitBoneTransform == null)
            throw new InvalidOperationException("The character has no initial pose to reset to.");
        character.ResetBodyPose();
        character.UpBodyReset();

        Quaternion left = Quaternion.Euler(0f, 90f, 0f);
        Quaternion right = Quaternion.Euler(180f, -90f, 0f);
        foreach (string digit in new[] { "Index", "Middle", "Pinky", "Ring" })
        {
            SetLocalRotation(character.transform, digit + "_01_L", left);
            SetLocalRotation(character.transform, digit + "_01_R", right);
            for (int segment = 2; segment <= 3; segment++)
            {
                SetLocalRotation(character.transform, digit + "_0" + segment + "_L", Quaternion.identity);
                SetLocalRotation(character.transform, digit + "_0" + segment + "_R", Quaternion.identity);
            }
        }
    }

    private static void SetLocalRotation(Transform root, string boneName, Quaternion rotation)
    {
        Transform bone = FindChild(root, boneName);
        if (bone == null) throw new InvalidOperationException("Uma finger bone was not found: " + boneName);
        bone.localRotation = rotation;
    }

    private static Dictionary<string, Vector3> BuildTargetSources(
        IList<GtaSaRenderWareWriter.Frame> frames, Transform root,
        Dictionary<string, Transform> sourceBones, bool flipHorizontal)
    {
        var targetSources = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [" Pelvis"] = "Hip",
            [" Spine"] = "Waist",
            [" Spine1"] = "Chest",
            [" Neck"] = "Neck",
            [" Head"] = "Head",
            ["Bip01 L Clavicle"] = "Shoulder_L",
            [" L UpperArm"] = "Arm_L",
            [" L ForeArm"] = "Elbow_L",
            [" L Hand"] = "Wrist_L",
            [" L Finger"] = "#Finger_L_01",
            ["L Finger01"] = "#Finger_L_02",
            ["Bip01 R Clavicle"] = "Shoulder_R",
            [" R UpperArm"] = "Arm_R",
            [" R ForeArm"] = "Elbow_R",
            [" R Hand"] = "Wrist_R",
            [" R Finger"] = "#Finger_R_01",
            ["R Finger01"] = "#Finger_R_02",
            [" L Thigh"] = "Thigh_L",
            [" L Calf"] = "Knee_L",
            [" L Foot"] = "Ankle_L",
            [" L Toe0"] = "Toe_L",
            [" R Thigh"] = "Thigh_R",
            [" R Calf"] = "Knee_R",
            [" R Foot"] = "Ankle_R",
            [" R Toe0"] = "Toe_R"
        };
        var frameNames = new HashSet<string>(frames.Select(frame => frame.Name), StringComparer.Ordinal);
        foreach (string name in ReferenceBoneOrientations.Keys)
            if (!frameNames.Contains(name))
                throw new InvalidDataException("GTA metadata DFF is missing reference bone: " + name);
            else if (name != "Root" && !targetSources.ContainsKey(name))
                throw new InvalidDataException("Uma position mapping is missing reference bone: " + name);

        var positions = new Dictionary<string, Vector3>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in targetSources)
        {
            if (!frameNames.Contains(pair.Key))
                throw new InvalidDataException("GTA metadata DFF is missing mapped frame: " + pair.Key);
            string sourceName = pair.Value;
            Vector3 sourcePosition;
            if (sourceName.StartsWith("#Finger_", StringComparison.Ordinal))
            {
                string[] parts = sourceName.Split('_');
                int segment = int.Parse(parts[2]);
                sourcePosition = GetFingerPosition(sourceBones, parts[1], segment, root, flipHorizontal);
                positions.Add(pair.Key, sourcePosition);
                continue;
            }
            else
            {
                if (!sourceBones.TryGetValue(sourceName, out Transform source))
                    throw new InvalidOperationException("Uma source bone was not found: " + sourceName);
                sourcePosition = root.InverseTransformPoint(source.position);
            }
            positions.Add(pair.Key, UnityToGta(sourcePosition, flipHorizontal));
        }
        return positions;
    }

    private static Vector3 GetFingerPosition(Dictionary<string, Transform> sourceBones,
        string side, int segment, Transform root, bool flipHorizontal)
    {
        string pinkyName = "Pinky_0" + segment + "_" + side;
        string middleName = "Middle_0" + segment + "_" + side;
        if (!sourceBones.TryGetValue(pinkyName, out Transform pinky))
            throw new InvalidOperationException("Uma finger bone was not found: " + pinkyName);
        if (!sourceBones.TryGetValue(middleName, out Transform middle))
            throw new InvalidOperationException("Uma finger bone was not found: " + middleName);

        Vector3 position = UnityToGta(root.InverseTransformPoint(pinky.position), flipHorizontal);
        Vector3 middlePosition = UnityToGta(root.InverseTransformPoint(middle.position), flipHorizontal);
        position.z = middlePosition.z;
        return position;
    }

    private static bool HasMirroredUmaHorizontalAxis(Transform root, Dictionary<string, Transform> sourceBones)
    {
        if (!sourceBones.TryGetValue("Shoulder_L", out Transform left) ||
            !sourceBones.TryGetValue("Shoulder_R", out Transform right))
            throw new InvalidOperationException("Uma shoulder bones are required to map GTA left and right sides.");
        float leftX = root.InverseTransformPoint(left.position).x;
        float rightX = root.InverseTransformPoint(right.position).x;
        if (Mathf.Abs(leftX - rightX) < 0.0001f)
            throw new InvalidOperationException("Uma shoulder positions do not establish left/right orientation.");
        return leftX < rightX;
    }

    private static void PlaceMappedFrames(IList<GtaSaRenderWareWriter.Frame> frames,
        Dictionary<string, Vector3> sourcePositions)
    {
        var worldPositions = new Vector3[frames.Count];
        var worldRotations = new Quaternion[frames.Count];
        for (int i = 0; i < frames.Count; i++)
        {
            GtaSaRenderWareWriter.Frame frame = frames[i];
            int parent = frame.ParentIndex;
            if (parent >= i)
                throw new InvalidDataException("GTA template frames are not in parent-first order: " + frame.Name);
            Vector3 parentPosition = parent >= 0 ? worldPositions[parent] : Vector3.zero;
            Quaternion parentRotation = parent >= 0 ? worldRotations[parent] : Quaternion.identity;
            Vector3 desiredPosition = frame.Name == "Root"
                ? ReferenceRootPosition
                : sourcePositions.TryGetValue(frame.Name, out Vector3 mappedPosition)
                    ? mappedPosition
                    : parentPosition;

            frame.Position = Quaternion.Inverse(parentRotation) * (desiredPosition - parentPosition);
            if (ReferenceBoneOrientations.TryGetValue(frame.Name, out ReferenceBoneOrientation orientation))
            {
                frame.Rotation = NormalizeRotation(
                    Quaternion.Inverse(parentRotation) * orientation.Rotation, frame.Name);
            }
            else
            {
                frame.Rotation = Quaternion.identity;
            }
            worldPositions[i] = parentPosition + parentRotation * frame.Position;
            Quaternion worldRotation = NormalizeRotation(parentRotation * frame.Rotation, frame.Name);
            if (!ReferenceBoneOrientations.ContainsKey(frame.Name) &&
                ReferenceBoneRolls.TryGetValue(frame.Name, out float targetRoll))
            {
                Quaternion align = AlignBoneAxis(worldRotation * Vector3.up, frame.Name);
                Quaternion rolledWorldRotation = NormalizeRotation(
                    align * Quaternion.AngleAxis(targetRoll, Vector3.up), frame.Name);
                frame.Rotation = NormalizeRotation(
                    Quaternion.Inverse(parentRotation) * rolledWorldRotation, frame.Name);
                worldRotation = rolledWorldRotation;
            }
            worldRotations[i] = worldRotation;
        }
    }

    private static Matrix4x4[] BuildInverseBindMatrices(
        IList<GtaSaRenderWareWriter.Frame> frames, Dictionary<string, int> boneIndexes,
        int atomicFrameIndex, out Matrix4x4 worldToAtomic)
    {
        int count = boneIndexes.Count;
        var result = new Matrix4x4[count];
        var worldMatrices = new Matrix4x4[frames.Count];
        for (int i = 0; i < frames.Count; i++)
        {
            GtaSaRenderWareWriter.Frame frame = frames[i];
            int parent = frame.ParentIndex;
            if (parent >= i)
                throw new InvalidDataException("GTA template frames are not in parent-first order: " + frame.Name);
            frame.Rotation = NormalizeRotation(frame.Rotation, frame.Name);
            Matrix4x4 local = Matrix4x4.TRS(frame.Position, frame.Rotation, Vector3.one);
            worldMatrices[i] = parent >= 0 ? worldMatrices[parent] * local : local;
        }

        if (atomicFrameIndex < 0 || atomicFrameIndex >= worldMatrices.Length)
            throw new InvalidDataException("GTA template has no valid atomic root frame.");
        worldToAtomic = worldMatrices[atomicFrameIndex].inverse;
        for (int i = 0; i < frames.Count; i++)
        {
            GtaSaRenderWareWriter.Frame frame = frames[i];
            if (frame.BoneId < 0 || !boneIndexes.TryGetValue(frame.Name, out int index)) continue;
            result[index] = (worldToAtomic * worldMatrices[i]).inverse;
        }
        return result;
    }

    private static GtaSaRenderWareWriter.GeometryData BuildGeometry(SkinnedMeshRenderer renderer,
        Transform root, Matrix4x4 worldToAtomic, Dictionary<string, int> boneIndexes,
        Dictionary<string, string> sourceToGta, bool flipHorizontal, Matrix4x4[] inverseBind,
        GtaSaDffTemplate template, string dffPath,
        List<GtaSaRenderWareWriter.TextureData> textures, Dictionary<int, string> textureNames)
    {
        Mesh mesh = renderer.sharedMesh;
        var bakedMesh = new Mesh();
        try
        {
            renderer.BakeMesh(bakedMesh, false);
            if (bakedMesh.vertexCount != mesh.vertexCount)
                throw new InvalidOperationException("Baked mesh vertex layout changed: " + renderer.name);
            return BuildGeometryFromBakedMesh(renderer, mesh, bakedMesh, root, worldToAtomic,
                boneIndexes, sourceToGta, flipHorizontal, inverseBind, template, dffPath, textures,
                textureNames);
        }
        finally { DestroyTemp(bakedMesh); }
    }

    private static GtaSaRenderWareWriter.GeometryData BuildGeometryFromBakedMesh(SkinnedMeshRenderer renderer,
        Mesh mesh, Mesh bakedMesh, Transform root, Matrix4x4 worldToAtomic,
        Dictionary<string, int> boneIndexes, Dictionary<string, string> sourceToGta, bool flipHorizontal,
        Matrix4x4[] inverseBind, GtaSaDffTemplate template,
        string dffPath, List<GtaSaRenderWareWriter.TextureData> textures,
        Dictionary<int, string> textureNames)
    {
        if (!mesh.isReadable) throw new InvalidOperationException("Mesh is not readable: " + renderer.name);
        if (mesh.vertexCount > ushort.MaxValue) throw new InvalidOperationException("Mesh exceeds GTA SA's 16-bit vertex index limit: " + renderer.name);
        if (mesh.subMeshCount == 0) throw new InvalidOperationException("Mesh has no submeshes: " + renderer.name);
        Transform[] bones = renderer.bones;
        if (bones == null || bones.Length == 0) throw new InvalidOperationException("Skinned mesh has no bones: " + renderer.name);
        Vector3[] vertices = bakedMesh.vertices;
        Vector3[] normals = bakedMesh.normals;
        Vector3[] sourceNormals = mesh.normals;
        Vector2[] uv = mesh.uv;
        if (normals.Length != vertices.Length || sourceNormals.Length != vertices.Length || uv.Length != vertices.Length)
            throw new InvalidOperationException("Mesh requires normals and UV0: " + renderer.name);
        Vector2[] gtaUv = uv.Select(value => new Vector2(value.x, 1f - value.y)).ToArray();
        for (int i = 0; i < normals.Length; i++)
        {
            if (IsValidNormal(normals[i])) continue;
            if (!IsValidNormal(sourceNormals[i]))
                throw new InvalidOperationException("Mesh has an invalid source and baked normal: " + renderer.name);
            normals[i] = sourceNormals[i];
        }

        Matrix4x4 toRoot = root.worldToLocalMatrix * renderer.transform.localToWorldMatrix;
        Matrix4x4 normalMatrix = toRoot.inverse.transpose;
        Matrix4x4 atomicNormalMatrix = worldToAtomic.inverse.transpose;
        var convertedPositions = vertices.Select(v =>
            worldToAtomic.MultiplyPoint3x4(UnityToGta(toRoot.MultiplyPoint3x4(v), flipHorizontal))).ToArray();
        var convertedNormals = normals.Select(n =>
            atomicNormalMatrix.MultiplyVector(UnityToGta(
                normalMatrix.MultiplyVector(n).normalized, flipHorizontal)).normalized).ToArray();
        var weights = mesh.boneWeights;
        if (weights.Length != vertices.Length) throw new InvalidOperationException("Mesh skin weights are missing: " + renderer.name);
        int[] gtaIndices = new int[vertices.Length * 4];
        float[] gtaWeights = new float[gtaIndices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            var combined = new Dictionary<int, float>();
            BoneWeight weight = weights[i];
            AddWeight(combined, bones, boneIndexes, sourceToGta, weight.boneIndex0, weight.weight0);
            AddWeight(combined, bones, boneIndexes, sourceToGta, weight.boneIndex1, weight.weight1);
            AddWeight(combined, bones, boneIndexes, sourceToGta, weight.boneIndex2, weight.weight2);
            AddWeight(combined, bones, boneIndexes, sourceToGta, weight.boneIndex3, weight.weight3);
            var ordered = combined.Where(pair => pair.Value > 0).OrderByDescending(pair => pair.Value).Take(4).ToArray();
            float total = ordered.Sum(pair => pair.Value);
            if (total <= 0) throw new InvalidOperationException("Vertex has no mapped GTA bone weights: " + i);
            for (int j = 0; j < ordered.Length; j++)
            {
                gtaIndices[i * 4 + j] = ordered[j].Key;
                gtaWeights[i * 4 + j] = ordered[j].Value / total;
            }
        }

        Material[] sourceMaterials = renderer.sharedMaterials;
        if (sourceMaterials == null || sourceMaterials.Length == 0)
            throw new InvalidOperationException("Skinned mesh has no materials: " + renderer.name);
        var materials = new List<GtaSaRenderWareWriter.MaterialData>();
        var indices = new List<int>();
        var triangleMaterials = new List<int>();
        for (int submesh = 0; submesh < mesh.subMeshCount; submesh++)
        {
            Material sourceMaterial = sourceMaterials[Math.Min(submesh, sourceMaterials.Length - 1)];
            if (sourceMaterial != null && HasExcludedMeshName(sourceMaterial.name)) continue;
            Texture2D texture = sourceMaterial != null ? FindMainTexture(sourceMaterial) : null;
            string textureName = null;
            if (sourceMaterial != null)
            {
                Texture2D temporaryBake = null;
                try
                {
                    if (TryBakeGtaTexture(renderer, mesh, submesh, sourceMaterial, out temporaryBake))
                    {
                        textureName = GetTextureName(temporaryBake, textures, textureNames, false);
                    }
                    else if (texture != null)
                    {
                        textureName = GetTextureName(texture, textures, textureNames);
                    }
                }
                finally
                {
                    if (temporaryBake != null) DestroyTemp(temporaryBake);
                }
            }
            int materialIndex = materials.Count;
            materials.Add(new GtaSaRenderWareWriter.MaterialData
            {
                TextureName = textureName,
                Color = template.DefaultMaterial.Color,
                Ambient = template.DefaultMaterial.Ambient,
                Specular = template.DefaultMaterial.Specular,
                Diffuse = template.DefaultMaterial.Diffuse
            });
            int[] submeshIndices = mesh.GetTriangles(submesh);
            if (submeshIndices.Length % 3 != 0) throw new InvalidOperationException("Non-triangle topology: " + renderer.name);
            for (int triangle = 0; triangle < submeshIndices.Length; triangle += 3)
            {
                if (flipHorizontal)
                {
                    indices.Add(submeshIndices[triangle + 1]);
                    indices.Add(submeshIndices[triangle]);
                }
                else
                {
                    indices.Add(submeshIndices[triangle]);
                    indices.Add(submeshIndices[triangle + 1]);
                }
                indices.Add(submeshIndices[triangle + 2]);
            }
            for (int i = 0; i < submeshIndices.Length / 3; i++) triangleMaterials.Add(materialIndex);
        }
        if (indices.Count == 0) return null;
        return new GtaSaRenderWareWriter.GeometryData
        {
            Positions = convertedPositions,
            Normals = convertedNormals,
            Uv = gtaUv,
            TriangleIndices = indices.ToArray(),
            TriangleMaterials = triangleMaterials.ToArray(),
            Materials = materials.ToArray(),
            BoneIndices = gtaIndices,
            BoneWeights = gtaWeights,
            InverseBindMatrices = inverseBind
        };
    }

    private static bool TryBakeGtaTexture(SkinnedMeshRenderer renderer, Mesh mesh, int submesh,
        Material source, out Texture2D baked)
    {
        baked = null;
        string shaderName = source.shader != null ? source.shader.name : string.Empty;
        if (IsFaceShader(shaderName)) return false;
        if (shaderName == "Gallop/3D/Chara/ToonEye/T" || shaderName == "Uma/Eye" ||
            shaderName == "Nars/UmaMusume/Eyes")
        {
            baked = PMXEyeTextureExporter.Bake(renderer, mesh, submesh, source);
            SetBakedTextureName(baked, source);
            return true;
        }

        if (PMXMaterialBakeProfile.TryCreate(renderer, submesh, source,
                out _, out string status, out string reason))
        {
            baked = PMXMaterialTextureExporter.Bake(renderer, submesh, source, true);
            SetBakedTextureName(baked, source);
            return true;
        }

        if (status == "unsupported" && HasAssignedMaskTexture(source))
            throw new InvalidOperationException("Could not bake Uma base-map channels for material '" +
                source.name + "' (" + shaderName + "): " + reason);
        return false;
    }

    private static bool IsFaceShader(string shaderName)
    {
        return !string.IsNullOrEmpty(shaderName) &&
            shaderName.IndexOf("face", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static void SetBakedTextureName(Texture2D baked, Material source)
    {
        Texture2D diffuse = FindMainTexture(source);
        baked.name = diffuse != null && !string.IsNullOrEmpty(diffuse.name)
            ? diffuse.name
            : source.name;
    }

    private static bool HasAssignedMaskTexture(Material material)
    {
        foreach (string property in new[] { "_BaseTex", "_TripleMaskMap" })
            if (material.HasProperty(property) && material.GetTexture(property) != null)
                return true;
        return false;
    }

    private static GtaSaRenderWareWriter.GeometryData CombineGeometry(
        IList<GtaSaRenderWareWriter.GeometryData> parts)
    {
        long vertexCount = parts.Sum(part => (long)part.Positions.Length);
        if (vertexCount == 0 || vertexCount > ushort.MaxValue)
            throw new InvalidOperationException("The combined GTA SA skin must contain 1..65535 vertices.");
        int totalVertices = (int)vertexCount;
        int totalIndices = parts.Sum(part => part.TriangleIndices.Length);
        int totalTriangles = parts.Sum(part => part.TriangleMaterials.Length);
        int totalMaterials = parts.Sum(part => part.Materials.Length);
        if (totalMaterials > ushort.MaxValue)
            throw new InvalidOperationException("The combined GTA SA skin has too many material slots.");

        var positions = new Vector3[totalVertices];
        var normals = new Vector3[totalVertices];
        var uv = new Vector2[totalVertices];
        var boneIndices = new int[totalVertices * 4];
        var boneWeights = new float[totalVertices * 4];
        var triangleIndices = new int[totalIndices];
        var triangleMaterials = new int[totalTriangles];
        var materials = new List<GtaSaRenderWareWriter.MaterialData>(totalMaterials);
        Matrix4x4[] inverseBind = parts[0].InverseBindMatrices;
        int vertexOffset = 0, indexOffset = 0, triangleOffset = 0, materialOffset = 0;

        foreach (GtaSaRenderWareWriter.GeometryData part in parts)
        {
            if (!ReferenceEquals(part.InverseBindMatrices, inverseBind))
                throw new InvalidOperationException("Skinned meshes do not share the same GTA bind pose.");
            Array.Copy(part.Positions, 0, positions, vertexOffset, part.Positions.Length);
            Array.Copy(part.Normals, 0, normals, vertexOffset, part.Normals.Length);
            Array.Copy(part.Uv, 0, uv, vertexOffset, part.Uv.Length);
            Array.Copy(part.BoneIndices, 0, boneIndices, vertexOffset * 4, part.BoneIndices.Length);
            Array.Copy(part.BoneWeights, 0, boneWeights, vertexOffset * 4, part.BoneWeights.Length);
            for (int i = 0; i < part.TriangleIndices.Length; i++)
                triangleIndices[indexOffset + i] = part.TriangleIndices[i] + vertexOffset;
            for (int i = 0; i < part.TriangleMaterials.Length; i++)
                triangleMaterials[triangleOffset + i] = part.TriangleMaterials[i] + materialOffset;
            materials.AddRange(part.Materials);
            vertexOffset += part.Positions.Length;
            indexOffset += part.TriangleIndices.Length;
            triangleOffset += part.TriangleMaterials.Length;
            materialOffset += part.Materials.Length;
        }

        return new GtaSaRenderWareWriter.GeometryData
        {
            Positions = positions,
            Normals = normals,
            Uv = uv,
            TriangleIndices = triangleIndices,
            TriangleMaterials = triangleMaterials,
            Materials = materials.ToArray(),
            BoneIndices = boneIndices,
            BoneWeights = boneWeights,
            InverseBindMatrices = inverseBind
        };
    }

    private static void AddWeight(Dictionary<int, float> result, Transform[] bones,
        Dictionary<string, int> gtaBoneIndices, Dictionary<string, string> sourceToGta,
        int index, float weight)
    {
        if (weight <= 0) return;
        if (index < 0 || index >= bones.Length || bones[index] == null)
            throw new InvalidOperationException("Mesh has an invalid source bone index.");
        Transform current = bones[index];
        while (current != null)
        {
            if (sourceToGta.TryGetValue(current.name, out string target) &&
                gtaBoneIndices.TryGetValue(target, out int gtaIndex))
            {
                result[gtaIndex] = result.TryGetValue(gtaIndex, out float previous) ? previous + weight : weight;
                return;
            }
            current = current.parent;
        }
        throw new InvalidOperationException("No GTA target bone or mapped ancestor for source bone: " + bones[index].name);
    }

    private static string GetTextureName(Texture2D texture,
        List<GtaSaRenderWareWriter.TextureData> textures, Dictionary<int, string> names, bool cache = true)
    {
        if (texture.width > 2048 || texture.height > 2048)
            throw new InvalidOperationException("Texture exceeds GTA SA's 2048-pixel limit: " + texture.name);
        int id = texture.GetInstanceID();
        if (cache && names.TryGetValue(id, out string existing)) return existing;
        Color32[] pixels;
        Texture2D readable = texture;
        bool temporary = false;
        try
        {
            if (!texture.isReadable)
            {
                RenderTexture rt = RenderTexture.GetTemporary(texture.width, texture.height, 0,
                    RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                RenderTexture previous = RenderTexture.active;
                try
                {
                    Graphics.Blit(texture, rt);
                    RenderTexture.active = rt;
                    readable = new Texture2D(texture.width, texture.height, TextureFormat.RGBA32, false);
                    temporary = true;
                    readable.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0);
                    readable.Apply();
                }
                finally { RenderTexture.active = previous; RenderTexture.ReleaseTemporary(rt); }
            }
            pixels = readable.GetPixels32();
            string contentHash = GetTextureContentHash(readable.width, readable.height, pixels);
            GtaSaRenderWareWriter.TextureData duplicate =
                textures.FirstOrDefault(item => item.ContentHash == contentHash);
            if (duplicate != null)
            {
                if (cache) names[id] = duplicate.Name;
                return duplicate.Name;
            }

            string baseName = SanitizeTextureName(texture.name);
            string name = baseName;
            int suffix = 1;
            while (textures.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                string tail = "_" + suffix++;
                name = baseName.Substring(0, Math.Min(baseName.Length, 31 - tail.Length)) + tail;
            }
            textures.Add(new GtaSaRenderWareWriter.TextureData
            {
                Name = name,
                Width = readable.width,
                Height = readable.height,
                Pixels = pixels,
                ContentHash = contentHash
            });
            if (cache) names[id] = name;
            return name;
        }
        finally { if (temporary) DestroyTemp(readable); }
    }

    private static string GetTextureContentHash(int width, int height, Color32[] pixels)
    {
        byte[] content = new byte[8 + pixels.Length * 4];
        Buffer.BlockCopy(BitConverter.GetBytes(width), 0, content, 0, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(height), 0, content, 4, 4);
        for (int i = 0; i < pixels.Length; i++)
        {
            int offset = 8 + i * 4;
            content[offset] = pixels[i].r;
            content[offset + 1] = pixels[i].g;
            content[offset + 2] = pixels[i].b;
            content[offset + 3] = pixels[i].a;
        }
        using (SHA256 hash = SHA256.Create())
            return BitConverter.ToString(hash.ComputeHash(content)).Replace("-", string.Empty);
    }

    private static Texture2D FindMainTexture(Material material)
    {
        foreach (string property in new[] { "_MainTex", "_BaseMap", "_DiffuseTex" })
            if (material.HasProperty(property) && material.GetTexture(property) is Texture2D texture)
                return texture;
        return null;
    }

    private static string SanitizeTextureName(string value)
    {
        var chars = (value ?? "uma").Where(c => c >= 32 && c <= 126 && c != '/' && c != '\\').ToArray();
        string result = new string(chars).Trim();
        if (result.Length == 0) result = "uma";
        return result.Substring(0, Math.Min(result.Length, 31));
    }

    private static void DestroyTemp(UnityEngine.Object value)
    {
        if (Application.isPlaying) UnityEngine.Object.Destroy(value);
        else UnityEngine.Object.DestroyImmediate(value);
    }

    private static Transform FindChild(Transform root, string name)
    {
        foreach (Transform transform in root.GetComponentsInChildren<Transform>(true))
            if (transform.name == name) return transform;
        return null;
    }

    private static Vector3 UnityToGta(Vector3 p, bool flipHorizontal = false)
        => new Vector3(flipHorizontal ? -p.x : p.x, -p.z, p.y);

    private static Quaternion NormalizeRotation(Quaternion rotation, string context)
    {
        float magnitudeSquared = rotation.x * rotation.x + rotation.y * rotation.y +
            rotation.z * rotation.z + rotation.w * rotation.w;
        if (float.IsNaN(magnitudeSquared) || float.IsInfinity(magnitudeSquared) ||
            magnitudeSquared < 0.00000001f)
            throw new InvalidDataException("Invalid GTA frame rotation: " + context);
        float inverseMagnitude = 1f / Mathf.Sqrt(magnitudeSquared);
        return new Quaternion(rotation.x * inverseMagnitude, rotation.y * inverseMagnitude,
            rotation.z * inverseMagnitude, rotation.w * inverseMagnitude);
    }

    private static bool IsValidNormal(Vector3 normal)
    {
        return !float.IsNaN(normal.x) && !float.IsInfinity(normal.x) &&
            !float.IsNaN(normal.y) && !float.IsInfinity(normal.y) &&
            !float.IsNaN(normal.z) && !float.IsInfinity(normal.z) &&
            normal.sqrMagnitude > 0.000001f;
    }

    private static Dictionary<string, ReferenceBoneOrientation> BuildReferenceBoneOrientations()
    {
        return new Dictionary<string, ReferenceBoneOrientation>(StringComparer.Ordinal)
        {
            ["Root"] = ReferenceOrientation(0.049999997f, 0.000000018477637f, 0f, 0f),
            [" Pelvis"] = ReferenceOrientation(0.000000016292068f, -0.049999997f, 0f, -90f),
            [" Spine"] = ReferenceOrientation(0.000000016292068f, -0.049999997f, 0f, -90f),
            [" Spine1"] = ReferenceOrientation(0.00000001629207f, -0.050000004f, 0f, -90f),
            [" Neck"] = ReferenceOrientation(0.000000016018538f, -0.048907381f, -0.010395646f, 90f),
            [" Head"] = ReferenceOrientation(0.000000016292068f, -0.050000001f, 0f, -90f),
            ["Bip01 L Clavicle"] = ReferenceOrientation(0f, 0.050000004f, 0f, 0f),
            [" L UpperArm"] = ReferenceOrientation(0f, 0.049999997f, 0f, 0f),
            [" L ForeArm"] = ReferenceOrientation(0f, 0.050000012f, 0f, 0f),
            [" L Hand"] = ReferenceOrientation(0f, 0f, -0.049999952f, 0f),
            [" L Finger"] = ReferenceOrientation(0f, -0.00000000372529f, -0.049999952f, 0f),
            ["L Finger01"] = ReferenceOrientation(0f, -0.00000000372529f, -0.049999952f, 0f),
            ["Bip01 R Clavicle"] = ReferenceOrientation(-0.000000018626451f, 0.050000001f, 0f, 180f),
            [" R UpperArm"] = ReferenceOrientation(-0.000000014901161f, 0.049999997f, 0f, 180f),
            [" R ForeArm"] = ReferenceOrientation(0f, 0.050000012f, 0f, 180f),
            [" R Hand"] = ReferenceOrientation(0f, 0f, -0.049999952f, 180f),
            [" R Finger"] = ReferenceOrientation(0f, 0.00000000372529f, -0.050000072f, 180f),
            ["R Finger01"] = ReferenceOrientation(0f, 0.00000000372529f, -0.049999952f, 180f),
            [" L Thigh"] = ReferenceOrientation(0.000000014901161f, -0.050000008f, 0f, 90f),
            [" L Calf"] = ReferenceOrientation(0.000000014901161f, -0.050000012f, 0f, 90f),
            [" L Foot"] = ReferenceOrientation(0.000000014901161f, -0.050000004f, 0f, 90f),
            [" L Toe0"] = ReferenceOrientation(0f, 0f, 0.050000008f, -90f),
            [" R Thigh"] = ReferenceOrientation(0.000000014901161f, -0.050000001f, 0f, 90f),
            [" R Calf"] = ReferenceOrientation(0.000000014901161f, -0.050000016f, 0f, 90f),
            [" R Foot"] = ReferenceOrientation(0.000000014901161f, -0.050000001f, 0f, 90f),
            [" R Toe0"] = ReferenceOrientation(0f, 0f, 0.050000008f, -90f)
        };
    }

    private static ReferenceBoneOrientation ReferenceOrientation(
        float tailX, float tailY, float tailZ, float rollDegrees)
    {
        Vector3 headToTail = new Vector3(tailX, tailY, tailZ);
        if (headToTail.sqrMagnitude < 0.000001f)
            throw new InvalidDataException("Reference bone has a zero-length head-to-tail direction.");
        Quaternion align = AlignBoneAxis(headToTail, "Blender head-tail-roll reference");
        Quaternion roll = Quaternion.AngleAxis(rollDegrees, Vector3.up);
        return new ReferenceBoneOrientation
        {
            Rotation = NormalizeRotation(align * roll, "Blender head-tail-roll reference")
        };
    }

    private static Quaternion AlignBoneAxis(Vector3 direction, string context)
    {
        if (direction.sqrMagnitude < 0.000001f)
            throw new InvalidDataException("Bone has a zero-length direction: " + context);
        direction.Normalize();
        Vector3 cross = Vector3.Cross(Vector3.up, direction);
        float dot = Mathf.Clamp(Vector3.Dot(Vector3.up, direction), -1f, 1f);
        Quaternion align = new Quaternion(cross.x, cross.y, cross.z, 1f + dot);
        float alignMagnitudeSquared = align.x * align.x + align.y * align.y +
            align.z * align.z + align.w * align.w;
        if (alignMagnitudeSquared < 0.00000000000000000001f)
            align = new Quaternion(0f, 0f, -1f, 0f);
        else
        {
            float inverseMagnitude = 1f / Mathf.Sqrt(alignMagnitudeSquared);
            align = new Quaternion(align.x * inverseMagnitude, align.y * inverseMagnitude,
                align.z * inverseMagnitude, align.w * inverseMagnitude);
        }
        return align;
    }

    private static Dictionary<string, float> BuildReferenceBoneRolls()
    {
        return new Dictionary<string, float>(StringComparer.Ordinal)
        {
            ["Root"] = 0f,
            [" Pelvis"] = -90f, [" Spine"] = -90f, [" Spine1"] = -90f,
            [" Neck"] = 90f, [" Head"] = -90f, ["Jaw"] = 90f,
            ["L Brow"] = 83.1f, ["R Brow"] = 97f,
            ["Bip01 L Clavicle"] = 0f, [" L UpperArm"] = 0f,
            [" L ForeArm"] = 0f, [" L Hand"] = 0f, [" L Finger"] = 0f,
            ["L Finger01"] = 0f,
            ["Bip01 R Clavicle"] = 180f, [" R UpperArm"] = 180f,
            [" R ForeArm"] = 180f, [" R Hand"] = 180f, [" R Finger"] = 180f,
            ["R Finger01"] = 180f,
            ["L breast"] = 70.5f, ["R breast"] = 98.7f, ["Belly"] = 90f,
            [" L Thigh"] = 90f, [" L Calf"] = 90f, [" L Foot"] = 90f,
            [" L Toe0"] = -90f, [" R Thigh"] = 90f, [" R Calf"] = 90f,
            [" R Foot"] = 90f, [" R Toe0"] = -90f
        };
    }

    private static Dictionary<string, string> BuildSourceMapping()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Position"] = "Root",
            ["Hip"] = " Pelvis",
            ["Thigh_L"] = " L Thigh", ["Knee_L"] = " L Calf", ["Ankle_L"] = " L Foot",
            ["Ankle_offset_L"] = " L Foot", ["Toe_L"] = " L Toe0", ["Toe_offset_L"] = " L Toe0",
            ["Thigh_R"] = " R Thigh", ["Knee_R"] = " R Calf", ["Ankle_R"] = " R Foot",
            ["Ankle_offset_R"] = " R Foot", ["Toe_R"] = " R Toe0", ["Toe_offset_R"] = " R Toe0",
            ["Waist"] = " Spine", ["Spine"] = " Spine1", ["Chest"] = " Spine1",
            ["Neck"] = " Neck", ["Head"] = " Head",
            ["Shoulder_L"] = "Bip01 L Clavicle", ["Arm_L"] = " L UpperArm",
            ["ShoulderRoll_L"] = " L UpperArm", ["Elbow_L"] = " L ForeArm",
            ["ArmRoll_L"] = " L ForeArm", ["Wrist_L"] = " L Hand", ["Hand_Attach_L"] = " L Hand",
            ["Shoulder_R"] = "Bip01 R Clavicle", ["Arm_R"] = " R UpperArm",
            ["ShoulderRoll_R"] = " R UpperArm", ["Elbow_R"] = " R ForeArm",
            ["ArmRoll_R"] = " R ForeArm", ["Wrist_R"] = " R Hand", ["Hand_Attach_R"] = " R Hand"
        };
        foreach (string side in new[] { "L", "R" })
        {
            for (int i = 1; i <= 3; i++)
            {
                result["Thumb_0" + i + "_" + side] = " " + side + " Hand";
                foreach (string digit in new[] { "Index", "Middle", "Pinky", "Ring" })
                    result[digit + "_0" + i + "_" + side] = i == 1 ? " " + side + " Finger" : side + " Finger01";
            }
        }
        return result;
    }
}
