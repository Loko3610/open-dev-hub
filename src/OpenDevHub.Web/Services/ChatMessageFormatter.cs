using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenDevHub.Web.Services;

public enum ChatSegmentKind
{
    Markdown,
    Choices,
    HtmlMockup
}

public sealed record ChoiceQuestion(
    string Question,
    bool Multi,
    IReadOnlyList<string> Options);

public sealed record ChatMessageSegment(
    ChatSegmentKind Kind,
    string Content,
    IReadOnlyList<ChoiceQuestion>? Questions = null);

/// <summary>
/// Splits agent chat messages into safe HTML-rendered Markdown, interactive ```choices blocks,
/// and sandboxed ```html mockup previews.
/// </summary>
public static partial class ChatMessageFormatter
{
    public static IReadOnlyList<ChatMessageSegment> ParseSegments(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return [];

        var segments = new List<ChatMessageSegment>();
        var pos = 0;

        foreach (Match m in SpecialFenceRegex().Matches(raw))
        {
            if (m.Index > pos)
            {
                var before = raw[pos..m.Index];
                if (!string.IsNullOrWhiteSpace(before))
                    segments.Add(new ChatMessageSegment(ChatSegmentKind.Markdown, RenderMarkdownToSafeHtml(before)));
            }

            var lang = m.Groups[1].Value.ToLowerInvariant();
            var body = m.Groups[2].Value;

            if (lang == "choices" && TryParseChoices(body, out var questions))
            {
                segments.Add(new ChatMessageSegment(ChatSegmentKind.Choices, body, questions));
            }
            else if (lang is "html" or "htm" or "mockup" &&
                     (body.Contains("<!doctype", StringComparison.OrdinalIgnoreCase) ||
                      body.Contains("<html", StringComparison.OrdinalIgnoreCase)))
            {
                segments.Add(new ChatMessageSegment(ChatSegmentKind.HtmlMockup, body));
            }
            else
            {
                segments.Add(new ChatMessageSegment(ChatSegmentKind.Markdown, RenderMarkdownToSafeHtml(m.Value)));
            }

            pos = m.Index + m.Length;
        }

        if (pos < raw.Length)
        {
            var tail = raw[pos..];
            if (!string.IsNullOrWhiteSpace(tail))
                segments.Add(new ChatMessageSegment(ChatSegmentKind.Markdown, RenderMarkdownToSafeHtml(tail)));
        }

        return segments;
    }

    public static string RenderMarkdownToSafeHtml(string markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return "";

        var sb = new StringBuilder();
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var inCodeBlock = false;
        var codeLang = "";
        var codeBuf = new StringBuilder();
        var inUl = false;
        var inOl = false;

        void CloseLists()
        {
            if (inUl) { sb.Append("</ul>"); inUl = false; }
            if (inOl) { sb.Append("</ol>"); inOl = false; }
        }

        foreach (var rawLine in lines)
        {
            if (rawLine.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                CloseLists();
                if (!inCodeBlock)
                {
                    inCodeBlock = true;
                    codeLang = WebUtility.HtmlEncode(rawLine.TrimStart()[3..].Trim());
                    codeBuf.Clear();
                }
                else
                {
                    inCodeBlock = false;
                    var langAttr = string.IsNullOrEmpty(codeLang) ? "" : $" data-lang=\"{codeLang}\"";
                    sb.Append($"<pre class=\"odh-md-pre\"{langAttr}><code>{WebUtility.HtmlEncode(codeBuf.ToString().TrimEnd('\n'))}</code></pre>");
                }
                continue;
            }

            if (inCodeBlock)
            {
                codeBuf.AppendLine(rawLine);
                continue;
            }

            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                CloseLists();
                sb.Append("<div class=\"odh-md-gap\"></div>");
                continue;
            }

            // Headings
            var heading = HeadingRegex().Match(trimmed);
            if (heading.Success)
            {
                CloseLists();
                var level = Math.Clamp(heading.Groups[1].Value.Length, 1, 4);
                sb.Append($"<h{level} class=\"odh-md-h\">{FormatInline(heading.Groups[2].Value)}</h{level}>");
                continue;
            }

            // Unordered list
            var ul = UnorderedListRegex().Match(rawLine);
            if (ul.Success)
            {
                if (inOl) { sb.Append("</ol>"); inOl = false; }
                if (!inUl) { sb.Append("<ul class=\"odh-md-list\">"); inUl = true; }
                sb.Append($"<li>{FormatInline(ul.Groups[1].Value)}</li>");
                continue;
            }

            // Ordered list
            var ol = OrderedListRegex().Match(rawLine);
            if (ol.Success)
            {
                if (inUl) { sb.Append("</ul>"); inUl = false; }
                if (!inOl) { sb.Append("<ol class=\"odh-md-list\">"); inOl = true; }
                sb.Append($"<li>{FormatInline(ol.Groups[1].Value)}</li>");
                continue;
            }

            // Blockquote
            if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                CloseLists();
                sb.Append($"<blockquote class=\"odh-md-quote\">{FormatInline(trimmed[2..])}</blockquote>");
                continue;
            }

