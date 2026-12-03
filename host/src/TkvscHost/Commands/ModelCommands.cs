using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using BfresSharp;
using BfresSharp.Model;
using TkvscHost.Formats;
using TxtgSharp;

namespace TkvscHost;

/// <summary>
/// The commands for BFRES models: what the model viewer draws and lists, the textures it colours them with, and export
/// and import of the BFRES inside its compression (MeshCodec, or a plugin's).
/// </summary>
/// <remarks>Each takes the file the way the texture commands do: a file on disk, or an archive and a path inside it.</remarks>
public static class ModelCommands
{
    public static void Register(Dictionary<string, CommandHandler> commands)
    {
        commands["read-model"] = ReadModel;
        commands["model-textures"] = ModelTextures;
        commands["export-model"] = ExportModel;
        commands["import-model"] = ImportModel;
        commands["set-load-attach-anim"] = SetLoadAttachAnim;
    }

    /// <summary>
    /// The empty file a Tears of the Kingdom model embeds to make the game load its companion
    /// <c>Prefix.anim.bfres.zs</c>: every model that has that file carries it, and no other.
    /// </summary>
    public const string LoadAttachAnimFlag = "LoadAttachAnim.flag";

    /// <summary>Textures are drawn at most this size; the viewer doesn't need more, and big PNGs are slow to make.</summary>
    private const int MaxTextureSize = 1024;

    private static (byte[] Stored, string Logical) Source(CommandContext c, string archive, string internalPath)
        => internalPath.Length > 0
            ? (new Archives(c.Containers).ReadArchiveFileBytes(archive, internalPath), internalPath)
            : (Archives.ReadShared(archive), archive);

    private static (UnwrappedModel Model, ResFile File, string Logical, byte[] Stored) Load(CommandContext c)
    {
        var (stored, logical) = Source(c, c.Arg(0), c.ArgOr(1, ""));
        UnwrappedModel model = ModelContainers.For(c).Unwrap(stored, logical);
        if (!model.Bfres.AsSpan().StartsWith("FRES"u8))
            throw new InvalidDataException($"{Path.GetFileName(logical.Replace('\\', '/'))} is not a BFRES file (compression: {model.Description}).");

        ResFile file;
        try
        {
            file = BfresFile.Read(model.Bfres);
        }
        catch (Exception e) when (e is BfresSharp.Errors.BfresFormatException or BfresSharp.Errors.BfresUnsupportedException or ArgumentException or IndexOutOfRangeException)
        {
            throw new InvalidDataException($"The BFRES could not be read: {e.Message}", e);
        }

        return (model, file, logical, stored);
    }

    // ---- read-model <archive> [<path>] ----

    private static JsonNode ReadModel(CommandContext c)
    {
        var (model, file, _, stored) = Load(c);
        ModelGeometry.Result geometry = ModelGeometry.Build(file);

        JsonObject result = geometry.Info;
        result["bfresModel"] = true;
        result["name"] = file.Name;
        result["platform"] = file.Platform.ToString();
        result["version"] = file.Version.ToString();
        result["compression"] = model.Description;
        result["storedSize"] = stored.Length;
        result["bfresSize"] = model.Bfres.Length;
        result["animations"] = new JsonObject
        {
            ["skeletal"] = Names(file.SkeletalAnims.Keys),
            ["material"] = Names([.. file.MaterialAnims.Keys, .. file.ShaderParamAnims.Keys, .. file.ColorAnims.Keys, .. file.TexSrtAnims.Keys, .. file.TexPatternAnims.Keys]),
            ["visibility"] = Names([.. file.VisibilityAnims.Keys, .. file.MatVisibilityAnims.Keys]),
            ["shape"] = Names(file.ShapeAnims.Keys),
        };
        result["externalFiles"] = Names(file.ExternalFiles.Keys);
        result["embeddedTextures"] = Names(file.Textures.Keys);
        var sources = Sources(c, file);
        result["texturePatterns"] = TexturePatterns.ToJson(Patterns(file, sources));
        result["loadAttachAnim"] = file.ExternalFiles.ContainsKey(LoadAttachAnimFlag);
        result["animFile"] = sources.Count > 1 ? sources[1].Source : null;
        result["animPath"] = sources.Count > 1 ? TexturePatterns.CompanionPath(c, c.Arg(0), c.ArgOr(1, "").Length > 0) : null;
        result["patternAnimations"] = file.MaterialAnims.Values.Count(BfresAnimText.HasPattern);
        result["geometryPath"] = Textures.TempFile("totk-model-", ".bin", geometry.Geometry);
        return result;
    }

    private static JsonArray Names(IEnumerable<string> names) => [.. names.Select(name => (JsonNode)name)];

    /// <summary>The texture pattern animations of the model's materials, from the file itself and its companion animation file.</summary>
    private static List<TexturePatterns.Pattern> Patterns(CommandContext c, ResFile file) => Patterns(file, Sources(c, file));

