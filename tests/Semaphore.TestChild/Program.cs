using System.Text;
using Microsoft.Win32.SafeHandles;

// Faux programme console des tests de l'hôte de sessions. Il lit des lignes sur son entrée (un terminal) et répond :
//   size        -> « SIZE <colonnes>x<lignes> » (taille du terminal perçue par l'enfant)
//   flood <N>   -> N lignes de 100 caractères d'un seul bloc (sortie abondante)
//   winch       -> « WINCH <n> » (Unix : SIGWINCH reçus)
//   tty         ->« TTY <entrée est un terminal> <sortie est un terminal> »
//   env <NOM>   -> « ENV <NOM>=<valeur> »
//   cwd         -> « CWD <dossier de travail> »
//   exit <N>    -> se termine avec le code N
//   autre       -> « GOT:<ligne> »
// Au démarrage : « READY pid=<pid> args=<arguments séparés par | > ». Sorties en octets bruts, sans dépendre de l'état du terminal de .NET.
// Windows : les octets écrits sur la console sont lus selon sa page de code (OEM 437 par défaut) ; on les écrit en UTF-8, donc on la règle.
if (OperatingSystem.IsWindows())
{
    Console.OutputEncoding = Encoding.UTF8;
    Console.InputEncoding = Encoding.UTF8;
}
var stdout = Console.OpenStandardOutput();

void Say(string text)
{
    stdout.Write(Encoding.UTF8.GetBytes(text + "\n"));
    stdout.Flush();
}

// Unix : nombre de SIGWINCH reçus (l'enfant n'en reçoit que si le pty est son terminal de contrôle).
var winches = 0;
using var winchRegistration = OperatingSystem.IsWindows()
    ? null
    : System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGWINCH, _ => Interlocked.Increment(ref winches));

// Sous Unix, descripteur 0 lu tel quel (le terminal reste en mode ligne, avec écho) ; sous Windows, flux standard de la console.
Stream stdin = OperatingSystem.IsWindows()
    ? Console.OpenStandardInput()
    : new FileStream(new SafeFileHandle(0, ownsHandle: false), FileAccess.Read, bufferSize: 1);

Say($"READY pid={Environment.ProcessId} args={string.Join('|', args)}");

var buffer = new byte[1024];
var line = new StringBuilder();
while (true)
{
    var read = stdin.Read(buffer, 0, buffer.Length);
    if (read <= 0) break;
    foreach (var c in Encoding.UTF8.GetString(buffer, 0, read))
    {
        if (c is not ('\r' or '\n'))
        {
            line.Append(c);
            continue;
        }
        if (line.Length == 0) continue;
        Handle(line.ToString());
        line.Clear();
    }
}

// Console.WindowWidth est mis en cache par .NET sous Unix : « stty size » (qui lit le terminal d'entrée, hérité) donne la taille réelle.
string TerminalSize()
{
    if (OperatingSystem.IsWindows()) return $"SIZE {Console.WindowWidth}x{Console.WindowHeight}";
    using var stty = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("stty", "size") { RedirectStandardOutput = true, UseShellExecute = false })!;
    var parts = stty.StandardOutput.ReadToEnd().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    stty.WaitForExit();
    return parts.Length == 2 ? $"SIZE {parts[1]}x{parts[0]}" : "SIZE ?";
}

void Handle(string text)
{
    var parts = text.Split(' ', 2);
    switch (parts[0])
    {
        case "size":
            Say(TerminalSize());
            break;
        case "flood" when parts.Length == 2 && int.TryParse(parts[1], out var lines):
            var block = new StringBuilder();
            for (var i = 0; i < lines; i++) block.Append("FLOOD ").Append(i).Append(' ').Append('x', 90).Append('\n');
            stdout.Write(Encoding.UTF8.GetBytes(block.ToString()));
            stdout.Flush();
            Say("FLOODED");
            break;
        case "winch":
            Say($"WINCH {Volatile.Read(ref winches)}");
            break;
        case "tty":
            Say($"TTY {!Console.IsInputRedirected} {!Console.IsOutputRedirected}");
            break;
        case "env" when parts.Length == 2:
            Say($"ENV {parts[1]}={Environment.GetEnvironmentVariable(parts[1])}");
            break;
        case "cwd":
            Say($"CWD {Directory.GetCurrentDirectory()}");
            break;
        case "exit":
            Environment.Exit(parts.Length == 2 && int.TryParse(parts[1], out var code) ? code : 0);
            break;
        default:
            Say($"GOT:{text}");
            break;
    }
}
