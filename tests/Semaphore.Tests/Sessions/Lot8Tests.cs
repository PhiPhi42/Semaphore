using System.Text;
using Semaphore.Cli.Commands;
using Semaphore.Cli.Dashboard;
using Semaphore.Cli.Rendering;
using Semaphore.Core;
using Semaphore.Core.Sessions;
using Semaphore.Core.Usage;
using Semaphore.Tests.Support;
using Spectre.Console;
using static Semaphore.Tests.Support.Jsonl;

namespace Semaphore.Tests.Sessions;

public class MouseDecoderTests
{
    [Theory]
    [InlineData("\u001b[<0;12;5M", MouseKind.Press, 12, 5)]
    [InlineData("\u001b[<0;12;5m", MouseKind.Release, 12, 5)]
    [InlineData("\u001b[<64;3;9M", MouseKind.WheelUp, 3, 9)]
    [InlineData("\u001b[<65;140;45M", MouseKind.WheelDown, 140, 45)]
    public void Decode_les_sequences_SGR(string sequence, MouseKind kind, int x, int y)
    {
        Assert.True(MouseDecoder.TryParse(sequence, out var mouse));
        Assert.Equal(new MouseEvent(kind, x, y), mouse);
    }

    [Theory]
    [InlineData("\u001b[<2;12;5M")]    // bouton droit
    [InlineData("\u001b[<32;12;5M")]   // mouvement
    [InlineData("\u001b[<64;3;9m")]    // molette sans appui
    [InlineData("\u001b[<0;12M")]      // incomplète
    [InlineData("\u001b[<a;b;cM")]
    [InlineData("\u001b[A")]
    [InlineData("")]
    public void Ignore_le_reste(string sequence) => Assert.False(MouseDecoder.TryParse(sequence, out _));

    [Fact]
    public void Les_sequences_d_activation_et_de_desactivation_sont_celles_de_xterm()
    {
        Assert.Equal("\u001b[?1000h\u001b[?1006h", MouseDecoder.Enable);
        Assert.Equal("\u001b[?1000l\u001b[?1006l", MouseDecoder.Disable);
    }

    // ---- assemblage de l'entrée ----------------------------------------------------------------------------------

    private static InputAssembler Feed(string input, out Queue<ConsoleKeyInfo> queue)
    {
        var q = new Queue<ConsoleKeyInfo>(input.Select(c => c == '\u001b'
            ? new ConsoleKeyInfo(c, ConsoleKey.Escape, false, false, false)
            : new ConsoleKeyInfo(c, ConsoleKey.NoName, false, false, false)));
        queue = q;
        return new InputAssembler(() => q.Count > 0, () => q.Dequeue(), _ => { });
    }

    [Fact]
    public void Un_Echap_seul_reste_une_touche_Echap()
    {
        var input = Feed("\u001b", out _).Read();

        Assert.Equal(ConsoleKey.Escape, input!.Value.Key!.Value.Key);
        Assert.Null(input.Value.Mouse);
    }

    [Fact]
    public void Une_touche_ordinaire_est_renvoyee_telle_quelle_sans_toucher_au_reste()
    {
        var assembler = Feed("qx", out var queue);

        var input = assembler.Read();

        Assert.Equal('q', input!.Value.Key!.Value.KeyChar);
        Assert.Single(queue);
    }

    [Fact]
    public void Une_sequence_souris_est_assemblee_puis_decodee()
    {
        var input = Feed("\u001b[<0;12;5M" + "q", out var queue).Read();

        Assert.Equal(new MouseEvent(MouseKind.Press, 12, 5), input!.Value.Mouse);
        Assert.Null(input.Value.Key);
        Assert.Single(queue); // la touche suivante n'est pas consommée
    }

    [Fact]
    public void Une_sequence_inconnue_est_ignoree_sans_bloquer()
    {
        Assert.Null(Feed("\u001b[99~", out _).Read());   // séquence non reconnue (F5, ESC[15~, est désormais traduite en touche)
        Assert.Null(Feed("\u001bx", out _).Read());      // Alt+x
    }

