using Semaphore.Core;
using Semaphore.Core.Sessions;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Sessions;

public class SessionResolverTests
{
    private static readonly SessionView Quorum = Views.Session("aaaa1111-0000-0000-0000-000000000001", "quorum-api", "/p/quorum", windowName: "quorum");
    private static readonly SessionView Quorum2 = Views.Session("aaaa2222-0000-0000-0000-000000000002", "quorum-front", "/p/quorum-front", windowName: "quorum-2");
    private static readonly SessionView Sgeelt = Views.Session("bbbb3333-0000-0000-0000-000000000003", "cave", "/p/sgeelt", windowName: "sgeelt");

    private static readonly IReadOnlyList<SessionView> All = [Quorum, Quorum2, Sgeelt];

    [Fact]
    public void Id_court_exact()
    {
        Assert.Same(Sgeelt, SessionResolver.Resolve(All, "bbbb3333"));
    }

    [Fact]
    public void Session_id_complet()
    {
        Assert.Same(Quorum2, SessionResolver.Resolve(All, "aaaa2222-0000-0000-0000-000000000002"));
    }

    [Fact]
    public void Prefixe_de_session_id()
    {
        Assert.Same(Quorum, SessionResolver.Resolve(All, "aaaa1"));
        Assert.Same(Sgeelt, SessionResolver.Resolve(All, "bbbb3333-0000"));
    }

    [Fact]
    public void Nom_de_fenetre_exact_prime_sur_la_sous_chaine_d_autres_noms()
    {
        // « quorum » est contenu dans « quorum-2 » mais correspond exactement à la fenêtre de Quorum
        Assert.Same(Quorum, SessionResolver.Resolve(All, "quorum"));
        Assert.Same(Quorum2, SessionResolver.Resolve(All, "quorum-2"));
    }

    [Fact]
    public void Nom_de_session_exact()
    {
        Assert.Same(Sgeelt, SessionResolver.Resolve(All, "cave"));
    }

    [Fact]
    public void Nom_de_projet_deduit_du_dossier()
    {
        Assert.Same(Quorum2, SessionResolver.Resolve(All, "quorum-front"));
    }

    [Fact]
    public void Partie_du_nom_de_fenetre_ou_de_session()
    {
        Assert.Same(Sgeelt, SessionResolver.Resolve(All, "geel"));
        Assert.Same(Quorum2, SessionResolver.Resolve(All, "front"));
        Assert.Same(Sgeelt, SessionResolver.Resolve(All, "av")); // dans le nom « cave »
    }

    [Theory]
    [InlineData("QUORUM-2")]
    [InlineData("Quorum-Front")]
    [InlineData("  quorum-2  ")]
    public void Insensible_a_la_casse_et_aux_espaces(string key)
    {
        Assert.Same(Quorum2, SessionResolver.Resolve(All, key));
    }

    [Fact]
    public void Id_insensible_a_la_casse()
    {
        Assert.Same(Quorum, SessionResolver.Resolve([Quorum], "AAAA1111"));
    }

    [Fact]
    public void Ambiguite_sur_un_prefixe_liste_les_candidats()
    {
        var ex = Assert.Throws<SemException>(() => SessionResolver.Resolve(All, "aaaa"));

        Assert.Contains("ambigu", ex.Message);
        Assert.Contains("quorum-api (aaaa1111)", ex.Message);
        Assert.Contains("quorum-front (aaaa2222)", ex.Message);
        Assert.DoesNotContain("cave", ex.Message);
    }

    [Fact]
    public void Ambiguite_sur_une_partie_du_nom()
    {
        var ex = Assert.Throws<SemException>(() => SessionResolver.Resolve(All, "uor"));

        Assert.Contains("quorum-api (aaaa1111)", ex.Message);
        Assert.Contains("quorum-front (aaaa2222)", ex.Message);
    }

    [Fact]
    public void Deux_sessions_au_meme_nom_exact_sont_ambigues()
    {
        var a = Views.Session("cccc0001-0000-0000-0000-000000000000", "meme", "/p/a", windowName: "w1");
        var b = Views.Session("cccc0002-0000-0000-0000-000000000000", "meme", "/p/b", windowName: "w2");

        var ex = Assert.Throws<SemException>(() => SessionResolver.Resolve([a, b], "meme"));

        Assert.Contains("meme (cccc0001)", ex.Message);
        Assert.Contains("meme (cccc0002)", ex.Message);
    }

    [Fact]
    public void Aucune_correspondance()
    {
        var ex = Assert.Throws<SemException>(() => SessionResolver.Resolve(All, "inconnu"));

        Assert.Contains("Aucune session", ex.Message);
        Assert.Contains("inconnu", ex.Message);
    }

