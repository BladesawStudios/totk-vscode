using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json.Nodes;
using BfresSharp.Container;
using BfresSharp.Gx2;
using BfresSharp.Model;
using BfresSharp.Model.Geometry;
using BfresSharp.Model.Skeleton;

namespace TkvscHost.Formats;

/// <summary>
/// What the model viewer draws: each shape's positions, normals, first UV set and triangle indices, in model space, in
/// one buffer of little-endian float32 and uint32 arrays. The JSON says where each array starts and how many items it has.
/// </summary>
/// <remarks>
/// Only the first level of detail is drawn. A shape bound to one bone (no skinning, or one weight per vertex) is moved
/// by that bone's bind pose, as the game does; smoothly skinned vertices are already in model space.
/// </remarks>
public static class ModelGeometry
{
    public sealed record Result(JsonObject Info, byte[] Geometry);

    private sealed class Buffer
    {
        private readonly MemoryStream _stream = new();

        public JsonArray Add(ReadOnlySpan<float> values, int itemSize)
        {
            long offset = _stream.Length;
            foreach (float value in values) Write(BitConverter.SingleToUInt32Bits(value));
            return [offset, values.Length / itemSize];
        }

        public JsonArray Add(ReadOnlySpan<uint> values)
        {
            long offset = _stream.Length;
            foreach (uint value in values) Write(value);
            return [offset, values.Length];
        }

        private void Write(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            _stream.Write(bytes);
        }

        public byte[] ToArray() => _stream.ToArray();
    }

    public static Result Build(ResFile file)
    {
        bool bigEndian = file.Platform == BfresPlatform.WiiU;
        Buffer buffer = new();
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        JsonArray models = [];

        foreach (var (modelName, model) in file.Models)
        {
            Matrix4x4[] bones = BoneWorldMatrices(model.Skeleton);
            JsonArray shapes = [];
            foreach (var (shapeName, shape) in model.Shapes)
            {
                JsonObject info = new()
                {
                    ["name"] = shapeName,
                    ["materialIndex"] = shape.MaterialIndex,
                    ["material"] = shape.MaterialIndex < model.Materials.Count ? model.Materials.Keys[shape.MaterialIndex] : "",
                    ["bone"] = shape.BoneIndex < model.Skeleton.Bones.Count ? model.Skeleton.Bones.Keys[shape.BoneIndex] : "",
                    ["skinCount"] = shape.VertexSkinCount,
                    ["lodCount"] = shape.Meshes.Count,
                    ["keyShapes"] = shape.KeyShapes.Count,
                };
                try
                {
                    BuildShape(shape, model, bones, bigEndian, buffer, info, ref min, ref max);
                }
                catch (Exception e) when (e is InvalidDataException or NotSupportedException or ArgumentException or IndexOutOfRangeException)
                {
                    info["unsupported"] = e.Message;
                }

                shapes.Add(info);
            }

            models.Add(new JsonObject
            {
                ["name"] = modelName,
                ["shapes"] = shapes,
                ["materials"] = new JsonArray([.. model.Materials.Select(pair => (JsonNode)Material(pair.Key, pair.Value))]),
                ["bones"] = new JsonArray([.. model.Skeleton.Bones.Keys.Select(name => (JsonNode)name)]),
                ["vertexBuffers"] = model.VertexBuffers.Count,
            });
        }

        JsonObject result = new() { ["models"] = models };
        if (min.X <= max.X)
            result["bounds"] = new JsonObject { ["min"] = new JsonArray(min.X, min.Y, min.Z), ["max"] = new JsonArray(max.X, max.Y, max.Z) };
        return new Result(result, buffer.ToArray());
    }

