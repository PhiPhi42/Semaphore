using System.Text;
using System.Text.Json;
using Semaphore.Cli.Commands;
using Semaphore.Cli.Dashboard;
using Semaphore.Cli.Rendering;
using Semaphore.Core;
using Semaphore.Core.Hooks;
using Semaphore.Core.Processes;
using Semaphore.Core.Sessions;
using Semaphore.Core.Terminal;
using Semaphore.Core.Transcripts;
using Semaphore.Tests.Support;
using Spectre.Console;
using static Semaphore.Tests.Support.Jsonl;

namespace Semaphore.Tests.Sessions;

/// <summary>0.12.0 : réponses envoyées depuis le tableau de bord (touches), garde « session en attente », catalogue et rendu.</summary>
public class Lot0120AnswerTests : IDisposable
{
    private const string S1 = "11111111-aaaa-bbbb-cccc-000000000001";
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);

    private readonly TempDir _dir = new();
    private readonly FakeTmux _tmux = new();
    private readonly FakeProbe _probe = new();
    private readonly List<TimeSpan> _sleeps = [];

    public void Dispose() => _dir.Dispose();

    private sealed class FakeProbe : IPendingProbe
    {
        public PendingChoice? Choice { get; set; }
        public PendingRequest? Request { get; set; }
        public SessionState? State { get; set; } = SessionState.WaitingInput;
        public SessionState? CurrentState(string sessionId) => State;
        public List<string> Cleared { get; } = [];
        public PendingChoice? CurrentChoice(string sessionId) => Choice;
        public PendingRequest? CurrentRequest(string sessionId) => Request;
        public void ClearRequest(string sessionId) => Cleared.Add(sessionId);
    }

    private SessionActions Actions() =>
        new(new TmuxSessionBackend(_tmux), new SemOptions { ProjectsRoot = _dir.Path, TmuxSession = "sem" }, () => "/usr/bin/claude",
            sleep: _sleeps.Add, pending: _probe);

    private static PendingChoice Choice(int options = 3, string id = "toolu_1", bool multi = false, int questions = 1) =>
        new(id, Now, "Droits", "Qui peut reporter ?", Enumerable.Range(1, options).Select(i => new AskOption($"Option {i}", $"desc {i}")).ToList(), multi, questions);

    private static PendingRequest Permission(DateTimeOffset? at = null) => new(S1, PendingKind.Permission, "Bash", "git push", null, at ?? Now, "/p");

    private SessionView Session(PendingChoice? choice = null, PendingRequest? request = null, SessionState state = SessionState.WaitingInput)
    {
        _tmux.Panes.Add(new TmuxPane("sem", 1, "demo", "%9", 10));
        return Views.Session(S1, tmuxTarget: "sem:1", paneId: "%9", alive: true) with { Choice = choice, Request = request, State = state };
    }

    // ---- question à choix : touches envoyées ----------------------------------------------------------------------------

    [Theory]
    [InlineData(1, new string[] { "Enter" })]
    [InlineData(2, new string[] { "Down", "Enter" })]
    [InlineData(3, new string[] { "Down", "Down", "Enter" })]
    public void Option_n_est_choisie_par_fleche_bas_n_moins_1_fois_puis_entree(int option, string[] expected)
    {
        var choice = Choice();
        var session = Session(choice);
        _probe.Choice = choice;

        var message = Actions().AnswerChoice(session, option);

        Assert.Equal(expected, _tmux.Keys.Select(k => k.Key));
        Assert.All(_tmux.Keys, k => Assert.Equal("%9", k.Pane));
        Assert.Empty(_tmux.Sent); // aucun texte tapé
        Assert.Contains($"Option {option}", message);
        Assert.Equal(expected.Length - 1, _sleeps.Count); // une pause entre deux touches : la TUI absorbe la flèche avant l'Entrée
    }

    [Fact]
    public void Question_deja_repondue_dans_la_session_rien_n_est_envoye()
    {
        var session = Session(Choice());
        _probe.Choice = null; // la transcription relue juste avant l'envoi montre un tool_result

        var ex = Assert.Throws<SemException>(() => Actions().AnswerChoice(session, 2));

        Assert.Contains("n'est plus en attente", ex.Message);
        Assert.Empty(_tmux.Keys);
    }

    [Fact]
    public void Autre_question_en_attente_que_celle_affichee_rien_n_est_envoye()
    {
        var session = Session(Choice(id: "toolu_1"));
        _probe.Choice = Choice(id: "toolu_2");

        Assert.Throws<SemException>(() => Actions().AnswerChoice(session, 1));

        Assert.Empty(_tmux.Keys);
    }

    [Fact]
    public void Questions_multiples_choix_multiple_ou_option_inexistante_sont_refuses()
    {
        _probe.Choice = Choice();
        var multiple = Session(Choice(questions: 2));
        var ex = Assert.Throws<SemException>(() => Actions().AnswerChoice(multiple, 1));
        Assert.Contains("ouvre la session", ex.Message);

        Assert.Throws<SemException>(() => Actions().AnswerChoice(Session(Choice(multi: true)), 1));
        Assert.Throws<SemException>(() => Actions().AnswerChoice(Session(Choice(options: 10)), 1));
        Assert.Throws<SemException>(() => Actions().AnswerChoice(Session(Choice(3)), 4));
        Assert.Throws<SemException>(() => Actions().AnswerChoice(Session(Choice(3)), 0));
        Assert.Throws<SemException>(() => Actions().AnswerChoice(Views.Session(S1) with { State = SessionState.WaitingInput }, 1)); // pas de question
        Assert.Empty(_tmux.Keys);
    }

    [Fact]
    public void Session_hors_tmux_ou_terminee_ou_panneau_disparu_rien_n_est_envoye()
    {
        var choice = Choice();
        _probe.Choice = choice;

        var outside = Views.Session(S1, alive: true) with { Choice = choice };
        Assert.Contains("n'est pas dans tmux", Assert.Throws<SemException>(() => Actions().AnswerChoice(outside, 1)).Message);

        var gone = Views.Session(S1, tmuxTarget: "sem:1", paneId: "%404", alive: true) with { Choice = choice }; // aucun panneau %404
        Assert.Contains("n'existe plus", Assert.Throws<SemException>(() => Actions().AnswerChoice(gone, 1)).Message);

        var finished = Views.Session(S1, tmuxTarget: "sem:1", paneId: "%9") with { Choice = choice, State = SessionState.Finished };
        Assert.Contains("terminée", Assert.Throws<SemException>(() => Actions().AnswerChoice(finished, 1)).Message);

        Assert.Empty(_tmux.Keys);
    }

    [Fact]
    public void Panneau_qui_execute_un_shell_rien_n_est_envoye()
    {
        _tmux.Panes.Add(new TmuxPane("sem", 1, "demo", "%9", 10, CurrentCommand: "zsh"));
        var choice = Choice();
        _probe.Choice = choice;
        var session = Views.Session(S1, tmuxTarget: "sem:1", paneId: "%9", alive: true) with { Choice = choice };

        Assert.Contains("shell", Assert.Throws<SemException>(() => Actions().AnswerChoice(session, 1)).Message);

        Assert.Empty(_tmux.Keys);
    }

    // ---- permission : Entrée = oui, Échap = non ------------------------------------------------------------------------

    [Fact]
    public void Permission_oui_envoie_entree_non_envoie_echap_et_efface_l_attente()
    {
        var request = Permission();
        _probe.Request = request;
        var session = Session(request: request);

        var yes = Actions().AnswerPermission(session, allow: true);
        var no = Actions().AnswerPermission(session, allow: false);

        Assert.Equal(["Enter", "Escape"], _tmux.Keys.Select(k => k.Key));
        Assert.Equal([S1, S1], _probe.Cleared);
        Assert.Contains("autorisé", yes);
        Assert.Contains("refusé", no);
    }

    [Fact]
    public void Permission_deja_traitee_ou_remplacee_rien_n_est_envoye()
    {
        var shown = Permission();
        var session = Session(request: shown);

        _probe.Request = null; // la transcription a avancé : attente effacée
        Assert.Contains("n'est plus en attente", Assert.Throws<SemException>(() => Actions().AnswerPermission(session, true)).Message);

        _probe.Request = Permission(Now.AddMinutes(1)); // une autre demande est arrivée depuis
        Assert.Throws<SemException>(() => Actions().AnswerPermission(session, true));

        _probe.Request = new PendingRequest(S1, PendingKind.Input, null, null, "attend", Now, null); // plus une permission
        Assert.Throws<SemException>(() => Actions().AnswerPermission(session, true));

        Assert.Throws<SemException>(() => Actions().AnswerPermission(Session(), true)); // aucune demande affichée

        Assert.Empty(_tmux.Keys);
        Assert.Empty(_probe.Cleared);
    }

    [Fact]
    public void Permission_acceptee_dans_la_session_outil_long_en_cours_rien_n_est_envoye()
    {
        // La demande est encore dans le fichier du hook (la transcription ne bouge pas pendant un outil long), mais la session travaille.
        var request = Permission();
        _probe.Request = request;
        var session = Session(request: request, state: SessionState.Running);

        foreach (var allow in new[] { true, false })
        {
            _probe.State = SessionState.Running;
            var ex = Assert.Throws<SemException>(() => Actions().AnswerPermission(session, allow));
            Assert.Contains("ne présente plus cette demande", ex.Message);
        }
        _probe.State = null; // session introuvable
        Assert.Throws<SemException>(() => Actions().AnswerPermission(session, true));

        Assert.Empty(_tmux.Keys); // ni Entrée (qui validerait le brouillon) ni Échap (qui interromprait le tour)
        Assert.Empty(_probe.Cleared);
    }

    [Theory]
    [InlineData("Bash", "ls -la", true, true)]
    [InlineData("Edit", "/p/a.cs", true, true)]
    [InlineData("Bash", "ls -la", false, false)]          // détail tronqué
    [InlineData("mcp__x__outil", "abc", true, false)]     // outil inconnu
    [InlineData("ExitPlanMode", "plan", true, false)]     // plan à valider
    [InlineData("Bash", "", true, false)]                 // pas de détail
    [InlineData(null, "ls", true, false)]                 // notification sans outil
    public void Oui_et_non_ne_sont_proposes_que_pour_un_outil_connu_au_detail_complet(string? tool, string detail, bool complete, bool expected)
    {
        var request = new PendingRequest(S1, PendingKind.Permission, tool, detail, null, Now, null, complete);

        Assert.Equal(expected, request.CanAnswerHere);
    }

    [Fact]
    public void Demande_non_repondable_d_ici_rien_n_est_envoye()
    {
        var request = new PendingRequest(S1, PendingKind.Permission, "ExitPlanMode", "plan", null, Now, null);
        _probe.Request = request;
        var session = Session(request: request);

        var ex = Assert.Throws<SemException>(() => Actions().AnswerPermission(session, true));

        Assert.Contains("ouvre la session", ex.Message);
        Assert.Empty(_tmux.Keys);
    }

    [Fact]
    public void Touches_natives_entree_echap_fleche_bas()
    {
        Assert.Equal("\r"u8.ToArray(), NativeSessionBackend.KeyBytes(SessionKey.Enter));
        Assert.Equal("\u001b"u8.ToArray(), NativeSessionBackend.KeyBytes(SessionKey.Escape));
        Assert.Equal("\u001b[B"u8.ToArray(), NativeSessionBackend.KeyBytes(SessionKey.Down));
    }

    // ---- garde « session en attente » (WaitingGuard) -----------------------------------------------------------------

    [Fact]
    public void Texte_refuse_quand_une_question_ou_une_permission_est_en_attente_meme_si_l_etat_est_en_retard()
    {
        // État « inactive » (retard de claude agents) mais une question à choix est en attente : le texte serait pris pour la réponse.
        var withChoice = Session(Choice(), state: SessionState.Idle);
        Assert.True(withChoice.IsWaitingForAnswer);
        Assert.Throws<SemException>(() => Actions().Send(withChoice, "bonjour"));

        var withPermission = Session(request: Permission(), state: SessionState.Idle);
        Assert.Throws<SemException>(() => Actions().Send(withPermission, "bonjour"));

        // --yes (allowWaiting) l'autorise toujours
        Actions().Send(withChoice, "bonjour", allowWaiting: true);
        Assert.Single(_tmux.Sent);
    }

    [Fact]
    public void Attente_de_saisie_simple_ne_bloque_pas_l_envoi()
    {
        var input = Session(request: new PendingRequest(S1, PendingKind.Input, null, null, "attend", Now, null), state: SessionState.Idle);

        Assert.False(input.IsWaitingForAnswer);
        Actions().Send(input, "bonjour");
        Assert.Single(_tmux.Sent);
    }

    [Fact]
    public void Message_de_la_garde_nomme_l_attente_et_indique_la_touche_r()
    {
        var plain = (SessionView s) => Markup.Remove(WaitingGuard.Prompt(s));

        Assert.Contains("question à choix", plain(Session(Choice(), state: SessionState.Idle)));
        Assert.Contains("touche r", plain(Session(Choice(), state: SessionState.Idle)));
        Assert.Contains("autorisation", plain(Session(request: Permission(), state: SessionState.Idle)));
        var generic = plain(Views.Session(S1, name: "demo") with { State = SessionState.WaitingInput });
        Assert.Contains("attend une réponse (autorisation ou question)", generic);
        Assert.DoesNotContain("touche r", generic);
    }

    // ---- catalogue : attentes et artefacts relus de la transcription et des fichiers de hook ------------------------------

    private SessionCatalog Catalog(out PendingStore store)
    {
        var options = new SemOptions { AgentsCacheTtl = TimeSpan.Zero };
        var paths = _dir.Claude;
        var runner = new FakeRunner { Handler = _ => new ProcessResult(0, "[]", "") };
        var cache = new TranscriptCache();
        store = new PendingStore(PendingStore.DirectoryIn(_dir.Path));
        var time = new FakeTime(Now);
        return new SessionCatalog(new SessionFileReader(paths), new AgentsClient(runner, time, options, () => "/usr/bin/claude"), new TmuxSessionBackend(_tmux),
            new FakeProcessTable(new Dictionary<int, int> { [1] = 0, [123] = 1 }), new TranscriptLocator(paths), cache, new SubagentReader(cache, time), options, pending: store);
    }

    private void SessionFileFor(int pid = 123, string status = "waiting") =>
        _dir.Write($".claude/sessions/{pid}.json", JsonSerializer.Serialize(new { pid, sessionId = S1, cwd = "/p/proj", status, startedAt = 1_781_000_000_000L, updatedAt = 1_781_000_100_000L }));

    [Fact]
    public void Session_en_cours_n_a_pas_de_demande_de_permission()
    {
        // Permission acceptée dans la session, outil long : le fichier du hook reste, la transcription n'a pas bougé, mais la session travaille.
        SessionFileFor(status: "busy");
        _dir.WriteLines($".claude/projects/-p-proj/{S1}.jsonl", [User("Q", "2026-11-27T09:58:00.000Z")]);
        var catalog = Catalog(out var store);
        store.Save(new PendingRequest(S1, PendingKind.Permission, "Bash", "sleep 600", null, Now, null));

        var running = Assert.Single(catalog.Load());
        Assert.Equal(SessionState.Running, running.State);
        Assert.Null(running.Request);
        Assert.False(running.IsWaitingForAnswer);

        SessionFileFor(status: "waiting"); // la session s'arrête sur la boîte : la demande réapparaît
        var waiting = Assert.Single(catalog.Load());
        Assert.NotNull(waiting.Request);
        Assert.Equal(SessionState.WaitingInput, catalog.CurrentState(S1));
    }

    private static string AskLine() => Assistant("msg_ask", timestamp: "2026-11-27T09:59:00.000Z", stopReason: "tool_use",
        content: [ToolUse("toolu_ask", "AskUserQuestion", new { questions = new[] { new { question = "Garder ?", header = "H", multiSelect = false, options = new[] { new { label = "Oui", description = "d" }, new { label = "Non", description = "d" } } } } })]);

    [Fact]
    public void Vue_de_session_porte_question_artefacts_derniere_reponse_et_attente_du_hook()
    {
        SessionFileFor();
        _dir.WriteLines($".claude/projects/-p-proj/{S1}.jsonl",
        [
            User("Fais-moi une maquette", "2026-11-27T09:58:00.000Z"),
            Assistant("msg_1", timestamp: "2026-11-27T09:58:30.000Z", content: [Text("Voici [la maquette](https://claude.ai/artifact/AAAAAA111111). Je la garde ?")]),
            AskLine()
        ]);
        var catalog = Catalog(out var store);
        store.Save(new PendingRequest(S1, PendingKind.Permission, "Bash", "git push", null, Now, "/p/proj"));

        var view = Assert.Single(catalog.Load());

        Assert.Equal("Garder ?", view.Choice!.Question);
        Assert.Equal("question : Garder ?", view.AttentionSummary);
        Assert.Equal("la maquette", Assert.Single(view.Artifacts).Label);
        Assert.Contains("Je la garde", view.LastReply);
        Assert.Equal("permission : Bash `git push`", view.Request!.Summary);
        Assert.True(view.IsWaitingForAnswer);
    }

    [Fact]
    public void Transcription_qui_avance_efface_la_permission_et_la_question()
    {
        SessionFileFor();
        var transcript = _dir.WriteLines($".claude/projects/-p-proj/{S1}.jsonl", [User("Q", "2026-11-27T09:58:00.000Z"), AskLine()]);
        var catalog = Catalog(out var store);
        store.Save(new PendingRequest(S1, PendingKind.Permission, "Bash", "ls", null, Now, null));
        var before = Assert.Single(catalog.Load());
        Assert.NotNull(before.Choice);
        Assert.NotNull(before.Request);

        // la question reçoit sa réponse puis l'outil s'exécute, 3 s après la demande de permission
        File.AppendAllText(transcript, string.Join("\n",
            UserBlocks([new { type = "tool_result", tool_use_id = "toolu_ask", content = "Your questions have been answered" }], "2026-11-27T10:00:01.000Z"),
            UserBlocks([new { type = "tool_result", tool_use_id = "toolu_bash", content = "ok" }], "2026-11-27T10:00:03.000Z")) + "\n");
        var after = Assert.Single(catalog.Load());

        Assert.Null(after.Choice);
        Assert.Null(after.Request);
    }

    [Fact]
    public void Relecture_juste_avant_l_envoi_voit_la_reponse_donnee_entre_deux_rafraichissements()
    {
        SessionFileFor();
        var transcript = _dir.WriteLines($".claude/projects/-p-proj/{S1}.jsonl", [User("Q", "2026-11-27T09:58:00.000Z"), AskLine()]);
        var catalog = Catalog(out var store);
        Assert.Equal("toolu_ask", catalog.CurrentChoice(S1)!.ToolUseId);

        File.AppendAllText(transcript, UserBlocks([new { type = "tool_result", tool_use_id = "toolu_ask", content = "answered" }], "2026-11-27T10:00:01.000Z") + "\n");

        Assert.Null(catalog.CurrentChoice(S1));
        store.Save(new PendingRequest(S1, PendingKind.Permission, "Bash", "ls", null, Now.AddMinutes(1), null));
        Assert.NotNull(catalog.CurrentRequest(S1));
        catalog.ClearRequest(S1);
        Assert.Null(catalog.CurrentRequest(S1));
    }

    [Fact]
    public void Activite_d_un_sous_agent_apres_la_demande_efface_la_permission()
    {
        SessionFileFor();
        _dir.WriteLines($".claude/projects/-p-proj/{S1}.jsonl", [User("Q", "2026-11-27T09:58:00.000Z")]);
        _dir.Write($".claude/projects/-p-proj/{S1}/subagents/agent-a.jsonl", "", Now.UtcDateTime.AddSeconds(-30)); // écrit avant la demande
        var catalog = Catalog(out var store);
        store.Save(new PendingRequest(S1, PendingKind.Permission, "Bash", "ls", null, Now, null));

        Assert.NotNull(Assert.Single(catalog.Load()).Request);

        File.SetLastWriteTimeUtc(_dir.Combine(".claude", "projects", "-p-proj", S1, "subagents", "agent-a.jsonl"), Now.UtcDateTime.AddSeconds(20)); // le sous-agent a repris
        Assert.Null(Assert.Single(catalog.Load()).Request);
        Assert.Null(catalog.CurrentRequest(S1));
    }

    // ---- rendu ---------------------------------------------------------------------------------------------------------

    private static string[] Render(DashboardView view, int width = 140, int height = 40)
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
        console.Write(new DashboardRenderer().Render(view, width, height));
        return writer.ToString().Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
    }

    private static DashboardView ViewOf(params SessionView[] sessions) =>
        new(sessions, null, sessions[0].Id, null, null, true, DensityMode.Auto, "Ctrl+b 0", Now, Inner: true);

    [Fact]
    public void Tableau_montre_l_attente_sur_la_ligne_l_indicateur_d_artefacts_et_les_touches()
    {
        var withChoice = Views.Session(S1, name: "quorum") with
        {
            State = SessionState.WaitingInput, LastQuestion = "ancienne question", Choice = Choice(),
            Artifacts = [new ArtifactLink("AAAAAA111111", "https://claude.ai/artifact/AAAAAA111111", null), new ArtifactLink("BBBBBB222222", "https://claude.ai/artifact/BBBBBB222222", "Maquette")]
        };
        var withRequest = Views.Session("22222222-aaaa-bbbb-cccc-000000000002", name: "autre") with
        {
            LastQuestion = "autre question", Request = Permission()
        };

        var text = string.Join('\n', Render(ViewOf(withChoice, withRequest)));

        Assert.Contains("question : Qui peut reporter ?", text); // à la place de la dernière question
        Assert.DoesNotContain("ancienne question", text);
        Assert.Contains("permission : Bash `git push`", text);
        Assert.Contains("◆2", text); // artefacts de la première session
        Assert.Contains("(r : répondre)", text); // rappel dans l'encadré de la session sélectionnée
        Assert.Contains("réponse attendue (r répondre", text); // ligne d'état sous le tableau
    }

    [Fact]
    public void Aide_mentionne_les_touches_r_et_o()
    {
        var text = string.Join('\n', DashboardRenderer.HelpLines(140, 40, inner: true, showAll: false, hidden: 0, returnShortcut: "Ctrl+b 0").Select(Markup.Remove));

        Assert.Contains("r répondre", text);
        Assert.Contains("o artefacts", text);
        Assert.Contains("a agents", text); // la touche des sous-agents ne change pas
    }

    [Fact]
    public void Indicateur_d_artefacts_est_court_et_absent_sans_artefact()
    {
        var none = Views.Session(S1);
        Assert.Equal("", SessionTable.ArtifactBadge(none));
        Assert.Equal(" ◆1", SessionTable.ArtifactBadge(none with { Artifacts = [new ArtifactLink("A", "u", null)] }));
        Assert.Equal(" ◆9+", SessionTable.ArtifactBadge(none with { Artifacts = Enumerable.Range(0, 12).Select(i => new ArtifactLink($"A{i}", "u", null)).ToList() }));
    }

    // ---- dernière réponse de Claude (question en texte libre) ----------------------------------------------------------

    [Fact]
    public void Derniere_reponse_courte_est_gardee_telle_quelle()
    {
        Assert.Equal("Veux-tu que je continue ?", ReplyPreview.Tail("  Veux-tu que je continue ?  \n"));
        Assert.Equal("", ReplyPreview.Tail(null));
        Assert.Equal("", ReplyPreview.Tail(" \n "));
        Assert.Null(ReplyPreview.Panel(null));
        Assert.NotNull(ReplyPreview.Panel("Une question ?"));
    }

    [Fact]
    public void Derniere_reponse_longue_garde_la_fin_coupee_sur_une_ligne_entiere()
    {
        var text = string.Join('\n', Enumerable.Range(1, 40).Select(i => $"ligne {i}"));

        var tail = ReplyPreview.Tail(text, maxLines: 5, maxChars: 1500);

        Assert.Equal("…\nligne 36\nligne 37\nligne 38\nligne 39\nligne 40", tail);
    }

    [Fact]
    public void Derniere_reponse_trop_longue_en_caracteres_garde_la_fin_sans_couper_un_mot()
    {
        var text = "début " + string.Join(' ', Enumerable.Range(1, 400).Select(i => $"mot{i}")) + " Quelle option choisis-tu ?";

        var tail = ReplyPreview.Tail(text, maxLines: 14, maxChars: 100);

        Assert.StartsWith("…", tail);
        Assert.EndsWith("Quelle option choisis-tu ?", tail);
        Assert.True(tail.Length <= 105);
        Assert.Matches(@"^…mot\d+ ", tail); // coupé après une espace : le premier mot est entier
    }

    [Fact]
    public void Derniere_reponse_ne_laisse_passer_aucune_sequence_d_echappement()
    {
        var tail = ReplyPreview.Tail("Bonjour \u001b]0;titre\u0007 et \u001b[31mrouge");

        Assert.DoesNotContain('\u001b', tail);
        Assert.DoesNotContain('\u0007', tail);
    }

    // ---- configuration : le chemin de sem des commandes est identique à celui de la ligne d'état -------------------------

    [Fact]
    public void Chemin_de_commande_de_la_ligne_d_etat_est_partage_avec_la_configuration()
    {
        Assert.Equal(StatusLine.CommandPath("C:\\a b\\sem.exe", true), Semaphore.Core.Setup.SemCommandLine.CommandPath("C:\\a b\\sem.exe", true));
        using var block = JsonDocument.Parse("{" + StatusLine.InstallBlock("/u/sem", windows: false) + "}");
        Assert.Equal("\"/u/sem\" statusline", block.RootElement.GetProperty("statusLine").GetProperty("command").GetString());
    }
}
