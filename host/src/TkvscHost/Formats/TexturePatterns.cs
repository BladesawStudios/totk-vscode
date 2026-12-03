using System.Text.Json.Nodes;
using BfresSharp;
using BfresSharp.Model;
using BfresSharp.Model.Animation;

namespace TkvscHost.Formats;

/// <summary>
/// Texture pattern animations: a material's sampler switched between the textures an animation lists, by frame.
/// </summary>
/// <remarks>
/// Tears of the Kingdom keeps them as material animations (<c>..._ftp</c>) in the model's companion
/// <c>Prefix.anim.bfres.zs</c>, not in the model: <c>Model/Animal_Bass.Bass.bfres.mc</c> goes with
/// <c>Model/Animal_Bass.anim.bfres.zs</c>. Most pick a variant (a frame for each colour); some play.
/// </remarks>
public static class TexturePatterns
{
    /// <summary>A pattern animation and the file it came from.</summary>
    public sealed record Pattern(string Name, string Source, int FrameCount, bool Loop, List<string> Textures, List<Track> Tracks);

    /// <summary>One sampler of one material: from each key's frame, the texture at <see cref="Key.Index"/>.</summary>
    public sealed record Track(string Material, string Sampler, List<Key> Keys);

    public readonly record struct Key(float Frame, int Index);

    /// <summary>
    /// The files that may hold the model's patterns: the model's own, then its companion <c>Prefix.anim</c> file beside
    /// it (a project's copy) or, failing that, in the romfs's <c>Model</c> folder.
    /// </summary>
    public static List<(string Source, ResFile File)> Sources(CommandContext c, ResFile model, string diskPath, bool insideArchive)
    {
        List<(string, ResFile)> sources = [(Path.GetFileName(diskPath), model)];
        if (CompanionPath(c, diskPath, insideArchive) is not { } companion) return sources;
        try
        {
            byte[] data = c.Containers.Decompress(Archives.ReadShared(companion), companion).Data;
            if (data.AsSpan().StartsWith("FRES"u8)) sources.Add((Path.GetFileName(companion), BfresFile.Read(data)));
        }
        catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException or IndexOutOfRangeException
            or BfresSharp.Errors.BfresFormatException or BfresSharp.Errors.BfresUnsupportedException)
        {
            Console.Error.WriteLine($"{companion}: {e.Message}");
        }

        return sources;
    }

    /// <summary>Where the model's companion <c>Prefix.anim</c> file is: beside it (a project's copy), or else in the romfs's <c>Model</c> folder.</summary>
    public static string? CompanionPath(CommandContext c, string diskPath, bool insideArchive)
    {
        if (insideArchive) return null;
        string fileName = Path.GetFileName(diskPath);
        int dot = fileName.IndexOf('.');
        if (dot <= 0) return null;
        string prefix = fileName[..dot];
        if (fileName.StartsWith(prefix + ".anim.", StringComparison.OrdinalIgnoreCase)) return null;

        List<string> folders = [Path.GetDirectoryName(Path.GetFullPath(diskPath)) ?? ""];
        if (c.Romfs.Length > 0) folders.Add(Path.Combine(c.Romfs, "Model"));
        return folders.Where(Directory.Exists)
            .SelectMany(folder => new[] { ".anim.bfres.zs", ".anim.bfres" }.Select(suffix => Path.GetFullPath(Path.Combine(folder, prefix + suffix))))
            .FirstOrDefault(File.Exists);
    }

    /// <summary>The pattern animations that change a material of <paramref name="materials"/>, with only those materials' tracks.</summary>
    public static List<Pattern> Read(IEnumerable<(string Source, ResFile File)> sources, IReadOnlySet<string> materials)
    {
        List<Pattern> patterns = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var (source, file) in sources)
            foreach (var (name, anim) in file.MaterialAnims.Concat(file.TexPatternAnims))
            {
                List<Track> tracks = [];
                foreach (MaterialAnimItem item in anim.Items)
                {
                    if (!materials.Contains(item.Name)) continue;
                    foreach (PatternAnimInfo info in item.PatternAnimInfos)
                        if (Keys(item, info, anim.TextureNames.Count) is { Count: > 0 } keys)
                            tracks.Add(new Track(item.Name, info.Name, keys));
                }

                if (tracks.Count > 0 && seen.Add(anim.Name.Length > 0 ? anim.Name : name))
                    patterns.Add(new Pattern(anim.Name.Length > 0 ? anim.Name : name, source, Math.Max(anim.FrameCount, 0), anim.Loop, anim.TextureNames, tracks));
            }

        return patterns;
    }

    // A step curve's keys (an integer curve keeps its offset as an integer in the float's bits), or a constant from frame 0.
    private static List<Key> Keys(MaterialAnimItem item, PatternAnimInfo info, int textureCount)
    {
        List<Key> keys = [];
        if (info.CurveIndex >= 0 && info.CurveIndex < item.Curves.Count)
        {
            AnimCurve curve = item.Curves[info.CurveIndex];
            if (curve.CurveType != AnimCurveType.StepInt) return keys;
            for (int i = 0; i < curve.Frames.Length; i++)
                if (KeyValue(curve, i) is int index && index >= 0 && index < textureCount) keys.Add(new Key(curve.Frames[i], index));
        }
        else if (info.BeginConstant < item.Constants.Count)
        {
            int index = item.Constants[info.BeginConstant].AsInt32;
            if (index >= 0 && index < textureCount) keys.Add(new Key(0, index));
        }

        return keys;
    }

    // An integer curve adds its offset, kept as an integer in the float's bits. A compressed one (Switch 2) keeps
    // unsigned steps of its scale from its offset, both as floats.
    private static int? KeyValue(AnimCurve curve, int i)
    {
        if (curve.IsCompressed)
        {
            int width = curve.KeyType switch { AnimCurveKeyType.Int16 => 2, AnimCurveKeyType.SByte => 1, _ => 4 };
            byte[] data = curve.CompressedKeyData;
            if ((i + 1) * width > data.Length) return null;
            uint step = width switch
            {
                1 => data[i],
                2 => BitConverter.ToUInt16(data, i * 2),
                _ => BitConverter.ToUInt32(data, i * 4),
            };
            return width == 4 ? (int)step : (int)Math.Round(step * (double)curve.Scale + curve.Offset);
        }

        int offset = BitConverter.SingleToInt32Bits(curve.Offset);
        if (curve.IntKeys.Length > 0) return i < curve.IntKeys.Length ? curve.IntKeys[i] + offset : null;
        return i < curve.Keys.Length ? (int)MathF.Round(curve.Keys[i]) + offset : null;
    }

    public static JsonArray ToJson(List<Pattern> patterns) => [.. patterns.Select(p => (JsonNode)new JsonObject
    {
        ["name"] = p.Name,
        ["source"] = p.Source,
        ["frameCount"] = p.FrameCount,
        ["loop"] = p.Loop,
        ["textures"] = new JsonArray([.. p.Textures.Select(t => (JsonNode)t)]),
        ["tracks"] = new JsonArray([.. p.Tracks.Select(t => (JsonNode)new JsonObject
        {
            ["material"] = t.Material,
            ["sampler"] = t.Sampler,
            ["keys"] = new JsonArray([.. t.Keys.Select(k => (JsonNode)new JsonArray(k.Frame, k.Index))]),
        })]),
    })];
}