    [Fact]
    public void Liste_vide_donne_aucune_correspondance()
    {
        Assert.Throws<SemException>(() => SessionResolver.Resolve([], "x"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Cle_vide_est_refusee(string key)
    {
        var ex = Assert.Throws<SemException>(() => SessionResolver.Resolve(All, key));

        Assert.Contains("Indique une session", ex.Message);
    }

    [Fact]
    public void Session_hors_tmux_sans_nom_de_fenetre_reste_resolvable_par_nom()
    {
        var s = Views.Session("dddd0000-0000-0000-0000-000000000000", "orphelin", cwd: null, windowName: null);

        Assert.Same(s, SessionResolver.Resolve([s], "orph"));
    }
}

public class SlugTests
{
    [Theory]
    [InlineData("Quorum", "quorum")]
    [InlineData("Café Été", "cafe-ete")]
    [InlineData("Mon Projet 2", "mon-projet-2")]
    [InlineData("a.b:c", "a-b-c")]
    [InlineData("  --Hello   World--  ", "hello-world")]
    [InlineData("a___b", "a-b")]
    [InlineData("Ça va ?", "ca-va")]
    public void Of_normalise_le_texte(string input, string expected)
    {
        Assert.Equal(expected, Slug.Of(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("日本語")]
    [InlineData("---")]
    public void Of_texte_vide_ou_sans_caractere_exploitable_donne_session(string? input)
    {
        Assert.Equal("session", Slug.Of(input));
    }

    [Fact]
    public void Of_tronque_a_24_caracteres_sans_tiret_final()
    {
        var slug = Slug.Of("abcdefghijklmnopqrstuvwx-yz");

        Assert.Equal("abcdefghijklmnopqrstuvwx", slug);
        Assert.Equal("abcdefghijklmnopqrstuvw", Slug.Of("abcdefghijklmnopqrstuvw-xyz")); // coupe sur le tiret
        Assert.True(Slug.Of(new string('a', 100)).Length <= 24);
    }

    [Fact]
    public void ForDirectory_utilise_le_nom_du_dossier()
    {
        Assert.Equal("quorum", Slug.ForDirectory("/Users/p/Projects/quorum"));
        Assert.Equal("quorum", Slug.ForDirectory("/Users/p/Projects/quorum/"));
        Assert.Equal("my-app", Slug.ForDirectory("/Users/p/Projects/My App"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void ForDirectory_vide_donne_session(string? cwd)
    {
        Assert.Equal("session", Slug.ForDirectory(cwd));
    }

    [Fact]
    public void ForDirectory_worktree_donne_projet_tiret_nom()
    {
        Assert.Equal("semaphore-console", Slug.ForDirectory("/Users/p/Projects/semaphore/.claude/worktrees/console"));
        Assert.Equal("semaphore-console", Slug.ForDirectory("/Users/p/Projects/semaphore/.claude/worktrees/console/"));
        Assert.Equal("semaphore-console", Slug.ForDirectory("/Users/p/Projects/semaphore/.claude/worktrees/console/src/Core"));
    }

    [Fact]
    public void ForDirectory_worktree_avec_chemin_windows()
    {
        Assert.Equal("semaphore-feat-x", Slug.ForDirectory(@"C:\dev\semaphore\.claude\worktrees\feat-x"));
    }

    [Fact]
    public void ForDirectory_worktree_avec_separateurs_mixtes_et_antislash_final()
    {
        Assert.Equal("semaphore-feat-x", Slug.ForDirectory(@"C:/dev/semaphore\.claude/worktrees\feat-x\src"));
        Assert.Equal("semaphore-feat-x", Slug.ForDirectory(@"c:\dev\semaphore\.claude\worktrees\feat-x\"));
        Assert.Equal("mon-projet", Slug.ForDirectory(@"C:\Users\p\Mon Projet\"));
    }

    [Fact]
    public void ForDirectory_worktree_au_nom_long_est_tronque()
    {
        var slug = Slug.ForDirectory("/p/un-projet-au-nom-long/.claude/worktrees/une-branche-tres-descriptive");

        Assert.True(slug.Length <= 24);
        Assert.StartsWith("un-projet-au-nom-long", slug);
    }

    [Fact]
    public void ForDirectory_dossier_nomme_worktrees_hors_marqueur_reste_un_dossier_normal()
    {
        Assert.Equal("worktrees", Slug.ForDirectory("/p/repo/worktrees"));
    }

    [Fact]
    public void Unique_sans_conflit_garde_le_slug()
    {
        Assert.Equal("quorum", Slug.Unique("quorum", ["autre", "sgeelt"]));
        Assert.Equal("quorum", Slug.Unique("quorum", []));
    }

    [Fact]
    public void Unique_numerote_a_partir_de_2()
    {
        Assert.Equal("quorum-2", Slug.Unique("quorum", ["quorum"]));
        Assert.Equal("quorum-3", Slug.Unique("quorum", ["quorum", "quorum-2"]));
        Assert.Equal("quorum-4", Slug.Unique("quorum", ["quorum", "quorum-2", "quorum-3"]));
    }

    [Fact]
    public void Unique_reutilise_le_premier_numero_libre_et_ignore_la_casse()
    {
        Assert.Equal("quorum-2", Slug.Unique("quorum", ["QUORUM", "quorum-3"]));
    }
}
