# Plan : Sémaphore sous Windows natif

Décision (2026-11-26) : remplacer tmux par un **hôte de sessions maison**, identique sur Windows, macOS et Linux.
Terminaux visés sous Windows : Windows Terminal avec zsh (MSYS), Git Bash et PowerShell.

## Pourquoi

tmux est aujourd'hui le cœur de `sem` : il garde les sessions vivantes quand le terminal se ferme, permet de s'y
attacher, d'y envoyer du texte (`/compact`, `/clear`, messages) et de les fermer. Il n'existe pas sous Windows.
Le reste (lecture de `~/.claude`, statistiques, ligne d'état) se porte sans difficulté.

## Architecture cible

```
 sem (tableau de bord, commandes)  ──IPC (socket local)──>  sem host (démon, un par utilisateur)
                                                                ├─ pseudo-terminal → claude (session A)
                                                                ├─ pseudo-terminal → claude attach <job> (session bg B)
                                                                └─ …
```

- **`sem host`** : processus détaché du terminal (Windows : `DETACHED_PROCESS`/`CREATE_NO_WINDOW` ; Unix : `setsid`),
  démarré à la demande par `sem`, arrêté quand plus aucune session ne tourne. Il possède un pseudo-terminal par
  session : ConPTY (`CreatePseudoConsole`) sous Windows, `forkpty`/`posix_openpt` sous Unix. Évaluer d'abord une
  bibliothèque existante (Porta.Pty, Pty.Net) avant d'écrire le P/Invoke.
- **IPC** : socket de domaine Unix (pris en charge par .NET sous Windows 10+), fichier dans `~/.cache/semaphore/`
  (droits limités à l'utilisateur). Protocole simple, à base de messages JSON plus un flux binaire pour l'attache :
  `list`, `create`, `write`, `resize`, `attach`, `detach`, `close`, `rename`.
- **Attache** : le client met son terminal en mode brut, relaie l'entrée et la sortie, et transmet les
  redimensionnements. À l'attache, l'hôte redimensionne le pseudo-terminal à la taille du client, ce qui force Claude à
  tout redessiner (vérifié sous tmux : l'historique est réaffiché après un redimensionnement). Il n'y a donc pas
  d'émulateur de terminal à écrire dans l'hôte.
- **Touches** : même préfixe que tmux (`Ctrl+b`) pour garder les réflexes. `Ctrl+b d` détache, `Ctrl+b n`/`p` passe à
  la session suivante ou précédente, `Ctrl+b 0` revient au tableau de bord, `Ctrl+b Ctrl+b` envoie un vrai `Ctrl+b`
  à Claude.
- **Envoi** (`send`, `compact`, `clear`, `close`) : écriture directe dans l'entrée du pseudo-terminal. C'est plus
  fiable que `send-keys`, et l'association fenêtre ↔ processus par `ps` devient inutile, puisque l'hôte connaît le
  pid de chaque enfant.
- **Sessions en arrière-plan** (démon Claude Code) : ouvertes dans l'hôte par `claude attach <job>`, comme
  aujourd'hui dans tmux.

## Lots

1. **W1, socle multiplateforme.** Abstraction `ISessionBackend`, avec l'implémentation tmux actuelle conservée.
   Utilitaires processus sans `ps` (API .NET, et pid parent par toolhelp32 ou WMI sous Windows). Chemins Windows
   (`%USERPROFILE%\.claude`, `sem.exe`). Commandes de lecture (`ls`, `show`, `usage`, `agents`, `statusline`)
   fonctionnelles sous Windows. Job CI sur runner Windows GitLab (`saas-windows-medium-amd64`) pour les tests.
2. **W2, hôte de sessions.** `sem host`, IPC, pseudo-terminaux (ConPTY et Unix), création, écriture,
   redimensionnement, fermeture. Tests d'intégration avec un faux programme console, sur les runners Linux, macOS (si
   disponible) et Windows.
3. **W3, attache et tableau de bord.** Client d'attache (mode brut, préfixe `Ctrl+b`), tableau de bord client de
   l'hôte, bascule, retour, session suivante ou précédente, souris. Le backend natif devient le défaut sous Windows ;
   tmux reste le défaut sous macOS jusqu'à validation.
4. **W4, finitions.** Ligne d'état Windows (chemin de `sem.exe`, Git Bash ou PowerShell), README Windows,
   `remoteControlAtStartup` vérifié pour les sessions hébergées, essai réel par l'utilisateur sous Windows.
5. **W5 (facultatif).** Backend natif par défaut sous macOS, puis abandon de tmux si l'usage le confirme.

## Risques

- **Relais du terminal sous ConPTY** : séquences d'échappement, Unicode, redimensionnement. C'est le point le plus
  délicat, à prototyper en premier dans W2.
- **Vie de l'hôte** : un redémarrage de la machine tue les sessions (comme tmux). Un plantage de l'hôte aussi : le
  garder minimal.
- **Tests réels sous Windows** : seulement sur les runners GitLab et chez l'utilisateur ; l'iMac ne peut rien vérifier
  sous Windows.
