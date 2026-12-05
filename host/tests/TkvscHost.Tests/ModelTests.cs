using System.Numerics;
using System.Text.Json.Nodes;
using BntxSharp;
using BfresSharp;
using BfresSharp.Container;
using BfresSharp.Gx2;
using BfresSharp.Model;
using BfresSharp.Model.Animation;
using BfresSharp.Model.Geometry;
using BfresSharp.Model.Skeleton;
using McSharp;
using Tkvsc.Plugins;
using TkvscHost.Formats;
using TkvscHost.Plugins;

namespace TkvscHost.Tests;

public class ModelTests
{
    /// <summary>A Switch BFRES with one triangle on a bone moved up by 10, so drawing it has to apply the bone.</summary>
    private static byte[] Triangle()
    {
        ResFile file = new()
        {
            Name = "tri",
            Platform = BfresPlatform.Switch,
            Version = new BfresVersion(BfresPlatform.Switch, 0x00090000),
            Alignment = 0x0C,
            TargetAddressSize = 0x40,
        };

        ResModel model = new() { Name = "Tri" };
        model.Skeleton.Bones.Add("Root", new Bone { Name = "Root", Position = new Vector3(0, 10, 0), RawFlags = 1 | (uint)BoneFlagsRotation.EulerXYZ });
        model.Skeleton.MatrixToBoneList.Add(0);

        byte[] positions = new byte[3 * 12];
        float[] values = [0, 0, 0, 1, 0, 0, 0, 1, 0];
        Buffer.BlockCopy(values, 0, positions, 0, positions.Length);
        VertexBuffer vertices = new() { VertexCount = 3 };
        vertices.Attributes.Add("_p0", new VertexAttrib { Name = "_p0", Format = GX2AttribFormat.Format_32_32_32_Single });
        vertices.Streams.Add(new VertexStream { Stride = 12, Data = positions });
        model.VertexBuffers.Add(vertices);

        model.Materials.Add("Mt", new BfresSharp.Model.Material.Material { Name = "Mt" });
        Shape shape = new() { Name = "Tri__Mt" };
        shape.Meshes.Add(new Mesh
        {
            IndexFormat = IndexFormat.UInt16,
            IndexData = new byte[] { 0, 0, 1, 0, 2, 0 },
            SubMeshes = [new SubMesh(0, 3)],
        });
        model.Shapes.Add(shape.Name, shape);
        file.Models.Add(model.Name, model);
        return BfresFile.Write(file);
    }

    /// <summary>A made-up model compression: "TMDL" then the BFRES.</summary>
    private sealed class TestModelCompression : IModelCompression
    {
        public string Name => "TestModel";
        public bool IsCompressed(ReadOnlySpan<byte> data) => data.StartsWith("TMDL"u8);
        public byte[] Decompress(byte[] data, string logicalPath) => data[4..];
        public byte[] Compress(byte[] bfres, byte[] original, string logicalPath) => [.. "TMDL"u8.ToArray(), .. bfres];
    }

    private static JsonObject Run(Workspace w, string command, GamePlugin? plugin, params string[] args)
    {
        Env env = w.Env();
        return (JsonObject)Commands.Find(command)!(new CommandContext(command, args, env, () => [], plugin));
    }

    private static float[] Positions(JsonObject result)
    {
        string bin = result["geometryPath"]!.GetValue<string>();
        byte[] data = File.ReadAllBytes(bin);
        File.Delete(bin);
        JsonArray position = result["models"]![0]!["shapes"]![0]!["geometry"]!["position"]!.AsArray();
        int offset = (int)position[0]!.GetValue<long>(), count = position[1]!.GetValue<int>();
        float[] floats = new float[count * 3];
        Buffer.BlockCopy(data, offset, floats, 0, floats.Length * 4);
        return floats;
    }

    [Fact]
    public void A_model_is_drawn_in_its_bones_space()
    {
        using Workspace w = new();
        string path = w.Path("tri.bfres");
        File.WriteAllBytes(path, Triangle());

        JsonObject result = Run(w, "read-model", null, path);

        Assert.Equal("none", result["compression"]!.GetValue<string>());
        JsonObject shape = result["models"]![0]!["shapes"]![0]!.AsObject();
        Assert.Equal(1, shape["triangleCount"]!.GetValue<int>());
        Assert.Equal("Mt", shape["material"]!.GetValue<string>());
        Assert.Equal([0, 10, 0, 1, 10, 0, 0, 11, 0], Positions(result));
    }

