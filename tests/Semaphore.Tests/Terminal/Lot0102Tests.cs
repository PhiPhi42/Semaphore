using Semaphore.Cli.Dashboard;
using Semaphore.Core.Terminal;

namespace Semaphore.Tests.Terminal;

/// <summary>Lot 0.10.2 : souris du tableau de bord sous Windows (entrée console en VT input) : mode demandé puis restitué, séquences VT traduites en touches.</summary>
public class Lot0102Tests
{
    private const string Esc = "\u001b";

    // ---- mode de la console ----

    private sealed class FakeConsoleMode(uint? initial)
    {
        internal uint? Mode = initial;
        internal readonly List<uint> Writes = [];

        internal bool FailWrites;
        internal readonly List<string> Events = [];

        internal VtInputMode Vt => new(() => Mode, mode =>
        {
            Events.Add("write");
            if (FailWrites) return false;
            Writes.Add(mode);
            Mode = mode;
            return true;
        });
    }

    [Fact]
    public void Le_mode_voulu_ajoute_le_VT_input_et_les_flags_etendus_retire_la_selection_rapide_et_garde_Ctrl_C()
    {
        const uint original = 0x1 | 0x2 | 0x4 | 0x10 | 0x40 | 0x20; // processed, ligne, écho, souris, quick edit, insert

        var wanted = VtInputMode.Compute(original);

        Assert.NotEqual(0u, wanted & 0x200); // ENABLE_VIRTUAL_TERMINAL_INPUT
        Assert.NotEqual(0u, wanted & 0x80);  // ENABLE_EXTENDED_FLAGS (nécessaire pour changer QUICK_EDIT)
        Assert.Equal(0u, wanted & 0x40);     // pas de sélection rapide : elle capturerait les clics
        Assert.NotEqual(0u, wanted & 0x1);   // ENABLE_PROCESSED_INPUT : Ctrl+C reste une interruption
        Assert.Equal(original & ~0x40u, wanted & ~(0x200u | 0x80u)); // le reste est inchangé
    }

    [Fact]
    public void Le_mode_est_demande_a_l_entree_et_restitue_exactement_a_la_sortie_une_seule_fois()
    {
        var console = new FakeConsoleMode(0x1F7);

        var scope = console.Vt.Enter();
        Assert.Equal(VtInputMode.Compute(0x1F7), console.Mode);

        scope.Dispose();
        scope.Dispose(); // idempotent : une sortie anormale peut le libérer aussi
        Assert.Equal(0x1F7u, console.Mode);
        Assert.Equal([VtInputMode.Compute(0x1F7), 0x1F7u], console.Writes);
    }

    [Fact]
    public void Sans_console_lisible_rien_n_est_modifie_et_un_mode_deja_bon_n_est_pas_reecrit()
    {
        var redirected = new FakeConsoleMode(null);
        redirected.Vt.Enter().Dispose();
        Assert.Empty(redirected.Writes);

        var already = new FakeConsoleMode(VtInputMode.Compute(0x7));
        var scope = already.Vt.Enter();
        scope.Dispose();
        Assert.Equal([VtInputMode.Compute(0x7)], already.Writes); // seulement la restitution (identique), pas de réécriture à l'entrée
    }

    [Fact]
    public void La_portee_est_enregistree_avant_le_changement_de_mode()
    {
        var console = new FakeConsoleMode(0x1F7);

        var scope = console.Vt.Enter(_ => console.Events.Add("registered"));

        Assert.Equal(["registered", "write"], console.Events); // Ctrl+C juste après le changement peut déjà restituer
        Assert.True(scope.Applied);
    }

    [Fact]
    public void Si_le_changement_de_mode_echoue_rien_n_est_applique_ni_restitue_et_la_souris_ne_doit_pas_etre_activee()
    {
        var console = new FakeConsoleMode(0x1F7) { FailWrites = true };

        var scope = console.Vt.Enter();
        scope.Dispose();

        Assert.False(scope.Applied);
        Assert.Equal(["write"], console.Events); // une seule tentative, aucune restitution
        Assert.Equal(0x1F7u, console.Mode);
    }

