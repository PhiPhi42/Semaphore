# Sémaphore

Gestionnaire de sessions Claude Code : console (`sem`) + PWA, alimentés par un démon local (`sem serve`).

- Maquette navigable : `maquette/index.html` (publiée : https://claude.ai/artifact/8xopzBpuuvfkhEn8jp5AZJ)
- Statut : maquette uniquement, aucune implémentation.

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