    [Fact]
    public void A_MeshCodec_package_is_read_and_exported_as_its_BFRES()
    {
        using Workspace w = new();
        byte[] bfres = Triangle();
        string path = w.Path("tri.bfres.mc");
        File.WriteAllBytes(path, McEncoder.CompressMc(bfres));

        JsonObject result = Run(w, "read-model", null, path);
        Assert.Equal("MeshCodec", result["compression"]!.GetValue<string>());
        Assert.Equal(11, Positions(result)[7]);

        JsonObject exported = Run(w, "export-model", null, path);
        Assert.Equal("tri.bfres", exported["name"]!.GetValue<string>());
        Assert.Equal(bfres, File.ReadAllBytes(exported["path"]!.GetValue<string>()));
        File.Delete(exported["path"]!.GetValue<string>());
    }

    [Fact]
    public void A_plugins_model_compression_is_used_instead_of_MeshCodec()
    {
        using Workspace w = new();
        byte[] bfres = Triangle();
        string path = w.Path("tri.bfres.tm");
        File.WriteAllBytes(path, [.. "TMDL"u8.ToArray(), .. bfres]);
        GamePlugin plugin = new(w.Env());
        plugin.UseModelCompression(new TestModelCompression());

        Assert.Equal("TestModel", Run(w, "read-model", plugin, path)["compression"]!.GetValue<string>());

        // A change is wrapped by the plugin again.
        Run(w, "set-load-attach-anim", plugin, path, "", "on");
        byte[] stored = File.ReadAllBytes(path);
        Assert.True(stored.AsSpan().StartsWith("TMDL"u8));
        Assert.True(BfresFile.Read(stored[4..]).ExternalFiles.ContainsKey(ModelCommands.LoadAttachAnimFlag));
    }

    [Theory]
    [InlineData("tri.bfres")]
    [InlineData("tri.bfres.mc")]
    public void LoadAttachAnim_flag_is_embedded_and_removed_and_the_model_is_otherwise_unchanged(string name)
    {
        using Workspace w = new();
        string path = w.Path(name);
        byte[] original = Triangle();
        File.WriteAllBytes(path, name.EndsWith(".mc") ? McEncoder.CompressMc(original) : original);
        float[] positions = Positions(Run(w, "read-model", null, path));

        JsonObject on = Run(w, "set-load-attach-anim", null, path, "", "on");
        Assert.True(on["changed"]!.GetValue<bool>());
        JsonObject read = Run(w, "read-model", null, path);
        Assert.True(read["loadAttachAnim"]!.GetValue<bool>());
        Assert.Equal(positions, Positions(read));
        byte[] bfres = ModelContainers.For(new CommandContext("read-model", [], w.Env(), () => [], null)).Unwrap(File.ReadAllBytes(path), path).Bfres;
        Assert.Equal(0, BfresFile.Read(bfres).ExternalFiles[ModelCommands.LoadAttachAnimFlag].Data.Length);

        byte[] withFlag = File.ReadAllBytes(path);
        Assert.False(Run(w, "set-load-attach-anim", null, path, "", "on")["changed"]!.GetValue<bool>());
        Assert.Equal(withFlag, File.ReadAllBytes(path));

        Assert.True(Run(w, "set-load-attach-anim", null, path, "", "off")["changed"]!.GetValue<bool>());
        read = Run(w, "read-model", null, path);
        Assert.False(read["loadAttachAnim"]!.GetValue<bool>());
        Assert.Equal(positions, Positions(read));
    }

