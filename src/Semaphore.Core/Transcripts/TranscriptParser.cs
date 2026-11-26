using System.Text;
using System.Text.Json;

namespace Semaphore.Core.Transcripts;

/// <summary>Interprète les lignes d'une transcription Claude Code et alimente un <see cref="TranscriptState"/>.</summary>
public static class TranscriptParser
{
    private const int MaxTextLength = 4000;
    private const string HandbackTool = "SubagentHandback";

    private static readonly string[] IgnoredPrefixes =
    [
        "<command-name>", "<command-message>", "<command-args>", "<local-command", "<system-reminder>",
        "<task-notification", "[Request interrupted"
    ];

    private static readonly byte[] TypeAssistant = "\"type\":\"assistant\""u8.ToArray();
    private static readonly byte[] TypeUser = "\"type\":\"user\""u8.ToArray();
    private static readonly byte[] ToolResult = "\"type\":\"tool_result\""u8.ToArray();

    /// <summary>Traite une ligne JSON (UTF-8). Les lignes illisibles ou sans intérêt sont ignorées.</summary>
    public static void Apply(TranscriptState state, ReadOnlySpan<byte> line)
    {
        var isAssistant = line.IndexOf(TypeAssistant) >= 0;
        var isUser = !isAssistant && line.IndexOf(TypeUser) >= 0;
        if (!isAssistant && !isUser) return;
        if (isUser && line.IndexOf(ToolResult) >= 0) return; // résultat d'outil : jamais une question

        try
        {
            using var doc = JsonDocument.Parse(line.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            var type = GetString(root, "type");
            var at = ParseTimestamp(root);
            if (at is { } t)
            {
                state.FirstAt ??= t;
                if (state.LastAt is null || t > state.LastAt) state.LastAt = t;
            }

            if (type == "user") ApplyUser(state, root, at);
            else if (type == "assistant") ApplyAssistant(state, root);
        }
        catch (JsonException)
        {
            // ligne corrompue ou tronquée : ignorée
        }
    }

    private static void ApplyUser(TranscriptState state, JsonElement root, DateTimeOffset? at)
    {
        var text = ExtractQuestion(root);
        if (text is null) return;
        state.Turns.Add(new Turn { Question = text, At = at });
    }

    /// <summary>Renvoie le texte d'une vraie question de l'utilisateur, ou null (méta, outil, commande, rappel système).</summary>
    internal static string? ExtractQuestion(JsonElement root)
    {
        if (IsTrue(root, "isMeta") || IsTrue(root, "isCompactSummary") || root.TryGetProperty("toolUseResult", out _)) return null;
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return null;
        if (!message.TryGetProperty("content", out var content)) return null;

        string? text;
        if (content.ValueKind == JsonValueKind.String)
        {
            text = content.GetString();
        }
        else if (content.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var block in content.EnumerateArray())
            {
                var blockType = GetString(block, "type");
                if (blockType == "tool_result") return null;
                if (blockType == "text" && GetString(block, "text") is { } part)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(part);
                }
            }
            text = sb.ToString();
        }
        else return null;

        text = text?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        foreach (var prefix in IgnoredPrefixes)
            if (text.StartsWith(prefix, StringComparison.Ordinal)) return null;
        return text.Length > MaxTextLength ? text[..MaxTextLength] : text;
    }

    private static void ApplyAssistant(TranscriptState state, JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return;

        var id = GetString(message, "id");
        // Plusieurs lignes partagent le même message.id (un bloc par ligne) : usage compté une seule fois.
        var firstTime = id is null || state.SeenMessages.Add(id);

        var model = GetString(message, "model");
        if (firstTime && !string.IsNullOrEmpty(model) && !model.StartsWith('<')) state.Model = model;

        if (firstTime && message.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
        {
            var usage = ReadUsage(usageEl);
            if (!usage.IsZero)
            {
                state.Totals += usage;
                state.LastUsage = usage;
                state.Calls++;
                if (state.Turns.Count == 0) state.Turns.Add(new Turn());
                var turn = state.Turns[^1];
                turn.Tokens += usage;
                turn.Calls++;
            }
        }

        if (firstTime && GetString(message, "stop_reason") is { } stop) state.LastStopReason = stop;

        if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                switch (GetString(block, "type"))
                {
                    case "text":
                        if (GetString(block, "text") is { Length: > 0 } text) state.LastAssistantText = Truncate(text);
                        break;
                    case "tool_use":
                        var toolId = GetString(block, "id");
                        if (toolId != null && !state.SeenToolUses.Add(toolId)) break;
                        var name = GetString(block, "name") ?? "?";
                        state.Tools[name] = state.Tools.GetValueOrDefault(name) + 1;
                        if (name == HandbackTool && block.TryGetProperty("input", out var input) && GetString(input, "message") is { } report)
                            state.HandbackReport = Truncate(report);
                        break;
                }
            }
        }
    }

    internal static TokenCounts ReadUsage(JsonElement usage) => new(
        GetLong(usage, "input_tokens"),
        GetLong(usage, "output_tokens"),
        GetLong(usage, "cache_read_input_tokens"),
        GetLong(usage, "cache_creation_input_tokens"));

    internal static string? GetString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    internal static long GetLong(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    internal static DateTimeOffset? ParseTimestamp(JsonElement root) =>
        GetString(root, "timestamp") is { } s && DateTimeOffset.TryParse(s, null, System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
            ? t
            : null;

    private static bool IsTrue(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string Truncate(string s) => s.Length > MaxTextLength ? s[..MaxTextLength] : s;
}
