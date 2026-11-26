namespace Semaphore.Core;

/// <summary>Erreur « métier » destinée à être affichée telle quelle à l'utilisateur.</summary>
public sealed class SemException : Exception
{
    public SemException(string message) : base(message) { }
    public SemException(string message, Exception inner) : base(message, inner) { }
}
