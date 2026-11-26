using System.Text;
using Semaphore.Core;
using Semaphore.Core.Pty;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Host;

/// <summary>Pseudo-terminal réel (pty Unix, ConPTY) avec le faux programme console : mêmes tests sur les trois plateformes.</summary>
public class PseudoTerminalTests
{
    private static IPseudoTerminal Start(string dir, int cols = 100, int rows = 30, IReadOnlyDictionary<string, string>? env = null, params string[] args) =>
        PseudoTerminal.Start(new PtyStartInfo(TestChild.Command(args), dir, env, cols, rows));

    private static void Type(IPseudoTerminal pty, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text + "\r"); // Entrée = « \r » (pty Unix : converti en fin de ligne ; ConPTY : touche Entrée)
        pty.Input.Write(bytes);
        pty.Input.Flush();
    }

    [Fact]
    public void Le_demarrage_donne_le_pid_reel_et_la_sortie_de_l_enfant()
    {
        var dir = TestChild.NewTempDir();
        using var pty = Start(dir, args: ["a b", "c"]);
        var output = TextCollector.FromStream(pty.Output);

        output.WaitFor($"READY pid={pty.Pid} args=a b|c");
        Assert.True(pty.Pid > 0);
        Assert.False(pty.HasExited);
    }

    [Fact]
    public void Ce_qui_est_ecrit_arrive_a_l_enfant_qui_voit_un_terminal()
    {
        var dir = TestChild.NewTempDir();
        using var pty = Start(dir);
        var output = TextCollector.FromStream(pty.Output);

        Type(pty, "bonjour");
        output.WaitFor("GOT:bonjour");
        Type(pty, "tty");
        output.WaitFor("TTY True True");
    }

    [Fact]
    public void La_taille_initiale_et_le_redimensionnement_sont_percus_par_l_enfant()
    {
        var dir = TestChild.NewTempDir();
        using var pty = Start(dir, cols: 100, rows: 30);
        var output = TextCollector.FromStream(pty.Output);

        Type(pty, "size");
        output.WaitFor("SIZE 100x30");

        pty.Resize(80, 24);
        // ConPTY propage la taille de façon asynchrone : on interroge jusqu'à voir la nouvelle taille.
        TextCollector.Eventually(() =>
        {
            Type(pty, "size");
            Thread.Sleep(100);
            return output.Text.Contains("SIZE 80x24", StringComparison.Ordinal);
        }, "SIZE 80x24");
    }

    // Le pty est le terminal de contrôle de l'enfant : le noyau lui envoie SIGWINCH au redimensionnement (sous macOS, un simple open ne suffit pas).
    [UnixFact]
    public void L_enfant_recoit_SIGWINCH_car_le_pty_est_son_terminal_de_controle()
    {
        var dir = TestChild.NewTempDir();
        using var pty = Start(dir, cols: 100, rows: 30);
        var output = TextCollector.FromStream(pty.Output);
        output.WaitFor("READY");

        pty.Resize(90, 25);

        TextCollector.Eventually(() =>
        {
            Type(pty, "winch");
            Thread.Sleep(100);
            return System.Text.RegularExpressions.Regex.IsMatch(output.Text, "WINCH [1-9]");
        }, "au moins un SIGWINCH reçu par l'enfant");
    }

    [Fact]
    public void Le_code_de_sortie_de_l_enfant_est_rapporte()
    {
        var dir = TestChild.NewTempDir();
        using var pty = Start(dir);
        var output = TextCollector.FromStream(pty.Output);
        output.WaitFor("READY");

        Type(pty, "exit 7");

        Assert.Equal(7, Wait(pty));
        Assert.True(pty.HasExited);
    }

    [Fact]
    public void Kill_arrete_l_enfant()
    {
        var dir = TestChild.NewTempDir();
        using var pty = Start(dir);
        var output = TextCollector.FromStream(pty.Output);
        output.WaitFor("READY");

        pty.Kill();

        Wait(pty);
        Assert.True(pty.HasExited);
        pty.Kill(); // sans effet une fois terminé
    }

    [Fact]
    public void L_environnement_et_le_dossier_de_travail_sont_ceux_demandes()
    {
        var dir = TestChild.NewTempDir();
        var env = new Dictionary<string, string>();
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            if (entry.Key is string key && entry.Value is string value) env[key] = value;
        env["SEM_TEST_VALEUR"] = "présent";
        using var pty = Start(dir, env: env);
        var output = TextCollector.FromStream(pty.Output);

        Type(pty, "env SEM_TEST_VALEUR");
        output.WaitFor("ENV SEM_TEST_VALEUR=présent");
        Type(pty, "cwd");
        output.WaitFor("CWD ");
        // Le dossier temporaire peut être un lien (macOS : /var → /private/var) : on compare la fin du chemin.
        output.WaitFor(Path.GetFileName(dir));
    }

    [Fact]
    public void Une_commande_introuvable_ou_un_dossier_absent_sont_une_erreur_claire()
    {
        var dir = TestChild.NewTempDir();

        var unknown = Assert.Throws<SemException>(() =>
            PseudoTerminal.Start(new PtyStartInfo(["commande-qui-n-existe-pas-sem"], dir)));
        Assert.Contains("introuvable", unknown.Message);

        var missing = Assert.Throws<SemException>(() =>
            PseudoTerminal.Start(new PtyStartInfo(TestChild.Command(), Path.Combine(dir, "absent"))));
        Assert.Contains("Dossier introuvable", missing.Message);

        Assert.Throws<SemException>(() => PseudoTerminal.Start(new PtyStartInfo([], dir)));
    }

    private static int Wait(IPseudoTerminal pty)
    {
        var task = pty.WaitForExitAsync();
        if (!task.Wait(TextCollector.DefaultTimeout)) Assert.Fail("L'enfant ne s'est pas terminé à temps.");
        return task.Result;
    }
}
