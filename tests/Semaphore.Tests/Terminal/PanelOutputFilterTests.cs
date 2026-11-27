using System.Text;
using Semaphore.Core.Terminal;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Terminal;

/// <summary>Filtre de sortie du panneau d'attache : réécriture de la marge, sûreté de l'injection, déclencheurs de redessin, séquences coupées entre deux trames.</summary>
public class PanelOutputFilterTests
{
    private const string Esc = "\u001b";

    private static string Run(PanelOutputFilter filter, string text) => Encoding.UTF8.GetString(filter.Process(Encoding.UTF8.GetBytes(text)));

    private static PanelOutputFilter Filter(int rows = 28) => new() { ContentRows = rows };

    [Theory]
    [InlineData("[1;30r", "[1;28r")]   // le bas dépasse : ramené aux lignes du programme
    [InlineData("[r", "[1;28r")]       // marge pleine = pleine hauteur du programme, pas du terminal
    [InlineData("[3;r", "[3;28r")]
    [InlineData("[;10r", "[1;10r")]
    [InlineData("[5;10r", "[5;10r")]   // déjà dans les limites : inchangée
    [InlineData("[1;28r", "[1;28r")]
    public void DECSTBM_est_reecrit_avec_un_bas_au_plus_egal_aux_lignes_du_programme(string input, string expected)
    {
        var filter = Filter();

        var output = Run(filter, $"avant{Esc}{input}apres");

        Assert.Equal($"avant{Esc}{expected}apres", output);
        Assert.True(filter.RedrawRequested);
        Assert.True(filter.Safe);
    }

    [Fact]
    public void Sans_lignes_reservees_rien_n_est_reecrit()
    {
        var filter = Filter(0);

        Assert.Equal($"{Esc}[1;30r", Run(filter, $"{Esc}[1;30r"));
    }

    [Fact]
    public void Une_sequence_DECSTBM_coupee_entre_deux_trames_est_retenue_puis_reecrite()
    {
        var filter = Filter();

        var first = Run(filter, $"abc{Esc}[1;3");
        Assert.Equal("abc", first);
        Assert.False(filter.Safe); // au milieu d'une séquence : rien ne doit être injecté

        var second = Run(filter, "0rdef");
        Assert.Equal($"{Esc}[1;28rdef", second);
        Assert.True(filter.Safe);
    }

    [Theory]
    [InlineData("\u001b")]
    [InlineData("\u001b[")]
    [InlineData("\u001b[1;")]
    [InlineData("\u001b[?20")]
    [InlineData("\u001b]0;titre")]
    [InlineData("\u001b(")]
    public void Une_sequence_incomplete_rend_le_flux_non_sur(string partial)
    {
        var filter = Filter();

        Run(filter, "texte" + partial);

        Assert.False(filter.Safe);
    }

    [Fact]
    public void Les_sequences_non_candidates_sont_transmises_au_fil_de_l_eau()
    {
        var filter = Filter();

        Assert.Equal($"{Esc}[?20", Run(filter, $"{Esc}[?20")); // mode privé sans interception : rien n'est retenu (le suivi des modes se fait au passage)
        Assert.Equal("25h", Run(filter, "25h"));
        Assert.Equal($"{Esc}[<5", Run(filter, $"{Esc}[<5")); // autre préfixe : jamais retenu
        Assert.Equal($"{Esc}]0;titre", Run(filter, $"{Esc}]0;titre"));
        Assert.Equal("\u0007ok", Run(filter, "\u0007ok"));
        Assert.True(filter.Safe);
    }

    [Fact]
    public void Un_caractere_UTF8_coupe_entre_deux_trames_n_est_pas_un_point_d_injection()
    {
        var filter = Filter();
        var bytes = Encoding.UTF8.GetBytes("é€😀"); // 2, 3 et 4 octets

        var written = new List<byte>();
        foreach (var b in bytes)
        {
            written.AddRange(filter.Process([b]));
            // sûr seulement quand le caractère en cours est complet
            var complete = written.Count is 2 or 5 or 9;
            Assert.True(filter.Safe == complete, $"après {written.Count} octets : sûr = {filter.Safe}");
        }

        Assert.Equal(bytes, written);
    }