    private static JsonObject Material(string name, BfresSharp.Model.Material.Material material)
    {
        JsonArray textures = [];
        for (int i = 0; i < material.TextureRefs.Count; i++)
        {
            textures.Add(new JsonObject
            {
                ["sampler"] = i < material.Samplers.Count ? material.Samplers.Keys[i] : "",
                ["name"] = material.TextureRefs[i],
            });
        }

        return new JsonObject
        {
            ["name"] = name,
            ["visible"] = material.Visible,
            ["shaderArchive"] = material.ShaderAssign.ShaderArchiveName,
            ["shadingModel"] = material.ShaderAssign.ShadingModelName,
            ["textures"] = textures,
            ["albedo"] = AlbedoTexture(material),
            ["albedoSampler"] = AlbedoSampler(material),
            ["shaderParams"] = material.ShaderParams.Count,
            ["renderInfos"] = material.RenderInfos.Count,
        };
    }

    /// <summary>
    /// The texture that colours a material: the one on the albedo sampler (<c>_a0</c>, or a shader sampler assigned to it),
    /// else the first whose name says albedo or base colour, else the first texture. Null when it has none.
    /// </summary>
    public static string? AlbedoTexture(BfresSharp.Model.Material.Material material)
        => AlbedoIndex(material) is var index and >= 0 ? material.TextureRefs[index] : null;

    /// <summary>The sampler of <see cref="AlbedoTexture"/>, which a texture pattern animation names to change it.</summary>
    public static string? AlbedoSampler(BfresSharp.Model.Material.Material material)
        => AlbedoIndex(material) is var index and >= 0 && index < material.Samplers.Count ? material.Samplers.Keys[index] : null;

    private static int AlbedoIndex(BfresSharp.Model.Material.Material material)
    {
        IReadOnlyList<string> refs = material.TextureRefs;
        if (refs.Count == 0) return -1;

        for (int i = 0; i < Math.Min(refs.Count, material.Samplers.Count); i++)
            if (material.Samplers.Keys[i] is "_a0" or "s_diffuse" or "_d0") return i;

        // A shader that names its albedo sampler can point it at any of the material's samplers.
        foreach (var (shaderSampler, materialSampler) in material.ShaderAssign.SamplerAssigns)
        {
            if (shaderSampler is not ("_a0" or "s_diffuse" or "_d0")) continue;
            int index = material.Samplers.IndexOf(materialSampler);
            if (index >= 0 && index < refs.Count) return index;
        }

        for (int i = 0; i < refs.Count; i++)
            if (refs[i].Contains("Alb", StringComparison.OrdinalIgnoreCase) || refs[i].EndsWith("_BaseColor", StringComparison.OrdinalIgnoreCase)) return i;
        return 0;
    }

    private static void BuildShape(Shape shape, ResModel model, Matrix4x4[] bones, bool bigEndian, Buffer buffer, JsonObject info, ref Vector3 min, ref Vector3 max)
    {
        if (shape.Cluster is not null) throw new NotSupportedException("Clustered geometry (Switch 2) can't be drawn yet.");
        if (shape.Meshes.Count == 0) throw new InvalidDataException("The shape has no meshes.");
        if (shape.VertexBufferIndex >= model.VertexBuffers.Count) throw new InvalidDataException($"Vertex buffer {shape.VertexBufferIndex} does not exist.");

        VertexBuffer vertices = model.VertexBuffers[shape.VertexBufferIndex];
        int count = (int)vertices.VertexCount;
        info["vertexCount"] = count;
        info["attributes"] = new JsonArray([.. vertices.Attributes.Select(pair => (JsonNode)$"{pair.Key} ({FormatName(pair.Value.Format)})")]);

        float[] positions = Read(vertices, "_p0", 3, bigEndian) ?? throw new InvalidDataException("The shape has no positions (_p0).");
        float[]? normals = Read(vertices, "_n0", 3, bigEndian);
        float[]? uvs = Read(vertices, "_u0", 2, bigEndian);
        float[]? indices = shape.VertexSkinCount == 1 ? Read(vertices, "_i0", 1, bigEndian) : null;

        // Shapes held by one bone sit in that bone's space.
        for (int v = 0; v < count; v++)
        {
            Matrix4x4? transform = shape.VertexSkinCount switch
            {
                0 => shape.BoneIndex < bones.Length ? bones[shape.BoneIndex] : null,
                1 when indices is not null => RigidBone(model.Skeleton, bones, (int)indices[v]),
                _ => null,
            };

            Vector3 position = new(positions[v * 3], positions[v * 3 + 1], positions[v * 3 + 2]);
            if (transform is { } m)
            {
                position = Vector3.Transform(position, m);
                positions[v * 3] = position.X;
                positions[v * 3 + 1] = position.Y;
                positions[v * 3 + 2] = position.Z;
                if (normals is not null)
                {
                    Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(normals[v * 3], normals[v * 3 + 1], normals[v * 3 + 2]), m));
                    if (float.IsFinite(normal.X))
                    {
                        normals[v * 3] = normal.X;
                        normals[v * 3 + 1] = normal.Y;
                        normals[v * 3 + 2] = normal.Z;
                    }
                }
            }

