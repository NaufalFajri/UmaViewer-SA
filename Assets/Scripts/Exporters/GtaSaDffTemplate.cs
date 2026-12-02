using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

internal sealed class GtaSaDffTemplate
{
    internal sealed class Frame
    {
        internal string Name;
        internal int ParentIndex;
        internal Vector3 Position;
        internal Quaternion Rotation;
        internal int BoneId = -1;
        internal int BoneType;
    }

    internal sealed class Material
    {
        internal Color32 Color = new Color32(255, 255, 255, 255);
        internal float Ambient = 1f;
        internal float Specular;
        internal float Diffuse = 1f;
    }

    internal readonly List<Frame> Frames = new List<Frame>();
    internal Material DefaultMaterial = new Material();

    private sealed class Chunk
    {
        internal uint Type;
        internal int DataOffset;
        internal int Size;
        internal List<Chunk> Children = new List<Chunk>();
    }

    internal static GtaSaDffTemplate Read(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            throw new FileNotFoundException("The GTA SA metadata DFF was not found.", path);
        byte[] bytes = File.ReadAllBytes(path);
        List<Chunk> chunks = ReadChunks(bytes, 0, bytes.Length);
        Chunk frameList = Find(chunks, 14);
        if (frameList == null) throw new InvalidDataException("The GTA SA metadata DFF has no Frame List.");
        Chunk structure = Find(frameList.Children, 1);
        if (structure == null || structure.Size < 4)
            throw new InvalidDataException("The GTA SA metadata DFF Frame List is invalid.");

        int frameCount = BitConverter.ToInt32(bytes, structure.DataOffset);
        const int frameSize = 56;
        if (frameCount <= 0 || 4L + (long)frameCount * frameSize > structure.Size)
            throw new InvalidDataException("GTA SA metadata DFF frame records are truncated.");

        var result = new GtaSaDffTemplate();
        for (int i = 0; i < frameCount; i++)
        {
            int offset = structure.DataOffset + 4 + i * frameSize;
            Vector3 right = ReadVector(bytes, offset);
            Vector3 up = ReadVector(bytes, offset + 12);
            Vector3 at = ReadVector(bytes, offset + 24);
            Vector3 pos = ReadVector(bytes, offset + 36);
            Matrix4x4 matrix = Matrix4x4.identity;
            matrix.SetColumn(0, new Vector4(right.x, right.y, right.z, 0));
            matrix.SetColumn(1, new Vector4(up.x, up.y, up.z, 0));
            matrix.SetColumn(2, new Vector4(at.x, at.y, at.z, 0));
            result.Frames.Add(new Frame
            {
                Name = "Frame_" + i,
                ParentIndex = BitConverter.ToInt32(bytes, offset + 48),
                Position = pos,
                Rotation = QuaternionFromMatrix(matrix)
            });
        }

        int nextFrame = 0;
        var boneTypesById = new Dictionary<int, int>();
        foreach (Chunk frameExtension in frameList.Children)
        {
            if (frameExtension.Type != 3 || nextFrame >= frameCount) continue;
            Frame frame = result.Frames[nextFrame++];
            foreach (Chunk plugin in frameExtension.Children)
            {
                if (plugin.Type == 39056126)
                    frame.Name = ReadCString(bytes, plugin.DataOffset, plugin.Size);
                else if (plugin.Type == 286)
                {
                    if (plugin.Size < 12) continue;
                    frame.BoneId = BitConverter.ToInt32(bytes, plugin.DataOffset + 4);
                    int count = BitConverter.ToInt32(bytes, plugin.DataOffset + 8);
                    if (count < 0 || (count > 0 && 20L + (long)count * 12 > plugin.Size))
                        throw new InvalidDataException("GTA SA metadata DFF HAnim data is truncated.");
                    if (count > 0)
                    {
                        for (int j = 0; j < count; j++)
                        {
                            int boneOffset = 20 + j * 12;
                            int boneId = BitConverter.ToInt32(bytes, plugin.DataOffset + boneOffset);
                            int type = BitConverter.ToInt32(bytes, plugin.DataOffset + boneOffset + 8);
                            if (boneTypesById.ContainsKey(boneId))
                                throw new InvalidDataException("GTA SA metadata DFF has duplicate HAnim bone IDs.");
                            boneTypesById[boneId] = type & 3;
                        }
                    }
                }
            }
        }
        if (nextFrame != frameCount)
            throw new InvalidDataException("GTA SA metadata DFF frame extensions are incomplete.");
        foreach (Frame frame in result.Frames)
            if (boneTypesById.TryGetValue(frame.BoneId, out int boneType))
                frame.BoneType = boneType;
        int boneFrameCount = result.Frames.Count(frame => frame.BoneId >= 0);
        if (boneTypesById.Count != boneFrameCount)
            throw new InvalidDataException("GTA SA metadata DFF HAnim nodes do not match its bone frames.");

        Chunk materialList = Find(chunks, 26);
        Chunk material = materialList != null ? Find(materialList.Children, 7) : null;
        Chunk materialStruct = material != null ? Find(material.Children, 1) : null;
        if (materialStruct != null && materialStruct.Size >= 28)
        {
            result.DefaultMaterial.Color = new Color32(bytes[materialStruct.DataOffset + 4],
                bytes[materialStruct.DataOffset + 5], bytes[materialStruct.DataOffset + 6],
                bytes[materialStruct.DataOffset + 7]);
            result.DefaultMaterial.Ambient = BitConverter.ToSingle(bytes, materialStruct.DataOffset + 16);
            result.DefaultMaterial.Specular = BitConverter.ToSingle(bytes, materialStruct.DataOffset + 20);
            result.DefaultMaterial.Diffuse = BitConverter.ToSingle(bytes, materialStruct.DataOffset + 24);
        }

        if (result.Frames.TrueForAll(frame => frame.BoneId < 0))
            throw new InvalidDataException("The GTA SA metadata DFF has no HAnim bone metadata.");
        return result;
    }

