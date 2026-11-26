using System.Text;
using Semaphore.Core;
using Semaphore.Core.Transcripts;
using Semaphore.Tests.Support;
using static Semaphore.Tests.Support.Jsonl;

namespace Semaphore.Tests.Transcripts;

public class JsonlTailTests
{
    private static (List<string> Lines, long Offset) Read(string path, long offset)
    {
        var lines = new List<string>();
        var next = JsonlTail.Read(path, offset, l => lines.Add(Encoding.UTF8.GetString(l)));
        return (lines, next);
    }

    [Fact]
    public void Lit_les_lignes_completes_et_ignore_les_lignes_vides()
    {
        using var dir = new TempDir();
        var path = dir.Write("a.jsonl", "un\n\ndeux\n");

        var (lines, offset) = Read(path, 0);

        Assert.Equal(["un", "deux"], lines);
        Assert.Equal(new FileInfo(path).Length, offset);
    }

    [Fact]
    public void Derniere_ligne_incomplete_n_est_pas_consommee_puis_lue_une_fois_terminee()
    {
        using var dir = new TempDir();
        var path = dir.Write("a.jsonl", "un\ndeu");

        var (first, offset) = Read(path, 0);
        Assert.Equal(["un"], first);
        Assert.Equal(3, offset);

        File.AppendAllText(path, "x\n");
        var (second, offset2) = Read(path, offset);
        Assert.Equal(["deux"], second);
        Assert.Equal(8, offset2);
    }

    [Fact]
    public void Fichier_tronque_repart_du_debut()
    {
        using var dir = new TempDir();
        var path = dir.Write("a.jsonl", "a\n");

        var (lines, offset) = Read(path, 999);

        Assert.Equal(["a"], lines);
        Assert.Equal(2, offset);
    }

    [Fact]
    public void Ligne_plus_grande_que_le_tampon_est_lue_en_entier()
    {
        using var dir = new TempDir();
        var big = new string('z', (1 << 20) + 500);
        var path = dir.Write("a.jsonl", big + "\nfin\n");

        var (lines, _) = Read(path, 0);

        Assert.Equal(2, lines.Count);
        Assert.Equal(big.Length, lines[0].Length);
        Assert.Equal("fin", lines[1]);
    }
}

public class TranscriptCacheTests
{
    [Fact]
    public void Fichier_introuvable_leve_une_SemException()
    {
        using var dir = new TempDir();

        Assert.Throws<SemException>(() => new TranscriptCache().Get(dir.Combine("absent.jsonl")));
    }

    [Fact]
    public void Lecture_incrementale_ne_recompte_pas_les_lignes_deja_lues()
    {
        using var dir = new TempDir();
        var path = dir.WriteLines("s.jsonl", [User("Q1"), Assistant("m1", input: 10)], new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        var cache = new TranscriptCache();

        Assert.Equal(10, cache.Get(path).Totals.Input);

        File.AppendAllText(path, Assistant("m2", input: 5) + "\n");
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 6, 2, 0, 0, 0, DateTimeKind.Utc));
        var state = cache.Get(path);

