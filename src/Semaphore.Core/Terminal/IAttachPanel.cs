using Semaphore.Core.Sessions;
using Semaphore.Core.Usage;

namespace Semaphore.Core.Terminal;

/// <summary>Données du panneau d'attache : sessions de l'hôte, vues consolidées (contexte, état, agents…) et limites du forfait.</summary>
/// <param name="Sessions">Sessions de l'hôte, tous groupes confondus.</param>
/// <param name="Views">Vues de <see cref="SessionCatalog"/> ; une session de l'hôte correspond à la vue dont <see cref="SessionView.TmuxTarget"/> est sa <see cref="HostedSession.Target"/>.</param>
/// <param name="Limits">Dernières limites du forfait reçues de Claude Code, s'il y en a.</param>
/// <param name="Usage">Usage global sur 7 jours (mode usage seulement ; calcul coûteux, au plus une fois par minute), s'il est connu.</param>
public sealed record AttachPanelInfo(IReadOnlyList<HostedSession> Sessions, IReadOnlyList<SessionView> Views, RateLimitSnapshot? Limits,
    UsageReport? Usage = null);

/// <summary>Ce qu'un clic gauche sur une zone du panneau déclenche.</summary>
public enum PanelZoneKind
{
    /// <summary>Onglet « tableau de bord » (comme <c>Ctrl+b 0</c>).</summary>
    Dashboard,

    /// <summary>Onglet d'une session (comme <c>Ctrl+b N</c>) ; sur la session courante, rien.</summary>
    Session
}

/// <summary>
/// Zone cliquable du panneau : <paramref name="Row"/> est la ligne dans <see cref="AttachPanelFrame.Lines"/> (à partir de 0), <paramref name="Start"/> (inclus) et
/// <paramref name="End"/> (exclu) des colonnes d'écran en cellules (à partir de 0), <paramref name="Target"/> la <see cref="HostedSession.Target"/> de la session.
/// </summary>
public sealed record PanelZone(int Row, int Start, int End, PanelZoneKind Kind, string? Target = null);

/// <summary>Le panneau rendu : ses lignes (de haut en bas) et la carte de ses zones cliquables.</summary>
public sealed record AttachPanelFrame(IReadOnlyList<string> Lines, IReadOnlyList<PanelZone> Zones);

/// <summary>Hauteurs du panneau d'attache (lignes du terminal prises à la session).</summary>
public static class AttachPanelLayout
{
    /// <summary>Mode normal : onglets et ligne de la session courante.</summary>
    public const int NormalRows = 2;

    /// <summary>Mode usage : une ligne de séparation, 5 lignes de blocs (forfait, modèles, agents), puis les 2 lignes du mode normal. Hauteur fixe : pas de redimensionnement quand les données arrivent.</summary>
    public const int UsageRows = 8;

    /// <summary>Lignes de blocs du mode usage (titre compris).</summary>
    public const int UsageBlockRows = 5;

    /// <summary>Hauteur minimale du terminal pour le mode usage ; en dessous, le mode normal est gardé.</summary>
    public const int UsageMinRows = 30;
}

/// <summary>
/// Panneau de deux lignes affiché en bas du terminal pendant une attache (backend natif) : onglets des sessions, puis informations de la session courante.
/// Le rendu (formats, couleurs) est fourni par l'interface en ligne de commande ; le cœur ne s'occupe que de l'emplacement et du dessin.
/// </summary>
public interface IAttachPanel
{
    /// <summary>Préférence « panneau affiché » (mémorisée) ; <c>Ctrl+b s</c> la bascule.</summary>
    bool Enabled { get; set; }

    /// <summary>Préférence « mode usage » (mémorisée) ; <c>Ctrl+b u</c> la bascule.</summary>
    bool UsageMode { get; set; }

    /// <summary>Préférence « le panneau capture la souris » (mémorisée) ; <c>Ctrl+b m</c> la bascule. Désactivée : onglets non cliquables, souris de la session relayée directement.</summary>
    bool MouseCapture { get; set; }

    /// <summary>
    /// Rassemble les informations à afficher pour la session <paramref name="target"/> et ses voisines (celles des onglets) : rien d'autre n'est montré, rien d'autre
    /// ne doit être lu. Peut être lent (<c>claude agents</c>, transcriptions) : appelé sur un fil de fond, jamais sur le fil de sortie, et jamais deux fois en même temps.
    /// </summary>
    /// <param name="cancellation">Annulé quand l'attache se termine : une collecte qui n'a pas commencé ne doit pas l'être.</param>
    /// <param name="includeUsage">Le mode usage est affiché : seul cas où l'usage global (transcriptions) est calculé.</param>
    AttachPanelInfo Collect(IReadOnlyList<HostedSession> sessions, string target, CancellationToken cancellation, bool includeUsage = false);

    /// <summary>
    /// Les lignes du panneau, de haut en bas, avec leurs séquences SGR (couleurs), sans retour à la ligne ni positionnement du curseur :
    /// <see cref="AttachPanelLayout.NormalRows"/> lignes, ou <see cref="AttachPanelLayout.UsageRows"/> en mode <paramref name="usage"/> ; et la carte des zones
    /// cliquables (onglets), calculée avec le même rendu. Rapide ; chaque ligne occupe au plus <paramref name="columns"/> − 1 colonnes.
    /// </summary>
    /// <param name="usageRefused">Le mode usage est voulu mais le terminal est trop bas : mode normal, avec une brève indication.</param>
    AttachPanelFrame RenderFrame(AttachPanelInfo info, string target, int columns, bool usage = false, bool usageRefused = false);
}

/// <summary>Navigation entre les sessions d'un groupe (<c>Ctrl+b n</c>/<c>p</c>/<c>1</c>…<c>9</c>) et numérotation des onglets du panneau.</summary>
public static class AttachNavigation
{
    /// <summary>
    /// Sessions du groupe de <paramref name="target"/>, par rang ; ni le tableau de bord ni les sessions terminées ne comptent (sauf la courante).
    /// Vide si la session courante est introuvable. L'onglet N du panneau est le N-ième élément.
    /// </summary>
    public static IReadOnlyList<HostedSession> Tabs(IReadOnlyList<HostedSession> sessions, string target)
    {
        var current = sessions.FirstOrDefault(s => s.Target == target || s.Id == target);
        if (current is null) return [];
        return sessions.Where(s => s.Group == current.Group && !s.IsDashboard() && (!s.Exited || s.Id == current.Id))
            .OrderBy(s => s.Position).ToList();
    }
}
