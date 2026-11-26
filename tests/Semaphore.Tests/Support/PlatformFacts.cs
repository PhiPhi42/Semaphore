namespace Semaphore.Tests.Support;

/// <summary>Test propre à Unix (macOS, Linux) : ignoré sous Windows.</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows()) Skip = "Test propre à Unix (macOS, Linux).";
    }
}

/// <summary>Cas de test propre à Unix (macOS, Linux) : ignoré sous Windows.</summary>
public sealed class UnixTheoryAttribute : TheoryAttribute
{
    public UnixTheoryAttribute()
    {
        if (OperatingSystem.IsWindows()) Skip = "Test propre à Unix (macOS, Linux).";
    }
}

/// <summary>Test propre à Windows : ignoré ailleurs (il ne s'exécute que sur le job CI Windows).</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Test propre à Windows.";
    }
}
