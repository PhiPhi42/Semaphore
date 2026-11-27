using System.Text.Json;
using Semaphore.Core;
using Semaphore.Core.Processes;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;

namespace Semaphore.Tests.Support;

/// <summary>Dossier temporaire supprimé à la fin du test (jamais les vraies données de ~/.claude).</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "semtests-" + Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public ClaudePaths Claude => new(System.IO.Path.Combine(Path, ".claude"));

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    /// <summary>Écrit un fichier (dossiers créés au besoin) et renvoie son chemin complet.</summary>
    public string Write(string relative, string content, DateTime? lastWriteUtc = null)
    {
        var full = System.IO.Path.Combine(Path, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        if (lastWriteUtc != null) File.SetLastWriteTimeUtc(full, lastWriteUtc.Value);
        return full;
    }

    public string WriteLines(string relative, IEnumerable<string> lines, DateTime? lastWriteUtc = null) =>
        Write(relative, string.Join("\n", lines) + "\n", lastWriteUtc);

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch (IOException) { }
    }
}

/// <summary>Horloge contrôlée ; le fuseau local est configurable.</summary>
public sealed class FakeTime : TimeProvider
{
    private readonly TimeZoneInfo _zone;

    public FakeTime(DateTimeOffset now, TimeSpan? localOffset = null)
    {
        Now = now;
        _zone = TimeZoneInfo.CreateCustomTimeZone("test", localOffset ?? TimeSpan.Zero, "test", "test");
    }

    public DateTimeOffset Now { get; set; }
    public override DateTimeOffset GetUtcNow() => Now;
    public override TimeZoneInfo LocalTimeZone => _zone;
}

/// <summary>Construit des lignes de transcription Claude Code (JSON compact, une ligne).</summary>
public static class Jsonl
{
    public static string Assistant(
        string? id, string? model = "claude-opus-4-7", long input = 0, long output = 0, long cacheRead = 0, long cacheCreation = 0,
        string? timestamp = null, string? stopReason = null, object[]? content = null, bool withUsage = true)
    {
        var message = new Dictionary<string, object?> { ["role"] = "assistant" };
        if (id != null) message["id"] = id;
        if (model != null) message["model"] = model;
        if (stopReason != null) message["stop_reason"] = stopReason;
        if (content != null) message["content"] = content;
        if (withUsage)
            message["usage"] = new Dictionary<string, long>
            {
                ["input_tokens"] = input,
                ["output_tokens"] = output,
                ["cache_read_input_tokens"] = cacheRead,
                ["cache_creation_input_tokens"] = cacheCreation
            };
        var root = new Dictionary<string, object?> { ["type"] = "assistant", ["message"] = message };
        if (timestamp != null) root["timestamp"] = timestamp;
        return JsonSerializer.Serialize(root);
    }

    public static object Text(string text) => new { type = "text", text };

    public static object ToolUse(string id, string name, object? input = null) =>
        new { type = "tool_use", id, name, input = input ?? new { } };

    public static string User(string text, string? timestamp = null, bool isMeta = false)
    {
        var root = new Dictionary<string, object?>
        {
            ["type"] = "user",
            ["message"] = new { role = "user", content = text }
        };
        if (timestamp != null) root["timestamp"] = timestamp;
        if (isMeta) root["isMeta"] = true;
        return JsonSerializer.Serialize(root);
    }

    public static string UserBlocks(object[] blocks, string? timestamp = null)
    {
        var root = new Dictionary<string, object?>
        {
            ["type"] = "user",
            ["message"] = new { role = "user", content = blocks }
        };
        if (timestamp != null) root["timestamp"] = timestamp;
        return JsonSerializer.Serialize(root);
    }

    public static string ToolResultLine(string toolUseId = "t1") =>
        UserBlocks([new { type = "tool_result", tool_use_id = toolUseId, content = "ok" }]);
}

public sealed record RunnerCall(string FileName, IReadOnlyList<string> Args, string? WorkingDirectory);

/// <summary>Faux IProcessRunner : enregistre les appels et répond via un gestionnaire.</summary>
public sealed class FakeRunner : IProcessRunner
{
    public List<RunnerCall> Calls { get; } = [];
    public List<RunnerCall> InteractiveCalls { get; } = [];
    public Func<RunnerCall, ProcessResult> Handler { get; set; } = _ => new ProcessResult(0, "", "");
    public int InteractiveExitCode { get; set; }

    public ProcessResult Run(string fileName, IReadOnlyList<string> args, string? workingDirectory = null, TimeSpan? timeout = null)
    {
        var call = new RunnerCall(fileName, args.ToList(), workingDirectory);
        Calls.Add(call);
        return Handler(call);
    }

    public int RunInteractive(string fileName, IReadOnlyList<string> args, string? workingDirectory = null)
    {
        InteractiveCalls.Add(new RunnerCall(fileName, args.ToList(), workingDirectory));
        return InteractiveExitCode;
    }
}

