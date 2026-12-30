using System.Text;
using System.Text.Json;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

/// <summary>
/// Removes the literal values explicitly configured for an agent from provider output.
/// Environment values are read only from secret-like names in AgentConfig.EnvVars,
/// never from process.env; ordinary values such as PATH and HOME remain untouched.
/// </summary>
public static class CredentialRedactor
{
    private const int MinimumValueLength = 8;
    public static CredentialRedactionScope For(AgentConfig agent)
    {
        var values = new[] { ("CUSTOM_API_KEY", agent.CustomApiKey) }
            .Concat(agent.EnvVars.Where(pair => IsSecretLikeName(pair.Key))
                .Select(pair => (pair.Key, pair.Value)))
            .Select(pair => (Name: pair.Item1, Value: pair.Item2.Trim()))
            .Where(pair => pair.Value.Length >= MinimumValueLength)
            .GroupBy(pair => pair.Value, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();

        var variants = new List<CredentialVariant>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, value) in values)
        {
            AddVariant(value, name);
            var escaped = JsonSerializer.Serialize(value)[1..^1];
            AddVariant(escaped, name);
            try { AddVariant(Uri.EscapeDataString(value), name); }
            catch (UriFormatException) { }

            var multiline = value.Replace("\r\n", "\n").Replace('\r', '\n');
            AddVariant(multiline, name);
            AddVariant(multiline.Replace("\n", "\r\n"), name);
            AddVariant(JsonSerializer.Serialize(multiline)[1..^1], name);
            AddVariant(multiline.TrimEnd('\n'), name);
        }

        return new CredentialRedactionScope(variants
            .OrderByDescending(variant => variant.Value.Length)
            .ThenBy(variant => variant.Name, StringComparer.Ordinal)
            .Select(variant => (variant.Value, variant.Name))
            .ToArray());

        void AddVariant(string value, string name)
        {
            if (value.Length >= MinimumValueLength && seen.Add(value))
                variants.Add(new CredentialVariant(value, name));
        }
    }

    public static AgentStreamEvent Redact(AgentStreamEvent evt, CredentialRedactionScope scope) =>
        scope.IsEmpty ? evt : evt with
        {
            Text = scope.Redact(evt.Text),
            ToolInput = scope.Redact(evt.ToolInput),
            ToolOutput = scope.Redact(evt.ToolOutput)
        };

    public static string Redact(string? text, AgentConfig agent) => For(agent).Redact(text) ?? string.Empty;

    private static bool IsSecretLikeName(string name)
    {
        var normalized = name.Trim().ToUpperInvariant();
        return normalized.Contains("KEY", StringComparison.Ordinal) ||
               normalized.Contains("TOKEN", StringComparison.Ordinal) ||
               normalized.Contains("SECRET", StringComparison.Ordinal) ||
               normalized.Contains("PASSWORD", StringComparison.Ordinal) ||
               normalized.Contains("PASSWD", StringComparison.Ordinal) ||
               normalized.Contains("CREDENTIAL", StringComparison.Ordinal) ||
               normalized.Contains("AUTH", StringComparison.Ordinal);
    }

    internal sealed record CredentialVariant(string Value, string Name);
}

public sealed class CredentialRedactionScope
{
    private readonly string[] _values;
    private readonly string[] _labels;

    internal CredentialRedactionScope(IReadOnlyList<(string Value, string Name)> variants)
    {
        _values = variants.Select(variant => variant.Value).ToArray();
        _labels = variants.Select(variant => $"[redacted credential:{variant.Name}]").ToArray();
    }
    internal bool IsEmpty => _values.Length == 0;

    public string? Redact(string? text)
    {
        if (string.IsNullOrEmpty(text) || IsEmpty) return text;
        StringBuilder? output = null;
        var cursor = 0;
        while (cursor < text.Length)
        {
            var match = FindNext(text, cursor);
            if (match.Index < 0)
            {
                if (output is null) return text;
                output.Append(text, cursor, text.Length - cursor);
                break;
            }

            output ??= new StringBuilder(text.Length);
            output.Append(text, cursor, match.Index - cursor);
            output.Append(_labels[match.Variant]);
            cursor = match.Index + _values[match.Variant].Length;
        }
        return output?.ToString() ?? text;
    }

    public string RedactDelta(string delta, StringBuilder carry)
    {
        if (IsEmpty && carry.Length == 0) return delta;
        var combined = carry.Length == 0 ? delta : carry.Append(delta).ToString();
        carry.Clear();
        if (combined.Length == 0) return string.Empty;

        var lastCompleteMatchEnd = 0;
        var cursor = 0;
        while (true)
        {
            var next = FindNext(combined, cursor);
            if (next.Index < 0) break;
            var valueLength = _values[next.Variant].Length;
            if (next.Index + valueLength > combined.Length) break;
            lastCompleteMatchEnd = next.Index + valueLength;
            cursor = lastCompleteMatchEnd;
        }

        var safeEnd = combined.Length - LongestSuffixPrefix(combined);
        if (lastCompleteMatchEnd > safeEnd) safeEnd = combined.Length;
        carry.Append(combined[safeEnd..]);
        return Redact(combined[..safeEnd]) ?? string.Empty;
    }

    public string Flush(StringBuilder carry)
    {
        var remaining = carry.ToString();
        carry.Clear();
        return Redact(remaining) ?? string.Empty;
    }

    private (int Index, int Variant) FindNext(string text, int startAt)
    {
        var bestIndex = -1;
        var bestVariant = -1;
        for (var i = 0; i < _values.Length; i++)
        {
            var index = text.IndexOf(_values[i], startAt, StringComparison.Ordinal);
            if (index >= 0 && (bestIndex < 0 || index < bestIndex))
            {
                bestIndex = index;
                bestVariant = i;
            }
        }
        return (bestIndex, bestVariant);
    }

    private int LongestSuffixPrefix(string text)
    {
        var longest = 0;
        for (var i = 0; i < _values.Length; i++)
        {
            var maxPrefix = Math.Min(text.Length, _values[i].Length - 1);
            for (var length = maxPrefix; length > longest; length--)
            {
                if (text.AsSpan(text.Length - length).Equals(
                        _values[i].AsSpan(0, length), StringComparison.Ordinal))
                {
                    longest = length;
                    break;
                }
            }
        }
        return longest;
    }
}
