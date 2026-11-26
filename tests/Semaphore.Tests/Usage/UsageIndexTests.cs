using Semaphore.Core;
using Semaphore.Core.Usage;
using Semaphore.Tests.Support;
using static Semaphore.Tests.Support.Jsonl;

namespace Semaphore.Tests.Usage;

public class UsageIndexTests : IDisposable
{
    // 12:00 UTC ; fuseau local = UTC+2 -> il est 14:00 localement, minuit local = 22:00 UTC la veille.
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDir _dir = new();
    private readonly FakeTime _time = new(Now, TimeSpan.FromHours(2));

    public void Dispose() => _dir.Dispose();

    private static string Ts(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    private static string Line(string id, DateTimeOffset at, long input = 0, long output = 0, long cacheRead = 0, long cacheCreation = 0, string model = "claude-opus-4-7") =>
        Assistant(id, model, input, output, cacheRead, cacheCreation, Ts(at));

    private string Transcript(string relative, IEnumerable<string> lines, DateTimeOffset? mtime = null) =>
        _dir.WriteLines(".claude/projects/" + relative, lines, (mtime ?? Now).UtcDateTime);

    private UsageIndex NewIndex(string? cacheDir = null) => new(_dir.Claude, _time, cacheDir);

    // ---- fenêtres ------------------------------------------------------------------------------------------------

    [Fact]
    public void Sans_dossier_projets_le_rapport_est_vide()
    {
        var report = NewIndex().Compute();

        Assert.True(report.Last5Hours.Total.IsZero);
        Assert.True(report.Today.Total.IsZero);
        Assert.True(report.Last7Days.Total.IsZero);
        Assert.Equal(Now, report.At);
        Assert.Equal(TimeSpan.FromHours(2), report.At.Offset);
    }

    [Fact]
    public void Fenetre_5h_inclut_les_messages_recents_et_exclut_les_plus_anciens()
    {
        Transcript("p/a.jsonl",
        [
            Line("m1", Now - TimeSpan.FromHours(4) - TimeSpan.FromMinutes(59), input: 1),
            Line("m2", Now - TimeSpan.FromHours(5) - TimeSpan.FromMinutes(5), input: 10),
            Line("m3", Now - TimeSpan.FromMinutes(1), input: 100)
        ]);

        var report = NewIndex().Compute();

        Assert.Equal(101, report.Last5Hours.Total.Input);
        Assert.Equal("5 h", report.Last5Hours.Label);
        Assert.Equal(111, report.Last7Days.Total.Input);
    }

    [Fact]
    public void Fenetre_du_jour_commence_a_minuit_heure_locale()
    {
        // minuit local = 22:00 UTC la veille
        Transcript("p/a.jsonl",
        [
            Line("avant", new DateTimeOffset(2026, 6, 14, 21, 50, 0, TimeSpan.Zero), input: 1),
            Line("apres", new DateTimeOffset(2026, 6, 14, 22, 5, 0, TimeSpan.Zero), input: 10),
            Line("midi", Now - TimeSpan.FromMinutes(30), input: 100)
        ]);

        var report = NewIndex().Compute();

        Assert.Equal(110, report.Today.Total.Input);
        Assert.Equal(111, report.Last7Days.Total.Input);
        Assert.Equal(100, report.Last5Hours.Total.Input);
    }

    [Fact]
    public void Fenetre_7_jours_exclut_ce_qui_est_plus_vieux_mais_reste_dans_l_horizon()
    {
        Transcript("p/a.jsonl",
        [
            Line("dedans", Now - TimeSpan.FromDays(7) + TimeSpan.FromMinutes(2), input: 1),
            Line("dehors", Now - TimeSpan.FromDays(7) - TimeSpan.FromMinutes(10), input: 10)
        ]);

        Assert.Equal(1, NewIndex().Compute().Last7Days.Total.Input);
    }

    [Fact]
    public void Messages_au_dela_de_l_horizon_de_7_jours_plus_1_h_ne_sont_jamais_retenus()
    {
        Transcript("p/a.jsonl",
        [
            Line("vieux", Now - TimeSpan.FromDays(9), input: 1),
            Line("recent", Now - TimeSpan.FromMinutes(5), input: 2)
        ]);

        Assert.Equal(2, NewIndex().Compute().Last7Days.Total.Input);
    }

    [Fact]
    public void Message_date_dans_le_futur_est_hors_fenetre()
    {
        Transcript("p/a.jsonl", [Line("futur", Now + TimeSpan.FromHours(1), input: 5)]);

        var report = NewIndex().Compute();

        Assert.True(report.Last5Hours.Total.IsZero);
        Assert.True(report.Today.Total.IsZero);
    }

    [Fact]
    public void Avance_de_l_horloge_fait_sortir_les_messages_des_fenetres()
    {
        Transcript("p/a.jsonl", [Line("m1", Now - TimeSpan.FromHours(1), input: 7)]);
        var index = NewIndex();
        Assert.Equal(7, index.Compute().Last5Hours.Total.Input);

        _time.Now = Now + TimeSpan.FromHours(5);

        Assert.True(index.Compute().Last5Hours.Total.IsZero);
        Assert.Equal(7, index.Compute().Last7Days.Total.Input);
    }

    // ---- contenu -------------------------------------------------------------------------------------------------

    [Fact]
    public void Somme_les_transcriptions_de_plusieurs_projets_et_les_sous_agents()
    {
        Transcript("p1/s1.jsonl", [Line("a", Now - TimeSpan.FromMinutes(10), input: 1, output: 2, cacheRead: 3, cacheCreation: 4)]);
        Transcript("p2/s2.jsonl", [Line("b", Now - TimeSpan.FromMinutes(10), input: 10, output: 20, cacheRead: 30, cacheCreation: 40)]);
        Transcript("p2/s2/subagents/agent-x.jsonl", [Line("c", Now - TimeSpan.FromMinutes(10), input: 100)]);

        var total = NewIndex().Compute().Last5Hours.Total;

        Assert.Equal(new TokenCounts(111, 22, 33, 44), total);
    }

    [Fact]
    public void Lignes_assistant_de_meme_id_comptent_une_fois()
    {
        var at = Now - TimeSpan.FromMinutes(3);
        Transcript("p/a.jsonl", [Line("dup", at, input: 5), Line("dup", at, input: 5), Line("dup", at, input: 5)]);

        Assert.Equal(5, NewIndex().Compute().Last5Hours.Total.Input);
    }

    [Fact]
    public void Ventilation_par_modele_triee_par_tokens_frais_decroissants()
    {
        var at = Now - TimeSpan.FromMinutes(3);
        Transcript("p/a.jsonl",
        [
            Line("a", at, input: 10, model: "petit"),
            Line("b", at, input: 1000, output: 500, model: "gros"),
            Line("c", at, input: 5, model: "petit"),
            Line("d", at, cacheRead: 9_999_999, model: "relu") // relectures de cache : pas « frais »
        ]);

        var byModel = NewIndex().Compute().Last5Hours.ByModel;

        Assert.Equal(["gros", "petit", "relu"], byModel.Keys);
        Assert.Equal(15, byModel["petit"].Input);
    }

    [Fact]
    public void Lignes_sans_usage_modele_ou_horodatage_valides_sont_ignorees()
    {
        var at = Now - TimeSpan.FromMinutes(3);
        Transcript("p/a.jsonl",
        [
            Line("ok", at, input: 1),
            Line("synthetique", at, input: 100, model: "<synthetic>"),
            Line("zero", at),
            Assistant("sans-ts", input: 100),
            Assistant("sans-usage", timestamp: Ts(at), withUsage: false),
            Assistant("sans-modele", model: null, input: 100, timestamp: Ts(at)),
            User("question", Ts(at)),
            "pas du json",
            """{"type":"assistant","message":{"id":"tronque","usage":{"input_tokens":"""
        ]);

        var total = NewIndex().Compute().Last5Hours.Total;

        Assert.Equal(1, total.Input);
    }

    // ---- index incrémental ---------------------------------------------------------------------------------------

    [Fact]
    public void Fichier_modifie_est_relu_a_partir_de_l_offset_sans_double_comptage()
    {
        var path = Transcript("p/a.jsonl", [Line("m1", Now - TimeSpan.FromMinutes(20), input: 1)], Now - TimeSpan.FromMinutes(20));
        var index = NewIndex();
        Assert.Equal(1, index.Compute().Last5Hours.Total.Input);

        File.AppendAllText(path, Line("m2", Now - TimeSpan.FromMinutes(10), input: 10) + "\n");
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime);

        Assert.Equal(11, index.Compute().Last5Hours.Total.Input);
        Assert.Equal(11, index.Compute().Last5Hours.Total.Input); // 3e passage : stable
    }

