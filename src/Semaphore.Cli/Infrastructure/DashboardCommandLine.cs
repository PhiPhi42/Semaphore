using System.Reflection;

namespace Semaphore.Cli.Infrastructure;

/// <summary>
/// Commande qui lance le tableau de bord dans la fenêtre 0 de tmux. Une fenêtre tmux hérite de l'environnement du serveur
/// et non de celui de l'appelant : les variables utiles de sem sont donc transmises explicitement (via « env »).
/// </summary>
public static class DashboardCommandLine
{
    private static readonly string[] ForwardedVariables =
    [
        "PATH", "DOTNET_ROOT", "HOME", "LANG", "LC_ALL", "CLAUDE_CONFIG_DIR",
        "SEM_TMUX_SESSION", "SEM_PROJECTS", "SEM_CONTEXT_MAX", "SEM_CONTEXT_MAX_1M", "SEM_CONTEXT_1M_MODELS"
    ];

    public static IReadOnlyList<string>? Build()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return null;

        var command = new List<string> { "env" };
        foreach (var name in ForwardedVariables)
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value) command.Add($"{name}={value}");

        command.Add(exe);
        // Lancé via « dotnet sem.dll » : l'exécutable est dotnet, il faut aussi passer l'assembly.
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && Assembly.GetEntryAssembly()?.Location is { Length: > 0 } dll)
            command.Add(dll);
        command.AddRange(["dashboard", "--inner"]);
        return command;
    }
}