    [Fact]
    public void Un_clic_sur_la_ligne_deja_selectionnee_l_ouvre()
    {
        Assert.Equal(MouseClick.Outcome.Select, MouseClick.Decide("b", "a"));
        Assert.Equal(MouseClick.Outcome.Open, MouseClick.Decide("a", "a"));
        Assert.Equal(MouseClick.Outcome.Ignore, MouseClick.Decide(null, "a"));
    }
}

public class HitMapTests
{
    private static SessionView S(int i, SessionState state = SessionState.Idle) =>
        Views.Session($"{i:D8}-0000-0000-0000-000000000000", name: $"Sess {i}") with
        {
            State = state,
            LastQuestion = "question",
            Tokens = new TokenCounts(1, 2, 3, 4000),
            ContextTokens = 50_000,
            ContextMax = 200_000
        };

    private static DashboardView View(int count, int finished = 0, string? selected = null, DensityMode density = DensityMode.Auto, UsageReport? usage = null)
    {
        var sessions = Enumerable.Range(1, count).Select(i => S(i, i > count - finished ? SessionState.Finished : SessionState.Idle)).ToList();
        return new DashboardView(sessions, usage, selected ?? sessions[0].Id, null, null, true, density, "Ctrl+b 0",
            new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero), Inner: true);
    }

    private static string[] Render(DashboardRenderer renderer, DashboardView view, int width, int height)
    {
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer),
            Interactive = InteractionSupport.No
        });
        console.Profile.Width = width;
        console.Profile.Height = height;
        console.Write(renderer.Render(view, width, height));
        return writer.ToString().Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
    }

    [Theory]
    [InlineData(140, 40, 5, 1)]   // aéré
    [InlineData(160, 45, 6, 2)]   // aéré avec panneau à droite
    [InlineData(80, 24, 8, 2)]    // compact
    [InlineData(120, 28, 8, 1)]   // compact avec panneau dessous
    [InlineData(140, 30, 12, 0)]  // compact, panneau à droite
    [InlineData(80, 12, 30, 0)]   // compact défilé
    [InlineData(160, 24, 30, 3)]
    public void Chaque_ligne_memorisee_correspond_bien_a_sa_session_a_l_ecran(int width, int height, int count, int finished)
    {
        foreach (var selectedIndex in new[] { 0, count / 2, count - 1 })
        {
            var renderer = new DashboardRenderer();
            var view = View(count, finished);
            view = view with { SelectedId = view.All[selectedIndex].Id };
            var lines = Render(renderer, view, width, height);

            Assert.NotEmpty(renderer.HitMap);
            foreach (var (line, id) in renderer.HitMap)
            {
                var session = view.All.Single(s => s.Id == id);
                Assert.Contains(session.Name, lines[line - 1]);
                Assert.Equal(id, renderer.SessionAtLine(line));
            }
            Assert.Contains(renderer.HitMap, h => h.Id == view.SelectedId); // la sélection est visible
            Assert.Null(renderer.SessionAtLine(1)); // l'en-tête n'est pas une session
        }
    }
}

