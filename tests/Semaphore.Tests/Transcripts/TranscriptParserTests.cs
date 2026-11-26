using System.Text;
using Semaphore.Core;
using Semaphore.Core.Transcripts;
using Semaphore.Tests.Support;
using static Semaphore.Tests.Support.Jsonl;

namespace Semaphore.Tests.Transcripts;

public class TranscriptParserTests
{
    private static TranscriptState Parse(params string[] lines)
    {
        var state = new TranscriptState("test.jsonl");
        foreach (var line in lines) TranscriptParser.Apply(state, Encoding.UTF8.GetBytes(line));
        return state;
    }

    // ---- dédoublonnage par message.id ----------------------------------------------------------------------------

    [Fact]
    public void Lignes_assistant_partageant_le_meme_id_comptent_une_seule_fois()
    {
        var state = Parse(
            User("Bonjour"),
            Assistant("msg_1", input: 10, output: 5, cacheRead: 100, cacheCreation: 20, content: [Text("a")]),
            Assistant("msg_1", input: 10, output: 5, cacheRead: 100, cacheCreation: 20, content: [ToolUse("tu1", "Bash")]),
            Assistant("msg_1", input: 10, output: 5, cacheRead: 100, cacheCreation: 20, content: [ToolUse("tu2", "Read")]));

        Assert.Equal(new TokenCounts(10, 5, 100, 20), state.Totals);
        Assert.Equal(1, state.Calls);
        Assert.Equal(1, state.Turns[0].Calls);
        // les blocs des trois lignes sont tout de même pris en compte
        Assert.Equal(1, state.Tools["Bash"]);
        Assert.Equal(1, state.Tools["Read"]);
    }

    [Fact]
    public void Messages_distincts_sont_additionnes()
    {
        var state = Parse(
            Assistant("m1", input: 1, output: 2, cacheRead: 3, cacheCreation: 4),
            Assistant("m2", input: 10, output: 20, cacheRead: 30, cacheCreation: 40));

        Assert.Equal(new TokenCounts(11, 22, 33, 44), state.Totals);
        Assert.Equal(2, state.Calls);
    }

    [Fact]
    public void Message_sans_id_est_toujours_compte()
    {
        var state = Parse(Assistant(null, input: 5), Assistant(null, input: 5));

        Assert.Equal(10, state.Totals.Input);
        Assert.Equal(2, state.Calls);
    }

    [Fact]
    public void Un_meme_tool_use_vu_sur_deux_lignes_n_est_compte_qu_une_fois()
    {
        var state = Parse(
            Assistant("m1", input: 1, content: [ToolUse("tu1", "Bash")]),
            Assistant("m1", input: 1, content: [ToolUse("tu1", "Bash")]));

        Assert.Equal(1, state.Tools["Bash"]);
    }

    [Fact]
    public void Usage_a_zero_n_ajoute_ni_appel_ni_tour()
    {
        var state = Parse(Assistant("m1"));

        Assert.True(state.Totals.IsZero);
        Assert.Equal(0, state.Calls);
        Assert.Empty(state.Turns);
    }

    // ---- contexte ------------------------------------------------------------------------------------------------

    [Fact]
    public void Contexte_est_input_plus_cache_read_plus_cache_creation_du_dernier_message()
    {
        var state = Parse(
            Assistant("m1", input: 1000, output: 50, cacheRead: 5000, cacheCreation: 500),
            Assistant("m2", input: 7, output: 999, cacheRead: 60_000, cacheCreation: 300));

        Assert.Equal(60_307, state.LastUsage.Context); // output exclu, m1 ignoré
        Assert.Equal(new TokenCounts(7, 999, 60_000, 300), state.LastUsage);
    }

    [Fact]
    public void Dernier_usage_n_est_pas_ecrase_par_un_doublon()
    {
        var state = Parse(
            Assistant("m1", input: 1, cacheRead: 10),
            Assistant("m2", input: 2, cacheRead: 20),
            Assistant("m1", input: 1, cacheRead: 10)); // ligne rejouée de m1

        Assert.Equal(22, state.LastUsage.Context);
    }

