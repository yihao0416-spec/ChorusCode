using System.Text.Json;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

/// <summary>
/// Shared per-process stream state and terminal/exit policy. Subclasses only parse protocol lines.
/// Drivers are singletons; one parser instance belongs to exactly one process attempt.
/// </summary>
internal abstract class CliStreamParser
{
    private HashSet<string>? _sessionIds;
    private HashSet<string>? _toolCallIds;

    protected bool EmittedText { get; private set; }
    public bool SawTextOrTool { get; private set; }
    public string Stderr { get; private set; } = string.Empty;

    private bool SawTerminal { get; set; }
    private bool SawError { get; set; }

    protected virtual bool DeduplicateToolCalls => false;

    protected abstract void Parse(string line, List<AgentStreamEvent> output);

    public void OnLine(string line, List<AgentStreamEvent> output)
    {
        Parse(line, output);

        var write = 0;
        for (var read = 0; read < output.Count; read++)
        {
            var evt = output[read];
            if (evt.Kind == AgentEventKind.SessionStarted && !string.IsNullOrEmpty(evt.SessionId) &&
                !(_sessionIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(evt.SessionId))
                continue;

            if (DeduplicateToolCalls && evt.Kind == AgentEventKind.ToolCall &&
                !string.IsNullOrEmpty(evt.ToolCallId) &&
                !(_toolCallIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(evt.ToolCallId))
                continue;

            switch (evt.Kind)
            {
                case AgentEventKind.TextDelta:
                    EmittedText = true;
                    if (!string.IsNullOrEmpty(evt.Text)) SawTextOrTool = true;
                    break;
                case AgentEventKind.ToolCall:
                case AgentEventKind.ToolResult:
                    SawTextOrTool = true;
                    break;
                case AgentEventKind.TurnCompleted:
                    SawTerminal = true;
                    break;
                case AgentEventKind.Error:
                    SawTerminal = true;
                    SawError = true;
                    break;
            }

            output[write++] = evt;
        }

        if (write < output.Count)
            output.RemoveRange(write, output.Count - write);
    }

    public void OnExit(int exitCode, string stderr, string label, List<AgentStreamEvent> output)
    {
        Stderr = stderr;
        if (exitCode != 0 && !SawError)
        {
            var text = string.IsNullOrWhiteSpace(stderr) ? $"{label} 异常退出 (code={exitCode})" : stderr;
            output.Add(new AgentStreamEvent(AgentEventKind.Error, Text: text));
        }
        else if (exitCode == 0 && !SawTerminal)
            output.Add(new AgentStreamEvent(AgentEventKind.TurnCompleted));
    }
}

internal sealed class JsonLineParser(Action<JsonElement, List<AgentStreamEvent>> parse, bool deduplicateTools = false) : CliStreamParser
{
    protected override bool DeduplicateToolCalls => deduplicateTools;
    protected override void Parse(string line, List<AgentStreamEvent> output)
    {
        if (!CliJson.TryParseObject(line, out var doc)) return;
        using (doc) parse(doc.RootElement, output);
    }

    public static List<AgentStreamEvent> ParseLine(string line, Action<JsonElement, List<AgentStreamEvent>> parse)
    {
        var results = new List<AgentStreamEvent>();
        new JsonLineParser(parse).Parse(line, results);
        return results;
    }
}

/// <summary>
/// Type-safe JSON readers and event helpers shared by stream-json drivers.
/// </summary>
internal static class CliJson
{
    internal static void AddSession(this List<AgentStreamEvent> results, string? sessionId)
    {
        if (!string.IsNullOrEmpty(sessionId))
            results.Add(new AgentStreamEvent(AgentEventKind.SessionStarted, SessionId: sessionId));
    }

    public static bool TryParseObject(string? line, out JsonDocument doc)
    {
        doc = null!;
        if (string.IsNullOrWhiteSpace(line)) return false;

        try
        {
            var parsed = JsonDocument.Parse(line);
            if (parsed.RootElement.ValueKind == JsonValueKind.Object)
            {
                doc = parsed;
                return true;
            }
            parsed.Dispose();
        }
        catch (JsonException)
        {
            // Malformed lines are handled by the caller's fallback policy.
        }
        return false;
    }

    public static bool TryProp(this JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out value))
            return true;
        value = default;
        return false;
    }

    public static string? Str(this JsonElement obj, string name) =>
        obj.TryProp(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static string? Text(this JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => value.GetRawText()
    };

    public static string? TextOf(this JsonElement obj, string name) =>
        obj.TryProp(name, out var value) ? value.Text() : null;

    public static string? ErrorText(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Object
            ? value.Str("message") ?? value.GetRawText()
            : value.Text();

    public static int? Int(this JsonElement obj, string name) =>
        obj.TryProp(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var result) ? result : null;

    public static double? Double(this JsonElement obj, string name) =>
        obj.TryProp(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var result) ? result : null;

    public static bool Bool(this JsonElement obj, string name) =>
        obj.TryProp(name, out var value) && value.ValueKind == JsonValueKind.True;

    public static void AddText(
        this List<AgentStreamEvent> output,
        AgentEventKind kind,
        string? text,
        bool startsThinkingBlock = false)
    {
        if (!string.IsNullOrEmpty(text))
        {
            output.Add(new AgentStreamEvent(kind, Text: text)
            {
                StartsThinkingBlock = startsThinkingBlock
            });
        }
    }
}