public class StatsPanelTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private static string Plain(IEnumerable<string> lines) => string.Join('\n', lines.Select(Markup.Remove));

    [Fact]
    public void Parts_top_n_et_autres()
    {
        var shares = StatsPanel.Shares([("a", 50), ("b", 30), ("c", 10), ("d", 6), ("e", 4)], top: 3);

        Assert.Equal(["a", "b", "c", "autres"], shares.Select(s => s.Name));
        Assert.Equal([50.0, 30.0, 10.0, 10.0], shares.Select(s => s.Percent));
        Assert.Empty(StatsPanel.Shares([("a", 0)], 3));
        Assert.Empty(StatsPanel.Shares(null, 3));
    }

    [Fact]
    public void Forfait_absent_message_d_installation()
    {
        var text = Plain(StatsPanel.PlanLines(null, Now));

        Assert.Contains("usage du forfait : non disponible", text);
        Assert.Contains("sem statusline --install", text);
    }

    [Fact]
    public void Forfait_avec_heure_de_reinitialisation_et_temps_restant()
    {
        var plan = new RateLimitSnapshot(new RateWindow(34.4, Now.AddMinutes(72)), new RateWindow(12, Now.AddDays(3).AddHours(1)), Now);

        var lines = StatsPanel.PlanLines(plan, Now).Select(Markup.Remove).ToList();

        Assert.Matches(@"^5 h\s+34 %\s+\S+\s+↻ \d\d:\d\d \(dans 1 h 12\)$", lines[1]);
        Assert.Matches(@"^7 j\s+12 %\s+\S+\s+↻ (lun|mar|mer|jeu|ven|sam|dim)\. \d\d:\d\d \(dans 3 j\)$", lines[2]);
        Assert.Equal(3, lines.Count); // pas d'avertissement : donnée fraîche
    }

    [Fact]
    public void Heure_de_reinitialisation_passee_affiche_reinitialise()
    {
        var plan = new RateLimitSnapshot(new RateWindow(90, Now.AddMinutes(-5)), null, Now);

        Assert.Contains("↻ réinitialisé", Plain(StatsPanel.PlanLines(plan, Now)));
    }

    [Fact]
    public void Donnee_de_plus_de_10_minutes_affiche_son_age()
    {
        var plan = new RateLimitSnapshot(new RateWindow(10, null), null, Now.AddMinutes(-25));

        Assert.Contains("donnée de 25 min", Plain(StatsPanel.PlanLines(plan, Now)));
        Assert.DoesNotContain("donnée de", Plain(StatsPanel.PlanLines(plan with { WrittenAt = Now.AddMinutes(-3) }, Now)));
    }

    [Theory]
    [InlineData(30, "1 min")]
    [InlineData(45 * 60, "45 min")]
    [InlineData(72 * 60, "1 h 12")]
    [InlineData(3 * 86400 + 3600, "3 j")]
    public void Temps_restant(int seconds, string expected) => Assert.Equal(expected, StatsPanel.Remaining(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void Modeles_et_agents_en_pourcentage_de_barres_alignees()
    {
        var report = Report(
            models: new() { ["claude-opus-5-5"] = new TokenCounts(0, 600, 0, 0), ["claude-sonnet-5-5"] = new TokenCounts(0, 400, 0, 0) },
            agents: new() { ["tester"] = new TokenCounts(0, 100, 0, 0), ["dotnet-developer"] = new TokenCounts(0, 300, 0, 0), ["inconnu"] = new TokenCounts(0, 100, 0, 0) });

        var models = StatsPanel.ModelLines(report).Select(Markup.Remove).ToList();
        var agents = StatsPanel.AgentLines(report).Select(Markup.Remove).ToList();

        Assert.Equal("Modèles · 7 j", models[0]);
        Assert.Matches(@"^opus-5-5\s+\S+\s+60 %$", models[1]);
        Assert.Matches(@"^sonnet-5-5\s+\S+\s+40 %$", models[2]);
        Assert.Matches(@"^dotnet-developer\s+\S+\s+60 %$", agents[1]);
        Assert.All(agents.Skip(1), l => Assert.Equal(agents[1].Length, l.Length)); // valeurs alignées
        Assert.Contains("aucune donnée", string.Join('\n', StatsPanel.AgentLines(null)));
    }

    private static UsageReport Report(Dictionary<string, TokenCounts> models, Dictionary<string, TokenCounts> agents)
    {
        var window = new UsageWindow("7 jours", default, models);
        var empty = new UsageWindow("x", default, new Dictionary<string, TokenCounts>());
        return new UsageReport(Now, empty, empty, window, agents);
    }

    // ---- mise en page à différentes largeurs ------------------------------------------------------------------------

    private static string[] Render(int width, int height, int count = 4)
    {
        var sessions = Enumerable.Range(1, count).Select(i => Views.Session($"{i:D8}-0000-0000-0000-000000000000", name: $"S{i}") with { State = SessionState.Idle, ContextMax = 200_000 }).ToList();
        var report = Report(new() { ["claude-opus-5-5"] = new TokenCounts(0, 1, 0, 0) }, new() { ["tester"] = new TokenCounts(0, 1, 0, 0) });
        var view = new DashboardView(sessions, report, sessions[0].Id, null, null, true, DensityMode.Auto, "Ctrl+b 0", Now, Inner: true);
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors, Out = new AnsiConsoleOutput(writer), Interactive = InteractionSupport.No
        });
        console.Profile.Width = width;
        console.Profile.Height = height;
        console.Write(new DashboardRenderer().Render(view, width, height));
        return writer.ToString().Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
    }

    [Fact]
    public void A_160_colonnes_le_panneau_est_a_droite_du_tableau()
    {
        var lines = Render(160, 45);
        var sessions = Array.FindIndex(lines, l => l.Contains("Sessions actives"));

        Assert.Contains("Statistiques", lines[sessions]); // sur la même ligne que le titre de section : côte à côte
        Assert.All(lines, l => Assert.True(l.Length <= 160));
        Assert.True(lines.Length <= 44);
    }

    [Fact]
    public void Entre_100_et_129_colonnes_le_panneau_passe_sous_le_tableau_en_trois_colonnes()
    {
        var lines = Render(120, 40);
        var panel = Array.FindIndex(lines, l => l.Contains("Statistiques"));
        var table = Array.FindIndex(lines, l => l.Contains("S4"));

        Assert.True(panel > table);
        Assert.Contains("Forfait", lines[panel + 1]);
        Assert.Contains("Modèles", lines[panel + 1]);
        Assert.Contains("Agents", lines[panel + 1]);
        Assert.All(lines, l => Assert.True(l.Length <= 120));
    }

    [Fact]
    public void En_compact_sous_100_colonnes_le_panneau_est_masque()
    {
        Assert.DoesNotContain(Render(80, 24), l => l.Contains("Statistiques"));
        Assert.DoesNotContain(Render(99, 40), l => l.Contains("Statistiques"));
    }

    [Fact]
    public void Un_panneau_trop_haut_pour_le_terminal_est_masque_sans_rogner_les_sessions()
    {
        var lines = Render(140, 24, count: 6);

        Assert.True(lines.Length <= 23);
        Assert.Contains(lines, l => l.Contains("S6")); // toutes les sessions visibles
    }
}

