using System.Diagnostics;
using System.Text;

namespace Semaphore.Core.Hooks;

public enum NotifyPlatform { MacOS, Windows, Linux }

/// <summary>Commande qui affiche une notification système (aucun shell : un argument = un élément ; le texte passe en argument ou en variable d'environnement).</summary>
public sealed record NotificationCommand(string FileName, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment)
{
    private const int MaxTitle = 80;
    private const int MaxBody = 240;

    private const string WindowsScript = """
        $ErrorActionPreference = 'Stop'
        [void][Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]
        [void][Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime]
        $xml = New-Object Windows.Data.Xml.Dom.XmlDocument
        $xml.LoadXml('<toast><visual><binding template="ToastGeneric"><text></text><text></text></binding></visual></toast>')
        $texts = $xml.GetElementsByTagName('text')
        [void]$texts.Item(0).AppendChild($xml.CreateTextNode($env:SEM_NOTIFY_TITLE))
        [void]$texts.Item(1).AppendChild($xml.CreateTextNode($env:SEM_NOTIFY_BODY))
        $toast = [Windows.UI.Notifications.ToastNotification]::new($xml)
        [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe').Show($toast)
        """;

    private const string MacScript = "on run argv\ndisplay notification (item 1 of argv) with title (item 2 of argv)\nend run";

    /// <summary>
    /// Commande de notification pour cette plateforme, ou null si rien n'est possible (Linux sans <c>notify-send</c>).
    /// <paramref name="locate"/> trouve un exécutable dans le PATH (null s'il n'existe pas).
    /// </summary>
    public static NotificationCommand? For(NotifyPlatform platform, string title, string body, Func<string, string?> locate)
    {
        title = Clean(title, MaxTitle);
        body = Clean(body, MaxBody);
        if (body.Length == 0 && title.Length == 0) return null;
        var none = new Dictionary<string, string>();
        switch (platform)
        {
            case NotifyPlatform.MacOS:
                return new NotificationCommand("osascript", ["-e", MacScript, "--", body, title], none);
            case NotifyPlatform.Windows:
                // Windows PowerShell 5.1 (WinRT) sans module tiers ; le script est encodé, le texte voyage en variables d'environnement (jamais interprété).
                var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(WindowsScript));
                return new NotificationCommand("powershell.exe",
                    ["-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-EncodedCommand", encoded],
                    new Dictionary<string, string> { ["SEM_NOTIFY_TITLE"] = title, ["SEM_NOTIFY_BODY"] = body });
            default:
                // notify-send interprète le corps comme du balisage Pango : & < > échappés (un texte de commande ne doit pas devenir du balisage).
                return locate("notify-send") is { } notify
                    ? new NotificationCommand(notify, ["-a", "Sémaphore", "--", Pango(title), Pango(body)], none)
                    : null;
        }
    }

    private static string Pango(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>Une ligne, sans caractère de contrôle, tronquée.</summary>
    public static string Clean(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var single = string.Join(' ', TextSanitizer.StripControl(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return single.Length <= max ? single : single[..Math.Max(0, max - 1)] + "…";
    }
}

public interface INotifier
{
    /// <summary>Affiche une notification système, sans attendre et sans jamais échouer.</summary>
    void Notify(string title, string body);
}

/// <summary>Notification du système : processus lancé puis abandonné (le hook ne l'attend pas).</summary>
public sealed class SystemNotifier : INotifier
{
    private readonly NotifyPlatform _platform;
    private readonly Func<string, string?> _locate;
    private readonly Action<NotificationCommand> _launch;

    public SystemNotifier(NotifyPlatform? platform = null, Func<string, string?>? locate = null, Action<NotificationCommand>? launch = null)
    {
        _platform = platform ?? (OperatingSystem.IsWindows() ? NotifyPlatform.Windows : OperatingSystem.IsMacOS() ? NotifyPlatform.MacOS : NotifyPlatform.Linux);
        _locate = locate ?? (name => ExecutableLocator.Find(name));
        _launch = launch ?? StartDetached;
    }

    public void Notify(string title, string body)
    {
        try
        {
            if (NotificationCommand.For(_platform, title, body, _locate) is { } command) _launch(command);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // une notification est un confort : jamais d'échec
        }
    }

    /// <summary>
    /// Lance sans attendre. Entrées et sorties redirigées (et jamais lues) : le processus n'hérite pas des tuyaux de Claude Code, qui attendrait
    /// leur fermeture avant de poursuivre.
    /// </summary>
    internal static void StartDetached(NotificationCommand command)
    {
        var info = new ProcessStartInfo(command.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in command.Arguments) info.ArgumentList.Add(argument);
        foreach (var (name, value) in command.Environment) info.Environment[name] = value;
        using var process = Process.Start(info);
        process?.StandardInput.Close();
    }
}