        Assert.Equal(15, state.Totals.Input);
        Assert.Equal(2, state.Calls);
        Assert.Single(state.QuestionTurns);
    }

    [Fact]
    public void Fichier_inchange_n_est_pas_relu()
    {
        using var dir = new TempDir();
        var mtime = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var path = dir.WriteLines("s.jsonl", [Assistant("m1", input: 10)], mtime);
        var cache = new TranscriptCache();
        var first = cache.Get(path);

        // même taille, même date : tout contenu différent prouve qu'aucune relecture n'a lieu
        var original = new FileInfo(path).Length;
        File.WriteAllText(path, Assistant("m1", input: 99).PadRight((int)original - 1) + "\n");
        Assert.Equal(original, new FileInfo(path).Length);
        File.SetLastWriteTimeUtc(path, mtime);

        var second = cache.Get(path);

        Assert.Same(first, second);
        Assert.Equal(10, second.Totals.Input);
    }

    [Fact]
    public void Fichier_reecrit_plus_court_est_relu_depuis_zero()
    {
        using var dir = new TempDir();
        var path = dir.WriteLines("s.jsonl", [Assistant("m1", input: 10), Assistant("m2", input: 10)], new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        var cache = new TranscriptCache();
        Assert.Equal(20, cache.Get(path).Totals.Input);

        File.WriteAllText(path, Assistant("m9", input: 7) + "\n");
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 6, 2, 0, 0, 0, DateTimeKind.Utc));
        var state = cache.Get(path);

        Assert.Equal(7, state.Totals.Input);
        Assert.Equal(1, state.Calls);
    }

    [Fact]
    public void Ligne_partielle_en_fin_de_fichier_est_completee_au_passage_suivant()
    {
        using var dir = new TempDir();
        var full = Assistant("m1", input: 10);
        var path = dir.Write("s.jsonl", full[..20], new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        var cache = new TranscriptCache();
        Assert.True(cache.Get(path).Totals.IsZero);

        File.AppendAllText(path, full[20..] + "\n");
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 6, 2, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(10, cache.Get(path).Totals.Input);
    }
}

public class TranscriptLocatorTests
{
    [Fact]
    public void Retrouve_la_transcription_dans_n_importe_quel_dossier_de_projet()
    {
        using var dir = new TempDir();
        var expected = dir.Write(".claude/projects/-Users-p-proj/abc-123.jsonl", "");
        dir.Write(".claude/projects/-autre/zzz.jsonl", "");

        Assert.Equal(expected, new TranscriptLocator(dir.Claude).Find("abc-123"));
    }