    [Fact]
    public void Modele_synthetique_est_ignore()
    {
        var state = Parse(
            Assistant("m1", model: "claude-opus-4-7[1m]", input: 1),
            Assistant("m2", model: "<synthetic>", input: 1));

        Assert.Equal("claude-opus-4-7[1m]", state.Model);
    }

    [Fact]
    public void Stop_reason_et_dernier_texte_assistant_sont_memorises()
    {
        var state = Parse(
            Assistant("m1", input: 1, stopReason: "tool_use", content: [Text("en cours")]),
            Assistant("m2", input: 1, stopReason: "end_turn", content: [Text("fini")]));

        Assert.Equal("end_turn", state.LastStopReason);
        Assert.Equal("fini", state.LastAssistantText);
        Assert.Equal("fini", state.Report);
    }

    [Fact]
    public void Rapport_du_handback_prime_sur_le_dernier_texte()
    {
        var state = Parse(
            Assistant("m1", input: 1, content: [ToolUse("tu1", "SubagentHandback", new { message = "RAPPORT FINAL" })]),
            Assistant("m2", input: 1, content: [Text("blabla")]));

        Assert.Equal("RAPPORT FINAL", state.Report);
        Assert.Equal("blabla", state.LastAssistantText);
        Assert.Equal(1, state.Tools["SubagentHandback"]);
    }

    [Fact]
    public void Texte_trop_long_est_tronque_a_4000_caracteres()
    {
        var state = Parse(Assistant("m1", input: 1, content: [Text(new string('x', 10_000))]));

        Assert.Equal(4000, state.LastAssistantText!.Length);
    }

    // ---- filtrage des questions ----------------------------------------------------------------------------------

    [Fact]
    public void Vraie_question_est_retenue_et_rattache_ses_tokens()
    {
        var state = Parse(
            User("Corrige le bug", "2026-06-15T10:00:00Z"),
            Assistant("m1", input: 4, output: 6, timestamp: "2026-06-15T10:00:05Z"));

        Assert.Equal("Corrige le bug", state.FirstQuestion);
        Assert.Equal("Corrige le bug", state.LastQuestion);
        var turn = Assert.Single(state.QuestionTurns);
        Assert.Equal(10, turn.Tokens.All);
        Assert.Equal(TimeSpan.FromSeconds(5), state.Duration);
    }

    [Fact]
    public void Question_en_blocs_texte_est_concatenee()
    {
        var state = Parse(UserBlocks([Text("ligne 1"), Text("ligne 2")]));

        Assert.Equal("ligne 1\nligne 2", state.FirstQuestion);
    }

    [Fact]
    public void Question_est_rognee_des_espaces()
    {
        Assert.Equal("salut", Parse(User("  \n salut \n ")).FirstQuestion);
    }

    [Fact]
    public void Question_trop_longue_est_tronquee()
    {
        Assert.Equal(4000, Parse(User(new string('q', 5000))).FirstQuestion!.Length);
    }

    [Fact]
    public void Message_isMeta_est_exclu()
    {
        Assert.Empty(Parse(User("Caveat: ...", isMeta: true)).Turns);
    }

    [Fact]
    public void Tool_result_est_exclu()
    {
        Assert.Empty(Parse(ToolResultLine()).Turns);
    }

    [Fact]
    public void Tool_result_dans_un_tableau_de_blocs_est_exclu()
    {
        // signature binaire absente (espace après les deux-points) : c'est l'analyse JSON qui doit l'écarter
        var line = """{"type":"user","message":{"content":[{"type": "tool_result","content":"x"}]}}""";
        var state = new TranscriptState("t");
        TranscriptParser.Apply(state, Encoding.UTF8.GetBytes(line));

        Assert.Empty(state.Turns);
    }

    [Fact]
    public void Ligne_avec_toolUseResult_est_exclue()
    {
        var line = """{"type":"user","toolUseResult":{"stdout":"x"},"message":{"content":"sortie"}}""";

        Assert.Empty(Parse(line).Turns);
    }

