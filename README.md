# Sémaphore

`sem` est un outil console .NET 10 qui pilote vos sessions Claude Code, dans tmux (défaut sous macOS et Linux) ou dans son propre hôte de sessions (backend natif, défaut sous Windows) : un tableau de bord unique pour voir ce que fait chaque session, l'ouvrir, lui écrire, la compacter, la vider ou la fermer.

```
Sémaphore 0.7.0                                                                21:06
5 h  3,7 M   ·   jour  4,3 M   ·   semaine  21,1 M   (hors cache lu)

Sessions actives (3)                                   ╭─Statistiques──────────────────────────╮
   session              état          lieu   contexte  │ Forfait                               │
   ▶ CyManage           ○ inactive    sem:1  ░░░░░  5% │ 5 h  34 %  ██░░░  ↻ 22:18 (dans 1 h 11)│
     CyMagine           ○ inactive    sem:11 ██░░░ 48% │ 7 j  12 %  █░░░░  ↻ dim. 22:06 (dans 3 j)│
     sem                ● en cours    sem:3  ██░░░ 31% │ Modèles · 7 j                         │
                                                       │ sonnet-5-5  █████░░░  59 %            │
                                                       │ Agents · 7 j                          │
                                                       │ dotnet-developer █████░░░  67 %       │
                                                       ╰───────────────────────────────────────╯
```

Maquette de l'interface : https://claude.ai/artifact/8xopzBpuuvfkhEn8jp5AZJ

## Prérequis

- macOS, Linux ou Windows 10 (1809) / 11 : voir la section [Windows](#windows).
- .NET 10 SDK.
- tmux 3.0 ou plus (`brew install tmux`) sous macOS et Linux ; inutile avec le backend natif et sous Windows.
- Claude Code (`claude` dans le PATH).

## Installation

Le paquet `Semaphore.Tool` est publié dans le registre NuGet privé du projet GitLab `phiphi67/semaphore` (id 89511581).

1. Créez un jeton d'accès personnel GitLab avec le droit `read_api` (Paramètres utilisateur > Jetons d'accès).
2. Déclarez la source NuGet :

   ```bash
   dotnet nuget add source "https://gitlab.com/api/v4/projects/89511581/packages/nuget/index.json" \
     --name semaphore --username <utilisateur GitLab> --password <jeton> --store-password-in-clear-text
   ```

3. Installez l'outil (mise à jour : `dotnet tool update`) :

   ```bash
   dotnet tool install -g Semaphore.Tool --add-source semaphore
   dotnet tool update -g Semaphore.Tool --add-source semaphore
   ```

4. Ajoutez `~/.dotnet/tools` au PATH :

   ```bash
   echo 'export PATH="$PATH:$HOME/.dotnet/tools"' >> ~/.zshrc
   ```

Installation depuis les sources :

```bash
dotnet pack src/Semaphore.Cli -c Release -o nupkg
dotnet tool install -g --add-source ./nupkg Semaphore.Tool
```

## Windows

Sous Windows, sem n'utilise pas tmux : il héberge lui-même les sessions (backend natif, voir plus bas). C'est le choix par défaut.

- **Prérequis** : Windows 10 1809 ou plus récent (pseudo-terminal ConPTY), .NET 10 SDK, Claude Code (`claude.exe`, ou le `claude.cmd` de npm, trouvé par `PATHEXT`), de préférence Windows Terminal. Terminaux testés visés : Windows Terminal avec Git Bash, PowerShell ou zsh (MSYS).
- **Installation** : mêmes commandes que ci-dessus (source NuGet puis `dotnet tool install -g Semaphore.Tool`). L'outil est installé dans `%USERPROFILE%\.dotnet\tools\sem.exe` ; ouvrez un nouveau terminal pour que le PATH soit pris en compte.
- **Utilisation** : `sem` ouvre le tableau de bord dans votre terminal ; une session s'ouvre dans le même terminal (touche `⏎` ou clic).
- **Raccourcis** (préfixe `Ctrl+b`, comme tmux) :

  | Raccourci | Effet |
  |---|---|
  | `Ctrl+b 0` | retour au tableau de bord |
  | `Ctrl+b n` / `Ctrl+b p` | session suivante / précédente |
  | `Ctrl+b 1` … `Ctrl+b 9` | aller à la session numéro N (numéros des onglets du panneau) |
  | `Ctrl+b s` | masquer / afficher le panneau d'information (préférence mémorisée) |
  | `Ctrl+b m` | le panneau capture la souris (onglets cliquables) ou la laisse à la session (préférence mémorisée) |
  | `Ctrl+b u` | panneau en mode usage : forfait, modèles et agents sur 7 jours sous les deux lignes habituelles (préférence mémorisée) |
  | `Ctrl+b d` | quitter sem (voir « Quitter » ci-dessous) |
  | `Ctrl+b Ctrl+b` | envoie un vrai `Ctrl+b` à Claude |

