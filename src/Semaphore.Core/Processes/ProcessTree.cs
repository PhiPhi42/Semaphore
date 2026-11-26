namespace Semaphore.Core.Processes;

/// <summary>Instantané de l'arbre des processus (pid → ppid).</summary>
public sealed class ProcessTree
{
    private readonly Dictionary<int, int> _parents;

    public ProcessTree(Dictionary<int, int> parents) => _parents = parents;

    public bool Exists(int pid) => _parents.ContainsKey(pid);

    /// <summary>Le processus lui-même puis ses ancêtres, jusqu'à la racine.</summary>
    public IEnumerable<int> SelfAndAncestors(int pid)
    {
        var guard = 0;
        while (_parents.TryGetValue(pid, out var parent) && guard++ < 256)
        {
            yield return pid;
            if (parent == pid || parent <= 0) yield break;
            pid = parent;
        }
    }

    /// <summary>Analyse la sortie de <c>ps -A -o pid=,ppid=</c>.</summary>
    public static ProcessTree Parse(string psOutput)
    {
        var map = new Dictionary<int, int>();
        foreach (var line in psOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length >= 2 && int.TryParse(parts[0], out var pid) && int.TryParse(parts[1], out var ppid))
                map[pid] = ppid;
        }
        return new ProcessTree(map);
    }
}

public interface IProcessTable
{
    ProcessTree Snapshot();
}

public sealed class PsProcessTable : IProcessTable
{
    private readonly IProcessRunner _runner;

    public PsProcessTable(IProcessRunner runner) => _runner = runner;

    public ProcessTree Snapshot()
    {
        var result = _runner.Run("ps", ["-A", "-o", "pid=,ppid="]);
        return result.Success ? ProcessTree.Parse(result.StdOut) : new ProcessTree(new Dictionary<int, int>());
    }
}