    [Theory]
    [InlineData("tri.bfres")]
    [InlineData("tri.bfres.mc")]
    public void A_materials_visibility_flag_is_set_and_the_model_is_otherwise_unchanged(string name)
    {
        using Workspace w = new();
        string path = w.Path(name);
        byte[] original = Triangle();
        File.WriteAllBytes(path, name.EndsWith(".mc") ? McEncoder.CompressMc(original) : original);
        float[] positions = Positions(Run(w, "read-model", null, path));
        uint flags = BfresFile.Read(original).Models["Tri"].Materials["Mt"].Flags;

        Assert.True(Run(w, "set-material-visible", null, path, "", "Tri", "Mt", "off")["changed"]!.GetValue<bool>());
        JsonObject read = Run(w, "read-model", null, path);
        Assert.False(read["models"]![0]!["materials"]![0]!["visible"]!.GetValue<bool>());
        Assert.Equal(positions, Positions(read));
        byte[] bfres = ModelContainers.For(new CommandContext("read-model", [], w.Env(), () => [], null)).Unwrap(File.ReadAllBytes(path), path).Bfres;
        Assert.Equal(flags & ~1u, BfresFile.Read(bfres).Models["Tri"].Materials["Mt"].Flags);

        byte[] hidden = File.ReadAllBytes(path);
        Assert.False(Run(w, "set-material-visible", null, path, "", "Tri", "Mt", "off")["changed"]!.GetValue<bool>());
        Assert.Equal(hidden, File.ReadAllBytes(path));

        Assert.True(Run(w, "set-material-visible", null, path, "", "Tri", "Mt", "on")["changed"]!.GetValue<bool>());
        read = Run(w, "read-model", null, path);
        Assert.True(read["models"]![0]!["materials"]![0]!["visible"]!.GetValue<bool>());
        Assert.Equal(positions, Positions(read));
        if (!name.EndsWith(".mc")) Assert.Equal(original, File.ReadAllBytes(path));

        Assert.Throws<ArgumentException>(() => Run(w, "set-material-visible", null, path, "", "Tri", "Nope", "off"));
    }

    [Fact]
    public void Something_that_is_not_a_BFRES_is_refused()
    {
        using Workspace w = new();
        string junk = w.Path("junk.bfres");
        File.WriteAllBytes(junk, [1, 2, 3, 4, 5, 6, 7, 8]);

        Assert.Throws<InvalidDataException>(() => Run(w, "read-model", null, junk));
    }

    [Fact]
    public void The_albedo_texture_is_the_one_on_the_albedo_sampler()
    {
        BfresSharp.Model.Material.Material material = new();
        material.TextureRefs.AddRange(["Thing_Nrm", "Thing_Alb"]);
        material.Samplers.Add("_n0", new BfresSharp.Model.Material.Sampler());
        material.Samplers.Add("_a0", new BfresSharp.Model.Material.Sampler());
        Assert.Equal("Thing_Alb", ModelGeometry.AlbedoTexture(material));

        BfresSharp.Model.Material.Material named = new();
        named.TextureRefs.AddRange(["Other_Nrm", "Other_Alb"]);
        Assert.Equal("Other_Alb", ModelGeometry.AlbedoTexture(named));
    }

    [Fact]
    public void Every_texture_is_listed_with_the_materials_and_samplers_that_use_it()
    {
        ResFile file = BfresFile.Read(Triangle());
        ResModel model = file.Models["Tri"];
        BfresSharp.Model.Material.Material first = model.Materials["Mt"];
        first.TextureRefs.AddRange(["Tri_Nrm", "Tri_Alb"]);
        first.Samplers.Add("_n0", new BfresSharp.Model.Material.Sampler());
        first.Samplers.Add("_a0", new BfresSharp.Model.Material.Sampler());
        BfresSharp.Model.Material.Material second = new() { Name = "Mt2" };
        second.TextureRefs.Add("Tri_Alb");
        second.Samplers.Add("_a0", new BfresSharp.Model.Material.Sampler());
        model.Materials.Add(second.Name, second);

        using Workspace w = new();
        string path = w.Path("tri.bfres");
        File.WriteAllBytes(path, BfresFile.Write(file));

        // Without "all", only the colour texture; with it, all of them in the materials' order.
        Assert.Equal(["Tri_Alb"], Run(w, "model-textures", null, path).AsObject()["missing"]!.AsObject().Select(p => p.Key));
        JsonObject all = Run(w, "model-textures", null, path, "", "all");
        Assert.Equal(["Tri_Nrm", "Tri_Alb"], all["order"]!.AsArray().Select(n => n!.GetValue<string>()));

        JsonObject albedo = all["details"]!["Tri_Alb"]!.AsObject();
        Assert.Equal("missing", albedo["source"]!.GetValue<string>());
        Assert.True(albedo["albedo"]!.GetValue<bool>());
        Assert.Equal(["Mt/_a0", "Mt2/_a0"], albedo["uses"]!.AsArray().Select(u => u!["material"]!.GetValue<string>() + "/" + u["sampler"]!.GetValue<string>()));
        Assert.False(all["details"]!["Tri_Nrm"]!["albedo"]!.GetValue<bool>());
        Assert.Equal("not found", all["missing"]!["Tri_Nrm"]!.GetValue<string>());
    }

