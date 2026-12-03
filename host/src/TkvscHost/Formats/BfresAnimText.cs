using System.Text;
using BfresSharp;
using BfresSharp.Errors;
using BfresSharp.Model;
using BfresSharp.Model.Animation;
using BfresSharp.Text;

namespace TkvscHost.Formats;

/// <summary>The texture pattern animations of a BFRES as YAML for the editor, and the edited YAML put back into the file.</summary>
/// <remarks>
/// Each material animation with a texture pattern is one YAML document in BfresSharp's readable form, after a line of
/// <c>---</c>. On saving, a document whose text is as it was read leaves its animation exactly as stored, so only what
/// was edited is written again. A document with a new name adds an animation and a missing one removes it; animations
/// without a texture pattern aren't shown and stay as they are.
/// </remarks>
public static class BfresAnimText
{
    private const string Separator = "---";

    private const string NoneYet = "# This file has no texture pattern animations yet.\n";

    public static bool HasPattern(MaterialAnim anim) => anim.Items.Any(item => item.PatternAnimInfos.Count > 0);

    public static string Read(byte[] bfres)
    {
        ResFile file = Parse(bfres);
        var text = new StringBuilder();
        List<MaterialAnim> shown = [.. file.MaterialAnims.Values.Where(HasPattern)];
        if (shown.Count == 0) text.Append(NoneYet);
        foreach (MaterialAnim anim in shown) text.Append(Separator).Append('\n').Append(Body(anim));
        return text.ToString();
    }

    /// <summary>The file with the edited animations, or <paramref name="original"/> itself when nothing changed.</summary>
    public static byte[] Write(byte[] original, string text)
    {
        ResFile file = Parse(original);
        Dictionary<string, string> before = file.MaterialAnims.Where(pair => HasPattern(pair.Value)).ToDictionary(pair => pair.Key, pair => Normal(Body(pair.Value)), StringComparer.Ordinal);
        HashSet<string> named = new(StringComparer.Ordinal);
        List<string> edited = [];
        int number = 0;
        foreach (string document in Documents(text))
        {
            number++;
            MaterialAnim parsed = Parse(document, null, number);
            string name = parsed.Name;
            if (name.Length == 0) throw new InvalidDataException($"Animation {number} needs a name.");
            if (!named.Add(name)) throw new InvalidDataException($"Animation {number}: there is already an animation named \"{name}\".");
            if (before.TryGetValue(name, out string? was) && was == Normal(document)) continue;

            // The animation it replaces tells an edited constant word from an edited float in the field-for-field form.
            if (file.MaterialAnims.ContainsKey(name)) file.MaterialAnims[name] = Parse(document, file.MaterialAnims[name], number);
            else file.MaterialAnims.Add(name, parsed);
            edited.Add(name);
        }

        List<string> removed = [.. before.Keys.Where(name => !named.Contains(name))];
        foreach (string name in removed) file.MaterialAnims.Remove(name);
        if (edited.Count == 0 && removed.Count == 0) return original;

        byte[] written;
        try
        {
            written = BfresFile.Write(file);
        }
        catch (Exception e) when (e is BfresFormatException or BfresUnsupportedException)
        {
            throw new InvalidDataException($"The BFRES could not be written: {e.Message}", e);
        }

        ResFile back = Parse(written);
        foreach (string name in edited)
        {
            if (!back.MaterialAnims.ContainsKey(name) || MaterialAnimYaml.ToYaml(back.MaterialAnims[name]) != MaterialAnimYaml.ToYaml(file.MaterialAnims[name]))
                throw new InvalidDataException($"\"{name}\" did not read back as written, so nothing was saved.");
        }

        return written;
    }

    private static ResFile Parse(byte[] bfres)
    {
        try
        {
            return BfresFile.Read(bfres);
        }
        catch (Exception e) when (e is BfresFormatException or BfresUnsupportedException)
        {
            throw new InvalidDataException($"The BFRES could not be read: {e.Message}", e);
        }
    }

    private static MaterialAnim Parse(string document, MaterialAnim? previous, int number)
    {
        try
        {
            return MaterialAnimYaml.FromYaml(document, previous);
        }
        catch (BfresFormatException e)
        {
            throw new InvalidDataException($"Animation {number}: {e.Message}", e);
        }
    }

    // An animation's YAML without BfresSharp's help comment, which would fill the top of every document.
    private static string Body(MaterialAnim anim)
    {
        string yaml = MaterialAnimYaml.ToYaml(anim);
        if (yaml.StartsWith(MaterialAnimYaml.Help, StringComparison.Ordinal)) yaml = yaml[MaterialAnimYaml.Help.Length..];
        return yaml.TrimEnd('\n') + "\n";
    }

    // The documents after each separator line, leaving out ones that hold nothing but comments.
    private static IEnumerable<string> Documents(string text)
    {
        var current = new StringBuilder();
        bool started = false;
        foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.TrimEnd() == Separator)
            {
                if (started && Normal(current.ToString()).Length > 0) yield return current.ToString();
                current.Clear();
                started = true;
                continue;
            }

            current.Append(raw).Append('\n');
        }

        if (!started && Normal(current.ToString()).Length > 0) throw new InvalidDataException("Each animation goes after a line of ---.");
        if (started && Normal(current.ToString()).Length > 0) yield return current.ToString();
    }

    // The lines that mean something, for telling whether a document was changed: no blank lines, comment lines or trailing spaces.
    private static string Normal(string document)
        => string.Join('\n', document.Replace("\r\n", "\n").Split('\n').Select(line => line.TrimEnd()).Where(line => line.Length > 0 && !line.TrimStart().StartsWith('#')));
}