    [Fact]
    public void Hors_Windows_il_n_y_a_pas_de_mode_a_changer()
    {
        if (OperatingSystem.IsWindows()) Assert.NotNull(VtInputMode.ForConsole());
        else Assert.Null(VtInputMode.ForConsole());
    }

    // ---- sortie de la boucle : souris coupée, entrée vidée, puis mode restitué ----

    [Fact]
    public void A_la_sortie_la_souris_est_coupee_l_entree_videe_puis_seulement_le_mode_restitue()
    {
        var events = new List<string>();
        var pending = new Queue<string>(["relâchement du clic", "molette", "molette"]);

        InputShutdown.Run(
            disableMouse: () => events.Add("souris coupée"),
            available: () => pending.Count > 0,
            discard: () => events.Add("jeté : " + pending.Dequeue()),
            restoreMode: () => events.Add("mode restitué"),
            window: TimeSpan.FromMilliseconds(50),
            sleep: _ => { });

        Assert.Equal("souris coupée", events[0]);
        Assert.Equal("mode restitué", events[^1]);
        Assert.Equal(3, events.Count(e => e.StartsWith("jeté", StringComparison.Ordinal)));
        Assert.Empty(pending); // rien ne reste pour l'invite ou la session qui suit
    }

    [Fact]
    public void Une_touche_qui_arrive_pendant_la_fenetre_de_vidage_est_jetee_aussi()
    {
        var pending = new Queue<string>();
        var sleeps = 0;
        var discarded = 0;

        InputShutdown.Run(() => { }, () => pending.Count > 0, () =>
        {
            pending.Dequeue();
            discarded++;
        }, () => { }, TimeSpan.FromMilliseconds(50), _ =>
        {
            if (++sleeps == 3) pending.Enqueue("relâchement en retard");
        });

        Assert.Equal(1, discarded);
        Assert.Equal(10, sleeps); // 50 ms par pas de 5 ms
    }

    [Fact]
    public void Sans_fenetre_pas_de_vidage_ni_d_attente()
    {
        var order = new List<string>();

        InputShutdown.Run(() => order.Add("souris"), () => true, () => order.Add("jeté"), () => order.Add("mode"), TimeSpan.Zero, _ => order.Add("attente"));

        Assert.Equal(["souris", "mode"], order);
    }

    // ---- séquences VT -> touches ----

    private static ConsoleKeyInfo Decode(string sequence)
    {
        Assert.True(KeySequence.TryDecode(sequence, out var key), sequence);
        return key;
    }

    [Theory]
    [InlineData("[A", ConsoleKey.UpArrow)]
    [InlineData("[B", ConsoleKey.DownArrow)]
    [InlineData("[C", ConsoleKey.RightArrow)]
    [InlineData("[D", ConsoleKey.LeftArrow)]
    [InlineData("OA", ConsoleKey.UpArrow)]
    [InlineData("OB", ConsoleKey.DownArrow)]
    [InlineData("[H", ConsoleKey.Home)]
    [InlineData("[F", ConsoleKey.End)]
    [InlineData("OH", ConsoleKey.Home)]
    [InlineData("OF", ConsoleKey.End)]
    [InlineData("[1~", ConsoleKey.Home)]
    [InlineData("[4~", ConsoleKey.End)]
    [InlineData("[7~", ConsoleKey.Home)]
    [InlineData("[8~", ConsoleKey.End)]
    [InlineData("[2~", ConsoleKey.Insert)]
    [InlineData("[3~", ConsoleKey.Delete)]
    [InlineData("[5~", ConsoleKey.PageUp)]
    [InlineData("[6~", ConsoleKey.PageDown)]
    [InlineData("OP", ConsoleKey.F1)]
    [InlineData("OQ", ConsoleKey.F2)]
    [InlineData("OR", ConsoleKey.F3)]
    [InlineData("OS", ConsoleKey.F4)]
    [InlineData("[11~", ConsoleKey.F1)]
    [InlineData("[12~", ConsoleKey.F2)]
    [InlineData("[13~", ConsoleKey.F3)]
    [InlineData("[14~", ConsoleKey.F4)]
    [InlineData("[15~", ConsoleKey.F5)]
    [InlineData("[17~", ConsoleKey.F6)]
    [InlineData("[18~", ConsoleKey.F7)]
    [InlineData("[19~", ConsoleKey.F8)]
    [InlineData("[20~", ConsoleKey.F9)]
    [InlineData("[21~", ConsoleKey.F10)]
    [InlineData("[23~", ConsoleKey.F11)]
    [InlineData("[24~", ConsoleKey.F12)]
    [InlineData("[Z", ConsoleKey.Tab)]
    public void Les_sequences_de_navigation_sont_traduites_en_touches(string body, ConsoleKey expected)
    {
        var key = Decode(Esc + body);

        Assert.Equal(expected, key.Key);
        Assert.Equal('\0', key.KeyChar);
    }

