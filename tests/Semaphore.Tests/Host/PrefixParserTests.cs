using System.Text;
using Semaphore.Core.Terminal;

namespace Semaphore.Tests.Host;

public class PrefixParserTests
{
    private static string Forwarded(IReadOnlyList<PrefixEvent> events) =>
        Encoding.UTF8.GetString(events.Where(e => e.Kind == PrefixEventKind.Forward).SelectMany(e => e.Data).ToArray());

    private static string Commands(IReadOnlyList<PrefixEvent> events) =>
        new(events.Where(e => e.Kind == PrefixEventKind.Command).Select(e => e.Command).ToArray());

    private static IReadOnlyList<PrefixEvent> Feed(PrefixParser parser, string text) => parser.Feed(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void Sans_prefixe_tout_passe_intact()
    {
        var events = Feed(new PrefixParser(), "bonjour é中\r\u007f");

        Assert.Equal("bonjour é中\r\u007f", Forwarded(events));
        Assert.Equal("", Commands(events));
    }

    [Theory]
    [InlineData("\u0002d", 'd')]
    [InlineData("\u00020", '0')]
    [InlineData("\u0002n", 'n')]
    [InlineData("\u0002p", 'p')]
    [InlineData("\u0002s", 's')]
    [InlineData("\u0002u", 'u')]
    [InlineData("\u0002m", 'm')]
    [InlineData("\u0002\u001b[109u", 'm')]       // kitty : touche « m » sans modificateur
    [InlineData("\u0002\u001b[117u", 'u')]        // kitty : touche « u » sans modificateur
    [InlineData("\u001b[98;5u\u001b[117u", 'u')]  // kitty : Ctrl+b puis « u »
    [InlineData("\u001b[27;5;98~u", 'u')]          // modifyOtherKeys : Ctrl+b puis « u »
    [InlineData("\u00021", '1')]
    [InlineData("\u00025", '5')]
    [InlineData("\u00029", '9')]
    [InlineData("\u0002\u001b[53u", '5')]        // kitty : touche « 5 » sans modificateur
    [InlineData("\u001b[98;5u\u001b[115u", 's')]  // kitty : Ctrl+b puis « s »
    [InlineData("\u001b[27;5;98~9", '9')]          // modifyOtherKeys : Ctrl+b puis « 9 »
    public void Le_prefixe_suivi_d_une_commande_produit_la_commande_sans_rien_transmettre(string input, char command)
    {
        var events = Feed(new PrefixParser(), input);

        var only = Assert.Single(events);
        Assert.Equal(PrefixEventKind.Command, only.Kind);
        Assert.Equal(command, only.Command);
    }

    [Fact]
    public void Les_octets_avant_la_commande_sont_transmis_dans_l_ordre()
    {
        var events = Feed(new PrefixParser(), "ab\u0002ncd\u0002d");

        Assert.Equal(["Forward:ab", "Command:n", "Forward:cd", "Command:d"],
            events.Select(e => e.Kind == PrefixEventKind.Forward ? "Forward:" + Encoding.UTF8.GetString(e.Data) : "Command:" + e.Command));
    }

    [Fact]
    public void Le_prefixe_peut_etre_coupe_entre_deux_blocs()
    {
        var parser = new PrefixParser();

        var first = Feed(parser, "x\u0002");
        var second = Feed(parser, "dy");

        Assert.Equal("x", Forwarded(first));
        Assert.Equal("d", Commands(second));
        Assert.Equal("y", Forwarded(second));
    }

    [Fact]
    public void Prefixe_prefixe_envoie_un_vrai_Ctrl_b()
    {
        var events = Feed(new PrefixParser(), "\u0002\u0002");

        Assert.Equal(new byte[] { 2 }, Assert.Single(events).Data);
    }

    [Theory]
    [InlineData("\u0002x")]
    [InlineData("\u0002D")]
    [InlineData("\u0002 ")]
    [InlineData("\u0002\r")]
    [InlineData("\u0002é")]
    [InlineData("\u0002中")]
    [InlineData("\u0002\u001b[A")]
    [InlineData("\u0002\u001bOA")]
    [InlineData("\u0002\u001b[<0;12;5M")]
    [InlineData("\u0002\u001bx")]
    public void Toute_autre_touche_apres_le_prefixe_est_ignoree_en_entier(string input)
    {
        var parser = new PrefixParser();

        var events = Feed(parser, input);
        var after = Feed(parser, "ok");

        Assert.Empty(events); // ni touche, ni octet orphelin d'une séquence ou d'un caractère UTF-8
        Assert.Equal("ok", Forwarded(after));
    }

    [Theory]
    [InlineData("\u001b[A")]
    [InlineData("\u001bOP")]
    [InlineData("\u001b[1;5C")]
    [InlineData("\u001b[<0;12;5M")]
    [InlineData("\u001b[<65;1;1M")]
    [InlineData("\u001b[M !#")]
    [InlineData("\u001b[200~coller\u001b[201~")]
    public void Les_sequences_d_echappement_et_la_souris_passent_intactes(string sequence)
    {
        var events = Feed(new PrefixParser(), "a" + sequence + "b");

        Assert.Equal("a" + sequence + "b", Forwarded(events));
        Assert.Equal("", Commands(events));
    }

    [Fact]
    public void Un_Ctrl_b_dans_un_collage_entre_crochets_n_est_pas_un_prefixe()
    {
        var parser = new PrefixParser();

        var inPaste = Feed(parser, "\u001b[200~avant\u0002dapres\u001b[201~");
        var after = Feed(parser, "\u0002d");

        Assert.Equal("\u001b[200~avant\u0002dapres\u001b[201~", Forwarded(inPaste));
        Assert.Equal("", Commands(inPaste));
        Assert.Equal("d", Commands(after)); // le préfixe fonctionne de nouveau une fois le collage terminé
    }

    [Fact]
    public void Une_sequence_coupee_entre_deux_blocs_reste_intacte()
    {
        var parser = new PrefixParser();

        var a = Feed(parser, "\u001b[<0;1");
        var b = Feed(parser, "2;5Mz");

        Assert.Equal("\u001b[<0;1" + "2;5Mz", Forwarded(a) + Forwarded(b));
    }

    [Fact]
    public void Une_touche_Echap_seule_ne_masque_pas_le_prefixe_suivant()
    {
        var parser = new PrefixParser();

        var escape = Feed(parser, "\u001b");
        var prefix = Feed(parser, "\u0002d");

        Assert.Equal("\u001b", Forwarded(escape));
        Assert.Equal("d", Commands(prefix));
        Assert.Equal("", Forwarded(prefix));
    }

    [Fact]
    public void Une_sequence_interrompue_par_Ctrl_b_laisse_le_prefixe_agir()
    {
        var parser = new PrefixParser();

        var events = Feed(parser, "\u001b[1\u0002d");

        Assert.Equal("d", Commands(events));
    }

    [Theory]
    [InlineData("\u001b[98;5u")]       // kitty (CSI u) : Ctrl+b
    [InlineData("\u001b[98;5:1u")]     // avec type d'événement (appui)
    [InlineData("\u001b[98;5:2u")]     // répétition
    [InlineData("\u001b[98;69u")]      // Ctrl + Verr. num (128) + Verr. maj (64) : les verrous ne comptent pas
    [InlineData("\u001b[98;5;98u")]    // avec le texte associé
    [InlineData("\u001b[27;5;98~")]    // modifyOtherKeys
    public void Ctrl_b_encode_par_les_protocoles_clavier_est_le_prefixe(string encoded)
    {
        var parser = new PrefixParser();

        var press = Feed(parser, encoded);
        var command = Feed(parser, "d");

        Assert.Empty(press); // ni transmis à la session, ni commande tant que la suite n'est pas là
        Assert.Equal("d", Commands(command));
        Assert.Equal("", Forwarded(command));
    }

    [Theory]
    [InlineData("\u001b[100u", 'd')]
    [InlineData("\u001b[48u", '0')]
    [InlineData("\u001b[110;1u", 'n')]
    [InlineData("\u001b[112;1:1u", 'p')]
    [InlineData("\u001b[27;1;100~", 'd')]
    public void Les_commandes_encodees_apres_le_prefixe_sont_reconnues(string key, char expected)
    {
        var parser = new PrefixParser();

        Feed(parser, "\u001b[98;5u");
        var events = Feed(parser, key);

        var only = Assert.Single(events);
        Assert.Equal((PrefixEventKind.Command, expected), (only.Kind, only.Command));
    }

    [Theory]
    [InlineData("\u001b[98;5u")]
    [InlineData("\u001b[27;5;98~")]
    public void Ctrl_b_Ctrl_b_encode_renvoie_la_sequence_encodee_d_origine(string encoded)
    {
        var parser = new PrefixParser();

        Feed(parser, encoded);
        var again = Feed(parser, encoded);

        Assert.Equal(encoded, Forwarded(again));
        Assert.Equal("", Commands(again));
        Assert.Equal("d", Commands(Feed(parser, "\u0002d"))); // et le préfixe fonctionne de nouveau
    }

    [Fact]
    public void Le_relachement_de_la_touche_prefixe_est_avale_sans_annuler_le_prefixe()
    {
        var parser = new PrefixParser();

        var first = Feed(parser, "\u001b[98;5:1u\u001b[98;5:3u"); // appui puis relâchement (événements de touche activés)
        var command = Feed(parser, "\u001b[100;1:1u\u001b[100;1:3u");
        var released = Feed(parser, "\u001b[98;5:3u");

        Assert.Empty(first);
        Assert.Equal("d", Commands(command));
        Assert.Empty(released);
    }

    [Theory]
    [InlineData("\u001b[98;3u")]   // Alt+b
    [InlineData("\u001b[98u")]     // b seul
    [InlineData("\u001b[99;5u")]   // Ctrl+c
    [InlineData("\u001b[66;5u")]   // Ctrl+Maj+b ? (code 66 = B)
    [InlineData("\u001b[27;5;99~")]
    [InlineData("\u001b[1;5A")]    // Ctrl+flèche
    [InlineData("\u001b[?u")]      // réponse d'interrogation kitty
    public void Les_autres_touches_encodees_passent_intactes(string sequence)
    {
        var events = Feed(new PrefixParser(), "a" + sequence + "b");

        Assert.Equal("a" + sequence + "b", Forwarded(events));
        Assert.Equal("", Commands(events));
    }

    [Fact]
    public void Une_touche_encodee_inconnue_apres_le_prefixe_est_ignoree_en_entier()
    {
        var parser = new PrefixParser();

        Feed(parser, "\u001b[98;5u");
        var events = Feed(parser, "\u001b[120;1uok"); // x encodé

        Assert.Equal("ok", Forwarded(events));
        Assert.Equal("", Commands(events));
    }

    [Fact]
    public void Un_prefixe_encode_coupe_entre_deux_blocs_n_est_pas_confondu_avec_une_sequence_ordinaire()
    {
        var parser = new PrefixParser();

        var first = Feed(parser, "\u001b[98;");
        var second = Feed(parser, "5ud");

        // Coupé après « ESC[98; » : la séquence est partie au fil de l'eau (cas rare), jamais interprétée à moitié.
        Assert.Equal("\u001b[98;5u", Forwarded(first) + Forwarded(second).Substring(0, 2));
    }

    [Fact]
    public void Ctrl_b_Ctrl_b_reste_un_vrai_Ctrl_b_et_les_chiffres_sans_prefixe_passent_intacts()
    {
        var events = Feed(new PrefixParser(), "12s\u0002\u0002 3");

        Assert.Equal("12s\u0002 3", Forwarded(events));
        Assert.Equal("", Commands(events));
    }
}