            min = Vector3.Min(min, position);
            max = Vector3.Max(max, position);
        }

        Mesh mesh = shape.Meshes[0];
        uint[] triangles = Triangles(mesh, bigEndian, count);
        info["triangleCount"] = triangles.Length / 3;

        JsonObject geometry = new() { ["position"] = buffer.Add(positions, 3), ["index"] = buffer.Add(triangles) };
        if (normals is not null) geometry["normal"] = buffer.Add(normals, 3);
        if (uvs is not null) geometry["uv"] = buffer.Add(uvs, 2);
        info["geometry"] = geometry;
    }

    private static Matrix4x4? RigidBone(Skeleton skeleton, Matrix4x4[] bones, int matrixIndex)
    {
        if (matrixIndex < 0 || matrixIndex >= skeleton.MatrixToBoneList.Count) return null;
        int bone = skeleton.MatrixToBoneList[matrixIndex];
        return bone < bones.Length ? bones[bone] : null;
    }

    /// <summary>Each bone's bind pose in model space (row vectors, as System.Numerics has them).</summary>
    public static Matrix4x4[] BoneWorldMatrices(Skeleton skeleton)
    {
        IReadOnlyList<Bone> list = skeleton.Bones.Values;
        Matrix4x4[] world = new Matrix4x4[list.Count];
        bool[] done = new bool[list.Count];

        Matrix4x4 Resolve(int index, int depth)
        {
            if (done[index]) return world[index];
            Bone bone = list[index];
            Matrix4x4 local = Local(bone);
            int parent = bone.ParentIndex;
            world[index] = parent >= 0 && parent < list.Count && parent != index && depth < list.Count ? local * Resolve(parent, depth + 1) : local;
            done[index] = true;
            return world[index];
        }

        for (int i = 0; i < list.Count; i++) Resolve(i, 0);
        return world;
    }

    private static Matrix4x4 Local(Bone bone)
    {
        Vector4 r = bone.Rotation;
        Matrix4x4 rotation = bone.FlagsRotation == BoneFlagsRotation.Quaternion
            ? Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(new Quaternion(r.X, r.Y, r.Z, r.W)))
            : Matrix4x4.CreateRotationX(r.X) * Matrix4x4.CreateRotationY(r.Y) * Matrix4x4.CreateRotationZ(r.Z);
        if (!float.IsFinite(rotation.M11)) rotation = Matrix4x4.Identity;
        return Matrix4x4.CreateScale(bone.Scale) * rotation * Matrix4x4.CreateTranslation(bone.Position);
    }

    // ---- indices ----

    private static uint[] Triangles(Mesh mesh, bool bigEndian, int vertexCount)
    {
        ReadOnlySpan<byte> data = mesh.IndexData.Span;
        int size = mesh.IndexSize;
        uint[] raw = new uint[mesh.IndexCount];
        for (int i = 0; i < raw.Length; i++)
        {
            ReadOnlySpan<byte> item = data.Slice(i * size, size);
            uint value = size switch
            {
                1 => item[0],
                2 => bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(item) : BinaryPrimitives.ReadUInt16LittleEndian(item),
                _ => bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(item) : BinaryPrimitives.ReadUInt32LittleEndian(item),
            };
            raw[i] = value + mesh.FirstVertex;
        }

        List<uint> triangles;
        switch (mesh.PrimitiveType)
        {
            case GX2PrimitiveType.Triangles:
                triangles = [.. raw.AsSpan(0, raw.Length - raw.Length % 3)];
                break;
            case GX2PrimitiveType.TriangleStrip:
                triangles = new List<uint>(Math.Max(0, raw.Length - 2) * 3);
                for (int i = 2; i < raw.Length; i++)
                {
                    if (i % 2 == 0) triangles.AddRange([raw[i - 2], raw[i - 1], raw[i]]);
                    else triangles.AddRange([raw[i - 1], raw[i - 2], raw[i]]);
                }
                break;
            case GX2PrimitiveType.TriangleFan:
                triangles = new List<uint>(Math.Max(0, raw.Length - 2) * 3);
                for (int i = 2; i < raw.Length; i++) triangles.AddRange([raw[0], raw[i - 1], raw[i]]);
                break;
            default:
                throw new NotSupportedException($"Meshes drawn as {mesh.PrimitiveType} can't be shown.");
        }

        // A triangle that points past the vertices would make the whole draw fail.
        List<uint> kept = new(triangles.Count);
        for (int i = 0; i + 2 < triangles.Count; i += 3)
            if (triangles[i] < vertexCount && triangles[i + 1] < vertexCount && triangles[i + 2] < vertexCount)
                kept.AddRange([triangles[i], triangles[i + 1], triangles[i + 2]]);
        return [.. kept];
    }

    // ---- vertex attributes ----

    /// <summary>An attribute's values as floats, <paramref name="width"/> per vertex; null when the buffer has no such attribute.</summary>
    private static float[]? Read(VertexBuffer vertices, string name, int width, bool bigEndian)
    {
        if (!vertices.Attributes.TryGetValue(name, out VertexAttrib attribute)) return null;
        if (attribute.BufferIndex >= vertices.Streams.Count) throw new InvalidDataException($"{name} is in stream {attribute.BufferIndex}, which does not exist.");

        VertexStream stream = vertices.Streams[attribute.BufferIndex];
        ReadOnlySpan<byte> data = stream.Data.Span;
        int count = (int)vertices.VertexCount;
        int stride = stream.Stride;
        int itemSize = Layout(attribute.Format).Bytes;
        if (stride == 0) stride = itemSize;
        if ((long)(count - 1) * stride + attribute.Offset + itemSize > data.Length && count > 0)
            throw new InvalidDataException($"{name} runs past the end of its stream.");

        float[] values = new float[count * width];
        Span<float> item = stackalloc float[4];
        for (int v = 0; v < count; v++)
        {
            item.Clear();
            Decode(attribute.Format, data.Slice(v * stride + attribute.Offset, itemSize), bigEndian, item);
            item[..width].CopyTo(values.AsSpan(v * width, width));
        }

        return values;
    }

    private enum Kind { UNorm, UInt, SNorm, SInt, Float }

    private readonly record struct FormatLayout(int Components, int Bits, int Bytes, bool Packed);

    private static FormatLayout Layout(GX2AttribFormat format) => ((uint)format & 0xFF) switch
    {
        0x00 => new(1, 8, 1, false),
        0x01 => new(2, 4, 1, true),
        0x02 or 0x03 => new(1, 16, 2, false),
        0x04 => new(2, 8, 2, false),
        0x05 or 0x06 => new(1, 32, 4, false),
        0x07 or 0x08 => new(2, 16, 4, false),
        0x09 => new(3, 11, 4, true),
        0x0A => new(4, 8, 4, false),
        0x0B => new(4, 10, 4, true),
        0x0C or 0x0D => new(2, 32, 8, false),
        0x0E or 0x0F => new(4, 16, 8, false),
        0x10 or 0x11 => new(3, 32, 12, false),
        0x12 or 0x13 => new(4, 32, 16, false),
        _ => throw new NotSupportedException($"Vertex format 0x{(uint)format:X} is not known."),
    };

    // The type byte says float for these; the others are integers converted by the kind bits.
    private static bool IsFloatType(uint type) => type is 0x03 or 0x06 or 0x08 or 0x09 or 0x0D or 0x0F or 0x11 or 0x13;

    private static Kind KindOf(GX2AttribFormat format)
    {
        uint type = (uint)format & 0xFF;
        if (IsFloatType(type)) return Kind.Float;
        return (((uint)format >> 8) & 0xF) switch
        {
            0x0 => Kind.UNorm,
            0x1 or 0x8 => Kind.UInt,
            0x2 => Kind.SNorm,
            _ => Kind.SInt,
        };
    }

    private static void Decode(GX2AttribFormat format, ReadOnlySpan<byte> data, bool bigEndian, Span<float> output)
    {
        FormatLayout layout = Layout(format);
        Kind kind = KindOf(format);
        uint type = (uint)format & 0xFF;

        if (layout.Packed)
        {
            uint word = layout.Bytes == 1 ? data[0] : bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data) : BinaryPrimitives.ReadUInt32LittleEndian(data);
            switch (type)
            {
                case 0x01:
                    output[0] = (word & 0xF) / 15f;
                    output[1] = ((word >> 4) & 0xF) / 15f;
                    return;
                case 0x09:
                    // Rare; drawn without its exact small-float decode.
                    output[0] = output[1] = output[2] = 0;
                    return;
                default:
                    for (int i = 0; i < 3; i++)
                    {
                        uint bits = (word >> (i * 10)) & 0x3FF;
                        output[i] = kind switch
                        {
                            Kind.SNorm => Math.Max(SignExtend(bits, 10) / 511f, -1f),
                            Kind.SInt => SignExtend(bits, 10),
                            Kind.UInt => bits,
                            _ => bits / 1023f,
                        };
                    }
                    uint top = word >> 30;
                    output[3] = kind is Kind.UNorm or Kind.SNorm ? top / 3f : top;
                    return;
            }
        }

        int componentBytes = layout.Bits / 8;
        for (int i = 0; i < layout.Components; i++)
        {
            ReadOnlySpan<byte> c = data.Slice(i * componentBytes, componentBytes);
            output[i] = (componentBytes, kind) switch
            {
                (2, Kind.Float) => (float)BitConverter.UInt16BitsToHalf(Read16(c, bigEndian)),
                (4, Kind.Float) => BitConverter.UInt32BitsToSingle(Read32(c, bigEndian)),
                (1, Kind.UNorm) => c[0] / 255f,
                (1, Kind.SNorm) => Math.Max((sbyte)c[0] / 127f, -1f),
                (1, Kind.UInt) => c[0],
                (1, Kind.SInt) => (sbyte)c[0],
                (2, Kind.UNorm) => Read16(c, bigEndian) / 65535f,
                (2, Kind.SNorm) => Math.Max((short)Read16(c, bigEndian) / 32767f, -1f),
                (2, Kind.UInt) => Read16(c, bigEndian),
                (2, Kind.SInt) => (short)Read16(c, bigEndian),
                (4, Kind.UInt) or (4, Kind.UNorm) => Read32(c, bigEndian),
                (4, _) => (int)Read32(c, bigEndian),
                _ => 0,
            };
        }
    }

    private static ushort Read16(ReadOnlySpan<byte> data, bool bigEndian)
        => bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(data) : BinaryPrimitives.ReadUInt16LittleEndian(data);

    private static uint Read32(ReadOnlySpan<byte> data, bool bigEndian)
        => bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data) : BinaryPrimitives.ReadUInt32LittleEndian(data);

    private static int SignExtend(uint value, int bits) => (int)(value << (32 - bits)) >> (32 - bits);

    private static string FormatName(GX2AttribFormat format)
        => Enum.IsDefined(format) ? format.ToString().Replace("Format_", "") : $"0x{(uint)format:X}";
}
