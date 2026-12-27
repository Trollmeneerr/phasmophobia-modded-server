using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace PhasmoServer.Services;

/// <summary>
/// Decides when two map names are the same for a player: also in capitals, with other spaces, in full-width letters, with an
/// accent as a character of its own, or with something invisible in it.
/// The server runs without ICU (InvariantGlobalization), and string.Normalize then returns every text unchanged, without
/// an error. So the forms come from name-forms.txt, which gives the same answer on every system.
/// </summary>
public static class MapName
{
    private const int FirstSyllable = 0xAC00, Syllables = 11172, Leads = 0x1100, Vowels = 0x1161, Tails = 0x11A7, VowelCount = 21, TailCount = 28;
    private static readonly FrozenDictionary<char, string> Forms;
    private static readonly FrozenDictionary<char, byte> Classes;

    static MapName()
    {
        var forms = new Dictionary<char, string>();
        var classes = new Dictionary<char, byte>();
        using var from = new StreamReader(typeof(MapName).Assembly.GetManifestResourceStream("name-forms.txt")!);
        while (from.ReadLine() is { } line)
        {
            if (line.StartsWith('#')) continue;
            string[] parts = line.TrimStart('*').Split(' ');
            int first = int.Parse(parts[0], NumberStyles.HexNumber);
            string rest = string.Concat(parts.Skip(1).Select(p => (char)int.Parse(p, NumberStyles.HexNumber)));
            if (line[0] != '*') forms[(char)first] = rest;
            else foreach (char mark in rest) classes[mark] = (byte)first;
        }
        Forms = forms.ToFrozenDictionary();
        Classes = classes.ToFrozenDictionary();
    }

    /// <summary>
    /// Equal for names that are the same; only to compare, never to show. Characters are taken apart (NFKD) instead of put together
    /// (NFKC): names that are equal in one are equal in the other, and this needs no second table. Never throws, whatever is in the name.
    /// </summary>
    public static string Key(string name)
    {
        var apart = new List<char>(name.Length + 8);
        foreach (char c in name)
        {
            if (Forms.TryGetValue(c, out string? form)) apart.AddRange(form);
            else if (c - FirstSyllable is >= 0 and < Syllables) AddSyllable(apart, c - FirstSyllable);
            else apart.Add(c);
        }
        apart.RemoveAll(Invisible);
        SortMarks(apart);

        var key = new StringBuilder(apart.Count);
        foreach (char c in apart)
        {
            if (!char.IsWhiteSpace(c)) key.Append(char.ToUpperInvariant(c));
            else if (key.Length > 0 && key[^1] != ' ') key.Append(' ');
        }
        return key.ToString().TrimEnd(' ');
    }

    private static void AddSyllable(List<char> to, int syllable)
    {
        to.Add((char)(Leads + syllable / (VowelCount * TailCount)));
        to.Add((char)(Vowels + syllable % (VowelCount * TailCount) / TailCount));
        if (syllable % TailCount is > 0 and int tail) to.Add((char)(Tails + tail));
    }

    /// <summary>Marks on the same letter can be typed in any order. Those of one class stay in their order, as that can be seen.</summary>
    private static void SortMarks(List<char> text)
    {
        for (int i = 1; i < text.Count; i++)
        {
            int mark = Class(text[i]);
            for (int at = i; mark > 0 && at > 0 && Class(text[at - 1]) > mark; at--) (text[at - 1], text[at]) = (text[at], text[at - 1]);
        }
    }

    private static int Class(char c) => Classes.GetValueOrDefault(c);

    /// <summary>Control and format characters, and the few others that show nothing: joiners, empty letters, variation selectors.</summary>
    private static bool Invisible(char c) =>
        char.GetUnicodeCategory(c) == UnicodeCategory.Format || char.IsControl(c) && !char.IsWhiteSpace(c)
        || c is '\u034F' or '\u115F' or '\u1160' or '\u17B4' or '\u17B5' or (>= '\u180B' and <= '\u180F') or '\u2065' or '\u2800' or (>= '\uFE00' and <= '\uFE0F') or (>= '\uFFF0' and <= '\uFFF8');
}