    [Fact]
    public void Une_mise_a_jour_synchronisee_n_est_pas_un_point_d_injection()
    {
        var filter = Filter();

        Run(filter, $"{Esc}[?2026hecran en cours");
        Assert.False(filter.Safe);

        Run(filter, $"{Esc}[?2026l");
        Assert.True(filter.Safe);
    }

    [Fact]
    public void Un_curseur_sauvegarde_et_pas_restaure_bloque_l_injection()
    {
        var filter = Filter();

        Run(filter, $"{Esc}7texte");
        Assert.False(filter.Safe);
        Run(filter, $"{Esc}8");
        Assert.True(filter.Safe);

        Run(filter, $"{Esc}[s");
        Assert.False(filter.Safe);
        Run(filter, $"{Esc}[u");
        Assert.True(filter.Safe);
    }

    [Fact]
    public void Les_sequences_clavier_kitty_ne_sont_pas_prises_pour_une_restauration_du_curseur()
    {
        var filter = Filter();

        Run(filter, $"{Esc}7");
        Run(filter, $"{Esc}[>1u{Esc}[<u{Esc}[=0u"); // protocole clavier : CSI u avec préfixe, pas un DECRC

        Assert.False(filter.Safe);
    }

    [Theory]
    [InlineData("[J")]
    [InlineData("[0J")]
    [InlineData("[2J")]
    [InlineData("[3J")]
    [InlineData("[?1049h")]
    [InlineData("[?1049l")]
    [InlineData("[?1047h")]
    [InlineData("[?47l")]
    [InlineData("[?1;1049h")]
    public void Les_sequences_qui_peuvent_toucher_le_panneau_demandent_un_redessin(string input)
    {
        var filter = Filter();

        Assert.Equal($"{Esc}{input}", Run(filter, $"{Esc}{input}"));

        Assert.True(filter.RedrawRequested);
        filter.Acknowledge();
        Assert.False(filter.RedrawRequested);
    }

    [Theory]
    [InlineData("[1J")]
    [InlineData("[K")]
    [InlineData("[2K")]
    [InlineData("[H")]
    [InlineData("[31m")]
    [InlineData("[?25l")]
    [InlineData("[?2004h")]
    public void Les_autres_sequences_ne_demandent_rien(string input)
    {
        var filter = Filter();

        Run(filter, $"{Esc}{input}");

        Assert.False(filter.RedrawRequested);
    }

    [Fact]
    public void RIS_demande_le_redessin_et_le_retablissement_de_la_marge_et_oublie_l_etat()
    {
        var filter = Filter();
        Run(filter, $"{Esc}7{Esc}[?2026h");
        Assert.False(filter.Safe);

        Run(filter, $"{Esc}c");

        Assert.True(filter.RedrawRequested);
        Assert.True(filter.MarginLost);
        Assert.True(filter.Safe); // un reset efface aussi le curseur sauvegardé et la mise à jour synchronisée
    }

    [Fact]
    public void Un_reset_doux_remet_la_marge_a_zero()
    {
        var filter = Filter();

        Assert.Equal($"{Esc}[!p", Run(filter, $"{Esc}[!p"));

        Assert.True(filter.MarginLost);
    }

    [Fact]
    public void Une_chaine_OSC_terminee_par_ST_ou_BEL_ne_laisse_pas_le_filtre_bloque()
    {
        var filter = Filter();

        Run(filter, $"{Esc}]0;titre{Esc}\\");
        Assert.True(filter.Safe);
        Run(filter, $"{Esc}]8;;http://x\u0007texte{Esc}]8;;\u0007");
        Assert.True(filter.Safe);
    }

