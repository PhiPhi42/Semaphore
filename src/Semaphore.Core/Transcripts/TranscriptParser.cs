using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Semaphore.Core.Transcripts;

/// <summary>Interprète les lignes d'une transcription Claude Code et alimente un <see cref="TranscriptState"/>.</summary>
public static class TranscriptParser
{
    private const int MaxTextLength = 4000;
    private const string HandbackTool = "SubagentHandback";
    private const string AskTool = "AskUserQuestion";
    private const int MaxArtifactStrings = 2000;

    private static readonly string[] IgnoredPrefixes =
    [
        "<command-name>", "<command-message>", "<command-args>", "<local-command", "<system-reminder>",
        "<task-notification", "[Request interrupted"
    ];

    private static readonly byte[] TypeAssistant = "\"type\":\"assistant\""u8.ToArray();
    private static readonly byte[] TypeUser = "\"type\":\"user\""u8.ToArray();
    private static readonly byte[] ToolResult = "\"type\":\"tool_result\""u8.ToArray();
    private static readonly byte[] TimestampKey = "\"timestamp\":\""u8.ToArray();
    private static readonly byte[] ArtifactMarker = "claude.ai/"u8.ToArray();
    private static readonly byte[] ArtifactWord = "artifact"u8.ToArray();

    // https://claude.ai/artifact/<id>, https://claude.ai/public/artifacts/<id>… : le segment après « artifact(s)/ » est l'identifiant.
    private static readonly Regex ArtifactUrl = new(
        @"https://claude\.ai/(?:[A-Za-z0-9_.~%-]+/)*?artifacts?/(?<id>[A-Za-z0-9_-]{6,})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    // [titre](url) : le titre est celui du lien markdown qui précède l'URL.
    private static readonly Regex ArtifactTitled = new(
        @"\[(?<title>[^\]\r\n]{1,120})\]\(\s*<?(?<url>https://claude\.ai/(?:[A-Za-z0-9_.~%-]+/)*?artifacts?/[A-Za-z0-9_-]{6,})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    /// <summary>Traite une ligne JSON (UTF-8). Les lignes illisibles ou sans intérêt sont ignorées.</summary>
    public static void Apply(TranscriptState state, ReadOnlySpan<byte> line)
    {
        var isAssistant = line.IndexOf(TypeAssistant) >= 0;
        var isUser = !isAssistant && line.IndexOf(TypeUser) >= 0;
        if (!isAssistant && !isUser) return;
        if (isUser && line.IndexOf(ToolResult) >= 0)
        {
            ApplyToolResult(state, line); // résultat d'outil : jamais une question
            return;
        }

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
                state.NoteEntry(t);
            }

            if (type == "user") ApplyUser(state, root, at);
            else if (type == "assistant") ApplyAssistant(state, root, at);
            if (line.IndexOf(ArtifactMarker) >= 0 && line.IndexOf(ArtifactWord) >= 0) CollectArtifacts(state, root);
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
        state.PendingChoice = null; // un vrai message de l'utilisateur : la conversation a continué, la question n'est plus en attente
    }

    /// <summary>
    /// Résultat d'outil : jamais une question, mais il avance la transcription, répond à une question <c>AskUserQuestion</c> en attente
    /// et peut contenir un lien d'artefact. La ligne n'est analysée que si l'un de ces cas est possible (les résultats d'outils sont parfois énormes).
    /// </summary>
    private static void ApplyToolResult(TranscriptState state, ReadOnlySpan<byte> line)
    {
        if (QuickTimestamp(line) is { } at) state.NoteEntry(at);

        var answers = state.PendingChoice is { } pending && line.IndexOf(Encoding.UTF8.GetBytes(pending.ToolUseId)) >= 0;
        var artifacts = line.IndexOf(ArtifactMarker) >= 0 && line.IndexOf(ArtifactWord) >= 0;
        if (!answers && !artifacts) return;

        try
        {
            using var doc = JsonDocument.Parse(line.ToArray());
            var root = doc.RootElement;
            if (answers && state.PendingChoice is { } choice && AnswersToolUse(root, choice.ToolUseId)) state.PendingChoice = null;
            if (artifacts) CollectArtifacts(state, root);
        }
        catch (JsonException)
        {
            // ligne corrompue ou tronquée : ignorée
        }
    }

    private static bool AnswersToolUse(JsonElement root, string toolUseId)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return false;
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return false;
        foreach (var block in content.EnumerateArray())
            if (GetString(block, "type") == "tool_result" && GetString(block, "tool_use_id") == toolUseId) return true;
        return false;
    }

