using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Semaphore.Core.Processes;

/// <summary>
/// Instantané des processus sous Windows, sans <c>ps</c> : pid, pid parent et nom de l'exécutable par toolhelp32
/// (<c>CreateToolhelp32Snapshot</c>), date de démarrage par <see cref="Process.StartTime"/>, lue à la demande seulement
/// (les fichiers de session ne désignent que quelques pids) et formatée comme <c>ps lstart</c> pour <see cref="ProcessTree.StartMatches"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsProcessTable : IProcessTable
{
    private const uint Th32csSnapProcess = 0x00000002;

    public ProcessTree Snapshot() => WindowsProcessSnapshot.Build(Enumerate(), StartOf);

    // Accès refusé (processus protégé), processus déjà terminé ou pid inconnu : pas de date, la comparaison ne conclut pas.
    private static DateTime? StartOf(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static List<(int Pid, int ParentPid, string Exe)> Enumerate()
    {
        var processes = new List<(int, int, string)>();
        using var snapshot = NativeMethods.CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot.IsInvalid) return processes;

        var entry = new NativeMethods.ProcessEntry32 { Size = (uint)Marshal.SizeOf<NativeMethods.ProcessEntry32>() };
        var more = NativeMethods.Process32FirstW(snapshot, ref entry);
        while (more)
        {
            processes.Add(((int)entry.ProcessId, (int)entry.ParentProcessId, entry.ExeFile));
            more = NativeMethods.Process32NextW(snapshot, ref entry);
        }
        return processes;
    }

    private static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct ProcessEntry32
        {
            public uint Size;
            public uint Usage;
            public uint ProcessId;
            public UIntPtr DefaultHeapId;
            public uint ModuleId;
            public uint Threads;
            public uint ParentProcessId;
            public int PriorityClassBase;
            public uint Flags;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string ExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry32 entry);
    }
}

/// <summary>Construction de l'arbre à partir des processus énumérés (sans appel système : testable sur toutes les plateformes).</summary>
internal static class WindowsProcessSnapshot
{
    /// <summary>Construit l'arbre à partir des processus énumérés ; <paramref name="startOf"/> n'est appelé que pour les pids dont on demande la date.</summary>
    internal static ProcessTree Build(IEnumerable<(int Pid, int ParentPid, string Exe)> processes, Func<int, DateTime?> startOf)
    {
        var parents = new Dictionary<int, int>();
        var exes = new Dictionary<int, string>();
        foreach (var (pid, parentPid, exe) in processes)
        {
            parents[pid] = parentPid;
            exes[pid] = exe;
        }
        return new ProcessTree(parents, resolveInfo: pid =>
            new ProcInfo(startOf(pid) is { } start ? FormatStart(start) : null, exes.GetValueOrDefault(pid)));
    }

    /// <summary>Date de démarrage (heure locale) au format de <c>ps lstart</c>, en culture invariante.</summary>
    internal static string FormatStart(DateTime localStart) => localStart.ToString(ProcessTree.StartFormat, CultureInfo.InvariantCulture);
}