    [Fact]
    public void Un_ESC_dans_une_sequence_en_ouvre_une_nouvelle_sans_rien_perdre()
    {
        var filter = Filter();

        var output = Run(filter, $"{Esc}[1;{Esc}[1;30r");

        Assert.Equal($"{Esc}[1;{Esc}[1;28r", output);
        Assert.True(filter.Safe);
    }

    [Fact]
    public void Le_texte_ordinaire_passe_a_l_identique_quelle_que_soit_la_decoupe()
    {
        var text = $"ligne {Esc}[31mrouge{Esc}[0m\r\n{Esc}[38;5;180mé{Esc}[2K{Esc}[1;28rfin";
        var bytes = Encoding.UTF8.GetBytes(text);
        for (var cut = 1; cut < bytes.Length; cut++)
        {
            var filter = Filter();
            var output = filter.Process(bytes.AsSpan(0, cut)).Concat(filter.Process(bytes.AsSpan(cut))).ToArray();
            Assert.Equal(text, Encoding.UTF8.GetString(output));
            Assert.True(filter.Safe);
        }
    }

    [Fact]
    public void Un_caractere_UTF8_coupe_en_fin_de_bloc_apres_du_texte_est_detecte_meme_en_copie_par_bloc()
    {
        var filter = Filter();
        var bytes = Encoding.UTF8.GetBytes("abc€");

        filter.Process(bytes.AsSpan(0, 5)); // « abc » + 2 octets sur 3
        Assert.False(filter.Safe);
        filter.Process(bytes.AsSpan(5));
        Assert.True(filter.Safe);
    }

    [Fact]
    public void Une_chaine_OSC_se_termine_par_BEL_ou_ST_mais_un_DCS_seulement_par_ST()
    {
        var filter = Filter();

        Run(filter, $"{Esc}]0;titre\u0007");
        Assert.True(filter.Safe);

        Run(filter, $"{Esc}Pq#0;2;0;0;0\u0007"); // BEL dans un DCS : la chaîne continue
        Assert.False(filter.Safe);
        Run(filter, $"{Esc}\\");
        Assert.True(filter.Safe);
    }

    [Fact]
    public void Un_ESC_dans_une_chaine_suivi_d_autre_chose_que_ST_ouvre_une_nouvelle_sequence()
    {
        var filter = Filter();

        var output = Run(filter, $"{Esc}]0;titre{Esc}[1;30r");

        Assert.Equal($"{Esc}]0;titre{Esc}[1;28r", output); // la chaîne est abandonnée, la marge réécrite
        Assert.True(filter.Safe);
    }

    [Fact]
    public void CAN_et_SUB_annulent_la_sequence_en_cours()
    {
        foreach (var cancel in new[] { "\u0018", "\u001a" })
        {
            var filter = Filter();

            Assert.Equal($"{Esc}[1;3{cancel}0r", Run(filter, $"{Esc}[1;3{cancel}0r")); // « 0r » est du texte : pas de réécriture
            Assert.True(filter.Safe);
            Assert.Equal($"{Esc}]0;ti{cancel}", Run(filter, $"{Esc}]0;ti{cancel}")); // chaîne annulée
            Assert.True(filter.Safe);
            Assert.Equal($"{Esc}({cancel}x", Run(filter, $"{Esc}({cancel}x"));
            Assert.True(filter.Safe);
            Assert.Equal($"{Esc}{cancel}", Run(filter, $"{Esc}{cancel}"));
            Assert.True(filter.Safe);
        }
    }

    [Fact]
    public void Un_controle_dans_une_sequence_ne_la_clot_pas()
    {
        var filter = Filter();

        var output = Run(filter, $"{Esc}\n[2J");

        Assert.Equal($"{Esc}\n[2J", output);
        Assert.True(filter.RedrawRequested); // la séquence a bien été reconnue malgré le saut de ligne
        Assert.True(filter.Safe);
    }

