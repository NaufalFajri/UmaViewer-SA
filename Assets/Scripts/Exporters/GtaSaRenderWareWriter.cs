using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

internal static class GtaSaRenderWareWriter
{
    private const uint Struct = 1, String = 2, Extension = 3, Texture = 6, Material = 7;
    private const uint MaterialList = 8, FrameList = 14, Geometry = 15, Clump = 16;
    private const uint Atomic = 20, TextureDictionary = 22, GeometryList = 26;
    private const uint SkinPlugin = 278, HAnimPlugin = 286, RightToRenderPlugin = 31, FrameNamePlugin = 39056126;
    private const uint RwVersion = 0x1803FFFF;
    private const int MaxTextureDimension = 2048;

    internal sealed class Frame
    {
        internal string Name;
        internal int ParentIndex;
        internal Vector3 Position;
        internal Quaternion Rotation;
        internal int BoneId = -1;
        internal int BoneType;
    }

    internal sealed class MaterialData
    {
        internal string TextureName;
        internal string MaskName = string.Empty;
        internal Color32 Color = new Color32(255, 255, 255, 255);
        internal float Ambient = 1f, Specular, Diffuse = 1f;
    }

    internal sealed class TextureData
    {
        internal string Name;
        internal int Width, Height;
        internal Color32[] Pixels;
        internal string ContentHash;
    }

    internal sealed class GeometryData
    {
        internal Vector3[] Positions, Normals;
        internal Vector2[] Uv;
        internal int[] TriangleIndices, TriangleMaterials;
        internal MaterialData[] Materials;
        internal int[] BoneIndices;
        internal float[] BoneWeights;
        internal Matrix4x4[] InverseBindMatrices;
    }

    internal static void Write(string dffPath, string txdPath, IList<Frame> frames,
        IList<GeometryData> geometries, IList<TextureData> textures, int atomicFrameIndex)
    {
        Validate(frames, geometries, textures, atomicFrameIndex);
        byte[] file = Chunk(Clump, Join(
            Chunk(Struct, UInts((uint)geometries.Count, 0, 0)),
            WriteFrames(frames),
            WriteGeometryList(geometries, frames.Count(frame => frame.BoneId >= 0)),
            WriteAtomics(geometries.Count, atomicFrameIndex),
            Chunk(Extension, Array.Empty<byte>())));
        byte[] dictionary = WriteTextureDictionary(textures);
        WritePairAtomically(dffPath, file, txdPath, dictionary);
    }

    private static void Validate(IList<Frame> frames, IList<GeometryData> geometries,
        IList<TextureData> textures, int atomicFrameIndex)
    {
        if (frames == null || frames.Count == 0) throw new InvalidOperationException("GTA template contains no frames.");
        if (geometries == null || geometries.Count == 0) throw new InvalidOperationException("No skinned geometry was captured.");
        if (textures == null) throw new InvalidOperationException("Texture collection is null.");
        if (atomicFrameIndex < 0 || atomicFrameIndex >= frames.Count) throw new InvalidOperationException("Invalid atomic frame.");
        if (textures.Count > ushort.MaxValue) throw new InvalidOperationException("TXD contains too many textures.");
        var boneIds = new HashSet<int>();
        foreach (Frame frame in frames)
        {
            if (frame.ParentIndex < -1 || frame.ParentIndex >= frames.Count)
                throw new InvalidOperationException("Invalid frame parent: " + frame.Name);
            if (frame.BoneId >= 0 && !boneIds.Add(frame.BoneId))
                throw new InvalidOperationException("Duplicate HAnim bone ID: " + frame.BoneId);
        }
        var textureNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (TextureData texture in textures)
        {
            if (string.IsNullOrEmpty(texture.Name) || texture.Name.Length > 31 ||
                texture.Name.Any(c => c > 127 || c == '/' || c == '\\'))
                throw new InvalidOperationException("TXD names must be unique ASCII names of at most 31 characters.");
            if (!textureNames.Add(texture.Name)) throw new InvalidOperationException("Duplicate TXD texture name: " + texture.Name);
            if (texture.Width <= 0 || texture.Height <= 0 || texture.Width > MaxTextureDimension ||
                texture.Height > MaxTextureDimension || texture.Pixels == null ||
                texture.Pixels.Length != texture.Width * texture.Height)
                throw new InvalidOperationException("Invalid TXD texture data: " + texture.Name);
        }
        int boneCount = frames.Count(frame => frame.BoneId >= 0);
        if (boneCount == 0 || boneCount > byte.MaxValue)
            throw new InvalidOperationException("DFF skin requires 1..255 GTA bones.");
        foreach (GeometryData geometry in geometries)
        {
            int vertexCount = geometry.Positions != null ? geometry.Positions.Length : 0;
            if (vertexCount == 0 || vertexCount > ushort.MaxValue) throw new InvalidOperationException("DFF geometry must have 1..65535 vertices.");
            if (geometry.Normals == null || geometry.Normals.Length != vertexCount ||
                geometry.Uv == null || geometry.Uv.Length != vertexCount)
                throw new InvalidOperationException("Vertex attributes have inconsistent lengths.");
            if (geometry.TriangleIndices == null || geometry.TriangleIndices.Length == 0 ||
                geometry.TriangleIndices.Length % 3 != 0 ||
                geometry.TriangleMaterials == null ||
                geometry.TriangleMaterials.Length != geometry.TriangleIndices.Length / 3)
                throw new InvalidOperationException("Invalid DFF triangle data.");
            if (geometry.Materials == null || geometry.Materials.Length == 0)
                throw new InvalidOperationException("DFF geometry needs at least one material.");
            if (geometry.Materials.Length > ushort.MaxValue)
                throw new InvalidOperationException("DFF geometry has too many materials.");
            if (geometry.BoneIndices == null || geometry.BoneWeights == null ||
                geometry.BoneIndices.Length != vertexCount * 4 || geometry.BoneWeights.Length != vertexCount * 4 ||
                geometry.InverseBindMatrices == null || geometry.InverseBindMatrices.Length != boneCount)
                throw new InvalidOperationException("Invalid GTA skin weights or bind matrices.");
            foreach (int index in geometry.TriangleIndices)
                if (index < 0 || index >= vertexCount) throw new InvalidOperationException("Triangle index is out of range.");
            foreach (int material in geometry.TriangleMaterials)
                if (material < 0 || material >= geometry.Materials.Length) throw new InvalidOperationException("Triangle material index is out of range.");
        }
    }