    [Fact]
    public void Resume_de_compactage_est_exclu()
    {
        var line = """{"type":"user","isCompactSummary":true,"message":{"content":"This session is being continued"}}""";

        Assert.Empty(Parse(line).Turns);
    }

    [Theory]
    [InlineData("<command-name>/compact</command-name>")]
    [InlineData("<command-message>compact</command-message>")]
    [InlineData("<command-args></command-args>")]
    [InlineData("<local-command-stdout>ok</local-command-stdout>")]
    [InlineData("<local-command-caveat>Caveat</local-command-caveat>")]
    [InlineData("<system-reminder>rappel</system-reminder>")]
    [InlineData("<task-notification>fini</task-notification>")]
    [InlineData("[Request interrupted by user]")]
    public void Prefixes_systeme_sont_exclus(string text)
    {
        Assert.Empty(Parse(User(text)).Turns);
        Assert.Empty(Parse(User("   " + text)).Turns); // espaces de tête ignorés avant le test du préfixe
    }

    [Fact]
    public void Prefixe_systeme_au_milieu_du_texte_ne_l_exclut_pas()
    {
        var state = Parse(User("Que fait <command-name> dans le code ?"));

        Assert.Equal("Que fait <command-name> dans le code ?", state.FirstQuestion);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Question_vide_est_ignoree(string text)
    {
        Assert.Empty(Parse(User(text)).Turns);
    }

    [Fact]
    public void Contenu_de_type_inattendu_est_ignore()
    {
        Assert.Empty(Parse("""{"type":"user","message":{"content":42}}""").Turns);
        Assert.Empty(Parse("""{"type":"user","message":"texte"}""").Turns);
        Assert.Empty(Parse("""{"type":"user","message":{}}""").Turns);
    }

    [Fact]
    public void Reponse_sans_question_prealable_cree_un_tour_sans_question()
    {
        var state = Parse(Assistant("m1", input: 3));

        var turn = Assert.Single(state.Turns);
        Assert.Null(turn.Question);
        Assert.Null(state.FirstQuestion);
        Assert.Empty(state.QuestionTurns);
    }

    [Fact]
    public void Deux_questions_donnent_deux_tours_avec_leurs_tokens()
    {
        var state = Parse(
            User("Q1"), Assistant("m1", input: 1), Assistant("m2", input: 2),
            User("Q2"), Assistant("m3", input: 4));

        Assert.Equal(["Q1", "Q2"], state.QuestionTurns.Select(t => t.Question));
        Assert.Equal(3, state.Turns[0].Tokens.Input);
        Assert.Equal(2, state.Turns[0].Calls);
        Assert.Equal(4, state.Turns[1].Tokens.Input);
        Assert.Equal("Q2", state.LastQuestion);
    }

    // ---- robustesse ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("pas du json")]
    [InlineData("{\"type\":\"assistant\",\"message\":{\"id\":\"m1\",")] // tronquée
    [InlineData("[\"type\":\"assistant\"]")]
    [InlineData("{\"type\":\"summary\",\"summary\":\"x\"}")]
    public void Lignes_invalides_ou_sans_interet_sont_ignorees(string line)
    {
        var state = Parse(line);

        Assert.True(state.Totals.IsZero);
        Assert.Empty(state.Turns);
    }

    [Fact]
    public void Ligne_invalide_entre_deux_lignes_valides_ne_bloque_pas_la_suite()
    {
        var state = Parse(
            Assistant("m1", input: 1),
            """{"type":"assistant","message":{"id":"m2","usage":{"input_tokens":""",
            Assistant("m3", input: 2));

        Assert.Equal(3, state.Totals.Input);
        Assert.Equal(2, state.Calls);
    }

    [Fact]
    public void Tableau_json_contenant_la_signature_assistant_ne_plante_pas()
    {
        Assert.Empty(Parse("""[{"type":"assistant"}]""").Turns);
    }

    [Fact]
    public void Horodatages_donnent_premiere_et_derniere_date_meme_hors_ordre()
    {
        var state = Parse(
            User("Q", "2026-06-15T10:00:10Z"),
            Assistant("m1", input: 1, timestamp: "2026-06-15T10:00:30Z"),
            Assistant("m2", input: 1, timestamp: "2026-06-15T10:00:20Z"));

        Assert.Equal(DateTimeOffset.Parse("2026-06-15T10:00:10Z"), state.FirstAt);
        Assert.Equal(DateTimeOffset.Parse("2026-06-15T10:00:30Z"), state.LastAt);
        Assert.Equal(TimeSpan.FromSeconds(20), state.Duration);
    }

    [Fact]
    public void Sans_horodatage_la_duree_est_inconnue()
    {
        Assert.Null(Parse(User("Q"), Assistant("m1", input: 1)).Duration);
    }

    [Fact]
    public void Compteurs_non_numeriques_valent_zero()
    {
        var line = """{"type":"assistant","message":{"id":"m1","usage":{"input_tokens":"12","output_tokens":3.5,"cache_read_input_tokens":null}}}""";

        var state = Parse(line);

        Assert.Equal(0, state.Totals.Input);
        Assert.Equal(0, state.Totals.CacheRead);
    }
}

public class TokenCountsTests
{
    [Fact]
    public void Agregats_sont_coherents()
    {
        var t = new TokenCounts(1, 2, 4, 8);

        Assert.Equal(13, t.Context); // 1 + 4 + 8
        Assert.Equal(11, t.Fresh);   // 1 + 2 + 8
        Assert.Equal(15, t.All);
        Assert.False(t.IsZero);
        Assert.True(TokenCounts.Zero.IsZero);
        Assert.Equal(new TokenCounts(2, 4, 8, 16), t + t);
    }
}

public class SemOptionsTests
{
    [Fact]
    public void Taille_par_defaut_200k()
    {
        Assert.Equal(200_000, new SemOptions().ContextMaxFor("claude-opus-4-7", 50_000));
    }

