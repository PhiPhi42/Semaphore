using System.Text;
using Semaphore.Core.Transcripts;
using Semaphore.Tests.Support;
using static Semaphore.Tests.Support.Jsonl;

namespace Semaphore.Tests.Transcripts;

/// <summary>0.12.0 : question à choix (AskUserQuestion) en attente ou répondue, avancement de la transcription, artefacts claude.ai.</summary>
public class Lot0120TranscriptTests
{
    private const string T1 = "2026-11-25T10:00:00.000Z";
    private const string T2 = "2026-11-25T10:00:05.000Z";
    private const string T3 = "2026-11-25T10:01:00.000Z";

    private static TranscriptState Parse(params string[] lines)
    {
        var state = new TranscriptState("test.jsonl");
        foreach (var line in lines) TranscriptParser.Apply(state, Encoding.UTF8.GetBytes(line));
        return state;
    }

    // Format relevé dans une vraie transcription : tool_use AskUserQuestion { questions: [{ question, header, multiSelect, options: [{ label, description }] }] }.
    private static object Ask(params (string Question, string Header, bool Multi, string[] Labels)[] questions) => new
    {
        questions = questions.Select(q => new
        {
            question = q.Question,
            header = q.Header,
            multiSelect = q.Multi,
            options = q.Labels.Select(l => new { label = l, description = "desc " + l }).ToArray()
        }).ToArray()
    };

    private static string AskLine(string messageId = "msg_1", string toolId = "toolu_1", string timestamp = T1, bool multi = false, int questions = 1)
    {
        var list = Enumerable.Range(1, questions).Select(i => ($"Question {i} ?", $"En-tête {i}", multi, new[] { "Oui", "Non", "Peut-être" })).ToArray();
        return Assistant(messageId, timestamp: timestamp, stopReason: "tool_use", content: [ToolUse(toolId, "AskUserQuestion", Ask(list))]);
    }

    private static string AnswerLine(string toolId = "toolu_1", string timestamp = T2, bool error = false) =>
        UserBlocks([new { type = "tool_result", tool_use_id = toolId, content = "Your questions have been answered: \"Question 1 ?\"=\"Non\".", is_error = error }], timestamp);

    // ---- AskUserQuestion -----------------------------------------------------------------------------------------

    [Fact]
    public void Question_sans_resultat_est_en_attente_avec_ses_options()
    {
        var state = Parse(User("Aide-moi", T1), AskLine());

        var choice = state.PendingChoice;
        Assert.NotNull(choice);
        Assert.Equal("toolu_1", choice!.ToolUseId);
        Assert.Equal("Question 1 ?", choice.Question);
        Assert.Equal("En-tête 1", choice.Header);
        Assert.Equal(["Oui", "Non", "Peut-être"], choice.Options.Select(o => o.Label));
        Assert.Equal("desc Non", choice.Options[1].Description);
        Assert.True(choice.IsSupported);
    }

    [Fact]
    public void Question_repondue_n_est_plus_en_attente()
    {
        var state = Parse(AskLine(), AnswerLine());

        Assert.Null(state.PendingChoice);
    }

    [Fact]
    public void Question_refusee_par_l_utilisateur_n_est_plus_en_attente()
    {
        var state = Parse(AskLine(), AnswerLine(error: true));

        Assert.Null(state.PendingChoice);
    }

    [Fact]
    public void Resultat_d_un_autre_outil_laisse_la_question_en_attente()
    {
        var state = Parse(AskLine(), AnswerLine(toolId: "toolu_autre"));

        Assert.NotNull(state.PendingChoice);
    }

    [Fact]
    public void Nouveau_message_de_l_assistant_ou_de_l_utilisateur_clot_la_question()
    {
        Assert.Null(Parse(AskLine(), Assistant("msg_2", content: [Text("suite")])).PendingChoice);
        Assert.Null(Parse(AskLine(), User("Finalement non", T3)).PendingChoice);
    }

    [Fact]
    public void Autre_ligne_du_meme_message_laisse_la_question_en_attente()
    {
        var state = Parse(AskLine(), Assistant("msg_1", content: [Text("en attendant")]));

        Assert.NotNull(state.PendingChoice);
    }

    [Fact]
    public void Plusieurs_questions_ou_choix_multiple_ne_sont_pas_pris_en_charge()
    {
        Assert.False(Parse(AskLine(questions: 2)).PendingChoice!.IsSupported);
        Assert.Equal(2, Parse(AskLine(questions: 2)).PendingChoice!.QuestionCount);
        Assert.False(Parse(AskLine(multi: true)).PendingChoice!.IsSupported);
    }

    [Fact]
    public void Plus_de_neuf_options_ne_sont_pas_prises_en_charge()
    {
        var many = Ask(("Q ?", "H", false, Enumerable.Range(1, 10).Select(i => $"o{i}").ToArray()));
        var state = Parse(Assistant("m", content: [ToolUse("t", "AskUserQuestion", many)]));

        Assert.False(state.PendingChoice!.IsSupported);
    }

    [Fact]
    public void Entree_sans_questions_est_ignoree()
    {
        var state = Parse(Assistant("m", content: [ToolUse("t", "AskUserQuestion", new { })]));

        Assert.Null(state.PendingChoice);
    }

    // ---- avancement de la transcription (effacement des attentes de permission) -----------------------------------

