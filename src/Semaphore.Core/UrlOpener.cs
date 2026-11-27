using System.Diagnostics;

namespace Semaphore.Core;

public interface IUrlOpener
{
    /// <summary>Ouvre l'URL dans le navigateur par défaut.</summary>
    /// <exception cref="SemException">URL refusée ou ouverture impossible.</exception>
    void Open(string url);
}

/// <summary>
/// Ouvre un lien claude.ai dans le navigateur (macOS <c>open</c>, Windows <c>explorer.exe</c>, Linux <c>xdg-open</c>). Les liens viennent de transcriptions : seuls
/// les liens <c>https://claude.ai/…</c> à caractères simples sont ouverts, et l'URL est passée en argument (jamais à un shell).
/// </summary>
public sealed class UrlOpener : IUrlOpener
{
    private readonly Action<string, string> _launch;

    public UrlOpener(Action<string, string>? launch = null) => _launch = launch ?? Start;

    /// <summary>Vrai pour une URL <c>https://claude.ai/…</c> sans caractère inattendu (espace, guillemet, contrôle).</summary>
    public static bool IsAllowed(string? url) =>
        url is { Length: > 12 and <= 300 } && url.StartsWith("https://claude.ai/", StringComparison.Ordinal)
        && url.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or '~' or '%' or ':' or '?' or '=' or '&' or '#');

    /// <summary>Programme qui ouvre une URL sur cette plateforme.</summary>
    public static string ProgramFor(bool windows, bool macOS) => windows ? "explorer.exe" : macOS ? "open" : "xdg-open";

    public void Open(string url)
    {
        if (!IsAllowed(url)) throw new SemException("Lien refusé : seuls les liens https://claude.ai/… sont ouverts.");
        var program = ProgramFor(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());
        try
        {
            _launch(program, url);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            throw new SemException($"Impossible d'ouvrir le navigateur ({program}) : {ex.Message}");
        }
    }

    private static void Start(string program, string url)
    {
        var info = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add(url);
        // Sorties redirigées pour ne pas écrire sur le tableau de bord, mais vidées en continu (sinon xdg-open ou le navigateur se bloquerait
        // sur un tuyau plein) ; le processus n'est pas libéré ici : la lecture asynchrone continue jusqu'à sa fin.
        var process = Process.Start(info);
        if (process is null) return;
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.StandardInput.Close();
    }
}