- **Panneau d'information** : pendant une attache, les deux dernières lignes du terminal montrent, comme la barre d'état de tmux, des onglets puis la session courante. Ligne 1 : l'onglet du tableau de bord (` 0 ⌂ tableau `, toujours visible, comme `Ctrl+b 0`) puis les sessions du groupe en onglets numérotés (la courante en évidence, pastille `●` en cours, `?` attend une réponse, `○` inactive, `✓` terminée). Ligne 2 : action attendue, modèle, contexte (barre, `34 %`, `340k/1M`), agents actifs/total, forfait 5 h et 7 j (si `sem statusline` est installé) et le rappel « Ctrl+b puis : 0 tableau · n/p · d quitter · u usage · s masquer · m souris » (le préfixe `Ctrl+b` se tape d'abord, la commande ensuite ; versions plus courtes, jusqu'à « Ctrl+b d : quitter », si la largeur manque). Les éléments les moins utiles disparaissent quand le terminal est étroit. **Les onglets sont cliquables** : un clic gauche sur un onglet de session y bascule (comme `Ctrl+b N`), un clic sur l'onglet `0 ⌂ tableau` revient au tableau de bord (comme `Ctrl+b 0`), un clic sur la session courante ne fait rien. Tant que le panneau est affiché, sem pilote la souris du terminal (clics et molette) : les événements sur le panneau lui appartiennent ; ailleurs ils ne sont transmis à la session que si elle a elle-même demandé la souris (dans l'encodage qu'elle a demandé), sinon ils sont ignorés : **la molette n'est donc pas transmise à une session qui n'a pas demandé la souris**. **Pour sélectionner du texte pendant qu'une session est ouverte : Maj + glisser** (Windows Terminal, iTerm2). **`Ctrl+b m` désactive la capture de la souris** (préférence mémorisée, `Ctrl+b m` la réactive) : les onglets ne sont plus cliquables et la souris est celle de la session, comme avant la 0.11.0. Panneau masqué (`Ctrl+b s`) ou terminal trop petit : la souris de la session est relayée directement, comme avant. La session Claude n'a que le reste de l'écran (son pseudo-terminal perd deux lignes) ; le panneau est absent sous 12 lignes ou 40 colonnes, ou après `Ctrl+b s`. Les informations sont rafraîchies toutes les 2 s en arrière-plan. **Mode usage** (`Ctrl+b u`) : les blocs du tableau de bord (Forfait 5 h / 7 j avec heure de réinitialisation, Modèles, Agents sur 7 jours) s'affichent au-dessus des deux lignes, côte à côte (les Agents puis les Modèles disparaissent si le terminal est étroit), soit 8 lignes au total ; il demande 30 lignes au moins (en dessous, le panneau normal est gardé avec l'indication « u : fenêtre trop basse »). L'usage global n'est calculé que dans ce mode, au plus une fois par minute.
- **Ligne d'état** (usage du forfait) : `sem statusline --install` affiche le bloc à ajouter à `%USERPROFILE%\.claude\settings.json`. Le chemin de `sem.exe` y figure avec des barres obliques et, s'il ne contient pas d'espace, sans guillemets : la commande est ainsi exécutée telle quelle par Git Bash comme par PowerShell. Avec un espace dans le chemin, les guillemets sont nécessaires et ne fonctionnent que sous Git Bash (PowerShell exigerait un `&` devant).
- **Quitter** : avec `q`, `Q` ou `Ctrl+b d`, si l'hôte a des sessions, sem demande « Quitter sem : ⏎/g garder les N sessions en arrière-plan · t tout arrêter · Échap annuler » (avec le nombre de sessions au travail). Entrée ou `g` : sem quitte et les sessions continuent (message « sem quitté — N sessions continuent en arrière-plan ») ; `t` : l'hôte et ses sessions sont arrêtés proprement (les conversations restent reprenables : `sem go <session>` les rouvre avec `claude --resume`) ; Échap : retour au tableau de bord (ou à la session pour `Ctrl+b d`). Sans session, sem quitte sans rien demander ; sous tmux, rien n'est demandé.
- **Mettre à jour** : le processus de l'hôte (`sem host`) reste actif tant qu'il a des sessions et garde les fichiers de l'outil ouverts ; sous Windows, `dotnet tool update` échoue alors avec « Access to the path … is denied ». **Avant de mettre à jour : `sem host stop`** (alias `sem stop` ; `--yes` pour passer la confirmation quand des sessions tournent ; « Aucun hôte en cours. » s'il n'y en a pas). Il attend la fin réelle du processus de l'hôte (15 s au plus). Quand l'hôte encore actif vient d'une autre version de sem, le tableau de bord l'indique (« hôte 0.8.0 encore actif : sem host stop pour passer à la nouvelle version »).
- **Choix du backend** : `sem backend` affiche le backend courant, `sem backend tmux|native|auto` l'enregistre (`SEM_BACKEND` a priorité). tmux n'existe pas sous Windows.
- **Limites** : un redémarrage de Windows arrête les sessions (comme tmux) ; une seule attache par session (la nouvelle remplace l'ancienne, l'ancienne revient au tableau de bord) ; pas de défilement de l'historique géré par sem (celui de Windows Terminal s'applique) ; les sessions lancées hors de sem (`claude` dans un autre terminal) sont listées mais sem ne peut ni leur écrire ni les fermer.

