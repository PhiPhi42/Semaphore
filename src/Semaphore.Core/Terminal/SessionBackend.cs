namespace Semaphore.Core.Terminal;

/// <summary>Information mémorisée avec une session hébergée (tmux : options de fenêtre <c>@sem-*</c>).</summary>
public enum HostedMetadata
{
    /// <summary>Nom voulu pour la session (distinct du titre technique de la fenêtre).</summary>
    DisplayName,

    /// <summary>Date (ms depuis 1970) de pose du nom : un renommage postérieur de Claude l'emporte.</summary>
    DisplayNameSince,

    /// <summary>Identifiant de job que la session affiche (<c>claude attach</c>).</summary>
    AttachId,

    /// <summary>Identifiant de la session Claude que l'hébergé reprend (<c>claude --resume</c>).</summary>
    SessionId,

    /// <summary>Rôle de la session hébergée (« dashboard » pour le tableau de bord ; aucun pour une session Claude).</summary>
    Role
}

/// <summary>
/// Session hébergée par un backend (tmux aujourd'hui, hôte natif ensuite), indépendamment de la technique.
/// <see cref="Id"/> et <see cref="Target"/> sont opaques pour les consommateurs : ils ne les interprètent jamais.
/// </summary>
public sealed record HostedSession
{
    /// <summary>Identité stable, utilisée pour écrire dans la session et la retrouver (tmux : identifiant du panneau, <c>%12</c>).</summary>
    public required string Id { get; init; }

    /// <summary>Désignation affichable, aussi utilisée pour aller à la session, la renommer ou la fermer (tmux : <c>sem:3</c>).</summary>
    public required string Target { get; init; }

    /// <summary>Ensemble qui regroupe les sessions de Sémaphore (tmux : nom de la session tmux).</summary>
    public required string Group { get; init; }

    /// <summary>Rang dans le groupe (tmux : index de fenêtre ; 0 est réservé au tableau de bord).</summary>
    public int Position { get; init; }

    /// <summary>Titre de la session (tmux : nom de la fenêtre).</summary>
    public required string Title { get; init; }

    /// <summary>Pid du processus racine hébergé (tmux : pid du panneau).</summary>
    public required int Pid { get; init; }

    public string? Role { get; init; }
    public string? DisplayName { get; init; }
    public long? DisplayNameSince { get; init; }
    public string? AttachId { get; init; }
    public string? SessionId { get; init; }

    /// <summary>Commande qui tourne au premier plan (tmux : <c>pane_current_command</c>) ; un shell n'est pas claude.</summary>
    public string? ForegroundCommand { get; init; }

    /// <summary>Commande de démarrage de la session.</summary>
    public string? StartCommand { get; init; }

    /// <summary>Dossier de travail, quand le backend le connaît (tmux : non lu).</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Le processus hébergé est terminé mais la session reste affichée (tmux : <c>remain-on-exit</c>).</summary>
    public bool Exited { get; init; }

    /// <summary>Taille actuelle du pseudo-terminal (backend natif ; 0 si inconnue) : l'attache sait ainsi si un redimensionnement suffira à faire redessiner le programme.</summary>
    public int Cols { get; init; }

    public int Rows { get; init; }

    /// <summary>L'entrée est momentanément captée par l'affichage (tmux : mode copie/défilement) : y écrire serait trompeur.</summary>
    public bool InputBlocked { get; init; }
}

/// <summary>Demande de création d'une session hébergée.</summary>
/// <param name="Group">Groupe qui contiendra la session.</param>
/// <param name="Title">Titre de la session.</param>
/// <param name="WorkingDirectory">Dossier de travail.</param>
/// <param name="Command">Commande à lancer (un argument = un élément, sans passer par un shell).</param>
/// <param name="Position">Rang voulu ; sans valeur, le premier rang libre à partir de 1 (0 est réservé au tableau de bord).</param>
public sealed record HostedSessionSpec(string Group, string Title, string WorkingDirectory, IReadOnlyList<string> Command, int? Position = null);

/// <summary>Touches que sem envoie à une session pour répondre à une question ou à une demande de permission.</summary>
public enum SessionKey
{
    Enter,
    Escape,
    Down
}

/// <summary>
/// Technique qui héberge les sessions Claude (tmux, puis l'hôte natif) : lister, créer, écrire une ligne, renommer, fermer,
/// aller à une session, détacher. Les consommateurs (<c>SessionActions</c>, <c>SessionCatalog</c>, <c>ControlPost</c>) n'en
/// connaissent que cette interface.
/// </summary>
public interface ISessionBackend
{
    /// <summary>Nom court de la technique (« tmux »…), pour les messages.</summary>
    string Name { get; }

    /// <summary>Vrai si le backend peut héberger des sessions sur cette machine (tmux trouvé, hôte joignable…).</summary>
    bool IsAvailable { get; }

    /// <summary>Toutes les sessions hébergées, tous groupes confondus (liste vide si rien ne tourne ou si le backend est indisponible).</summary>
    IReadOnlyList<HostedSession> List();

    bool GroupExists(string group);

    /// <summary>Crée une session sans y aller ; renvoie sa <see cref="HostedSession.Target"/>.</summary>
    string Create(HostedSessionSpec spec);

    /// <summary>Déplace une session vers un autre rang (sans y aller ni la fermer).</summary>
    void Move(string target, string destination);

    /// <summary>Tape le texte dans la session puis valide ; avec <paramref name="clearInputFirst"/>, vide d'abord la ligne de saisie.</summary>
    void WriteLine(string id, string text, bool clearInputFirst = false);

    /// <summary>Envoie une touche (réponse à une question à choix ou à une boîte de permission) sans rien taper d'autre.</summary>
    void SendKey(string id, SessionKey key);

    void Rename(string target, string title);

    void SetMetadata(string target, HostedMetadata key, string value);

    /// <summary>Relance la commande d'origine d'une session terminée, sans en créer une nouvelle.</summary>
    void Restart(string id);

    void Close(string target);

    /// <summary>Affiche la session : bascule le terminal courant dessus, ou s'y attache.</summary>
    void Go(string target);

    /// <summary>Détache le terminal courant : toutes les sessions continuent de tourner.</summary>
    void Detach();

    /// <summary>Réglage cosmétique du groupe (tmux : barre d'état avec le raccourci de retour) ; ne ferme ni ne modifie jamais une session.</summary>
    void ConfigureChrome(string group, string returnHint);
}

public static class HostedSessionExtensions
{
    public const string DashboardRole = "dashboard";

    /// <summary>Rôle posé sur la session du tableau de bord, avec la version qui l'a lancé (« dashboard@0.6.2 »).</summary>
    public static string DashboardRoleFor(string version) => $"{DashboardRole}@{version}";

    public static bool IsDashboard(this HostedSession session) =>
        session.Role is { } role && (role == DashboardRole || role.StartsWith(DashboardRole + "@", StringComparison.Ordinal));

    /// <summary>Sessions Claude : celle du tableau de bord (<see cref="HostedSession.Role"/>) est exclue.</summary>
    public static IReadOnlyList<HostedSession> SessionsOnly(this ISessionBackend backend) => backend.List().Where(s => s.Role is null).ToList();
}
