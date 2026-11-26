# Sémaphore

Gestionnaire de sessions Claude Code : console (`sem`) + PWA, alimentés par un démon local (`sem serve`).

- Maquette navigable : `maquette/index.html` (publiée : https://claude.ai/artifact/8xopzBpuuvfkhEn8jp5AZJ)
- Statut : maquette + lot 1 (console `sem`, ci-dessous). Démon `sem serve` et PWA : à venir.

## Sources de données (vérifiées sur l'iMac le 2026-11-26)

| Besoin | Source |
|---|---|
| Sessions vivantes | `~/.claude/sessions/<pid>.json` (pid, sessionId, cwd, name, status) |
| Questions / réponses | `~/.claude/projects/<dossier>/<sessionId>.jsonl` |
| Tokens par tour | `message.usage` des messages assistant (input, output, cache_read, cache_creation) |
| Taille du contexte | usage du dernier tour (input + cache_read + cache_creation) |
| Sous-agents | `<sessionId>/subagents/agent-*.jsonl` |
| Fin de tâche / attente | hooks `Stop`, `Notification`, `SubagentStop` → POST vers `sem serve` |
| Créer une session | `tmux new-window` + `claude -n --model --effort --agent --permission-mode --worktree` (options vérifiées) |
| Envoyer message, /clear, /compact | `tmux send-keys` (exige que les sessions tournent dans tmux) |
| Usage global 5 h / semaine | pas d'API publique → repli : somme des tokens locaux |

## Points ouverts

1. Recouvrement avec l'existant : Remote Control + notifications push natives sont déjà activés dans `~/.claude/settings.json`.
2. Interaction : imposer tmux, ou passer par le SDK (`claude -p --resume`), incompatible avec une TUI ouverte en parallèle.
3. Accès distant : Tailscale (le démon peut écrire dans les sessions, ne pas l'exposer publiquement).
4. Stack : à décider (proposition : .NET minimal API + Angular PWA, cohérent avec Quorum/SGeelt).

## Console

Outil .NET 10 (`sem`) qui pilote les sessions Claude Code dans une session tmux dédiée (`sem`) : le tableau de bord est la fenêtre 0, puis une fenêtre par session. Prérequis : `tmux` (Homebrew) et `claude` dans le PATH.

Installation :

```bash
dotnet pack src/Semaphore.Cli -c Release -o ./nupkg
dotnet tool install -g Semaphore.Tool --add-source ./nupkg   # mise à jour : dotnet tool update -g ...
```

## Utilisation

`sem` ouvre le poste de pilotage : il crée au besoin la session tmux `sem` et son tableau de bord en fenêtre 0 (jamais plus d'un), puis s'y rattache. Les sessions Claude sont les fenêtres suivantes.

| Raccourci | Effet |
|---|---|
| `Ctrl+b 0` | retour au tableau de bord (rappelé dans la barre d'état de tmux) |
| `Ctrl+b n` / `Ctrl+b p` | session suivante / précédente |
| `Ctrl+b w` | liste des fenêtres (sessions) |
| `Ctrl+b d` | quitter tmux sans rien arrêter ; `sem` s'y rattache de nouveau |
| `q` (tableau de bord) | détache le client, tout continue de tourner ; `Q` quitte le tableau de bord (avec confirmation) |

La souris est activée pour la seule session `sem` : clic sur une fenêtre dans la barre du bas pour y aller, molette pour remonter l'historique (`q` pour en sortir) ; maintenir Option (iTerm2) ou Fn (Terminal) pour sélectionner du texte. `?` affiche l'aide complète des touches du tableau de bord.

Une fenêtre déjà en position 0 est déplacée, jamais fermée ; les nouvelles sessions ne prennent jamais l'index 0.

Tableau de bord : clic sur une ligne pour sélectionner une session, clic sur la ligne déjà sélectionnée (ou double-clic) pour l'ouvrir, molette pour changer de session. À droite du tableau (en dessous sous 130 colonnes, masqué en compact sous 100) : usage du forfait (5 h et 7 jours, avec heure de réinitialisation et temps restant), modèles et agents les plus utilisés sur 7 jours (`sem usage` affiche les mêmes blocs).

Usage du forfait : Claude Code ne l'expose que via le script de ligne d'état. `sem statusline --install` affiche le bloc `statusLine` à ajouter à `~/.claude/settings.json` (sem ne modifie jamais ce fichier) ; `sem statusline` enregistre alors les limites dans `~/.cache/semaphore/ratelimits.json`. Sans cela, le panneau indique « non disponible ».

Commandes (`<s>` = id court, préfixe de sessionId, nom de fenêtre ou partie du nom) :

| Commande | Rôle |
|---|---|
| `sem` | ouvre le poste de pilotage (tableau de bord en fenêtre 0 de la session tmux `sem`) ; touches du tableau de bord : ↑↓ choisir, ⏎ basculer, n nouvelle, v détail, c /compact, x /clear, a agents, s envoyer, f fermer, h sessions vides, d densité (aérée/compacte, mémorisée), q détacher, Q quitter |
| `sem ls [--json] [--all]` | liste des sessions (état, contexte, tokens, agents, dernière question) ; `--all` affiche aussi les sessions vides ; le JSON expose `needs`, `detail`, `result` |
| `sem show <s>` | questions, contexte, tokens par tour, agents |
| `sem agents <s> [--full]` | sous-agents : type, consigne, outils, tokens, durée, rapport |
| `sem usage` | tokens sur 5 h / aujourd'hui / 7 jours par modèle, puis forfait, modèles et agents les plus utilisés |
| `sem statusline [--install]` | ligne d'état de Claude Code : enregistre les limites du forfait ; `--install` affiche le bloc à ajouter à `settings.json` |
| `sem new <projet\|chemin> [-n] [-m] [--model] [--effort] [--agent] [--permission-mode] [--worktree] [--from <s>] [--bg]` | nouvelle session dans une fenêtre tmux |
| `sem close <s> [--yes]` | ferme une session après confirmation : bg = `claude stop` (conversation conservée) puis fermeture des fenêtres d'attache ; dans tmux = `/exit` puis suppression de la fenêtre morte ; hors tmux = refus (jamais de signal) |
| `sem go <s>` | sélectionne la fenêtre de la session (`select-window`/`switch-client` dans tmux, sinon `attach`) ; rouvre une session hors tmux (`claude attach` / `claude --resume`) |
| `sem send <s> "texte"`, `sem compact <s> [instructions]`, `sem clear <s> [--yes]` | écrit dans la session via `tmux send-keys` (session dans tmux uniquement ; refusé si le panneau a changé ; `--yes` pour confirmer quand la session attend une réponse) |

Variables : `SEM_TMUX_SESSION` (défaut `sem`), `SEM_PROJECTS` (défaut `~/Projects`), `SEM_CONTEXT_MAX` / `SEM_CONTEXT_MAX_1M` (tailles de contexte, 200 000 / 1 000 000). L'index d'usage est mis en cache dans `~/.cache/semaphore/`.
