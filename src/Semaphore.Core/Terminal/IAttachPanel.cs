using Semaphore.Core.Sessions;
using Semaphore.Core.Usage;

namespace Semaphore.Core.Terminal;

/// <summary>Données du panneau d'attache : sessions de l'hôte, vues consolidées (contexte, état, agents…) et limites du forfait.</summary>
/// <param name="Sessions">Sessions de l'hôte, tous groupes confondus.</param>
/// <param name="Views">Vues de <see cref="SessionCatalog"/> ; une session de l'hôte correspond à la vue dont <see cref="SessionView.TmuxTarget"/> est sa <see cref="HostedSession.Target"/>.</param>
/// <param name="Limits">Dernières limites du forfait reçues de Claude Code, s'il y en a.</param>
public sealed record AttachPanelInfo(IReadOnlyList<HostedSession> Sessions, IReadOnlyList<SessionView> Views, RateLimitSnapshot? Limits);

/// <summary>
/// Panneau de deux lignes affiché en bas du terminal pendant une attache (backend natif) : onglets des sessions, puis informations de la session courante.
/// Le rendu (formats, couleurs) est fourni par l'interface en ligne de commande ; le cœur ne s'occupe que de l'emplacement et du dessin.
/// </summary>
public interface IAttachPanel
{
    /// <summary>Préférence « panneau affiché » (mémorisée) ; <c>Ctrl+b s</c> la bascule.</summary>
    bool Enabled { get; set; }

    /// <summary>
    /// Rassemble les informations à afficher pour la session <paramref name="target"/> et ses voisines (celles des onglets) : rien d'autre n'est montré, rien d'autre
    /// ne doit être lu. Peut être lent (<c>claude agents</c>, transcriptions) : appelé sur un fil de fond, jamais sur le fil de sortie, et jamais deux fois en même temps.
    /// </summary>
    /// <param name="cancellation">Annulé quand l'attache se termine : une collecte qui n'a pas commencé ne doit pas l'être.</param>
    AttachPanelInfo Collect(IReadOnlyList<HostedSession> sessions, string target, CancellationToken cancellation);

    /// <summary>
    /// Les deux lignes du panneau, avec leurs séquences SGR (couleurs), sans retour à la ligne ni positionnement du curseur.
    /// Rapide ; chaque ligne occupe au plus <paramref name="columns"/> − 1 colonnes.
    /// </summary>
    IReadOnlyList<string> Render(AttachPanelInfo info, string target, int columns);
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
