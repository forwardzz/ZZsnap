using System.Text;
using ZZsnap.Models;

namespace ZZsnap.Services;

/// <summary>
/// OCR 文本智能排版器：消除 Windows.Media.Ocr 在中文单字之间插入的多余空格，
/// 同时保持英文单词、数字之间的正常单空格分隔。
/// </summary>
public static class OcrTextFormatter
{
    private const string TightNextPunctuation = ".,;:!?%)]}、。，；：！？》）】」』";
    private const string OpeningBrackets = "([{《【（「『";

    /// <summary>将同一行内的词按中英文混排规则拼接为自然文本。</summary>
    public static string FormatLine(IReadOnlyList<string> words)
    {
        if (words is null || words.Count == 0) return string.Empty;

        var builder = new StringBuilder();
        string? previous = null;

        for (int i = 0; i < words.Count; i++)
        {
            string? raw = words[i];
            if (string.IsNullOrWhiteSpace(raw)) continue;

            string current = raw.Trim();
            if (current.Length == 0) continue;

            if (previous is not null && NeedsSpace(previous, current))
            {
                builder.Append(' ');
            }

            builder.Append(current);
            previous = current;
        }

        return builder.ToString();
    }

    /// <summary>按阅读顺序合并多行文本，去除纯空白行及首尾多余空白。</summary>
    public static string FormatDocument(IReadOnlyList<OcrLineInfo> lines)
    {
        if (lines is null || lines.Count == 0) return string.Empty;

        var builder = new StringBuilder();
        for (int i = 0; i < lines.Count; i++)
        {
            OcrLineInfo? line = lines[i];
            if (line is null || string.IsNullOrWhiteSpace(line.Text)) continue;

            string trimmed = line.Text.Trim();
            if (trimmed.Length == 0) continue;

            if (builder.Length > 0) builder.Append(Environment.NewLine);
            builder.Append(trimmed);
        }

        return builder.ToString();
    }

    private static bool NeedsSpace(string previous, string next)
    {
        char left = previous[^1];
        char right = next[0];

        // 任一侧为 CJK 表意文字、假名或全角标点：中文/日文语境不插空格。
        if (IsCjk(left) || IsCjk(right)) return false;

        // 下一个词是紧贴前词的标点：不插空格。
        if (TightNextPunctuation.Contains(right)) return false;

        // 上一个词以开括号结尾：与后续内容紧贴。
        if (OpeningBrackets.Contains(left)) return false;

        // 英文单词/数字之间保留单个 ASCII 空格。
        return true;
    }

    private static bool IsCjk(char c)
    {
        return (c >= '\u4E00' && c <= '\u9FFF')
            || (c >= '\u3400' && c <= '\u4DBF')
            || (c >= '\uF900' && c <= '\uFAFF')
            || (c >= '\u3040' && c <= '\u30FF')
            || (c >= '\u3000' && c <= '\u303F')
            || (c >= '\uFF00' && c <= '\uFFEF');
    }
}