public class RateLimitStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static byte[] Json(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public void Analyse_le_json_de_la_ligne_d_etat_de_claude_code()
    {
        var json = """
            {"model":{"id":"opus"},"context_window":{"used_percentage":40},
             "rate_limits":{"five_hour":{"used_percentage":34.4,"resets_at":1781524800},
                            "seven_day":{"used_percentage":12,"resets_at":1781784000}}}
            """;

        var snapshot = RateLimitStore.ParseStatusLineInput(Json(json), Now)!;

        Assert.Equal(34.4, snapshot.FiveHour!.UsedPercentage);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1781524800), snapshot.FiveHour.ResetsAt);
        Assert.Equal(12, snapshot.SevenDay!.UsedPercentage);
        Assert.Equal(Now, snapshot.WrittenAt);
    }

    [Theory]
    [InlineData("1781524800")]            // secondes
    [InlineData("1781524800000")]         // millisecondes
    [InlineData("\"2026-06-15T12:00:00Z\"")] // ISO 8601
    public void Les_formats_de_resets_at_sont_acceptes(string resetsAt)
    {
        var snapshot = RateLimitStore.ParseStatusLineInput(Json("{\"rate_limits\":{\"five_hour\":{\"used_percentage\":1,\"resets_at\":" + resetsAt + "}}}"), Now)!;

        Assert.NotNull(snapshot.FiveHour!.ResetsAt);
    }

    [Fact]
    public void Une_seule_fenetre_ou_des_champs_manquants_sont_toleres()
    {
        var one = RateLimitStore.ParseStatusLineInput(Json("""{"rate_limits":{"seven_day":{"used_percentage":50}}}"""), Now)!;

        Assert.Null(one.FiveHour);
        Assert.Null(one.SevenDay!.ResetsAt);
        Assert.Equal(50, one.SevenDay.UsedPercentage);
    }

    [Theory]
    [InlineData("{pas du json")]
    [InlineData("""{"model":{}}""")]
    [InlineData("""{"rate_limits":{}}""")]
    [InlineData("""{"rate_limits":{"five_hour":{"used_percentage":"x"}}}""")]
    [InlineData("[]")]
    [InlineData("")]
    public void Json_illisible_ou_sans_limites_donne_null(string json) =>
        Assert.Null(RateLimitStore.ParseStatusLineInput(Json(json), Now));

    [Fact]
    public void Enregistrement_atomique_puis_relecture_et_pourcentage_borne()
    {
        var store = new RateLimitStore(_dir.Combine("cache"));
        var snapshot = new RateLimitSnapshot(new RateWindow(34.4, Now.AddHours(1)), new RateWindow(12, null), Now);

        Assert.True(store.Save(snapshot));

        var loaded = new RateLimitStore(_dir.Combine("cache")).Load()!;
        Assert.Equal(34.4, loaded.FiveHour!.UsedPercentage);
        Assert.Equal(Now.AddHours(1), loaded.FiveHour.ResetsAt);
        Assert.Equal(Now, loaded.WrittenAt);
        Assert.Empty(Directory.GetFiles(_dir.Combine("cache"), "*.tmp")); // pas de fichier temporaire oublié
        Assert.Equal(100, RateLimitStore.ParseStatusLineInput(Json("""{"rate_limits":{"five_hour":{"used_percentage":250}}}"""), Now)!.FiveHour!.UsedPercentage);
    }

    [Fact]
    public void Fichier_absent_ou_corrompu_donne_null()
    {
        Assert.Null(new RateLimitStore(_dir.Combine("rien")).Load());
        _dir.Write("cache/ratelimits.json", "{pas du json");
        Assert.Null(new RateLimitStore(_dir.Combine("cache")).Load());
    }

    [Fact]
    public void La_commande_statusline_enregistre_sans_rien_imprimer_et_ne_echoue_jamais()
    {
        var store = new RateLimitStore(_dir.Combine("cache"));
        var output = new StringWriter();

        var rc = StatusLine.Run(new MemoryStream(Json("""{"rate_limits":{"five_hour":{"used_percentage":34.4},"seven_day":{"used_percentage":12}}}""")), output, store, Now);

        Assert.Equal(0, rc);
        Assert.Equal("", output.ToString()); // rien au-dessus du mode de Claude Code : le forfait est dans le panneau de sem
        Assert.Equal(34.4, store.Load()!.FiveHour!.UsedPercentage);

        // entrée illisible : code 0, dernière donnée conservée, rien d'écrit de faux
        var again = new StringWriter();
        Assert.Equal(0, StatusLine.Run(new MemoryStream(Json("n'importe quoi")), again, store, Now));
        Assert.Equal("", again.ToString());
        Assert.Equal(34.4, store.Load()!.FiveHour!.UsedPercentage);

        // flux qui lève : code 0 quand même
        Assert.Equal(0, StatusLine.Run(new ThrowingStream(), new StringWriter(), store, Now));
    }

    [Fact]
    public void Le_bloc_d_installation_est_un_json_valide_sans_modifier_de_fichier()
    {
        var block = StatusLine.InstallBlock("/usr/local/bin/sem");

        using var doc = System.Text.Json.JsonDocument.Parse("{" + block + "}");
        var status = doc.RootElement.GetProperty("statusLine");
        Assert.Equal("command", status.GetProperty("type").GetString());
        // Sous Windows (plateforme par défaut d'InstallBlock), un chemin sans caractère spécial reste nu : PowerShell n'exécute pas une chaîne entre guillemets.
        Assert.Equal(OperatingSystem.IsWindows() ? "/usr/local/bin/sem statusline" : "\"/usr/local/bin/sem\" statusline", status.GetProperty("command").GetString());
        Assert.True(status.GetProperty("refreshInterval").GetInt32() > 0);
        // Hors Windows, un antislash du chemin est protégé pour le shell (\\), puis échappé pour le JSON (\\\\).
        using var escaped = System.Text.Json.JsonDocument.Parse("{" + StatusLine.InstallBlock("C:\\tools\\sem", windows: false) + "}");
        Assert.Equal("\"C:\\\\tools\\\\sem\" statusline", escaped.RootElement.GetProperty("statusLine").GetProperty("command").GetString());
    }

    [Fact]
    public void Sous_Windows_le_chemin_de_sem_est_entre_guillemets_avec_des_barres_obliques()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("{" + StatusLine.InstallBlock(@"C:\Users\Jean Dupont\.dotnet\tools\sem.exe", windows: true) + "}");

        Assert.Equal("\"C:/Users/Jean Dupont/.dotnet/tools/sem.exe\" statusline", doc.RootElement.GetProperty("statusLine").GetProperty("command").GetString());
    }

    [Fact]
    public void Sous_Windows_un_chemin_sans_espace_reste_nu_pour_fonctionner_sous_PowerShell_comme_sous_Git_Bash()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("{" + StatusLine.InstallBlock(@"C:\Users\jean\.dotnet\tools\sem.exe", windows: true) + "}");

        Assert.Equal("C:/Users/jean/.dotnet/tools/sem.exe statusline", doc.RootElement.GetProperty("statusLine").GetProperty("command").GetString());
    }

    [Fact]
    public void Le_chemin_de_sem_avec_des_espaces_est_entre_guillemets_dans_la_commande()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("{" + StatusLine.InstallBlock(@"C:\Users\Jean Dupont\.dotnet\tools\sem.exe", windows: false) + "}");

        Assert.Equal("\"C:\\\\Users\\\\Jean Dupont\\\\.dotnet\\\\tools\\\\sem.exe\" statusline", doc.RootElement.GetProperty("statusLine").GetProperty("command").GetString());
    }

    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new IOException();
        public override long Position { get => throw new IOException(); set => throw new IOException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("boom");
        public override long Seek(long offset, SeekOrigin origin) => throw new IOException();
        public override void SetLength(long value) => throw new IOException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException();
    }
}

