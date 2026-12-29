using System.Text;
using System.Text.RegularExpressions;

namespace Pulot.Services;

/// <summary>Turns a token stream into speakable sentences as soon as each one is complete.</summary>
public sealed partial class SentenceChunker
{
    private const int LongRun = 180; // split at a comma rather than wait forever for a period
    private readonly StringBuilder _buffer = new();

    public IEnumerable<string> Push(string token)
    {
        _buffer.Append(token);
        while (true)
        {
            var text = _buffer.ToString();
            var match = Boundary().Match(text);
            var cut = match.Success ? match.Index + match.Length : 0;
            if (cut == 0 && text.Length > LongRun) cut = text.LastIndexOf(", ", StringComparison.Ordinal) + 1;
            if (cut == 0) yield break;

            _buffer.Remove(0, cut);
            var sentence = Clean(text[..cut]);
            if (sentence.Length > 0) yield return sentence;
        }
    }

    public string? Flush()
    {
        var rest = Clean(_buffer.ToString());
        _buffer.Clear();
        return rest.Length > 0 ? rest : null;
    }

    private static string Clean(string s) => Unspeakable().Replace(s, "").Trim();

    // End punctuation counts only once whitespace follows it, so "3.5" is not split.
    [GeneratedRegex(@"[.!?…]+[""')\]]*\s+|\n+")]
    private static partial Regex Boundary();

    [GeneratedRegex(@"[*_#`~]|\p{Cs}|\p{So}")]
    private static partial Regex Unspeakable();
}
