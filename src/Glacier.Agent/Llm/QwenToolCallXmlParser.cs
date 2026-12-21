namespace Glacier.Agent.Llm;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Qwen4 native XML <c>&lt;tool_call&gt;&lt;function=NAME&gt;&lt;parameter=K&gt;V&lt;/parameter&gt;&lt;/function&gt;&lt;/tool_call&gt;</c>
/// and Qwen3 JSON fallback parser, streaming partial-tag filter, and RFC 8259 UTF-16 surrogate-pair
/// JSON sanitizer matching <c>Glacier.Engine/src/strix_server.cpp</c>.
/// </summary>
internal static class QwenToolCallXmlParser
{
    public const string OpenTag = "<tool_call>";
    public const string CloseTag = "</tool_call>";

    internal readonly record struct ParsedCall(string Id, string Name, JsonNode? Args);

    /// <summary>
    /// Strips <c>&lt;think&gt;...&lt;/think&gt;</c> blocks as well as leading prompt-injected
    /// <c>...&lt;/think&gt;</c> prefixes (when the chat template opens <c>&lt;think&gt;</c> in the prompt).
    /// </summary>
    public static string StripThinkPrefix(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        int closeThink = text.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        int toolIdx = text.IndexOf(OpenTag, StringComparison.Ordinal);
        if (closeThink >= 0 && (toolIdx < 0 || closeThink < toolIdx))
            return text[(closeThink + 8)..].TrimStart();

        return text;
    }

    /// <summary>
    /// Parses all <c>&lt;tool_call&gt;...&lt;/tool_call&gt;</c> blocks from <paramref name="rawText"/>
    /// (supporting both Qwen4 XML and Qwen3 JSON fallback) and returns clean prose without XML tags.
    /// </summary>
    public static (string CleanContent, List<ParsedCall> Calls) ExtractToolCalls(string rawText, int idStart = 1)
    {
        var calls = new List<ParsedCall>();
        if (string.IsNullOrEmpty(rawText))
            return (string.Empty, calls);

        var clean = new StringBuilder(rawText.Length);
        int pos = 0;
        int idx = idStart;

        while (pos < rawText.Length)
        {
            int t0 = rawText.IndexOf(OpenTag, pos, StringComparison.Ordinal);
            if (t0 < 0)
            {
                clean.Append(rawText, pos, rawText.Length - pos);
                break;
            }

            if (t0 > pos)
                clean.Append(rawText, pos, t0 - pos);

            int innerStart = t0 + OpenTag.Length;
            int t1 = rawText.IndexOf(CloseTag, innerStart, StringComparison.Ordinal);
            if (t1 < 0)
            {
                int fnEnd = rawText.IndexOf("</function>", innerStart, StringComparison.Ordinal);
                if (fnEnd < 0)
                {
                    clean.Append(rawText, t0, rawText.Length - t0);
                    break;
                }
                t1 = fnEnd + 11;
                pos = t1;
            }
            else
            {
                pos = t1 + CloseTag.Length;
            }

            string inner = rawText.Substring(innerStart, t1 - innerStart);
            ParseInnerBlock(inner, calls, ref idx);
        }

        return (clean.ToString().Trim(), calls);
    }