    [Theory]
    [InlineData("claude-opus-4-7[1m]")]
    [InlineData("claude-opus-4-7[1M]")]
    public void Modele_1m_donne_une_fenetre_d_un_million(string model)
    {
        Assert.Equal(1_000_000, new SemOptions().ContextMaxFor(model, 10));
    }

    [Fact]
    public void Modele_inconnu_ou_nul_reste_a_200k()
    {
        Assert.Equal(200_000, new SemOptions().ContextMaxFor(null, 0));
    }

    [Fact]
    public void Usage_observe_au_dela_de_la_limite_bascule_sur_la_grande_fenetre()
    {
        var o = new SemOptions();

        Assert.Equal(1_000_000, o.ContextMaxFor("claude-opus-4-7", 250_000));
        Assert.Equal(1_200_000, o.ContextMaxFor("claude-opus-4-7[1m]", 1_200_000));
        Assert.Equal(200_000, o.ContextMaxFor("claude-opus-4-7", 200_000)); // pile sur la limite : pas de bascule
    }

    [Fact]
    public void Valeurs_personnalisees_sont_respectees()
    {
        var o = new SemOptions { ContextMax = 100, ExtendedContextMax = 500 };

        Assert.Equal(100, o.ContextMaxFor("m", 10));
        Assert.Equal(500, o.ContextMaxFor("m[1m]", 10));
    }

    [Fact]
    public void ExpandHome_gere_tilde_chemin_relatif_au_home_et_chemin_absolu()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.Equal(home, SemOptions.ExpandHome("~"));
        Assert.Equal(Path.Combine(home, "Projects"), SemOptions.ExpandHome("~/Projects"));
        Assert.Equal(Path.Combine(home, "Projects"), SemOptions.ExpandHome("~\\Projects")); // Windows
        Assert.Equal(Path.Combine(home, "Projects", "quorum"), SemOptions.ExpandHome("~\\Projects" + Path.DirectorySeparatorChar + "quorum"));
        Assert.Equal("/tmp/x", SemOptions.ExpandHome("/tmp/x"));
        Assert.Equal("~autre", SemOptions.ExpandHome("~autre"));
    }
}
