using BfresSharp;
using BfresSharp.Container;
using BfresSharp.Model;
using BfresSharp.Model.Animation;

namespace TkvscHost.Tests;

public class BfresAnimTextTests
{
    /// <summary>
    /// An anim file with a texture pattern stored as the game stores them, and a visibility animation whose curve's delta
    /// is a word YAML can't hold (a NaN with other bits), so a save that rewrote it would show.
    /// </summary>
    private static byte[] AnimFile()
    {
        var file = new ResFile
        {
            Name = "Tri.anim",
            Platform = BfresPlatform.Switch,
            Version = new BfresVersion(BfresPlatform.Switch, 0x00090000),
            Alignment = 0x0C,
            TargetAddressSize = 0x40,
        };
        file.MaterialAnims.Add("Tri_Color_ftp", new MaterialAnim
        {
            Name = "Tri_Color_ftp",
            FrameCount = 2,
            BindIndices = [ushort.MaxValue],
            TextureNames = ["Tri_Alb.0", "Tri_Alb.1", "Tri_Alb.2"],
            TextureBinds = [-1, -1, -1],
            Items = [new MaterialAnimItem
            {
                Name = "Mt",
                ShaderParamCurveIndex = ushort.MaxValue,
                TexturePatternCurveIndex = 0,
                VisualConstantIndex = ushort.MaxValue,
                VisualCurveIndex = ushort.MaxValue,
                BeginVisualConstantIndex = ushort.MaxValue,
                PatternAnimInfos = [new PatternAnimInfo { Name = "_a0", CurveIndex = 0, BeginConstant = ushort.MaxValue }],
                Curves = [new AnimCurve
                {
                    KeyType = AnimCurveKeyType.SByte,
                    CurveType = AnimCurveType.StepInt,
                    FrameType = AnimCurveFrameType.Byte,
                    EndFrame = 2,
                    Offset = BitConverter.Int32BitsToSingle(1),
                    Delta = BitConverter.Int32BitsToSingle(2),
                    Frames = [0, 1, 2],
                    Keys = [-1, 0, 1],
                }],
            }],
        });
        file.MaterialAnims.Add("Tri_fvm", new MaterialAnim
        {
            Name = "Tri_fvm",
            FrameCount = 2,
            BindIndices = [ushort.MaxValue],
            Items = [new MaterialAnimItem
            {
                Name = "Mt",
                ShaderParamCurveIndex = ushort.MaxValue,
                TexturePatternCurveIndex = ushort.MaxValue,
                VisualConstantIndex = 0,
                VisualCurveIndex = 0,
                BeginVisualConstantIndex = ushort.MaxValue,
                Curves = [new AnimCurve
                {
                    CurveType = AnimCurveType.StepBool,
                    FrameType = AnimCurveFrameType.Byte,
                    StartFrame = 1,
                    EndFrame = 2,
                    Scale = BitConverter.Int32BitsToSingle(1),
                    Delta = BitConverter.Int32BitsToSingle(-1),
                    Frames = [1, 2],
                    BoolKeys = [true, false],
                }],
            }],
        });
        return BfresFile.Write(file);
    }

    private static string Read(Workspace w, string path) => w.Run("read-disk", [path])["content"]!.GetValue<string>();

    private static void Write(Workspace w, string path, string text) => w.Run("write-disk", [path], text);

    [Fact]
    public void Texture_patterns_show_as_frames_and_textures_and_an_edit_is_saved()
    {
        using Workspace w = new();
        string path = w.Path("Tri.anim.bfres");
        File.WriteAllBytes(path, AnimFile());

        string text = Read(w, path);
        Assert.Contains("---\nname: Tri_Color_ftp", text);
        Assert.Contains("- {frame: 1, texture: Tri_Alb.1}", text);
        Assert.DoesNotContain("Tri_fvm", text);

        Write(w, path, text.Replace("{frame: 1, texture: Tri_Alb.1}", "{frame: 1, texture: Tri_Alb.9}"));

        ResFile saved = BfresFile.Read(File.ReadAllBytes(path));
        MaterialAnim pattern = saved.MaterialAnims["Tri_Color_ftp"];
        Assert.Equal(["Tri_Alb.0", "Tri_Alb.1", "Tri_Alb.2", "Tri_Alb.9"], pattern.TextureNames);
        Assert.Contains("- {frame: 1, texture: Tri_Alb.9}", Read(w, path));
        Assert.Equal(-1, BitConverter.SingleToInt32Bits(saved.MaterialAnims["Tri_fvm"].Items[0].Curves[0].Delta));
    }

    [Fact]
    public void Saving_the_text_unchanged_leaves_the_file_as_it_was()
    {
        using Workspace w = new();
        string path = w.Path("Tri.anim.bfres");
        byte[] original = AnimFile();
        File.WriteAllBytes(path, original);

        string text = Read(w, path);
        Assert.StartsWith("---\nname: Tri_Color_ftp", text);
        Write(w, path, text.Replace("materials:", "# A comment of my own.\nmaterials:"));

        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void A_new_document_adds_an_animation_and_a_deleted_one_is_removed()
    {
        using Workspace w = new();
        string path = w.Path("Tri.anim.bfres");
        File.WriteAllBytes(path, AnimFile());
        string text = Read(w, path);
        string copy = text[text.IndexOf("---\n", StringComparison.Ordinal)..].Replace("Tri_Color_ftp", "Tri_Blink_ftp");

        Write(w, path, text + copy);
        Assert.Equal(["Tri_Color_ftp", "Tri_fvm", "Tri_Blink_ftp"], BfresFile.Read(File.ReadAllBytes(path)).MaterialAnims.Keys);

        Write(w, path, text[..text.IndexOf("---\n", StringComparison.Ordinal)] + copy);
        Assert.Equal(["Tri_fvm", "Tri_Blink_ftp"], BfresFile.Read(File.ReadAllBytes(path)).MaterialAnims.Keys);
    }

    [Fact]
    public void A_bad_edit_is_refused_with_the_animation_it_is_in_and_nothing_is_written()
    {
        using Workspace w = new();
        string path = w.Path("Tri.anim.bfres");
        byte[] original = AnimFile();
        File.WriteAllBytes(path, original);
        string text = Read(w, path);

        InvalidDataException error = Assert.Throws<InvalidDataException>(() => Write(w, path, text.Replace("{frame: 2, texture: Tri_Alb.2}", "{frame: 1, texture: Tri_Alb.2}")));
        Assert.StartsWith("Animation 1:", error.Message);
        Assert.Throws<InvalidDataException>(() => Write(w, path, text + text[text.IndexOf("---\n", StringComparison.Ordinal)..]));
        Assert.Equal(original, File.ReadAllBytes(path));
    }
}