    [Fact]
    public void Resultat_d_outil_avance_la_derniere_entree_sans_changer_la_derniere_date_de_question()
    {
        var state = Parse(Assistant("m1", timestamp: T1, content: [ToolUse("t1", "Bash")]), UserBlocks([new { type = "tool_result", tool_use_id = "t1", content = "ok" }], T3));

        Assert.Equal(DateTimeOffset.Parse(T3), state.LastEntryAt);
        Assert.Equal(DateTimeOffset.Parse(T1), state.LastAt); // comportement d'avant : les résultats d'outils n'étendent pas la durée
        Assert.Empty(state.QuestionTurns);
    }

    [Fact]
    public void Horodatage_rapide_ignore_les_textes_imbriques()
    {
        var line = UserBlocks([new { type = "tool_result", tool_use_id = "t", content = "{\"timestamp\":\"1999-01-01T00:00:00Z\"}" }], T3);

        Assert.Equal(DateTimeOffset.Parse(T3), TranscriptParser.QuickTimestamp(Encoding.UTF8.GetBytes(line)));
    }

    // ---- artefacts -----------------------------------------------------------------------------------------------

    [Fact]
    public void Artefact_dans_un_texte_et_dans_un_resultat_d_outil()
    {
        var state = Parse(
            Assistant("m1", content: [Text("Voici la maquette : https://claude.ai/artifact/8xopzBpuuvfkhEn8jp5AZJ.")]),
            UserBlocks([new { type = "tool_result", tool_use_id = "t", content = "created https://claude.ai/public/artifacts/abc123-def456-ghi789" }], T2));

        Assert.Equal(["8xopzBpuuvfkhEn8jp5AZJ", "abc123-def456-ghi789"], state.Artifacts.Select(a => a.Id));
        Assert.Equal("https://claude.ai/artifact/8xopzBpuuvfkhEn8jp5AZJ", state.Artifacts[0].Url);
        Assert.Equal("https://claude.ai/public/artifacts/abc123-def456-ghi789", state.Artifacts[1].Url);
    }

    [Fact]
    public void Artefact_repete_est_dedoublonne_et_le_titre_complete_le_lien_nu()
    {
        var state = Parse(
            Assistant("m1", content: [Text("https://claude.ai/artifact/AAAAAA111111")]),
            Assistant("m2", content: [Text("Lien : [Tableau de bord](https://claude.ai/artifact/AAAAAA111111) et encore https://claude.ai/artifact/AAAAAA111111")]),
            Assistant("m3", content: [Text("[Autre](https://claude.ai/artifact/BBBBBB222222)")]));

        Assert.Equal(2, state.Artifacts.Count);
        Assert.Equal("Tableau de bord", state.Artifacts[0].Title);
        Assert.Equal("Tableau de bord", state.Artifacts[0].Label);
        Assert.Equal("Autre", state.Artifacts[1].Title);
    }

    [Fact]
    public void Lien_sans_titre_utilise_l_identifiant_comme_libelle()
    {
        var state = Parse(Assistant("m1", content: [Text("https://claude.ai/artifact/AAAAAA111111")]));

        Assert.Equal("AAAAAA111111", Assert.Single(state.Artifacts).Label);
    }

    [Theory]
    [InlineData("https://example.com/artifact/AAAAAA111111")]
    [InlineData("https://claude.ai/chat/AAAAAA111111")]
    [InlineData("parle de claude.ai/artifact sans lien")]
    public void Liens_hors_sujet_ne_sont_pas_des_artefacts(string text)
    {
        Assert.Empty(Parse(Assistant("m1", content: [Text(text)])).Artifacts);
    }

    [Fact]
    public void Lecture_incrementale_ne_relit_que_les_nouvelles_lignes_et_garde_les_artefacts()
    {
        using var dir = new TempDir();
        var path = dir.WriteLines("t.jsonl", [AskLine(), Assistant("m2", content: [Text("https://claude.ai/artifact/AAAAAA111111")])]);
        var cache = new TranscriptCache();

        var first = cache.Get(path);
        Assert.Single(first.Artifacts);
        Assert.Null(first.PendingChoice); // m2 est un autre message : la question est close

        File.AppendAllText(path, Assistant("m3", content: [Text("https://claude.ai/artifact/AAAAAA111111 et https://claude.ai/artifact/BBBBBB222222")]) + "\n");
        var second = cache.Get(path);

        Assert.Same(first, second);
        Assert.Equal(["AAAAAA111111", "BBBBBB222222"], second.Artifacts.Select(a => a.Id)); // pas de doublon, pas de relecture complète
    }

    [Fact]
    public void Fichier_reecrit_remet_les_attentes_et_artefacts_a_zero()
    {
        using var dir = new TempDir();
        var path = dir.WriteLines("t.jsonl", [AskLine(), Assistant("m2", content: [Text("https://claude.ai/artifact/AAAAAA111111")]), User("une très longue question pour grossir le fichier", T3)]);
        var cache = new TranscriptCache();
        Assert.Single(cache.Get(path).Artifacts);

        File.WriteAllText(path, AskLine() + "\n"); // plus court : réécrit

        var state = cache.Get(path);
        Assert.Empty(state.Artifacts);
        Assert.NotNull(state.PendingChoice);
    }
}