## Backend natif (macOS et Linux, facultatif)

Le backend natif remplace tmux par un hôte de sessions propre à sem (`sem host`, démarré à la demande, qui s'arrête seul 30 s après la dernière session). Il est facultatif sous macOS et Linux, où tmux reste le défaut :

```bash
sem backend native   # ou SEM_BACKEND=native pour un essai ponctuel
sem backend tmux     # retour à tmux ; sem backend auto : défaut de la plateforme
```

Les sessions déjà ouvertes dans l'un des deux backends y restent. Avec le backend natif, le tableau de bord tourne dans votre terminal (pas de session tmux `sem`), les raccourcis sont ceux du tableau ci-dessus, et le journal de l'hôte est `~/.cache/semaphore/host.log`.

- sem passe en écran alternatif tant qu'il tourne : à la sortie (`Ctrl+b d` ou `q`), l'écran de votre shell réapparaît, comme avec tmux.
- Les sessions survivent à la fermeture du terminal ; un redémarrage de la machine les arrête.
- Remote Control (`remoteControlAtStartup`) s'applique aussi aux sessions hébergées par le backend natif (vérifié sous macOS).
- Les envois (`send`, `compact`, `clear`) et `close` écrivent directement dans le pseudo-terminal de la session.
- Le panneau d'information (deux lignes en bas : onglets des sessions, détail de la session courante), `Ctrl+b 1`-`9`, `Ctrl+b s` et `Ctrl+b u` (mode usage) fonctionnent de la même façon que sous Windows (voir plus haut). Le panneau n'est jamais dessiné au milieu d'une séquence d'échappement ni pendant une mise à jour synchronisée de Claude Code ; sous tmux, la barre d'état tmux joue ce rôle.
- Le préfixe `Ctrl+b` fonctionne aussi quand Claude Code active le protocole clavier kitty ou `modifyOtherKeys` (iTerm2, Windows Terminal récents).
- L'hôte écoute sur `~/.cache/semaphore/host.sock` (dossier privé 0700, vérifié avant chaque connexion). Si ce chemin est trop long pour un socket, il est placé dans `$XDG_RUNTIME_DIR` s'il existe, sinon dans `/tmp/sem-<uid>/` (Windows : dossier temporaire de l'utilisateur).
- Si le terminal ne suit plus (fenêtre figée, `Ctrl+s`), sem s'en détache avec un message au lieu de ralentir la session ; `sem go` la rouvre.

## Usage du forfait (facultatif)

Claude Code n'expose les limites de votre forfait que par son script de ligne d'état. Pour les afficher dans sem :

```bash
sem statusline --install
```

La commande affiche le bloc `statusLine` à ajouter à `~/.claude/settings.json` (sem ne modifie jamais ce fichier). Une fois ajouté, Claude Code appelle `sem statusline` : il enregistre pour sem le pourcentage du forfait sur 5 h et sur 7 jours (`~/.cache/semaphore/ratelimits.json`) et affiche une ligne courte en bas de chaque session Claude. Sans cette étape, le panneau indique « non disponible ».

## Utilisation

Avec le backend natif, `sem` ouvre le tableau de bord directement dans votre terminal (voir [Backend natif](#backend-natif-macos-et-linux-facultatif)). Avec tmux, `sem` ouvre le poste de pilotage : il crée au besoin la session tmux `sem` avec le tableau de bord en fenêtre 0 (jamais plus d'un), puis s'y rattache. Chaque session Claude est une fenêtre suivante.

### Tableau de bord

| Touche | Effet |
|---|---|
| `↑` `↓` | choisir une session |
| `⏎` | ouvrir la session sélectionnée |
| clic | sélectionner une session |
| double-clic, ou clic sur la ligne déjà sélectionnée | ouvrir la session |
| molette | changer de session |
| `v` | détail de la session |
| `a` | sous-agents |
| `n` | nouvelle session |
| `s` | envoyer un message |
| `c` | `/compact` |
| `x` | `/clear` |
| `f` | fermer la session |
| `h` | afficher / masquer les sessions vides |
| `d` | densité aérée / compacte (mémorisée) |
| `?` | aide complète |
| `q` | détacher le client (tout continue de tourner) |
| `Q` | quitter le tableau de bord (avec confirmation) |

Le panneau de statistiques est à droite du tableau (dessous sous 130 colonnes, masqué en mode compact sous 100 colonnes).

### Raccourcis tmux

| Raccourci | Effet |
|---|---|
| `Ctrl+b 0` | retour au tableau de bord (rappelé dans la barre d'état) |
| `Ctrl+b n` / `Ctrl+b p` | session suivante / précédente |
| `Ctrl+b l` | session précédemment consultée |
| `Ctrl+b w` | liste des fenêtres (sessions) |
| `Ctrl+b d` | quitter tmux sans rien arrêter ; `sem` s'y rattache de nouveau |
| clic sur une fenêtre de la barre du bas | aller à cette session |
| molette | remonter l'historique (`q` pour en sortir) |
| `Option` (iTerm2) ou `Fn` (Terminal) maintenu | sélectionner du texte à la souris |

La souris n'est activée que pour la session tmux `sem`.

## Commandes

`<s>` désigne une session : préfixe de sessionId, nom de fenêtre ou partie du nom.

| Commande | Rôle | Exemple |
|---|---|---|
| `sem ls [--json] [--all]` | liste des sessions (état, contexte, tokens, agents, dernière question) ; `--all` inclut les sessions vides | `sem ls --json` |
| `sem show <s>` | questions, contexte, tokens par tour, agents | `sem show cymanage` |
| `sem agents <s> [--full]` | sous-agents : type, consigne, outils, tokens, durée, rapport | `sem agents cymanage --full` |
| `sem usage` | tokens sur 5 h / jour / 7 jours par modèle, forfait, modèles et agents les plus utilisés | `sem usage` |
| `sem new <projet\|chemin> [options]` | nouvelle session (fenêtre tmux ou hôte natif) | `sem new quorum -n "Correctif" --model sonnet --effort high` |
| `sem go <s>` | ouvre la fenêtre de la session (la rouvre si besoin) | `sem go cymanage` |
| `sem send <s> "texte"` | envoie un message à la session | `sem send cymanage "lance les tests"` |
| `sem compact <s> [instructions]` | envoie `/compact` | `sem compact cymanage "garde le plan"` |
| `sem clear <s> [--yes]` | envoie `/clear` | `sem clear cymanage --yes` |
| `sem close <s> [--yes]` | ferme la session après confirmation | `sem close cymanage` |
| `sem host stop [--yes]` (ou `sem stop`) | arrête l'hôte natif et ses sessions (confirmation s'il en reste) ; à faire avant `dotnet tool update` | `sem host stop` |
| `sem backend [tmux\|native\|auto]` | affiche ou enregistre l'hébergement des sessions | `sem backend native` |
| `sem statusline [--install]` | ligne d'état Claude Code ; `--install` affiche le bloc à ajouter à `settings.json` | `sem statusline --install` |
| `sem --version` (`-v`) | version installée | `sem --version` |

Options de `sem new` : `-n` (nom), `-m` (message initial), `--model`, `--effort`, `--agent`, `--permission-mode`, `--worktree`, `--from <s>` (reprise d'une session), `--bg` (session en arrière-plan).

Les envois (`send`, `compact`, `clear`) ne fonctionnent que pour une session lancée par sem (tmux ou backend natif) ; ils sont refusés si le panneau a changé, et `--yes` confirme quand la session attend une réponse. `sem close` arrête proprement la session (conversation conservée pour une session en arrière-plan) et refuse pour une session lancée hors de sem : aucun signal n'est jamais envoyé.

Variables d'environnement : `SEM_BACKEND` (`tmux` ou `native`), `SEM_TMUX_SESSION` (défaut `sem`), `SEM_PROJECTS` (défaut `~/Projects`), `SEM_CONTEXT_MAX` / `SEM_CONTEXT_MAX_1M` (tailles de contexte, 200 000 / 1 000 000), `SEM_CONTEXT_1M_MODELS` (modèles à contexte 1 M).

## Bon à savoir

- Les sessions en arrière-plan sont affichées par `claude attach` : fermer la fenêtre n'arrête rien.
- Les sessions restent vivantes onglets fermés, et accessibles depuis un mobile (Remote Control), tant que la machine est éveillée.
- Au premier lancement dans un dossier, Claude Code pose la question de confiance du dossier. `sem new` prévient si le dossier n'est pas approuvé, sans jamais valider à votre place.
- Après une mise à jour de sem, le tableau de bord est relancé automatiquement.

## Publication

Chaque push sur `main` dont la version (`Directory.Build.props`) n'a pas encore d'étiquette publie le paquet NuGet, crée l'étiquette `vX.Y.Z` et une Release GitLab dont les notes viennent de `CHANGELOG.md`.

Pour publier : monter la version, ajouter la section `## [X.Y.Z]` au `CHANGELOG.md`, pousser sur `main`.

## Développement

```
src/Semaphore.Core   lecture des sessions et transcriptions, index d'usage, intégration tmux,
                     hôte natif (Host/), pseudo-terminaux ConPTY et Unix (Pty/), attache (Terminal/)
src/Semaphore.Cli    outil `sem` : tableau de bord et commandes (dont `sem host`, cachée)
tests/               tests xUnit ; Semaphore.TestChild : faux programme console des tests de l'hôte
```

```bash
dotnet test
```

Sources de données lues dans `~/.claude` :

| Besoin | Source |
|---|---|
| Sessions vivantes | `~/.claude/sessions/<pid>.json` (pid, sessionId, cwd, name, status) |
| Questions / réponses | `~/.claude/projects/<dossier>/<sessionId>.jsonl` |
| Tokens par tour | `message.usage` des messages assistant (input, output, cache_read, cache_creation) |
| Taille du contexte | usage du dernier tour (input + cache_read + cache_creation) |
| Sous-agents | `<sessionId>/subagents/agent-*.jsonl` |
| Sessions en arrière-plan | `claude agents --json --all`, `~/.claude/jobs/<jobId>/state.json` |
| Limites du forfait | `~/.cache/semaphore/ratelimits.json`, alimenté par `sem statusline` |

Le cache de l'index d'usage est dans `~/.cache/semaphore/`.