    private static void WritePairAtomically(string dffPath, byte[] dff, string txdPath, byte[] txd)
    {
        string dffDirectory = Path.GetDirectoryName(dffPath);
        string txdDirectory = Path.GetDirectoryName(txdPath);
        if (!string.IsNullOrEmpty(dffDirectory)) Directory.CreateDirectory(dffDirectory);
        if (!string.IsNullOrEmpty(txdDirectory)) Directory.CreateDirectory(txdDirectory);
        string suffix = ".tmp-" + Guid.NewGuid().ToString("N");
        string dffTemp = dffPath + suffix, txdTemp = txdPath + suffix;
        string dffBackup = dffPath + suffix + ".bak", txdBackup = txdPath + suffix + ".bak";
        bool hadDff = File.Exists(dffPath), hadTxd = File.Exists(txdPath);
        bool backedUpDff = false, backedUpTxd = false, installedDff = false, installedTxd = false;
        bool committed = false;
        try
        {
            File.WriteAllBytes(dffTemp, dff);
            File.WriteAllBytes(txdTemp, txd);
            if (hadDff) { File.Move(dffPath, dffBackup); backedUpDff = true; }
            if (hadTxd) { File.Move(txdPath, txdBackup); backedUpTxd = true; }
            File.Move(dffTemp, dffPath); installedDff = true;
            File.Move(txdTemp, txdPath); installedTxd = true;
            committed = true;
            if (backedUpDff) File.Delete(dffBackup);
            if (backedUpTxd) File.Delete(txdBackup);
        }
        catch (Exception exception)
        {
            if (committed)
                throw new IOException("DFF/TXD files were written, but temporary backup cleanup failed.", exception);
            try
            {
                if (installedDff && File.Exists(dffPath)) File.Delete(dffPath);
                if (installedTxd && File.Exists(txdPath)) File.Delete(txdPath);
                if (backedUpDff && File.Exists(dffBackup)) File.Move(dffBackup, dffPath);
                if (backedUpTxd && File.Exists(txdBackup)) File.Move(txdBackup, txdPath);
            }
            catch (Exception rollbackException)
            {
                throw new IOException("DFF/TXD export failed and the previous output pair could not be fully restored.",
                    new AggregateException(exception, rollbackException));
            }
            throw;
        }
        finally
        {
            if (File.Exists(dffTemp)) File.Delete(dffTemp);
            if (File.Exists(txdTemp)) File.Delete(txdTemp);
        }
    }