public class AgentUsageTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private void Agent(string session, string id, string? type, long output, string model = "claude-sonnet-5-5")
    {
        var path = $".claude/projects/p/{session}/subagents/agent-{id}.jsonl";
        _dir.WriteLines(path, [Assistant("m-" + id, model: model, output: output, timestamp: "2026-06-15T11:30:00.000Z")], DateTime.UtcNow);
        if (type != null)
            _dir.Write($".claude/projects/p/{session}/subagents/agent-{id}.meta.json", $$"""{"agentType":"{{type}}","finished":true}""");
    }

    [Fact]
    public void Tokens_des_sous_agents_agreges_par_type_avec_inconnu_pour_les_types_absents()
    {
        Agent("s1", "a1", "dotnet-developer", 300);
        Agent("s1", "a2", "dotnet-developer", 100);
        Agent("s2", "a3", "tester", 200);
        Agent("s2", "a4", null, 50);
        _dir.WriteLines(".claude/projects/p/s1.jsonl", [Assistant("main", output: 9999, timestamp: "2026-06-15T11:30:00.000Z")], DateTime.UtcNow); // session principale : exclue

        var report = new UsageIndex(_dir.Claude, new FakeTime(Now)).Compute();

        var agents = report.AgentsLast7Days!;
        Assert.Equal(400, agents["dotnet-developer"].Output);
        Assert.Equal(200, agents["tester"].Output);
        Assert.Equal(50, agents["inconnu"].Output);
        Assert.Equal(3, agents.Count);
        Assert.Equal("dotnet-developer", agents.Keys.First()); // trié par tokens décroissants
        Assert.Equal(9999 + 300 + 100 + 200 + 50, report.Last7Days.Total.Output); // les modèles incluent tout
    }

    [Fact]
    public void Le_type_est_retrouve_quand_le_fichier_meta_arrive_apres_et_persiste_dans_l_index()
    {
        var cache = _dir.Combine("cache");
        Agent("s1", "a1", null, 100);
        var index = new UsageIndex(_dir.Claude, new FakeTime(Now), cache);
        Assert.Contains("inconnu", index.Compute().AgentsLast7Days!.Keys);

        _dir.Write(".claude/projects/p/s1/subagents/agent-a1.meta.json", """{"agentType":"reviewer"}""");
        var later = index.Compute();
        index.Flush();

        Assert.Contains("reviewer", later.AgentsLast7Days!.Keys);
        Assert.DoesNotContain("inconnu", later.AgentsLast7Days.Keys);
        var reloaded = new UsageIndex(_dir.Claude, new FakeTime(Now), cache).Compute(); // relu depuis le disque
        Assert.Equal(100, reloaded.AgentsLast7Days!["reviewer"].Output);
    }
}