    private static List<TexturePatterns.Pattern> Patterns(ResFile file, List<(string Source, ResFile File)> sources)
    {
        HashSet<string> materials = new(StringComparer.Ordinal);
        foreach (var (_, model) in file.Models)
            foreach (var (name, _) in model.Materials) materials.Add(name);
        return materials.Count == 0 ? [] : TexturePatterns.Read(sources, materials);
    }

    // The model itself, then its companion animation file when there is one.
    private static List<(string Source, ResFile File)> Sources(CommandContext c, ResFile file)
        => TexturePatterns.Sources(c, file, c.Arg(0), c.ArgOr(1, "").Length > 0);

    // ---- model-textures <archive> [<path>] [all] ----

    /// <summary>Thumbnails for the texture grid are at most this size.</summary>
    private const int MaxThumbnailSize = 256;

    /// <summary>
    /// A PNG of each material's colour texture, from a BNTX embedded in the BFRES or, for Tears of the Kingdom, the
    /// romfs's <c>TexToGo</c> folder. Textures that can't be found or decoded are listed as missing.
    /// </summary>
    /// <remarks>
    /// With <c>all</c>, every texture the materials use (and any in an embedded BNTX) as a thumbnail, with
    /// <c>details</c> saying its size, format, where it was found and which materials use it on which sampler.
    /// </remarks>
    private static JsonNode ModelTextures(CommandContext c)
    {
        var (_, file, _, _) = Load(c);
        bool all = c.ArgOr(2, "") == "all";

        // Each texture's uses, in the order the materials list them, then the texture pattern animations'.
        Dictionary<string, List<(string Material, string Sampler, string? Animation)>> uses = new(StringComparer.Ordinal);
        void Use(string texture, string material, string sampler, string? animation)
        {
            if (!uses.TryGetValue(texture, out var list)) uses[texture] = list = [];
            if (!list.Contains((material, sampler, animation))) list.Add((material, sampler, animation));
        }

        HashSet<string> albedo = new(StringComparer.Ordinal);
        Dictionary<string, string> albedoSamplers = new(StringComparer.Ordinal);
        foreach (var (_, model) in file.Models)
            foreach (var (materialName, material) in model.Materials)
            {
                string? colour = ModelGeometry.AlbedoTexture(material);
                if (colour is not null) albedo.Add(colour);
                if (ModelGeometry.AlbedoSampler(material) is { } colourSampler) albedoSamplers.TryAdd(materialName, colourSampler);
                for (int i = 0; i < material.TextureRefs.Count; i++)
                    Use(material.TextureRefs[i], materialName, i < material.Samplers.Count ? material.Samplers.Keys[i] : "", null);
            }

        // A pattern on a material's colour sampler is drawn too, so its textures are made at full size like the material's own.
        foreach (TexturePatterns.Pattern pattern in Patterns(c, file))
            foreach (TexturePatterns.Track track in pattern.Tracks)
                foreach (int index in track.Keys.Select(k => k.Index).Distinct())
                {
                    string texture = pattern.Textures[index];
                    Use(texture, track.Material, track.Sampler, pattern.Name);
                    if (albedoSamplers.TryGetValue(track.Material, out var sampler) && sampler == track.Sampler) albedo.Add(texture);
                }

        List<byte[]> embedded = [.. file.ExternalFiles
            .Where(pair => pair.Key.EndsWith(".bntx", StringComparison.OrdinalIgnoreCase) || pair.Value.Data.Span.StartsWith("BNTX"u8))
            .Select(pair => pair.Value.Data.ToArray())];

        List<string> wanted = all ? [.. uses.Keys] : [.. albedo];
        if (all)
            foreach (byte[] bntx in embedded)
                foreach (BntxNames.Info info in BntxNames.ParseInfo(bntx))
                    if (!uses.ContainsKey(info.Name) && !wanted.Contains(info.Name)) wanted.Add(info.Name);

        int maxSize = all ? MaxThumbnailSize : MaxTextureSize;
        ConcurrentDictionary<string, string> found = new(StringComparer.Ordinal);
        ConcurrentDictionary<string, string> missing = new(StringComparer.Ordinal);
        ConcurrentDictionary<string, JsonObject> details = new(StringComparer.Ordinal);
        Parallel.ForEach(wanted, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) }, name =>
        {
            try
            {
                if (Locate(c, name, embedded) is not { } located)
                {
                    missing[name] = "not found";
                    return;
                }

                details[name] = located.Details;
                if (located.Pixels() is { } pixels)
                {
                    var (rgba, width, height) = Shrink(pixels.Rgba, pixels.Width, pixels.Height, maxSize);
                    found[name] = Textures.TempFile("totk-model-tex-", ".png", Textures.Png(rgba, width, height));
                }
                else missing[name] = $"can't decode {located.Details["format"]}";
            }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException or IOException or ArgumentException or IndexOutOfRangeException or InvalidOperationException)
            {
                missing[name] = e.Message;
            }
        });

        JsonObject result = new()
        {
            ["textures"] = new JsonObject([.. found.OrderBy(p => p.Key).Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))]),
            ["missing"] = new JsonObject([.. missing.OrderBy(p => p.Key).Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))]),
        };
        if (!all) return result;

        JsonObject described = [];
        foreach (string name in wanted)
        {
            JsonObject entry = details.TryGetValue(name, out var d) ? d : new JsonObject { ["source"] = "missing" };
            entry["albedo"] = albedo.Contains(name);
            entry["uses"] = new JsonArray([.. (uses.TryGetValue(name, out var list) ? list : [])
                .Select(use => (JsonNode)new JsonObject { ["material"] = use.Material, ["sampler"] = use.Sampler, ["animation"] = use.Animation })]);
            described[name] = entry;
        }

        result["order"] = new JsonArray([.. wanted.Select(name => (JsonNode)name)]);
        result["details"] = described;
        return result;
    }

    private sealed record Located(JsonObject Details, Func<(byte[] Rgba, int Width, int Height)?> Pixels);

    /// <summary>Where a texture is (an embedded BNTX, or the romfs's TexToGo folder), what it is, and its pixels when asked for.</summary>
    private static Located? Locate(CommandContext c, string name, List<byte[]> embedded)
    {
        foreach (byte[] bntx in embedded)
            if (BntxNames.ParseInfo(bntx).FirstOrDefault(t => t.Name == name) is { } info)
                return new Located(new JsonObject
                {
                    ["source"] = "bntx",
                    ["width"] = info.Width,
                    ["height"] = info.Height,
                    ["format"] = Textures.BntxFormatName(info.FormatId),
                    ["mips"] = info.MipCount,
                    ["layers"] = Math.Max(info.ArrayCount, 1),
                }, () => Textures.BntxPixels(bntx, name));

        if (c.Romfs.Length == 0) return null;
        foreach (string candidate in new[] { $"TexToGo/{name}.txtg", $"TexToGo/{name}.txtg.zs" })
        {
            string path = Path.Combine(c.Romfs, candidate.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) continue;
            byte[] data = c.Containers.Decompress(Archives.ReadShared(path), path).Data;
            TxtgFile txtg = TxtgFile.FromBytes(data);
            return new Located(new JsonObject
            {
                ["source"] = "txtg",
                ["path"] = Path.GetFullPath(path),
                ["romfsPath"] = candidate,
                ["width"] = txtg.Width,
                ["height"] = txtg.Height,
                ["format"] = txtg.FormatName,
                ["mips"] = txtg.MipCount,
                ["layers"] = Math.Max(txtg.LayerCount, 1),
            }, () => Textures.TxtgPixels(data));
        }

        return null;
    }

    /// <summary>Halves the picture, averaging each 2x2 block, until it fits <paramref name="maxSize"/>.</summary>
    private static (byte[] Rgba, int Width, int Height) Shrink(byte[] rgba, int width, int height, int maxSize = MaxTextureSize)
    {
        while (Math.Max(width, height) > maxSize && width > 1 && height > 1)
        {
            int w = width / 2, h = height / 2;
            byte[] smaller = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    for (int ch = 0; ch < 4; ch++)
                    {
                        int sum = rgba[((y * 2) * width + x * 2) * 4 + ch] + rgba[((y * 2) * width + x * 2 + 1) * 4 + ch]
                            + rgba[((y * 2 + 1) * width + x * 2) * 4 + ch] + rgba[((y * 2 + 1) * width + x * 2 + 1) * 4 + ch];
                        smaller[(y * w + x) * 4 + ch] = (byte)((sum + 2) / 4);
                    }

            (rgba, width, height) = (smaller, w, h);
        }

        return (rgba, width, height);
    }

    // ---- export-model <archive> [<path>] ----

    /// <summary>The BFRES without its compression, in a temp file.</summary>
    private static JsonNode ExportModel(CommandContext c)
    {
        var (model, _, logical, _) = Load(c);
        string name = BfresName(c, logical);
        return new JsonObject
        {
            ["path"] = Textures.TempFile("totk-model-", "-" + name, model.Bfres),
            ["name"] = name,
            ["compression"] = model.Description,
        };
    }

    /// <summary>The file's name as a plain BFRES: <c>Model.Name.bfres.mc</c> becomes <c>Model.Name.bfres</c>.</summary>
    private static string BfresName(CommandContext c, string logical)
    {
        string name = c.Env.StripCompressedSuffix(Path.GetFileName(logical.Replace('\\', '/')));
        int index = name.LastIndexOf(".bfres", StringComparison.OrdinalIgnoreCase);
        return string.Concat((index >= 0 ? name[..(index + ".bfres".Length)] : name + ".bfres").Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' ? ch : '_'));
    }

    // ---- import-model <archive> <path or ""> <bfres file> ----

    /// <summary>
    /// Replaces the model with a BFRES from disk, compressed the way the file it replaces was. The new file is read back
    /// before it is written, so one that wouldn't open again is never saved.
    /// </summary>
    private static JsonNode ImportModel(CommandContext c)
    {
        string archive = c.Arg(0);
        string internalPath = c.Arg(1);
        var (model, _, logical, _) = Load(c);
        ModelContainers containers = ModelContainers.For(c);

        // A picked file may itself be compressed, such as another .bfres.mc.
        string picked = c.Arg(2);
        byte[] bfres = containers.Unwrap(File.ReadAllBytes(picked), picked).Bfres;
        if (!bfres.AsSpan().StartsWith("FRES"u8)) throw new InvalidDataException($"{Path.GetFileName(picked)} is not a BFRES file.");
        ResFile imported;
        try
        {
            imported = BfresFile.Read(bfres);
        }
        catch (Exception e) when (e is BfresSharp.Errors.BfresFormatException or BfresSharp.Errors.BfresUnsupportedException or ArgumentException or IndexOutOfRangeException)
        {
            throw new InvalidDataException($"{Path.GetFileName(picked)} could not be read as a BFRES: {e.Message}", e);
        }

        byte[] stored = containers.Wrap(bfres, model, logical);
        if (!containers.Unwrap(stored, logical).Bfres.AsSpan().SequenceEqual(bfres))
            throw new InvalidDataException($"The model compressed as {model.Description} did not decompress to the same BFRES, so nothing was written.");

        if (internalPath.Length > 0) new Archives(c.Containers).WriteArchiveFileBytes(archive, internalPath, stored);
        else Archives.AtomicWrite(archive, stored);

        return new JsonObject
        {
            ["success"] = true,
            ["compression"] = model.Description,
            ["models"] = imported.Models.Count,
            ["size"] = stored.Length,
        };
    }

    // ---- set-load-attach-anim <archive> <path or ""> <on|off> ----

    /// <summary>
    /// Adds or removes <see cref="LoadAttachAnimFlag"/>. The model is written again in its compression; a MeshCodec model
    /// keeps its mesh section, and the result is read back and must have the same geometry before it is saved.
    /// </summary>
    private static JsonNode SetLoadAttachAnim(CommandContext c)
    {
        string archive = c.Arg(0), internalPath = c.Arg(1);
        bool on = c.Arg(2) switch
        {
            "on" => true,
            "off" => false,
            var other => throw new ArgumentException($"Expected on or off, not {other}."),
        };
        var (model, file, logical, _) = Load(c);
        if (file.ExternalFiles.ContainsKey(LoadAttachAnimFlag) == on)
            return new JsonObject { ["success"] = true, ["loadAttachAnim"] = on, ["changed"] = false };

        ModelGeometry.Result before = ModelGeometry.Build(file);
        if (on) file.ExternalFiles.Add(LoadAttachAnimFlag, new ExternalFile { Data = ReadOnlyMemory<byte>.Empty });
        else file.ExternalFiles.Remove(LoadAttachAnimFlag);

        byte[] bfres;
        try
        {
            bfres = BfresFile.Write(file);
        }
        catch (BfresSharp.Errors.BfresUnsupportedException e)
        {
            // The geometry isn't edited here, so a refusal means the file's own layout can't be written yet.
            throw new InvalidDataException(
                (file.ExternalFlags & ResFile.MeshSectionFlag) != 0
                    ? "This model can't be written back into its MeshCodec mesh section yet (some of its meshes share index data), so nothing was changed."
                    : $"This model can't be written back yet ({e.Message}), so nothing was changed.", e);
        }

        ModelContainers containers = ModelContainers.For(c);
        byte[] stored = containers.Wrap(bfres, model, logical);
        ResFile back = BfresFile.Read(containers.Unwrap(stored, logical).Bfres);
        ModelGeometry.Result after = ModelGeometry.Build(back);
        if (back.ExternalFiles.ContainsKey(LoadAttachAnimFlag) != on || !after.Geometry.AsSpan().SequenceEqual(before.Geometry) || !JsonNode.DeepEquals(after.Info, before.Info))
            throw new InvalidDataException("The model written back did not read the same, so nothing was saved.");

        if (internalPath.Length > 0) new Archives(c.Containers).WriteArchiveFileBytes(archive, internalPath, stored);
        else Archives.AtomicWrite(archive, stored);
        return new JsonObject { ["success"] = true, ["loadAttachAnim"] = on, ["changed"] = true, ["size"] = stored.Length };
    }
}
