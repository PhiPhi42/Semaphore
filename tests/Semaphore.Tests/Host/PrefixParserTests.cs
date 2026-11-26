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
}
