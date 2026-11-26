using System.Globalization;
using Semaphore.Core;
using Semaphore.Core.Sessions;
using Spectre.Console;

namespace Semaphore.Cli.Rendering;

/// <summary>Formatage commun (tokens, barres, états) pour la console.</summary>
public static class Fmt
{
    private static readonly NumberFormatInfo Fr = new() { NumberDecimalSeparator = ",", NumberGroupSeparator = " " };

    public static string Tokens(long n) => n switch
    {
        >= 1_000_000 => (n / 1_000_000d).ToString("0.#", Fr) + " M",
        >= 1_000 => (n / 1_000d).ToString("0.#", Fr) + " k",
        _ => n.ToString(Fr)
    };

    /// <summary>Tokens sur 5 caractères au plus : « 950 », « 9,5k », « 143k », « 1,4M ».</summary>
    public static string TokensShort(long n) => n switch
    {
        >= 10_000_000 => $"{n / 1_000_000}M",
        >= 1_000_000 => (n / 1_000_000d).ToString("0.0", Fr) + "M",
        >= 100_000 => $"{n / 1_000}k",
        >= 1_000 => (n / 1_000d).ToString("0.0", Fr) + "k",
        _ => n.ToString(Fr)
    };

    public static string Duration(TimeSpan? d) => d switch
    {
        null => "-",
        { TotalHours: >= 1 } t => $"{(int)t.TotalHours} h {t.Minutes:00}",
        { TotalMinutes: >= 1 } t => $"{(int)t.TotalMinutes} min {t.Seconds:00} s",
        var t => $"{Math.Max(0, (int)t.Value.TotalSeconds)} s"
    };

    public static string Truncate(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        // Les caractères de contrôle (ESC, OSC…) d'un texte venant d'une transcription ne doivent jamais atteindre le terminal.
        var single = string.Join(' ', TextSanitizer.StripControl(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return single.Length <= max ? single : single[..Math.Max(0, max - 1)] + "…";
    }

    /// <summary>Texte déjà échappé pour Spectre (markup).</summary>
    public static string Safe(string? text, int max = int.MaxValue) => Markup.Escape(Truncate(text, max));

    public static string PercentColor(double pct) => pct >= 85 ? "red" : pct >= 70 ? "yellow" : "green";

    /// <summary>Barre de progression en markup (10 cases par défaut).</summary>
    public static string Bar(double pct, int width = 10)
    {
        var filled = (int)Math.Round(pct / 100d * width);
        filled = Math.Clamp(filled, 0, width);
        return $"[{PercentColor(pct)}]{new string('█', filled)}[/][grey]{new string('░', width - filled)}[/]";
    }

    public static string Context(SessionView s, int width = 10)
    {
        if (s.ContextTokens <= 0) return "[grey]" + new string('░', width) + "   - [/]";
        return $"{Bar(s.ContextPercent, width)} {s.ContextPercent,3:0} %";
    }

    /// <summary>Barre courte (5 cases) + pourcentage : 10 caractères.</summary>
    public static string ContextCompact(SessionView s) =>
        s.ContextTokens <= 0 ? "[grey]░░░░░   -[/]" : $"{Bar(s.ContextPercent, 5)} {s.ContextPercent,3:0}%";

    public static string StateShort(SessionState state) => state switch
    {
        SessionState.Running => "[green]● en cours[/]",
        SessionState.WaitingInput => "[yellow]◆ attend[/]",
        SessionState.Finished => "[grey]✓ terminée[/]",
        _ => "[grey]○ inactive[/]"
    };

    /// <summary>Fenêtre tmux (<c>sem:2</c>) ou « — » hors tmux.</summary>
    public static string PlaceShort(SessionView s) => s.TmuxTarget is { } t ? $"[blue]{Safe(t, 8)}[/]" : "[grey]—[/]";

    public static string State(SessionState state) => state switch
    {
        SessionState.Running => "[green]● en cours[/]",
        SessionState.WaitingInput => "[yellow]◆ attend une réponse[/]",
        SessionState.Finished => "[grey]✓ terminée[/]",
        _ => "[grey]○ inactive[/]"
    };

    public static string Place(SessionView s) => s.TmuxTarget is { } t
        ? $"[blue]{Safe(t)}[/]"
        : "[grey]hors tmux[/]";

    public static string Agents(SessionView s) => s.AgentsTotal == 0
        ? "[grey]-[/]"
        : s.AgentsActive > 0 ? $"[cyan]{s.AgentsActive}[/][grey]/{s.AgentsTotal}[/]" : $"[grey]0/{s.AgentsTotal}[/]";
}
