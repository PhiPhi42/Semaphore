using System.Diagnostics;
using System.Runtime.Versioning;
using Semaphore.Core.Processes;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Terminal;

/// <summary>Construction de l'arbre sous Windows : la partie sans appel système tourne partout, l'énumération réelle seulement sous Windows.</summary>
public class WindowsProcessTableTests
{
    private static readonly DateTime Start = new(2026, 11, 5, 9, 3, 7, DateTimeKind.Local); // un jeudi

    [Fact]
    public void La_date_de_demarrage_est_au_format_de_ps_lstart_quelle_que_soit_la_culture()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            Assert.Equal("Thu Nov 5 09:03:07 2026", WindowsProcessSnapshot.FormatStart(Start));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Fact]
    public void L_arbre_donne_parents_executable_et_date_lue_a_la_demande()
    {
        var asked = new List<int>();
        var tree = WindowsProcessSnapshot.Build(
            [(1, 0, "System"), (10, 1, "cmd.exe"), (20, 10, "claude.exe")],
            pid => { asked.Add(pid); return pid == 20 ? Start : null; });

        Assert.Equal([20, 10, 1], tree.SelfAndAncestors(20));
        Assert.Empty(asked); // aucune date lue tant qu'on ne la demande pas

        var info = tree.InfoOf(20)!;
        Assert.Equal("Thu Nov 5 09:03:07 2026", info.Start);
        Assert.Equal("claude.exe", info.Comm);
        Assert.Equal([20], asked);

        tree.InfoOf(20);
        Assert.Equal([20], asked); // mémorisée
        Assert.Null(tree.InfoOf(999)); // pid inconnu : rien n'est demandé
        Assert.Equal([20], asked);
    }

    [Fact]
    public void StartMatches_fonctionne_avec_la_date_formatee_et_ne_conclut_pas_sans_date()
    {
        var tree = WindowsProcessSnapshot.Build([(20, 1, "claude.exe"), (30, 1, "protege.exe")], pid => pid == 20 ? Start : null);

        Assert.True(tree.StartMatches(20, "Thu Nov  5 09:03:08 2026")); // tolérance de 2 s, comme avec ps
        Assert.False(tree.StartMatches(20, "Thu Nov  5 10:03:07 2026"));
        Assert.True(tree.StartMatches(30, "Thu Nov  5 10:03:07 2026")); // accès refusé : pas de date, on ne peut pas conclure
        Assert.Null(tree.InfoOf(30)!.Start);
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void Le_processus_courant_est_trouve_avec_son_parent()
    {
        var self = Environment.ProcessId;
        using var current = Process.GetCurrentProcess();

        var tree = new WindowsProcessTable().Snapshot();

        Assert.True(tree.Exists(self));
        Assert.True(tree.SelfAndAncestors(self).Count() >= 2, "le parent du processus de test doit figurer dans l'arbre");
        Assert.Equal(Path.GetFileName(Environment.ProcessPath), tree.InfoOf(self)!.Comm, ignoreCase: true);
        Assert.NotNull(tree.InfoOf(self)!.Start);
        Assert.True(tree.StartMatches(self, WindowsProcessSnapshot.FormatStart(current.StartTime)));
        Assert.True(tree.Exists(0) || tree.Exists(4)); // processus système : présents même sans droit de lecture de leur date
    }
}