            CloseLists();
            sb.Append($"<div class=\"odh-md-line\">{FormatInline(rawLine)}</div>");
        }

        CloseLists();
        if (inCodeBlock)
            sb.Append($"<pre class=\"odh-md-pre\"><code>{WebUtility.HtmlEncode(codeBuf.ToString().TrimEnd('\n'))}</code></pre>");

        return sb.ToString();
    }

    private static string FormatInline(string text)
    {
        // Encode everything first so raw HTML in agent output cannot execute
        var encoded = WebUtility.HtmlEncode(text);

        // Protect inline code spans from bold/italic formatting
        var codePlaceholders = new List<string>();
        encoded = InlineCodeRegex().Replace(encoded, m =>
        {
            var idx = codePlaceholders.Count;
            codePlaceholders.Add($"<code class=\"odh-md-code\">{m.Groups[1].Value}</code>");
            return $"\u0000CODE{idx}\u0000";
        });

        // Links (http/https only)
        encoded = LinkRegex().Replace(encoded, m =>
        {
            var label = m.Groups[1].Value;
            var url = m.Groups[2].Value;
            return $"<a href=\"{url}\" target=\"_blank\" rel=\"noopener noreferrer\" class=\"odh-md-link\">{label}</a>";
        });

        // Bold, italic, strikethrough
        encoded = BoldRegex().Replace(encoded, "<strong>$1</strong>");
        encoded = ItalicRegex().Replace(encoded, "<em>$1</em>");
        encoded = StrikeRegex().Replace(encoded, "<del>$1</del>");

        for (var i = 0; i < codePlaceholders.Count; i++)
            encoded = encoded.Replace($"\u0000CODE{i}\u0000", codePlaceholders[i], StringComparison.Ordinal);

        return encoded;
    }

    private static bool TryParseChoices(string json, out IReadOnlyList<ChoiceQuestion> questions)
    {
        questions = [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("questions", out var qArr) || qArr.ValueKind != JsonValueKind.Array)
                return false;

            var list = new List<ChoiceQuestion>();
            foreach (var q in qArr.EnumerateArray())
            {
                var title = q.TryGetProperty("question", out var tEl) ? tEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(title)) continue;
                var multi = q.TryGetProperty("multi", out var mEl) && mEl.ValueKind == JsonValueKind.True;
                var opts = new List<string>();
                if (q.TryGetProperty("options", out var oArr) && oArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var o in oArr.EnumerateArray())
                    {
                        var val = o.GetString();
                        if (!string.IsNullOrWhiteSpace(val)) opts.Add(val);
                    }
                }
                if (opts.Count > 0)
                    list.Add(new ChoiceQuestion(title, multi, opts));
            }

            if (list.Count == 0) return false;
            questions = list;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"```(choices|html|htm|mockup)[ \t]*\r?\n([\s\S]*?)```", RegexOptions.IgnoreCase)]
    private static partial Regex SpecialFenceRegex();

    [GeneratedRegex(@"^(#{1,4})\s+(.+)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^\s*[-*]\s+(.+)$")]
    private static partial Regex UnorderedListRegex();

    [GeneratedRegex(@"^\s*\d+\.\s+(.+)$")]
    private static partial Regex OrderedListRegex();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\((https?://[^)\s]+)\)")]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"\*\*(.+?)\*\*")]
    private static partial Regex BoldRegex();

    [GeneratedRegex(@"(?<!\*)\*([^*]+?)\*(?!\*)")]
    private static partial Regex ItalicRegex();

    [GeneratedRegex(@"~~(.+?)~~")]
    private static partial Regex StrikeRegex();
}