    private static List<Chunk> ReadChunks(byte[] data, int start, int end)
    {
        var chunks = new List<Chunk>();
        int offset = start;
        while (offset + 12 <= end)
        {
            uint type = BitConverter.ToUInt32(data, offset);
            uint size = BitConverter.ToUInt32(data, offset + 4);
            if (size > end - offset - 12) throw new InvalidDataException("DFF chunk exceeds its parent.");
            int content = offset + 12;
            int contentEnd = content + (int)size;
            var chunk = new Chunk { Type = type, DataOffset = content, Size = (int)size };
            chunks.Add(chunk);
            if (type == 3 || type == 6 || type == 14 || type == 26 || type == 15 ||
                type == 7 || type == 8 || type == 20 || type == 16)
                chunk.Children = ReadChunks(data, content, contentEnd);
            offset = contentEnd;
        }
        return chunks;
    }

    private static Chunk Find(List<Chunk> chunks, uint type)
    {
        foreach (Chunk chunk in chunks)
        {
            if (chunk.Type == type) return chunk;
            Chunk found = Find(chunk.Children, type);
            if (found != null) return found;
        }
        return null;
    }

    private static Vector3 ReadVector(byte[] data, int offset)
        => new Vector3(BitConverter.ToSingle(data, offset), BitConverter.ToSingle(data, offset + 4),
            BitConverter.ToSingle(data, offset + 8));

    private static string ReadCString(byte[] data, int offset, int size)
    {
        int length = Array.IndexOf(data, (byte)0, offset, size);
        if (length < 0) length = size;
        else length -= offset;
        return Encoding.ASCII.GetString(data, offset, length);
    }

    private static Quaternion QuaternionFromMatrix(Matrix4x4 matrix)
    {
        Vector3 forward = matrix.GetColumn(2);
        Vector3 upwards = matrix.GetColumn(1);
        if (forward.sqrMagnitude < 0.000001f || upwards.sqrMagnitude < 0.000001f)
            return Quaternion.identity;
        return Quaternion.LookRotation(forward, upwards);
    }
}