    private static byte[] WriteFrames(IList<Frame> frames)
    {
        byte[] records;
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write((uint)frames.Count);
            foreach (Frame frame in frames)
            {
                Matrix4x4 m = Matrix4x4.Rotate(frame.Rotation);
                WriteVector(writer, m.GetColumn(0));
                WriteVector(writer, m.GetColumn(1));
                WriteVector(writer, m.GetColumn(2));
                WriteVector(writer, frame.Position);
                writer.Write(frame.ParentIndex);
                writer.Write(0u);
            }
            records = Chunk(Struct, stream.ToArray());
        }
        var plugins = new List<byte[]>();
        IList<int> boneFrameIndices = frames.Select((f, i) => new { f, i })
            .Where(item => item.f.BoneId >= 0).Select(item => item.i).ToList();
        IList<Frame> bones = boneFrameIndices.Select(index => frames[index]).ToList();
        for (int i = 0; i < frames.Count; i++)
        {
            Frame frame = frames[i];
            var extension = new List<byte[]>();
            if (frame.BoneId >= 0)
                extension.Add(Chunk(HAnimPlugin, WriteHAnim(frame, boneFrameIndices.IndexOf(i), bones)));
            if (!string.IsNullOrEmpty(frame.Name))
                extension.Add(Chunk(FrameNamePlugin, Encoding.ASCII.GetBytes(frame.Name + "\0")));
            plugins.Add(Chunk(Extension, Join(extension.ToArray())));
        }
        return Chunk(FrameList, Join(records, Join(plugins.ToArray())));
    }

    private static byte[] WriteHAnim(Frame frame, int boneIndex, IList<Frame> bones)
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(0x100);
            writer.Write(frame.BoneId);
            writer.Write(boneIndex == 0 ? bones.Count : 0);
            if (boneIndex == 0)
            {
                writer.Write(0u);
                writer.Write(36u);
                int index = 0;
                for (int i = 0; i < bones.Count; i++)
                {
                    writer.Write(bones[i].BoneId);
                    writer.Write(index++);
                    writer.Write(bones[i].BoneType & 3);
                }
            }
            return stream.ToArray();
        }
    }

    private static byte[] WriteGeometryList(IList<GeometryData> geometries, int boneCount)
    {
        return Chunk(GeometryList, Join(
            Chunk(Struct, UInts((uint)geometries.Count)),
            Join(geometries.Select(g => WriteGeometry(g, boneCount)).ToArray())));
    }

    private static byte[] WriteGeometry(GeometryData geometry, int boneCount)
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            uint flags = 0x02 | 0x04 | 0x10 | 0x20;
            writer.Write(flags);
            writer.Write((uint)(geometry.TriangleIndices.Length / 3));
            writer.Write((uint)geometry.Positions.Length);
            writer.Write(1u);
            foreach (Vector2 uv in geometry.Uv) { writer.Write(uv.x); writer.Write(uv.y); }
            for (int i = 0; i < geometry.TriangleMaterials.Length; i++)
            {
                int p = i * 3;
                writer.Write((ushort)geometry.TriangleIndices[p + 1]);
                writer.Write((ushort)geometry.TriangleIndices[p]);
                writer.Write((ushort)geometry.TriangleMaterials[i]);
                writer.Write((ushort)geometry.TriangleIndices[p + 2]);
            }
            Vector3 min = geometry.Positions.Aggregate(Vector3.Min);
            Vector3 max = geometry.Positions.Aggregate(Vector3.Max);
            Vector3 center = (min + max) * 0.5f;
            WriteVector(writer, center);
            writer.Write(geometry.Positions.Max(p => Vector3.Distance(center, p)));
            writer.Write(1u); writer.Write(1u);
            foreach (Vector3 p in geometry.Positions) WriteVector(writer, p);
            foreach (Vector3 n in geometry.Normals) WriteVector(writer, n.normalized);
            byte[] skin = Chunk(SkinPlugin, WriteSkin(geometry, boneCount));
            return Chunk(Geometry, Join(
                Chunk(Struct, stream.ToArray()),
                WriteMaterialList(geometry.Materials),
                Chunk(Extension, skin)));
        }
    }

    private static byte[] WriteSkin(GeometryData geometry, int boneCount)
    {
        var used = new SortedSet<byte>();
        int maxWeights = 0;
        for (int i = 0; i < geometry.Positions.Length; i++)
        {
            int active = 0;
            for (int j = 0; j < 4; j++)
            {
                int slot = i * 4 + j;
                if (geometry.BoneWeights[slot] <= 0) continue;
                int index = geometry.BoneIndices[slot];
                if (index < 0 || index >= boneCount) throw new InvalidOperationException("Invalid GTA bone index in weight.");
                used.Add((byte)index); active++;
            }
            maxWeights = Math.Max(maxWeights, active);
        }
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write((byte)boneCount); writer.Write((byte)used.Count);
            writer.Write((byte)maxWeights); writer.Write((byte)0);
            foreach (byte bone in used) writer.Write(bone);
            foreach (int index in geometry.BoneIndices) writer.Write((byte)index);
            foreach (float weight in geometry.BoneWeights) writer.Write(weight);
            // DragonFF transposes the serialized matrix when reconstructing each bind pose.
            foreach (Matrix4x4 matrix in geometry.InverseBindMatrices)
                for (int r = 0; r < 4; r++)
                    for (int c = 0; c < 4; c++) writer.Write(matrix[c, r]);
            writer.Write(new byte[12]);
            return stream.ToArray();
        }
    }

    private static byte[] WriteMaterialList(IList<MaterialData> materials)
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write((uint)materials.Count);
            for (int i = 0; i < materials.Count; i++) writer.Write(-1);
            var chunks = new List<byte[]> { Chunk(Struct, stream.ToArray()) };
            foreach (MaterialData material in materials) chunks.Add(WriteMaterial(material));
            return Chunk(MaterialList, Join(chunks.ToArray()));
        }
    }

    private static byte[] WriteMaterial(MaterialData m)
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(0u);
            writer.Write(m.Color.r); writer.Write(m.Color.g); writer.Write(m.Color.b); writer.Write(m.Color.a);
            writer.Write(1u); writer.Write(string.IsNullOrEmpty(m.TextureName) ? 0u : 1u);
            writer.Write(m.Ambient); writer.Write(m.Specular); writer.Write(m.Diffuse);
            byte[] texture = string.IsNullOrEmpty(m.TextureName) ? Array.Empty<byte>() :
                Chunk(Texture, Join(Chunk(Struct, new byte[4]),
                    Chunk(String, Encoding.ASCII.GetBytes(m.TextureName + "\0")),
                    Chunk(String, Encoding.ASCII.GetBytes((m.MaskName ?? "") + "\0")),
                    Chunk(Extension, Array.Empty<byte>())));
            return Chunk(Material, Join(Chunk(Struct, stream.ToArray()), texture, Chunk(Extension, Array.Empty<byte>())));
        }
    }

    private static byte[] WriteAtomics(int count, int frameIndex)
    {
        var chunks = new List<byte[]>();
        for (int i = 0; i < count; i++)
            chunks.Add(Chunk(Atomic, Join(
                Chunk(Struct, UInts((uint)frameIndex, (uint)i, 4, 0)),
                Chunk(Extension, Chunk(RightToRenderPlugin, UInts(0x0116, 1))))));
        return Join(chunks.ToArray());
    }

    private static byte[] WriteTextureDictionary(IList<TextureData> textures)
    {
        var chunks = new List<byte[]>();
        chunks.Add(Chunk(Struct, UShorts((ushort)textures.Count, 2)));
        foreach (TextureData texture in textures) chunks.Add(WriteNativeTexture(texture));
        chunks.Add(Chunk(Extension, Array.Empty<byte>()));
        return Chunk(TextureDictionary, Join(chunks.ToArray()));
    }

    private static byte[] WriteNativeTexture(TextureData texture)
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(9u); writer.Write((byte)0x06); writer.Write((byte)0x11); writer.Write((ushort)0);
            WriteFixedString(writer, texture.Name, 32); WriteFixedString(writer, "", 32);
            writer.Write(0x500u); writer.Write(21u);
            writer.Write((ushort)texture.Width); writer.Write((ushort)texture.Height);
            writer.Write((byte)32); writer.Write((byte)1); writer.Write((byte)4);
            writer.Write((byte)1);
            writer.Write((uint)(texture.Pixels.Length * 4));
            for (int y = texture.Height - 1; y >= 0; y--)
            for (int x = 0; x < texture.Width; x++)
            {
                Color32 color = texture.Pixels[y * texture.Width + x];
                writer.Write(color.b); writer.Write(color.g); writer.Write(color.r); writer.Write(color.a);
            }
            return Chunk(21, Join(Chunk(Struct, stream.ToArray()), Chunk(Extension, Array.Empty<byte>())));
        }
    }

    private static byte[] Chunk(uint type, byte[] data)
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(type); writer.Write((uint)data.Length); writer.Write(RwVersion); writer.Write(data);
            return stream.ToArray();
        }
    }

    private static byte[] UInts(params uint[] values)
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream)) { foreach (uint value in values) writer.Write(value); return stream.ToArray(); }
    }

    private static byte[] UShorts(params ushort[] values)
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream)) { foreach (ushort value in values) writer.Write(value); return stream.ToArray(); }
    }

    private static byte[] Join(params byte[][] arrays)
    {
        using (var stream = new MemoryStream())
        {
            foreach (byte[] array in arrays)
                if (array != null && array.Length > 0) stream.Write(array, 0, array.Length);
            return stream.ToArray();
        }
    }

    private static void WriteVector(BinaryWriter writer, Vector3 vector)
    { writer.Write(vector.x); writer.Write(vector.y); writer.Write(vector.z); }

    private static void WriteFixedString(BinaryWriter writer, string value, int size)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(value ?? "");
        writer.Write(bytes, 0, Math.Min(size - 1, bytes.Length));
        for (int i = Math.Min(size - 1, bytes.Length); i < size; i++) writer.Write((byte)0);
    }
}