    internal static void ParseInnerBlock(string inner, List<ParsedCall> calls, ref int idx)
    {
        // Format A: Qwen4 Native XML (<function=NAME><parameter=KEY>\nVAL\n</parameter></function>)
        int fpos = 0;
        bool parsedXml = false;
        while (fpos < inner.Length)
        {
            int f0 = inner.IndexOf("<function=", fpos, StringComparison.Ordinal);
            if (f0 < 0) break;
            int fgt = inner.IndexOf('>', f0 + 10);
            if (fgt < 0) break;

            string fnName = inner.Substring(f0 + 10, fgt - (f0 + 10)).Trim();
            int fend = inner.IndexOf("</function>", fgt + 1, StringComparison.Ordinal);
            string fnBody = fend >= 0
                ? inner.Substring(fgt + 1, fend - (fgt + 1))
                : inner[(fgt + 1)..];
            fpos = fend >= 0 ? (fend + 11) : inner.Length;

            var argsObj = new JsonObject();
            int pcur = 0;
            while (pcur < fnBody.Length)
            {
                int p0 = fnBody.IndexOf("<parameter=", pcur, StringComparison.Ordinal);
                if (p0 < 0) break;
                int pgt = fnBody.IndexOf('>', p0 + 11);
                if (pgt < 0) break;

                string pName = fnBody.Substring(p0 + 11, pgt - (p0 + 11)).Trim();
                int pend = fnBody.IndexOf("</parameter>", pgt + 1, StringComparison.Ordinal);
                if (pend < 0) break;

                string pVal = fnBody.Substring(pgt + 1, pend - (pgt + 1));
                pcur = pend + 12;

                // Strip template wrapper newlines: <parameter=k>\n{v}\n</parameter>
                if (pVal.Length > 0 && pVal[0] == '\n') pVal = pVal[1..];
                if (pVal.Length > 0 && pVal[^1] == '\n') pVal = pVal[..^1];
                if (pVal.Length > 0 && pVal[^1] == '\r') pVal = pVal[..^1];

                if (!string.IsNullOrEmpty(pName))
                    argsObj[pName] = ParseParameterJsonValue(pVal);
            }

            if (!string.IsNullOrEmpty(fnName))
            {
                calls.Add(new ParsedCall($"call_xml_{idx++}", fnName, argsObj));
                parsedXml = true;
            }
        }

        if (parsedXml)
            return;

        // Format B: Qwen3 JSON fallback ({"name": "...", "arguments": {...}})
        string trimmed = inner.Trim();
        if (trimmed.StartsWith('{'))
        {
            JsonNode? parsed = TryParseJsonBalanced(trimmed);
            if (parsed is JsonObject obj)
            {
                string? fnName = obj["name"]?.GetValue<string>() ?? obj["tool"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(fnName))
                {
                    JsonNode? argsNode = null;
                    if (obj["arguments"] is { } rawArgsNode)
                    {
                        if (rawArgsNode is JsonValue jv && jv.TryGetValue<string>(out string? argsStr))
                        {
                            argsNode = TryParseJsonBalanced(argsStr) ?? new JsonObject();
                        }
                        else
                        {
                            argsNode = rawArgsNode.DeepClone();
                        }
                    }

                    calls.Add(new ParsedCall($"call_xml_{idx++}", fnName, argsNode ?? new JsonObject()));
                }
            }
        }
    }

    private static JsonNode? ParseParameterJsonValue(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.Equals("true", StringComparison.Ordinal)) return JsonValue.Create(true);
        if (trimmed.Equals("false", StringComparison.Ordinal)) return JsonValue.Create(false);
        if (trimmed.Equals("null", StringComparison.Ordinal)) return null;