    /// <summary>A model whose material uses the given textures, the first on the colour sampler.</summary>
    private static byte[] TriangleUsing(params string[] textures)
    {
        ResFile file = BfresFile.Read(Triangle());
        BfresSharp.Model.Material.Material material = file.Models["Tri"].Materials["Mt"];
        for (int i = 0; i < textures.Length; i++)
        {
            material.TextureRefs.Add(textures[i]);
            material.Samplers.Add(i == 0 ? "_a0" : $"_n{i - 1}", new BfresSharp.Model.Material.Sampler());
        }
        return BfresFile.Write(file);
    }

    /// <summary>A Switch 2 BNTX holding one grey texture of the given name and size, at <paramref name="romfs"/>/Tex.</summary>
    private static void WriteTexBntx(string romfs, string name, int size)
    {
        Directory.CreateDirectory(Path.Combine(romfs, "Tex"));
        BntxSharp.BntxTexture texture = new() { Name = name, Format = BntxSharp.SurfaceFormat.R8_G8_B8_A8_UNORM, Depth = 1, ArrayLength = 1, GobLayout = BntxSharp.Tegra.GobLayout.Switch2 };
        texture.ReplaceFromDds(new TexSharp.DdsImage(size, size, TexSharp.TextureFormat.Rgba8, [Enumerable.Repeat((byte)0x80, size * size * 4).ToArray()]));
        BntxSharp.BntxFile bntx = new() { Platform = BntxSharp.BntxPlatform.Switch2 };
        bntx.Textures.Add(texture);
        File.WriteAllBytes(Path.Combine(romfs, "Tex", name + ".bntx"), bntx.Save());
    }

    private static JsonObject AllTextures(string model, string dump)
    {
        Env env = TkvscHost.Env.From(name => name switch
        {
            "TKVSC_COMPRESSION_BACKEND" => "plain-zstd-yaz0",
            "TKVSC_ROMFS" => dump,
            _ => null,
        });
        JsonObject all = (JsonObject)Commands.Find("model-textures")!(new CommandContext("model-textures", [model, "", "all"], env, () => [], null));
        foreach (var (_, png) in all["textures"]!.AsObject()) File.Delete(png!.GetValue<string>());
        return all;
    }

    [Fact]
    public void A_texture_with_a_BNTX_of_its_own_in_the_romfs_Tex_folder_is_found_as_Ocarina_of_Time_keeps_them()
    {
        using Workspace w = new();
        string path = w.Path("tri.bfres");
        File.WriteAllBytes(path, TriangleUsing("Tri_Alb"));
        string romfs = w.Path("romfs");
        WriteTexBntx(romfs, "Tri_Alb", 8);

        JsonObject all = AllTextures(path, romfs);

        Assert.Empty(all["missing"]!.AsObject());
        JsonObject details = all["details"]!["Tri_Alb"]!.AsObject();
        Assert.Equal("bntx", details["source"]!.GetValue<string>());
        Assert.Equal("Tex/Tri_Alb.bntx", details["romfsPath"]!.GetValue<string>());
        Assert.Equal(8, details["width"]!.GetValue<int>());
        Assert.Null(details["mod"]);
    }