    [Fact]
    public void Fichier_inchange_n_est_pas_relu()
    {
        var mtime = Now - TimeSpan.FromMinutes(5);
        var line = Line("m1", Now - TimeSpan.FromMinutes(5), input: 1);
        var path = Transcript("p/a.jsonl", [line], mtime);
        var index = NewIndex();
        Assert.Equal(1, index.Compute().Last5Hours.Total.Input);

        // même taille, même date, contenu différent : si le fichier était relu depuis zéro le total changerait
        var length = new FileInfo(path).Length;
        File.WriteAllText(path, Line("m9", Now - TimeSpan.FromMinutes(5), input: 9) + "\n");
        Assert.Equal(length, new FileInfo(path).Length);
        File.SetLastWriteTimeUtc(path, mtime.UtcDateTime);

        Assert.Equal(1, index.Compute().Last5Hours.Total.Input);
    }

    [Fact]
    public void Fichier_modifie_mais_meme_taille_est_relu_a_partir_de_la_fin_et_ne_perd_rien()
    {
        var mtime = Now - TimeSpan.FromMinutes(5);
        var path = Transcript("p/a.jsonl", [Line("m1", Now - TimeSpan.FromMinutes(5), input: 1)], mtime);
        var index = NewIndex();
        index.Compute();

        File.SetLastWriteTimeUtc(path, Now.UtcDateTime); // date changée, aucun ajout

        Assert.Equal(1, index.Compute().Last5Hours.Total.Input);
    }