    /// <summary>Horodatage de premier niveau d'une ligne sans l'analyser entièrement (les guillemets d'un texte imbriqué sont échappés, jamais confondus).</summary>
    internal static DateTimeOffset? QuickTimestamp(ReadOnlySpan<byte> line)
    {
        var start = line.IndexOf(TimestampKey);
        if (start < 0) return null;
        var value = line[(start + TimestampKey.Length)..];
        var end = value.IndexOf((byte)'"');
        if (end <= 0 || end > 40) return null;
        return DateTimeOffset.TryParse(Encoding.UTF8.GetString(value[..end]), null, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;
    }

    /// <summary>Relève les liens d'artefacts dans toutes les chaînes de la ligne (texte, résultat d'outil, résultat structuré).</summary>
    private static void CollectArtifacts(TranscriptState state, JsonElement root)
    {
        var seen = 0;
        Walk(root);

        void Walk(JsonElement el)
        {
            if (seen >= MaxArtifactStrings) return;
            switch (el.ValueKind)
            {
                case JsonValueKind.String:
                    seen++;
                    if (el.GetString() is { Length: > 0 } text) ScanText(state, text);
                    break;
                case JsonValueKind.Array:
                    foreach (var item in el.EnumerateArray()) Walk(item);
                    break;
                case JsonValueKind.Object:
                    foreach (var property in el.EnumerateObject()) Walk(property.Value);
                    break;
            }
        }
    }

    internal static void ScanText(TranscriptState state, string text)
    {
        if (!text.Contains("artifact", StringComparison.Ordinal)) return;
        try
        {
            var titles = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match m in ArtifactTitled.Matches(text))
                if (ArtifactUrl.Match(m.Groups["url"].Value) is { Success: true } u) titles.TryAdd(u.Groups["id"].Value, m.Groups["title"].Value.Trim());
            foreach (Match m in ArtifactUrl.Matches(text))
            {
                var id = m.Groups["id"].Value;
                state.AddArtifact(new ArtifactLink(id, m.Value, titles.GetValueOrDefault(id)));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // texte pathologique : ignoré
        }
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

    private static void ApplyAssistant(TranscriptState state, JsonElement root, DateTimeOffset? at)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return;

        var id = GetString(message, "id");
        // Plusieurs lignes partagent le même message.id (un bloc par ligne) : usage compté une seule fois.
        var firstTime = id is null || state.SeenMessages.Add(id);
        // Un autre message de l'assistant après la question : Claude a continué, la question n'est plus en attente.
        if (firstTime && state.PendingChoice is not null && id != state.PendingChoiceMessageId) state.PendingChoice = null;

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
                        if (name == AskTool && toolId != null && block.TryGetProperty("input", out var ask) && ReadChoice(toolId, at, ask) is { } choice)
                        {
                            state.PendingChoice = choice;
                            state.PendingChoiceMessageId = id;
                        }
                        break;
                }
            }
        }
    }

    /// <summary>Lit l'entrée d'un tool_use <c>AskUserQuestion</c> : <c>questions[]</c> avec <c>question</c>, <c>header</c>, <c>multiSelect</c>, <c>options[]</c> (<c>label</c>, <c>description</c>).</summary>
    internal static PendingChoice? ReadChoice(string toolUseId, DateTimeOffset? at, JsonElement input)
    {
        if (!input.TryGetProperty("questions", out var questions) || questions.ValueKind != JsonValueKind.Array) return null;
        var count = questions.GetArrayLength();
        if (count == 0) return null;
        var first = questions[0];
        var options = new List<AskOption>();
        if (first.TryGetProperty("options", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var option in list.EnumerateArray())
                if (GetString(option, "label") is { Length: > 0 } label) options.Add(new AskOption(label, GetString(option, "description")));
        var multi = first.TryGetProperty("multiSelect", out var m) && m.ValueKind == JsonValueKind.True;
        return new PendingChoice(toolUseId, at, GetString(first, "header"), GetString(first, "question") ?? "", options, multi, count);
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
