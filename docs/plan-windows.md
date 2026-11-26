# Plan : Sémaphore sous Windows natif

Décision (2026-11-26) : remplacer tmux par un **hôte de sessions maison**, identique sur Windows, macOS et Linux.
Terminaux visés sous Windows : Windows Terminal avec zsh (MSYS), Git Bash et PowerShell.

État (0.8.0) : lots W1 à W4 livrés ; à valider par un essai réel sous Windows (la CI Windows ne couvre que les tests). W5 examiné, basculement du défaut sous macOS reporté (voir le lot 5).

## Pourquoi

tmux est aujourd'hui le cœur de `sem` : il garde les sessions vivantes quand le terminal se ferme, permet de s'y
attacher, d'y envoyer du texte (`/compact`, `/clear`, messages) et de les fermer. Il n'existe pas sous Windows.
Le reste (lecture de `~/.claude`, statistiques, ligne d'état) se porte sans difficulté.

## Architecture

```
 sem (tableau de bord, commandes)  ──IPC (socket local)──>  sem host (démon, un par utilisateur)
                                                                ├─ pseudo-terminal → claude (session A)
                                                                ├─ pseudo-terminal → claude attach <job> (session bg B)
                                                                └─ …
```

- **`sem host`** : processus détaché du terminal (Windows : `DETACHED_PROCESS` ; Unix : `posix_spawn` avec nouvelle session,
  `setsid` et SIGHUP ignoré), démarré à la demande par `sem`, arrêté après 30 s sans session ni client. Instance unique
  (verrou sur `host.lock`, journal `host.log`, dans `~/.cache/semaphore/`). Il possède un pseudo-terminal
  par session : ConPTY sous Windows, pty Unix ailleurs. Une session terminée reste listée (comme `remain-on-exit`) jusqu'à `close`.
- **IPC** : socket de domaine Unix (`host.sock`, droits 0600 ; si le chemin dépasse 100 octets, repli dans `$XDG_RUNTIME_DIR` ou `/tmp/sem-<uid>/`). Dossier et socket sont vérifiés avant chaque connexion (à nous, 0700, pas un lien symbolique).
  Trames préfixées par leur longueur (5 octets d'en-tête), messages JSON versionnés pour `list`, `create`, `write`, `writeLine`,
  `resize`, `rename`, `setMetadata`, `move`, `restart`, `close`, `ping`, `shutdown`, plus `attach`/`detach` et les trames
  binaires d'entrée et de sortie. Une seule attache par session : la nouvelle remplace l'ancienne.
- **Attache** : le client met son terminal en mode brut, relaie l'entrée et la sortie, et transmet les
  redimensionnements. À l'attache, l'hôte redimensionne le pseudo-terminal à la taille du client et un petit coup de
  colonnes−1 puis colonnes force Claude à redessiner. Il n'y a donc pas d'émulateur de terminal à écrire dans l'hôte.
- **Touches** : préfixe `Ctrl+b` comme tmux. `Ctrl+b d` quitte sem (les sessions continuent), `n`/`p` passent à la session
  suivante ou précédente, `Ctrl+b 0` revient au tableau de bord, `Ctrl+b Ctrl+b` envoie un vrai `Ctrl+b`.
- **Tableau de bord** : avec le backend natif, il tourne directement dans le terminal de l'utilisateur (pas de rôle dashboard côté
  hôte) ; une session s'attache dans le même processus et le tableau de bord reprend au retour.
- **Envoi** (`send`, `compact`, `clear`, `close`) : écriture directe dans l'entrée du pseudo-terminal ; l'hôte connaît le pid de chaque enfant.
- **Choix du backend** : `SEM_BACKEND`, sinon préférence `backend` (`sem backend`), sinon Windows : natif, Unix : tmux.

## Décisions prises en route

- **Pseudo-terminal Unix : P/Invoke maison** plutôt que Porta.Pty (un seul mainteneur, shim natif précompilé). `posix_openpt`, puis
  `posix_spawn` avec `POSIX_SPAWN_SETSID`, signaux par défaut et masque vide ; jamais de `fork` depuis le runtime .NET.
- **macOS : `/bin/sh -c 'exec "$@"'`** pour lancer l'enfant : ouvrir l'esclave ne lui donne pas son terminal de contrôle (constaté),
  sans lequel il ne reçoit pas SIGWINCH ; `/bin/sh` l'acquiert et l'`exec` conserve le pid et le terminal.
- **`ioctl` variadique sur Apple Silicon** : arguments factices pour que le pointeur passe par la pile (non testé sur cette architecture).
- **Mode brut Unix : termios opaque** (`tcgetattr` / `cfmakeraw` / `tcsetattr` sur un bloc de 256 octets) : la structure diffère entre macOS
  et Linux, et un `stty` lancé par `Process` serait écrasé par la gestion du terminal de .NET.
- **Windows** : ConPTY avec poignées standard explicitement nulles et sans héritage ; job object `KILL_ON_JOB_CLOSE` par session ;
  réponse à la demande de position du curseur (`ESC[6n`) de conhost ; lecture de l'entrée par `ReadConsole` après attente (entrée VT).
- **Ligne d'état Windows** : chemin de `sem.exe` avec barres obliques, sans guillemets s'il n'a pas d'espace (valable sous Git Bash et PowerShell).
- **`ForegroundCommand`** : nom de l'exécutable lancé (les sessions démarrent claude directement, sans shell).

## Lots

1. **W1, socle multiplateforme** (livré). Abstraction `ISessionBackend`, tmux conservé. Utilitaires processus sans `ps`, chemins Windows,
   commandes de lecture sous Windows, job CI `qualite-windows` (runner `saas-windows-medium-amd64`).
2. **W2, hôte de sessions** (livré). `sem host`, IPC, pseudo-terminaux, tests d'intégration avec un faux programme console
   (`tests/Semaphore.TestChild`) sur Linux, macOS et Windows. ConPTY corrigé après les premiers essais de la CI Windows.
3. **W3, attache et tableau de bord** (livré). Client d'attache, tableau de bord dans le terminal, `sem backend`. Natif par défaut sous
   Windows ; tmux reste le défaut sous macOS et Linux.
4. **W4, finitions** (livré). Ligne d'état Windows, README (section Windows, backend natif facultatif), changelog 0.8.0.
   Reste : vérifier `remoteControlAtStartup` pour les sessions hébergées et faire l'essai réel sous Windows.
5. **W5 (facultatif).** Backend natif par défaut sous macOS, puis abandon de tmux si l'usage le confirme.
   Décision du 2026-11-26 : **défaut inchangé** (tmux sous macOS et Linux). Le backend natif y est utilisable dès
   0.8.0 (`sem backend native`), essai réel réussi sous macOS (session Claude, `Ctrl+b 0`/`d`, `go`, `close`, Remote
   Control, arrêt de l'hôte). Le basculement attend : (1) quelques jours d'usage réel en `sem backend native` ;
   (2) un essai dans iTerm2/Terminal hors tmux (protocole clavier kitty non vérifié en vrai) ; (3) l'essai réel sous
   Windows. Basculer avant ferait disparaître du tableau de bord les sessions ouvertes dans tmux.

## Risques

- **Relais du terminal sous ConPTY** : séquences d'échappement, Unicode, redimensionnement ; seule la CI Windows et l'utilisateur peuvent le vérifier.
- **Vie de l'hôte** : un redémarrage de la machine tue les sessions (comme tmux). Un plantage de l'hôte aussi : le
  garder minimal.
- **Entrée de la console Windows** (`WindowsConsole`) : lecture par `ReadConsole` et filtrage des événements sans texte, non éprouvée.
- **Tests réels sous Windows** : seulement sur les runners GitLab et chez l'utilisateur ; l'iMac ne peut rien vérifier
  sous Windows.
