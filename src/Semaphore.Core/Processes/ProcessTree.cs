using System.Globalization;

namespace Semaphore.Core.Processes;

/// <summary>Informations complémentaires d'un processus (ps lstart / comm), quand elles sont disponibles.</summary>
public sealed record ProcInfo(string? Start, string? Comm);

/// <summary>Instantané de l'arbre des processus (pid → ppid).</summary>
public sealed class ProcessTree
{
    private static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(2);

    /// <summary>Format de la date de démarrage (celui de <c>ps -o lstart</c>), partagé par tous les fournisseurs de processus.</summary>
    public const string StartFormat = "ddd MMM d HH:mm:ss yyyy";

    private readonly Dictionary<int, int> _parents;
    private readonly Dictionary<int, ProcInfo> _info;
    private readonly Func<int, ProcInfo?>? _resolveInfo;
    private readonly HashSet<int> _resolved = [];

    /// <param name="resolveInfo">Complète à la demande les informations d'un processus (Windows : date de démarrage, coûteuse à lire pour tous les processus).</param>
    public ProcessTree(Dictionary<int, int> parents, Dictionary<int, ProcInfo>? info = null, Func<int, ProcInfo?>? resolveInfo = null)
    {
        _parents = parents;
        _info = info ?? new Dictionary<int, ProcInfo>();
        _resolveInfo = resolveInfo;
    }

    public bool Exists(int pid) => _parents.ContainsKey(pid);

    public ProcInfo? InfoOf(int pid)
    {
        if (_info.TryGetValue(pid, out var known)) return known;
        if (_resolveInfo is null || !_parents.ContainsKey(pid) || !_resolved.Add(pid)) return null;
        var resolved = _resolveInfo(pid);
        if (resolved != null) _info[pid] = resolved;
        return resolved;
    }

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

    /// <summary>
    /// Vrai si le processus <paramref name="pid"/> a bien démarré à l'instant <paramref name="procStart"/> (champ <c>procStart</c>
    /// du fichier de session). Protège d'un pid réutilisé par un autre processus. Vrai aussi quand l'une des deux dates est
    /// inconnue ou illisible (on ne peut pas conclure). Le fichier de session peut être en UTC : les deux lectures sont admises.
    /// </summary>
    public bool StartMatches(int pid, string? procStart)
    {
        var psStart = InfoOf(pid)?.Start;
        if (string.IsNullOrWhiteSpace(procStart) || string.IsNullOrWhiteSpace(psStart)) return true;
        if (!TryParseStart(psStart, out var actual) || !TryParseStart(procStart, out var expected)) return true;

        var actualLocal = DateTime.SpecifyKind(actual, DateTimeKind.Local).ToUniversalTime();
        var asLocal = DateTime.SpecifyKind(expected, DateTimeKind.Local).ToUniversalTime();
        var asUtc = DateTime.SpecifyKind(expected, DateTimeKind.Utc);
        return (actualLocal - asLocal).Duration() <= StartTolerance || (actualLocal - asUtc).Duration() <= StartTolerance;
    }

    private static bool TryParseStart(string text, out DateTime value)
    {
        var normalized = string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return DateTime.TryParseExact(normalized, StartFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    /// <summary>Analyse la sortie de <c>ps -A -o pid=,ppid=[,lstart=,comm=]</c>.</summary>
    public static ProcessTree Parse(string psOutput)
    {
        var map = new Dictionary<int, int>();
        var info = new Dictionary<int, ProcInfo>();
        foreach (var line in psOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2 || !int.TryParse(parts[0], out var pid) || !int.TryParse(parts[1], out var ppid)) continue;
            map[pid] = ppid;

            // pid ppid ddd MMM d HH:mm:ss yyyy comm... : lstart occupe 5 mots
            if (parts.Length >= 7 && parts[2].Length == 3 && parts[2].All(char.IsAsciiLetter))
                info[pid] = new ProcInfo(string.Join(' ', parts[2..7]), parts.Length > 7 ? string.Join(' ', parts[7..]) : null);
        }
        return new ProcessTree(map, info);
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
        // LC_ALL=C : dates lstart en anglais, quelle que soit la langue du système.
        var result = _runner.Run("env", ["LC_ALL=C", "ps", "-A", "-o", "pid=,ppid=,lstart=,comm="]);
        return result.Success ? ProcessTree.Parse(result.StdOut) : new ProcessTree(new Dictionary<int, int>());
    }
}