        if ((trimmed.StartsWith('{') && trimmed.EndsWith('}')) ||
            (trimmed.StartsWith('[') && trimmed.EndsWith(']')))
        {
            JsonNode? structured = TryParseJsonBalanced(trimmed);
            if (structured is not null)
                return structured;
        }

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lVal) &&
            !(trimmed.Length > 1 && trimmed[0] == '0'))
        {
            return JsonValue.Create(lVal);
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double dVal) &&
            double.IsFinite(dVal) &&
            (trimmed.Contains('.') || trimmed.Contains('e') || trimmed.Contains('E')))
        {
            return JsonValue.Create(dVal);
        }

        return JsonValue.Create(raw);
    }

    /// <summary>
    /// Returns the length of the longest suffix of <paramref name="buffer"/> that is a proper prefix of <paramref name="tag"/>.
    /// </summary>
    public static int PartialTagSuffixLen(string buffer, string tag)
    {
        if (string.IsNullOrEmpty(buffer) || string.IsNullOrEmpty(tag) || tag.Length <= 1)
            return 0;

        int maxK = Math.Min(buffer.Length, tag.Length - 1);
        for (int k = maxK; k >= 1; k--)
        {
            if (MemoryExtensions.SequenceEqual(buffer.AsSpan(buffer.Length - k, k), tag.AsSpan(0, k)))
                return k;
        }
        return 0;
    }

    /// <summary>
    /// Extracts and parses the first balanced JSON object/value from <paramref name="input"/>
    /// (respecting quoted strings and escaped characters) while sanitizing unpaired UTF-16 surrogates
    /// and preserving valid RFC 8259 surrogate pairs.
    /// </summary>
    public static JsonNode? TryParseJsonBalanced(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        string sanitized = SanitizeLoneSurrogates(input);
        try
        {
            int start = sanitized.IndexOf('{');
            if (start >= 0)
            {
                int end = FindMatchingBrace(sanitized, start, '{', '}');
                if (end >= start)
                {
                    return JsonNode.Parse(sanitized.Substring(start, end - start + 1));
                }
            }

            return JsonNode.Parse(sanitized);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Replaces unpaired <c>\uD800..\uDFFF</c> JSON escapes with <c>\uFFFD</c> while preserving
    /// valid RFC 8259 UTF-16 surrogate pairs (<c>\uD800..\uDBFF\uDC00..\uDFFF</c>).
    /// </summary>
    public static string SanitizeLoneSurrogates(string json)
    {
        if (string.IsNullOrEmpty(json) || !json.Contains("\\u", StringComparison.OrdinalIgnoreCase))
            return json;

        StringBuilder? sb = null;
        int i = 0;
        while (i < json.Length)
        {
            if (json[i] == '\\' && i + 1 < json.Length)
            {
                char esc = json[i + 1];
                if ((esc == 'u' || esc == 'U') && i + 5 < json.Length && TryParseHex4(json.AsSpan(i + 2, 4), out ushort u1))
                {
                    if (u1 is >= 0xD800 and <= 0xDBFF)
                    {
                        if (i + 11 < json.Length && json[i + 6] == '\\' && (json[i + 7] == 'u' || json[i + 7] == 'U') &&
                            TryParseHex4(json.AsSpan(i + 8, 4), out ushort u2) &&
                            u2 is >= 0xDC00 and <= 0xDFFF)
                        {
                            sb?.Append(json, i, 12);
                            i += 12;
                            continue;
                        }

                        sb ??= new StringBuilder(json.Length).Append(json, 0, i);
                        sb.Append("\\ufffd");
                        i += 6;
                        continue;
                    }

                    if (u1 is >= 0xDC00 and <= 0xDFFF)
                    {
                        sb ??= new StringBuilder(json.Length).Append(json, 0, i);
                        sb.Append("\\ufffd");
                        i += 6;
                        continue;
                    }
                }

                // Consume two-character escape (including \\ before uXXXX) so it cannot be re-parsed!
                sb?.Append(json, i, 2);
                i += 2;
                continue;
            }

            sb?.Append(json[i]);
            i++;
        }

        return sb?.ToString() ?? json;
    }

    private static int FindMatchingBrace(string s, int openPos, char openCh, char closeCh)
    {
        int depth = 0;
        bool inStr = false;
        for (int i = openPos; i < s.Length; i++)
        {
            char c = s[i];
            if (inStr)
            {
                if (c == '\\')
                {
                    i++;
                    continue;
                }
                if (c == '"')
                    inStr = false;
            }
            else
            {
                if (c == '"')
                    inStr = true;
                else if (c == openCh)
                    depth++;
                else if (c == closeCh)
                {
                    depth--;
                    if (depth == 0)
                        return i;
                }
            }
        }
        return -1;
    }

    private static bool TryParseHex4(ReadOnlySpan<char> hex, out ushort value)
    {
        value = 0;
        for (int i = 0; i < 4; i++)
        {
            char c = hex[i];
            int digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'f' => c - 'a' + 10,
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => -1
            };
            if (digit < 0) return false;
            value = (ushort)((value << 4) | digit);
        }
        return true;
    }
}

