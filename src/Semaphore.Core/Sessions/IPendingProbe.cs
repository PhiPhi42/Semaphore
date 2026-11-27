using Semaphore.Core.Hooks;
using Semaphore.Core.Transcripts;

namespace Semaphore.Core.Sessions;

/// <summary>
/// Relecture ponctuelle de ce qu'une session attend, faite par <see cref="SessionActions"/> juste avant d'envoyer des touches : la vue affichée peut avoir
/// quelques secondes de retard, et une réponse envoyée à une question qui n'existe plus serait prise pour un texte.
/// </summary>
public interface IPendingProbe
{
    /// <summary>Question à choix actuellement en attente d'après la transcription, relue maintenant (null si répondue ou absente).</summary>
    PendingChoice? CurrentChoice(string sessionId);

    /// <summary>Demande de permission actuellement en attente (fichier de hook non dépassé par la transcription), ou null.</summary>
    PendingRequest? CurrentRequest(string sessionId);

    /// <summary>État de la session relu maintenant (fichier de session et <c>claude agents</c>), ou null si elle est introuvable.</summary>
    SessionState? CurrentState(string sessionId);

    /// <summary>Efface l'attente enregistrée par un hook (réponse envoyée).</summary>
    void ClearRequest(string sessionId);
}