    [Fact]
    public void A_mods_own_textures_are_used_before_the_game_dumps()
    {
        using Workspace w = new();
        string dump = w.Path("dump");
        WriteTexBntx(dump, "Tri_Alb", 8);
        WriteTexBntx(dump, "Tri_Nrm", 8);
        string mod = w.Path(Path.Combine("MyMod", "romfs"));
        WriteTexBntx(mod, "Tri_Alb", 16);
        Directory.CreateDirectory(Path.Combine(mod, "Model"));
        string path = Path.Combine(mod, "Model", "Tri.Tri.bfres");
        File.WriteAllBytes(path, TriangleUsing("Tri_Alb", "Tri_Nrm"));

        JsonObject all = AllTextures(path, dump);

        Assert.Empty(all["missing"]!.AsObject());
        JsonObject albedo = all["details"]!["Tri_Alb"]!.AsObject();
        Assert.Equal(16, albedo["width"]!.GetValue<int>());
        Assert.True(albedo["mod"]!.GetValue<bool>());
        Assert.Equal(Path.Combine(mod, "Tex", "Tri_Alb.bntx"), albedo["path"]!.GetValue<string>());
        JsonObject normal = all["details"]!["Tri_Nrm"]!.AsObject();
        Assert.Equal(8, normal["width"]!.GetValue<int>());
        Assert.Null(normal["mod"]);
    }

    [Fact]
    public void A_texture_pattern_in_the_companion_anim_file_is_read_and_its_textures_are_drawn_and_listed()
    {
        ResFile file = BfresFile.Read(Triangle());
        BfresSharp.Model.Material.Material material = file.Models["Tri"].Materials["Mt"];
        material.TextureRefs.Add("Tri_Alb.0");
        material.Samplers.Add("_a0", new BfresSharp.Model.Material.Sampler());

        // As Tears of the Kingdom stores a colour variant: an 8-bit step curve whose offset is an integer in a float's bits.
        ResFile anim = BfresFile.Read(Triangle());
        anim.Models.Clear();
        anim.MaterialAnims.Add("Tri_Color_ftp", new MaterialAnim
        {
            Name = "Tri_Color_ftp",
            FrameCount = 2,
            TextureNames = ["Tri_Alb.0", "Tri_Alb.1", "Tri_Alb.2"],
            BindIndices = [0],
            Items = [new MaterialAnimItem
            {
                Name = "Mt",
                PatternAnimInfos = [new PatternAnimInfo { Name = "_a0", CurveIndex = 0 }],
                Curves = [new AnimCurve
                {
                    KeyType = AnimCurveKeyType.SByte, CurveType = AnimCurveType.StepInt, FrameType = AnimCurveFrameType.Byte,
                    Offset = BitConverter.Int32BitsToSingle(1), Frames = [0, 1, 2], Keys = [-1, 0, 1],
                }],
            }],
        });

        using Workspace w = new();
        string path = w.Path("Tri.Tri.bfres");
        File.WriteAllBytes(path, BfresFile.Write(file));
        File.WriteAllBytes(w.Path("Tri.anim.bfres"), BfresFile.Write(anim));

        JsonObject model = Run(w, "read-model", null, path);
        File.Delete(model["geometryPath"]!.GetValue<string>());
        JsonObject pattern = model["texturePatterns"]![0]!.AsObject();
        Assert.Equal("Tri_Color_ftp", pattern["name"]!.GetValue<string>());
        Assert.Equal("Tri.anim.bfres", pattern["source"]!.GetValue<string>());
        JsonObject track = pattern["tracks"]![0]!.AsObject();
        Assert.Equal("Mt/_a0", track["material"]!.GetValue<string>() + "/" + track["sampler"]!.GetValue<string>());
        Assert.Equal([0, 1, 2], track["keys"]!.AsArray().Select(k => k![1]!.GetValue<int>()));
        Assert.Equal("_a0", model["models"]![0]!["materials"]![0]!["albedoSampler"]!.GetValue<string>());

        // Each texture the pattern can switch the colour to is made for drawing, and the grid says where it comes from.
        Assert.Equal(["Tri_Alb.0", "Tri_Alb.1", "Tri_Alb.2"], Run(w, "model-textures", null, path)["missing"]!.AsObject().Select(p => p.Key));
        JsonObject all = Run(w, "model-textures", null, path, "", "all");
        JsonObject second = all["details"]!["Tri_Alb.1"]!.AsObject();
        Assert.True(second["albedo"]!.GetValue<bool>());
        Assert.Equal("Tri_Color_ftp", second["uses"]![0]!["animation"]!.GetValue<string>());
    }
}