/// <summary>
/// Stateful streaming filter matching <c>StreamCtx</c> in <c>Glacier.Engine/src/strix_server.cpp</c>.
/// Emits prose immediately while holding back only proper prefixes of <c>&lt;tool_call&gt;</c>
/// and suppressing <c>&lt;tool_call&gt;...&lt;/tool_call&gt;</c> XML bodies until parsed.
/// </summary>
internal sealed class StreamingToolCallContentFilter
{
    private readonly StringBuilder _holdBuf = new(128);
    private readonly StringBuilder _xmlInnerBuf = new(512);
    private readonly List<QwenToolCallXmlParser.ParsedCall> _calls = [];
    private bool _inToolCall;
    private int _nextCallId = 1;

    public IReadOnlyList<QwenToolCallXmlParser.ParsedCall> ToolCalls => _calls;

    public string? ProcessChunk(string delta)
    {
        if (string.IsNullOrEmpty(delta))
            return null;

        _holdBuf.Append(delta);
        StringBuilder? proseOut = null;

        while (_holdBuf.Length > 0)
        {
            string current = _holdBuf.ToString();
            if (_inToolCall)
            {
                int endP = current.IndexOf(QwenToolCallXmlParser.CloseTag, StringComparison.Ordinal);
                if (endP < 0)
                {
                    int keep = Math.Min(current.Length, QwenToolCallXmlParser.CloseTag.Length - 1);
                    int flushLen = current.Length - keep;
                    if (flushLen > 0)
                    {
                        _xmlInnerBuf.Append(current, 0, flushLen);
                        _holdBuf.Remove(0, flushLen);
                    }
                    break;
                }

                _xmlInnerBuf.Append(current, 0, endP);
                QwenToolCallXmlParser.ParseInnerBlock(_xmlInnerBuf.ToString(), _calls, ref _nextCallId);
                _xmlInnerBuf.Clear();
                _holdBuf.Remove(0, endP + QwenToolCallXmlParser.CloseTag.Length);
                _inToolCall = false;
            }
            else
            {
                int startP = current.IndexOf(QwenToolCallXmlParser.OpenTag, StringComparison.Ordinal);
                if (startP >= 0)
                {
                    if (startP > 0)
                    {
                        proseOut ??= new StringBuilder();
                        proseOut.Append(current, 0, startP);
                    }
                    _xmlInnerBuf.Clear();
                    _holdBuf.Remove(0, startP + QwenToolCallXmlParser.OpenTag.Length);
                    _inToolCall = true;
                }
                else
                {
                    int keep = QwenToolCallXmlParser.PartialTagSuffixLen(current, QwenToolCallXmlParser.OpenTag);
                    int emitLen = current.Length - keep;
                    if (emitLen > 0)
                    {
                        proseOut ??= new StringBuilder();
                        proseOut.Append(current, 0, emitLen);
                        _holdBuf.Remove(0, emitLen);
                    }
                    break;
                }
            }
        }

        return proseOut is { Length: > 0 } ? proseOut.ToString() : null;
    }

    public string? FlushRemainingProse()
    {
        if (_inToolCall)
        {
            if (_holdBuf.Length > 0)
            {
                _xmlInnerBuf.Append(_holdBuf);
                _holdBuf.Clear();
            }
            string inner = _xmlInnerBuf.ToString();
            int fnEnd = inner.IndexOf("</function>", StringComparison.Ordinal);
            if (fnEnd >= 0)
            {
                QwenToolCallXmlParser.ParseInnerBlock(inner[..(fnEnd + 11)], _calls, ref _nextCallId);
            }
            _xmlInnerBuf.Clear();
            _inToolCall = false;
            return null;
        }

        if (_holdBuf.Length == 0)
            return null;

        string tail = _holdBuf.ToString();
        _holdBuf.Clear();
        return tail;
    }
}
