using System.Runtime.CompilerServices;
using ToolGood.Words.Pinyin;

namespace ResourceManager.App;

// Match adjacent syllables. Each Chinese character may be entered literally,
// as an initial, or as a syllable prefix. Ordinary substring search stays first.
internal sealed class ChineseSearch
{
    private static readonly ConditionalWeakTable<string, string[]> Pronunciations = new();
    private static readonly object ConvertGate = new();
    private static readonly Lazy<Task> Ready = new(() => Task.Run(() => Pronunciations.GetValue("资源", Convert)));
    internal static Task PrepareAsync() => Ready.Value;

    private readonly string literal;
    private readonly string spelling;
    internal Func<string, bool>? Alternate { get; }

    internal ChineseSearch(string? query)
    {
        literal = query?.Trim() ?? "";
        var text = literal.TrimStart('#', '＃');
        spelling = text.Any(char.IsAsciiLetter) && text.Length <= 256
            ? string.Concat(text.Where(ch => !Separator(ch))).ToUpperInvariant().Replace('Ü', 'V') : "";
        if (spelling.Length != 0) Alternate = Phonetic;
    }

    private static bool Han(char ch) => ch is >= '\u3400' and <= '\u9fff';
    private static bool Separator(char ch) => char.IsWhiteSpace(ch) || ch is '-' or '_' or '/' or '\\' or '·';
    private static string[] Convert(string text)
    {
        // The dictionary is initialized on first use. The cache holds no strong references
        // to old catalogs and never persists file names or tags on disk.
        string[] codes;
        lock (ConvertGate) codes = WordsHelper.GetPinyinList(text, false);
        if (codes.Length != text.Length) return [];
        for (var i = 0; i < codes.Length; i++)
            if (!Han(text[i])) codes[i] = string.Empty;
        return codes;
    }

    internal bool Matches(string? value) => literal.Length == 0 || value != null &&
        (value.Contains(literal, StringComparison.OrdinalIgnoreCase) || Phonetic(value));

    internal bool Phonetic(string value)
    {
        if (spelling.Length == 0 || string.IsNullOrEmpty(value) ||
            value.AsSpan().IndexOfAnyInRange('\u3400', '\u9fff') < 0) return false;
        var codes = Pronunciations.GetValue(value, Convert);
        if (codes.Length == 0) return false;

        // Descending update lets one character advance multiple possible prefixes without
        // using the same character twice. Chinese text in a mixed query must still match.
        Span<bool> matched = stackalloc bool[spelling.Length + 1];
        matched.Clear();
        matched[0] = true;
        var high = 0;
        for (var pos = 0; pos < value.Length; pos++)
        {
            var ch = value[pos];
            if (Separator(ch)) continue;
            var code = codes[pos].AsSpan();
            var next = 0;
            for (var i = high; i >= 0; --i)
            {
                if (!matched[i]) continue;
                if (i != 0) matched[i] = false;
                if (char.ToUpperInvariant(ch) == spelling[i])
                {
                    if (i + 1 == spelling.Length) return true;
                    matched[i + 1] = true;
                    next = Math.Max(next, i + 1);
                }
                for (var j = 0; j < code.Length && i + j < spelling.Length && char.ToUpperInvariant(code[j]) == spelling[i + j]; j++)
                {
                    if (i + j + 1 == spelling.Length) return true;
                    matched[i + j + 1] = true;
                    next = Math.Max(next, i + j + 1);
                }
            }
            high = next;
        }
        return false;
    }
}
