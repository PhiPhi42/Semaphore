namespace Semaphore.Core.Terminal;

/// <summary>Raccourci tmux pour revenir au tableau de bord (fenêtre 0 de la session sem) depuis une session.</summary>
public static class ReturnHint
{
    /// <summary>Le tableau de bord vit dans la fenêtre 0 de la session sem : le retour est toujours le même.</summary>
    public const string Shortcut = "Ctrl+b 0";

    public const string Text = Shortcut + " → tableau de bord";
}
