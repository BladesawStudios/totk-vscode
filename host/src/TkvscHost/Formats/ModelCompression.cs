using McSharp;
using Tkvsc.Plugins;

namespace TkvscHost.Formats;

/// <summary>Tears of the Kingdom's MeshCodec packages (<c>.bfres.mc</c>), built in for every game since a package says what it is.</summary>
public sealed class MeshCodecCompression : IModelCompression
{
    public static readonly MeshCodecCompression Instance = new();

    public string Name => "MeshCodec";

    public bool IsCompressed(ReadOnlySpan<byte> data) => data.StartsWith("MCPK"u8);

    public byte[] Decompress(byte[] data, string logicalPath)
        => MeshCodec.DecompressMc(data, out McStatus status)
            ?? throw new InvalidDataException($"The MeshCodec package could not be decoded ({status}).");

    /// <remarks>
    /// A BFRES that says its geometry is in a mesh section, as BfresSharp writes one whose geometry is unchanged, gets the
    /// section of the file it replaces. The package is decoded again and must give back the file it was made from.
    /// </remarks>
    public byte[] Compress(byte[] bfres, byte[] original, string logicalPath)
    {
        if (!McEncoder.DeclaresMeshSection(bfres)) return McEncoder.CompressMc(bfres);

        if (IsCompressed(original) && McEncoder.FindFmshOffset(original) >= 0)
        {
            byte[] packed = McEncoder.Repack(original, bfres);
            if (MeshCodec.DecompressMc(packed) is { } back && back.AsSpan().StartsWith(bfres)) return packed;
        }

        throw new InvalidDataException("This model's geometry is in a MeshCodec mesh section that the file it replaces doesn't have, so it can't be written.");
    }
}

/// <summary>A model file as stored, unwrapped: the BFRES, and how to wrap a replacement the same way.</summary>
/// <param name="Bfres">The BFRES.</param>
/// <param name="Model">The model compression it was in, if any.</param>
/// <param name="ModelStored">The file as the model compression stored it (inside any zstd or Yaz0), for <see cref="IModelCompression.Compress"/>.</param>
/// <param name="Outer">The ordinary compression around it.</param>
public sealed record UnwrappedModel(byte[] Bfres, IModelCompression? Model, byte[] ModelStored, Unwrapped Outer)
{
    /// <summary>The layers, outermost first, for the viewer: "zstd", "MeshCodec", or "none".</summary>
    public string Description
    {
        get
        {
            List<string> layers = [];
            if (Outer.WasYaz0) layers.Add("Yaz0");
            if (Outer.WasZstd) layers.Add("zstd");
            if (Model is not null) layers.Add(Model.Name);
            return layers.Count == 0 ? "none" : string.Join(" + ", layers);
        }
    }
}

/// <summary>
/// Unwraps model files: a plugin's model compressions first, then MeshCodec, inside the game's ordinary compression
/// (zstd, Yaz0 or the plugin's backend).
/// </summary>
public sealed class ModelContainers(Containers containers, IReadOnlyList<IModelCompression> pluginCompressions)
{
    public static ModelContainers For(CommandContext c) => new(c.Containers, c.Plugin.ModelCompressions);

    public IReadOnlyList<IModelCompression> Compressions { get; } = [.. pluginCompressions, MeshCodecCompression.Instance];

    private IModelCompression? Find(ReadOnlySpan<byte> data)
    {
        foreach (IModelCompression compression in Compressions)
            if (compression.IsCompressed(data)) return compression;
        return null;
    }

    public UnwrappedModel Unwrap(byte[] stored, string logicalPath)
    {
        // A model compression's own header comes first; otherwise it may be inside the ordinary compression.
        Unwrapped outer = Find(stored) is null ? containers.Decompress(stored, logicalPath) : new Unwrapped(stored, false, false);
        IModelCompression? model = Find(outer.Data);
        byte[] bfres = model?.Decompress(outer.Data, logicalPath) ?? outer.Data;
        return new UnwrappedModel(bfres, model, outer.Data, outer);
    }

    /// <summary>A replacement BFRES wrapped the way <paramref name="like"/> was.</summary>
    public byte[] Wrap(byte[] bfres, UnwrappedModel like, string logicalPath)
    {
        byte[] data = like.Model?.Compress(bfres, like.ModelStored, logicalPath) ?? bfres;
        return like.Outer.WasZstd || like.Outer.WasYaz0 ? containers.Compress(data, logicalPath, like.Outer.WasZstd, like.Outer.WasYaz0) : data;
    }
}