    [Fact]
    public void Fichier_plus_vieux_que_l_horizon_n_est_jamais_ouvert()
    {
        // le fichier trop ancien contient pourtant un message récent (50 tokens) : s'il était lu, il serait compté
        var path = Transcript("p/vieux.jsonl", [Line("m1", Now - TimeSpan.FromMinutes(5), input: 50)], Now - TimeSpan.FromDays(8) - TimeSpan.FromHours(2));
        Transcript("p/frais.jsonl", [Line("m2", Now - TimeSpan.FromMinutes(5), input: 1)]);

        var report = NewIndex().Compute();

        Assert.Equal(1, report.Last5Hours.Total.Input);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Fichier_reecrit_plus_court_repart_de_zero()
    {
        var path = Transcript("p/a.jsonl",
            [Line("m1", Now - TimeSpan.FromMinutes(20), input: 1), Line("m2", Now - TimeSpan.FromMinutes(19), input: 1)],
            Now - TimeSpan.FromMinutes(19));
        var index = NewIndex();
        Assert.Equal(2, index.Compute().Last5Hours.Total.Input);

        File.WriteAllText(path, Line("n1", Now - TimeSpan.FromMinutes(5), input: 40) + "\n");
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime);

        Assert.Equal(40, index.Compute().Last5Hours.Total.Input);
    }

    [Fact]
    public void Fichier_supprime_disparait_du_total()
    {
        var path = Transcript("p/a.jsonl", [Line("m1", Now - TimeSpan.FromMinutes(5), input: 3)]);
        var index = NewIndex();
        Assert.Equal(3, index.Compute().Last5Hours.Total.Input);

        File.Delete(path);

        Assert.True(index.Compute().Last5Hours.Total.IsZero);
    }

    // ---- persistance ---------------------------------------------------------------------------------------------

    [Fact]
    public void Index_persiste_est_recharge_sans_relire_les_fichiers()
    {
        var cache = _dir.Combine("cache");
        var mtime = Now - TimeSpan.FromMinutes(5);
        var path = Transcript("p/a.jsonl", [Line("m1", Now - TimeSpan.FromMinutes(5), input: 4, output: 1, cacheRead: 2, cacheCreation: 3)], mtime);
        Assert.Equal(new TokenCounts(4, 1, 2, 3), NewIndex(cache).Compute().Last5Hours.Total);
        Assert.True(File.Exists(Path.Combine(cache, "usage-index.json")));

        // même taille/date, contenu différent : un nouvel index qui relirait le fichier verrait 9
        var length = new FileInfo(path).Length;
        File.WriteAllText(path, Line("m1", Now - TimeSpan.FromMinutes(5), input: 9, output: 1, cacheRead: 2, cacheCreation: 3) + "\n");
        Assert.Equal(length, new FileInfo(path).Length);
        File.SetLastWriteTimeUtc(path, mtime.UtcDateTime);

        var total = NewIndex(cache).Compute().Last5Hours.Total;

        Assert.Equal(new TokenCounts(4, 1, 2, 3), total);
    }

    [Fact]
    public void Index_persiste_continue_en_incremental_apres_rechargement()
    {
        var cache = _dir.Combine("cache");
        var path = Transcript("p/a.jsonl", [Line("m1", Now - TimeSpan.FromMinutes(20), input: 1)], Now - TimeSpan.FromMinutes(20));
        NewIndex(cache).Compute();

        File.AppendAllText(path, Line("m2", Now - TimeSpan.FromMinutes(5), input: 10) + "\n");
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime);

        Assert.Equal(11, NewIndex(cache).Compute().Last5Hours.Total.Input);
    }

    [Theory]
    [InlineData("{ pas du json")]
    [InlineData("""{"Version":999,"Files":[]}""")]
    public void Cache_illisible_ou_d_une_autre_version_est_reconstruit(string content)
    {
        var cache = _dir.Combine("cache");
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "usage-index.json"), content);
        Transcript("p/a.jsonl", [Line("m1", Now - TimeSpan.FromMinutes(5), input: 6)]);

        Assert.Equal(6, NewIndex(cache).Compute().Last5Hours.Total.Input);
    }

    [Fact]
    public void Dossier_de_cache_impossible_a_creer_ne_bloque_pas_le_calcul()
    {
        var blocker = _dir.Write("fichier-bloquant", "x");
        Transcript("p/a.jsonl", [Line("m1", Now - TimeSpan.FromMinutes(5), input: 2)]);

        // le « dossier » de cache est en réalité un fichier : la sauvegarde échoue, le résultat reste correct
        var report = NewIndex(Path.Combine(blocker, "sous")).Compute();

        Assert.Equal(2, report.Last5Hours.Total.Input);
    }
}