/// <summary>Faux ITmux pour tester SessionActions et SessionCatalog.</summary>
public sealed class FakeTmux : ITmux
{
    public bool IsAvailable { get; set; } = true;
    public bool InsideTmux { get; set; }
    public List<TmuxPane> Panes { get; } = [];
    public List<(string Session, string Name, string Dir, IReadOnlyList<string> Command)> Created { get; } = [];
    public List<(string Pane, string Text)> Sent { get; } = [];
    public List<(string Pane, string Text)> SentWithClear { get; } = [];
    public List<string> GoTargets { get; } = [];
    public string NextTarget { get; set; } = "sem:9";

    public int ListCalls { get; private set; }
    public Action<int>? OnListPanes { get; set; } // simule une fenêtre qui apparaît entre deux lectures
    public IReadOnlyList<TmuxPane> ListPanes()
    {
        ListCalls++;
        OnListPanes?.Invoke(ListCalls);
        return Panes.ToList();
    }
    public bool HasSession(string session) => Panes.Any(p => p.Session == session);

    public string CreateWindow(string session, string windowName, string workingDirectory, IReadOnlyList<string> command, int? index = null)
    {
        Created.Add((session, windowName, workingDirectory, command.ToList()));
        CreatedIndexes.Add(index);
        Operations.Add($"create:{(index is null ? "auto" : index.ToString())}:{windowName}");
        return index is null ? NextTarget : $"{session}:{index}";
    }

    public List<int?> CreatedIndexes { get; } = [];
    public List<(string From, string To)> Moves { get; } = [];
    public int Detaches { get; private set; }
    public void MoveWindow(string sourceTarget, string destinationTarget) { Moves.Add((sourceTarget, destinationTarget)); Operations.Add($"move:{sourceTarget}->{destinationTarget}"); }
    public void DetachClient() => Detaches++;

    public void SendLine(string paneId, string text, bool clearInputFirst = false)
    {
        Sent.Add((paneId, text));
        Operations.Add((clearInputFirst ? "clear+" : "") + "send:" + text);
        if (clearInputFirst) SentWithClear.Add((paneId, text));
        AfterSend?.Invoke();
    }
    public List<(string Pane, string Key)> Keys { get; } = [];
    public void SendKey(string paneId, string key)
    {
        Keys.Add((paneId, key));
        Operations.Add("key:" + key);
    }
    public void Go(string windowTarget) { GoTargets.Add(windowTarget); Operations.Add("go:" + windowTarget); }
    public List<(string Target, string Option, string Value)> WindowOptions { get; } = [];
    public List<string> Respawned { get; } = [];
    public List<string> Killed { get; } = [];
    public List<(string Target, string Name)> Renamed { get; } = [];
    public void RenameWindow(string windowTarget, string name) { Renamed.Add((windowTarget, name)); Operations.Add($"rename:{windowTarget}={name}"); }
    public string? CurrentSessionName { get; set; }
    public List<(string Session, string Hint)> StatusConfigs { get; } = [];
    public string? CurrentSession() => CurrentSessionName;
    public void ConfigureStatus(string session, string returnHint)
    {
        StatusConfigs.Add((session, returnHint));
        Operations.Add("status:" + returnHint);
    }
    public Action? AfterSend { get; set; }
    public List<string> Operations { get; } = []; // ordre des opérations : envois, fermetures
    public void KillWindow(string windowTarget) { Killed.Add(windowTarget); Operations.Add("kill:" + windowTarget); }
    public void RespawnPane(string paneId) => Respawned.Add(paneId);
    public void SetWindowOption(string windowTarget, string option, string value)
    {
        WindowOptions.Add((windowTarget, option, value));
        if (option == "@sem-name") // le vrai tmux relit @sem-name au prochain list-panes
            for (var i = 0; i < Panes.Count; i++)
                if (Panes[i].WindowTarget == windowTarget) Panes[i] = Panes[i] with { SemName = value };
    }
}

public sealed class FakeProcessTable : IProcessTable
{
    private readonly ProcessTree _tree;
    public FakeProcessTable(Dictionary<int, int> parents) => _tree = new ProcessTree(parents);
    public ProcessTree Snapshot() => _tree;
}

public static class Views
{
    public static SessionView Session(
        string sessionId = "11111111-aaaa-bbbb-cccc-000000000001", string name = "demo", string? cwd = null,
        string? windowName = null, string? tmuxTarget = null, string? paneId = null,
        bool alive = false, string? kind = null, int? pid = null) =>
        new()
        {
            Id = sessionId[..8],
            SessionId = sessionId,
            Name = name,
            Cwd = cwd,
            WindowName = windowName,
            TmuxTarget = tmuxTarget,
            TmuxPaneId = paneId,
            Alive = alive,
            Kind = kind,
            Pid = pid
        };
}