    [Fact]
    public void Un_ESC_apres_un_intermediaire_ouvre_une_nouvelle_sequence()
    {
        var filter = Filter();

        var output = Run(filter, $"{Esc}({Esc}[1;30r");

        Assert.Equal($"{Esc}({Esc}[1;28r", output);
        Assert.True(filter.Safe);
    }

    [Fact]
    public void Un_ESC_seul_en_fin_de_trame_est_retenu_puis_rendu_apres_le_delai_de_garde()
    {
        var time = new FakeTime(DateTimeOffset.UnixEpoch);
        var filter = new PanelOutputFilter(time) { ContentRows = 28 };

        Assert.Equal("abc", Run(filter, $"abc{Esc}"));
        Assert.False(filter.Safe);

        time.Now += TimeSpan.FromSeconds(1);
        Assert.Empty(filter.Expire());
        Assert.False(filter.Safe);

        time.Now += PanelOutputFilter.StuckLimit;
        Assert.Equal(new byte[] { 0x1B }, filter.Expire()); // l'octet retenu est transmis, le flux est de nouveau sûr
        Assert.True(filter.Safe);
        Assert.Equal("x", Run(filter, "x"));
    }

    [Fact]
    public void Une_mise_a_jour_synchronisee_jamais_terminee_n_empeche_plus_de_dessiner_apres_une_seconde()
    {
        var time = new FakeTime(DateTimeOffset.UnixEpoch);
        var filter = new PanelOutputFilter(time) { ContentRows = 28 };
        Run(filter, $"{Esc}[?2026h");

        time.Now += PanelOutputFilter.SynchronizedLimit - TimeSpan.FromMilliseconds(10);
        filter.Expire();
        Assert.False(filter.Safe);

        time.Now += TimeSpan.FromMilliseconds(20);
        filter.Expire();
        Assert.True(filter.Safe);
    }

    [Fact]
    public void Un_curseur_sauvegarde_ou_une_chaine_jamais_terminee_sont_oublies_apres_le_delai_de_garde()
    {
        var time = new FakeTime(DateTimeOffset.UnixEpoch);
        var filter = new PanelOutputFilter(time) { ContentRows = 28 };
        Run(filter, $"{Esc}7{Esc}]0;titre");
        Assert.False(filter.Safe);

        time.Now += PanelOutputFilter.StuckLimit - TimeSpan.FromMilliseconds(10);
        filter.Expire();
        Assert.False(filter.Safe);

        time.Now += TimeSpan.FromMilliseconds(20);
        filter.Expire();
        Assert.True(filter.Safe);
    }

    [Fact]
    public void L_ecran_alternatif_remet_la_marge_en_cause_sauf_si_un_DECSTBM_suit_dans_la_meme_trame()
    {
        var filter = Filter();

        Run(filter, $"{Esc}[?1049h");
        Assert.True(filter.MarginLost);
        Assert.True(filter.RedrawRequested);
        filter.Acknowledge();

        Run(filter, $"{Esc}[?1049l{Esc}[1;30r");
        Assert.False(filter.MarginLost); // la marge posée juste après est déjà bornée par le filtre
        Assert.True(filter.RedrawRequested);

        Run(filter, $"{Esc}c{Esc}[r");
        Assert.False(filter.MarginLost);
        Run(filter, $"{Esc}c");
        Assert.True(filter.MarginLost);
    }

    [Fact]
    public void Reset_rend_les_octets_retenus_et_oublie_l_etat()
    {
        var filter = Filter();
        Run(filter, $"{Esc}7{Esc}[?2026h{Esc}[1;3");

        Assert.Equal($"{Esc}[1;3", Encoding.ASCII.GetString(filter.Reset()));

        Assert.True(filter.Safe);
        Assert.False(filter.RedrawRequested);
    }
}