    [Theory]
    [InlineData("[1;2A", ConsoleKey.UpArrow, ConsoleModifiers.Shift)]
    [InlineData("[1;3D", ConsoleKey.LeftArrow, ConsoleModifiers.Alt)]
    [InlineData("[1;5C", ConsoleKey.RightArrow, ConsoleModifiers.Control)]
    [InlineData("[1;6B", ConsoleKey.DownArrow, ConsoleModifiers.Control | ConsoleModifiers.Shift)]
    [InlineData("[1;7H", ConsoleKey.Home, ConsoleModifiers.Control | ConsoleModifiers.Alt)]
    [InlineData("[5;2~", ConsoleKey.PageUp, ConsoleModifiers.Shift)]
    [InlineData("[3;5~", ConsoleKey.Delete, ConsoleModifiers.Control)]
    [InlineData("[15;2~", ConsoleKey.F5, ConsoleModifiers.Shift)]
    [InlineData("[1;5P", ConsoleKey.F1, ConsoleModifiers.Control)]
    [InlineData("[Z", ConsoleKey.Tab, ConsoleModifiers.Shift)]
    public void Les_modificateurs_sont_le_second_parametre(string body, ConsoleKey expected, ConsoleModifiers modifiers)
    {
        var key = Decode(Esc + body);

        Assert.Equal(expected, key.Key);
        Assert.Equal(modifiers, key.Modifiers);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\u001b")]
    [InlineData("\u001b[")]
    [InlineData("\u001b[99~")]    // touche inconnue
    [InlineData("\u001b[<0;12;5M")] // souris : décodée ailleurs
    [InlineData("\u001b[?1;2c")]  // réponse du terminal
    [InlineData("\u001b[1;2;3A")]
    [InlineData("\u001bOZ")]
    [InlineData("\u001bx")]
    [InlineData("\u001b[12;5R")]   // réponse de position du curseur (CPR), pas F3
    [InlineData("\u001b[24;80R")]
    [InlineData("\u001b[2;5A")]    // une lettre finale n'a de sens qu'avec le paramètre 1
    public void Le_reste_n_est_pas_une_touche(string sequence) => Assert.False(KeySequence.TryDecode(sequence, out _));

    // ---- assemblage ----

    private static InputAssembler Feed(string input, out Queue<ConsoleKeyInfo> queue)
    {
        // en VT input, chaque caractère arrive comme une touche sans nom particulier
        var q = new Queue<ConsoleKeyInfo>(input.Select(c => new ConsoleKeyInfo(c, ConsoleKey.NoName, false, false, false)));
        queue = q;
        return new InputAssembler(() => q.Count > 0, () => q.Dequeue(), _ => { });
    }

    [Fact]
    public void Une_fleche_en_VT_input_navigue_comme_une_touche_et_la_suite_n_est_pas_collee()
    {
        var assembler = Feed(Esc + "[B" + Esc + "[A" + "x", out var queue);

        var down = assembler.Read();
        var up = assembler.Read();
        var letter = assembler.Read();

        Assert.Equal(ConsoleKey.DownArrow, down!.Value.Key!.Value.Key);
        Assert.Equal(ConsoleKey.UpArrow, up!.Value.Key!.Value.Key);
        Assert.Equal('x', letter!.Value.Key!.Value.KeyChar);
        Assert.Empty(queue);
    }

    [Fact]
    public void Une_sequence_en_tilde_se_termine_au_tilde_et_ne_mange_pas_la_touche_suivante()
    {
        var assembler = Feed(Esc + "[3~" + "q", out _);

        Assert.Equal(ConsoleKey.Delete, assembler.Read()!.Value.Key!.Value.Key);
        Assert.Equal('q', assembler.Read()!.Value.Key!.Value.KeyChar);
    }

    [Fact]
    public void Un_clic_SGR_et_une_fleche_se_suivent_sans_se_melanger()
    {
        var assembler = Feed(Esc + "[<0;12;5M" + Esc + "[C", out _);

        Assert.Equal(new MouseEvent(MouseKind.Press, 12, 5), assembler.Read()!.Value.Mouse);
        Assert.Equal(ConsoleKey.RightArrow, assembler.Read()!.Value.Key!.Value.Key);
    }

    [Theory]
    [InlineData('\r', ConsoleKey.Enter)]
    [InlineData('\t', ConsoleKey.Tab)]
    [InlineData('\b', ConsoleKey.Backspace)]
    [InlineData('\u007f', ConsoleKey.Backspace)]
    public void Entree_Tab_et_Retour_arriere_arrivent_avec_leur_touche_meme_sans_nom(char c, ConsoleKey expected)
    {
        var input = Feed(c.ToString(), out _).Read();

        Assert.Equal(expected, input!.Value.Key!.Value.Key);
        Assert.Equal(c, input.Value.Key.Value.KeyChar);
    }

    [Fact]
    public void Les_lettres_et_Echap_seul_arrivent_correctement()
    {
        var letter = Feed("q", out _).Read();
        var escape = Feed(Esc, out _).Read();
        var question = Feed("?", out _).Read();

        Assert.Equal('q', letter!.Value.Key!.Value.KeyChar);
        Assert.Equal(ConsoleKey.Escape, escape!.Value.Key!.Value.Key);
        Assert.Equal('?', question!.Value.Key!.Value.KeyChar);
    }

    [Theory]
    [InlineData('A', ConsoleKey.F1)]
    [InlineData('B', ConsoleKey.F2)]
    [InlineData('E', ConsoleKey.F5)]
    public void Les_touches_de_fonction_de_la_console_Linux_ne_sont_pas_coupees_au_second_crochet(char final, ConsoleKey expected)
    {
        var assembler = Feed(Esc + "[[" + final + "q", out var queue);

        var function = assembler.Read();

        Assert.Equal(expected, function!.Value.Key!.Value.Key); // « A » n'est jamais lu comme la touche Agents
        Assert.Single(queue);
        Assert.Equal('q', assembler.Read()!.Value.Key!.Value.KeyChar);
    }

    [Fact]
    public void Une_reponse_de_position_du_curseur_est_ignoree_et_ne_devient_pas_F3()
    {
        var assembler = Feed(Esc + "[12;5R" + "q", out _);

        Assert.Null(assembler.Read());
        Assert.Equal('q', assembler.Read()!.Value.Key!.Value.KeyChar);
    }

    [Fact]
    public void Alt_lettre_est_ignore_proprement()
    {
        var assembler = Feed(Esc + "x" + "q", out _);

        Assert.Null(assembler.Read());
        Assert.Equal('q', assembler.Read()!.Value.Key!.Value.KeyChar);
    }

    [Fact]
    public void Une_sequence_arrivee_en_plusieurs_morceaux_est_assemblee_apres_une_courte_attente()
    {
        var queue = new Queue<ConsoleKeyInfo>([new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, false, false, false)]);
        var later = new Queue<char>(['[', 'B']); // chaque morceau n'arrive qu'après une attente
        var assembler = new InputAssembler(() => queue.Count > 0, () => queue.Dequeue(), _ =>
        {
            if (later.Count > 0) queue.Enqueue(new ConsoleKeyInfo(later.Dequeue(), ConsoleKey.NoName, false, false, false));
        });

        var key = assembler.Read();

        Assert.Equal(ConsoleKey.DownArrow, key!.Value.Key!.Value.Key);
    }

    [Fact]
    public void Une_sequence_inconnue_est_ignoree_sans_manger_la_touche_suivante()
    {
        var assembler = Feed(Esc + "[99~" + "q", out _);

        Assert.Null(assembler.Read());
        Assert.Equal('q', assembler.Read()!.Value.Key!.Value.KeyChar);
    }
}