    [Fact]
    public void Session_inconnue_ou_dossier_projets_absent_donne_null()
    {
        using var dir = new TempDir();
        var locator = new TranscriptLocator(dir.Claude);
        Assert.Null(locator.Find("abc")); // pas de dossier projects

        dir.Write(".claude/projects/p/x.jsonl", "");
        Assert.Null(locator.Find("abc"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../secret")]
    [InlineData("a/b")]
    [InlineData("a b")]
    [InlineData("..")]
    public void Identifiant_dangereux_est_refuse(string id)
    {
        using var dir = new TempDir();
        dir.Write(".claude/projects/p/secret.jsonl", "");
        dir.Write("secret.jsonl", "");

        Assert.Null(new TranscriptLocator(dir.Claude).Find(id));
    }

    [Fact]
    public void Identifiant_trop_long_est_refuse()
    {
        using var dir = new TempDir();
        var id = new string('a', 81);
        dir.Write($".claude/projects/p/{id}.jsonl", "");

        Assert.Null(new TranscriptLocator(dir.Claude).Find(id));
    }

    [Fact]
    public void Dossier_des_sous_agents_se_deduit_du_chemin_de_la_transcription()
    {
        var path = Path.Combine("x", "projects", "p", "sess-1.jsonl");

        Assert.Equal(Path.Combine("x", "projects", "p", "sess-1", "subagents"), TranscriptLocator.SubagentsDir(path));
    }
}

public class SubagentReaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private sealed class Fixture : IDisposable
    {
        public TempDir Dir { get; } = new();
        public FakeTime Time { get; } = new(Now);
        public string Transcript { get; }
        public string SubDir { get; }
        public SubagentReader Reader { get; }

        public Fixture()
        {
            Transcript = Dir.Write("projects/p/sess-1.jsonl", "");
            SubDir = Dir.Combine("projects", "p", "sess-1", "subagents");
            Directory.CreateDirectory(SubDir);
            Reader = new SubagentReader(new TranscriptCache(), Time);
        }

        public string Agent(string id, IEnumerable<string> lines, DateTimeOffset? mtime = null) =>
            Dir.WriteLines($"projects/p/sess-1/subagents/agent-{id}.jsonl", lines, (mtime ?? Now).UtcDateTime);

        public string Meta(string id, string json, DateTimeOffset? mtime = null) =>
            Dir.Write($"projects/p/sess-1/subagents/agent-{id}.meta.json", json, (mtime ?? Now).UtcDateTime);

        public void Dispose() => Dir.Dispose();
    }

    [Fact]
    public void Sans_dossier_de_sous_agents_la_liste_est_vide()
    {
        using var dir = new TempDir();
        var transcript = dir.Write("projects/p/s.jsonl", "");
        var reader = new SubagentReader(new TranscriptCache(), new FakeTime(Now));

        Assert.Empty(reader.List(transcript));
        Assert.Equal((0, 0), reader.Count(transcript));
    }

    [Fact]
    public void Detaille_consigne_outils_tokens_modele_et_rapport()
    {
        using var f = new Fixture();
        f.Agent("a1",
        [
            User("Explore le dépôt et liste les tests", "2026-06-15T11:00:00Z"),
            Assistant("m1", model: "claude-haiku-4-5", input: 10, output: 5, cacheRead: 1000, cacheCreation: 100,
                timestamp: "2026-06-15T11:00:10Z", content: [ToolUse("t1", "Grep"), ToolUse("t2", "Read")]),
            Assistant("m2", model: "claude-haiku-4-5", input: 20, output: 15, cacheRead: 2000, cacheCreation: 0,
                timestamp: "2026-06-15T11:01:00Z", stopReason: "end_turn",
                content: [ToolUse("t3", "Read"), Text("Voici le bilan.")])
        ]);
        f.Meta("a1", """{"agentType":"Explore","description":"Cartographier les tests","finished":true}""");

        var info = Assert.Single(f.Reader.List(f.Transcript));

        Assert.Equal("a1", info.AgentId);
        Assert.Equal("Explore", info.Type);
        Assert.Equal("Cartographier les tests", info.Description);
        Assert.Equal("Explore le dépôt et liste les tests", info.Prompt);
        Assert.Equal(2, info.Tools["Read"]);
        Assert.Equal(1, info.Tools["Grep"]);
        Assert.Equal(new TokenCounts(30, 20, 3000, 100), info.Tokens);
        Assert.Equal("claude-haiku-4-5", info.Model);
        Assert.Equal(TimeSpan.FromMinutes(1), info.Duration);
        Assert.Equal("Voici le bilan.", info.Report);
        Assert.True(info.Finished);
    }

    [Fact]
    public void Le_rapport_du_handback_est_prefere_au_dernier_texte()
    {
        using var f = new Fixture();
        f.Agent("a1",
        [
            User("Fais X"),
            Assistant("m1", input: 1, content: [ToolUse("t1", "SubagentHandback", new { message = "Rapport officiel" }), Text("texte libre")])
        ]);

        Assert.Equal("Rapport officiel", f.Reader.List(f.Transcript).Single().Report);
    }

    [Fact]
    public void Meta_finished_false_est_actif_meme_si_le_fichier_est_ancien()
    {
        using var f = new Fixture();
        f.Agent("a1", [User("Q"), Assistant("m1", input: 1, stopReason: "end_turn")], Now - TimeSpan.FromHours(2));
        f.Meta("a1", """{"finished":false}""");

        Assert.False(f.Reader.List(f.Transcript).Single().Finished);
        Assert.Equal((1, 1), f.Reader.Count(f.Transcript));
    }

    [Fact]
    public void Meta_finished_true_est_termine_meme_si_le_fichier_est_recent()
    {
        using var f = new Fixture();
        f.Agent("a1", [User("Q"), Assistant("m1", input: 1, stopReason: "tool_use")]);
        f.Meta("a1", """{"finished":true}""");

        Assert.True(f.Reader.List(f.Transcript).Single().Finished);
        Assert.Equal((0, 1), f.Reader.Count(f.Transcript));
    }

    [Fact]
    public void Sans_meta_end_turn_signifie_termine()
    {
        using var f = new Fixture();
        f.Agent("a1", [User("Q"), Assistant("m1", input: 1, stopReason: "end_turn")]);

        Assert.True(f.Reader.List(f.Transcript).Single().Finished);
    }

    [Fact]
    public void Sans_meta_ni_end_turn_recent_est_actif_et_inactif_depuis_plus_de_3_minutes_est_termine()
    {
        using var f = new Fixture();
        f.Agent("recent", [User("Q"), Assistant("m1", input: 1, stopReason: "tool_use")], Now - TimeSpan.FromSeconds(30));
        f.Agent("ancien", [User("Q"), Assistant("m2", input: 1, stopReason: "tool_use")], Now - TimeSpan.FromMinutes(4));

        var list = f.Reader.List(f.Transcript).ToDictionary(i => i.AgentId);

        Assert.False(list["recent"].Finished);
        Assert.True(list["ancien"].Finished);
    }

    [Fact]
    public void Count_sans_meta_se_base_sur_l_inactivite_seulement()
    {
        using var f = new Fixture();
        f.Agent("recent", [Assistant("m1", input: 1, stopReason: "end_turn")], Now - TimeSpan.FromSeconds(10));
        f.Agent("ancien", [Assistant("m2", input: 1)], Now - TimeSpan.FromMinutes(10));

        // Count n'analyse pas les transcriptions : end_turn n'est pas consulté
        Assert.Equal((1, 2), f.Reader.Count(f.Transcript));
    }

    [Fact]
    public void Meta_illisible_est_ignoree()
    {
        using var f = new Fixture();
        f.Agent("a1", [User("Q"), Assistant("m1", input: 1, stopReason: "end_turn")]);
        f.Meta("a1", "{ pas du json");

        var info = Assert.Single(f.Reader.List(f.Transcript));

        Assert.Null(info.Type);
        Assert.True(info.Finished);
    }

    [Fact]
    public void Meta_finished_non_booleen_est_ignore()
    {
        using var f = new Fixture();
        f.Agent("a1", [User("Q"), Assistant("m1", input: 1, stopReason: "end_turn")]);
        f.Meta("a1", """{"agentType":"Plan","finished":"oui"}""");

        var info = f.Reader.List(f.Transcript).Single();

        Assert.Equal("Plan", info.Type);
        Assert.True(info.Finished); // retombe sur end_turn
    }

    [Fact]
    public void Changement_de_meta_est_pris_en_compte()
    {
        using var f = new Fixture();
        f.Agent("a1", [User("Q"), Assistant("m1", input: 1, stopReason: "tool_use")]);
        f.Meta("a1", """{"finished":false}""", Now - TimeSpan.FromMinutes(2));
        Assert.False(f.Reader.List(f.Transcript).Single().Finished);

        f.Meta("a1", """{"finished":true}""", Now);

        Assert.True(f.Reader.List(f.Transcript).Single().Finished);
    }

    [Fact]
    public void Liste_triee_par_premiere_activite_et_ignore_les_fichiers_hors_motif()
    {
        using var f = new Fixture();
        f.Agent("tard", [User("Q", "2026-06-15T11:30:00Z"), Assistant("m1", input: 1, timestamp: "2026-06-15T11:30:05Z")]);
        f.Agent("tot", [User("Q", "2026-06-15T10:00:00Z"), Assistant("m2", input: 1, timestamp: "2026-06-15T10:00:05Z")]);
        f.Agent("sans-date", [Assistant("m3", input: 1)]);
        f.Dir.Write("projects/p/sess-1/subagents/notes.jsonl", "{}");

        var ids = f.Reader.List(f.Transcript).Select(i => i.AgentId).ToList();

        Assert.Equal(["tot", "tard", "sans-date"], ids);
    }
}
