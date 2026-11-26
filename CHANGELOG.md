# Changelog

Toutes les évolutions notables de Sémaphore sont consignées ici.
Format inspiré de [Keep a Changelog](https://keepachangelog.com/fr/1.1.0/), versionnement [SemVer](https://semver.org/lang/fr/).

## [Non publié]

### Ajouté
- Socle Windows (lot W1 du plan `docs/plan-windows.md`) : `ls`, `show`, `usage`, `agents` et `statusline` fonctionnent sans tmux ni hôte de sessions. `sem` sans argument affiche un message clair au lieu du tableau de bord, et les actions (`new`, `go`, `send`…) échouent avec un message explicite en attendant l'hôte de sessions (lot W2).
- Abstraction `ISessionBackend` (lister, créer, écrire une ligne, renommer, fermer, aller à, détacher) : l'implémentation tmux est conservée (`TmuxSessionBackend`), `UnavailableSessionBackend` est choisi sous Windows.
- Table des processus Windows (`WindowsProcessTable`, toolhelp32) : pid, pid parent, exécutable et date de démarrage, lue à la demande.
- Chemins Windows : `~\` dans `SEM_PROJECTS` et pour un projet, séparateurs `\` et `/` pour les worktrees et les dossiers approuvés, recherche de `claude` par `PATHEXT` (`claude.exe`, `claude.cmd`) et dans `~\.local\bin`.
- CI : job `qualite-windows` (runner Windows partagé GitLab) qui compile sans avertissement et exécute les tests.

### Modifié
- `sem statusline --install` met le chemin de `sem` entre guillemets s'il contient des espaces.
- Tests rendus portables (chemins par `Path.Combine`, dossiers temporaires) ; les cas propres à Unix ou à Windows sont marqués `UnixFact` / `WindowsFact`.

## [0.7.0] - 2026-11-26

### Ajouté
- Clic souris dans le tableau de bord : clic pour sélectionner, clic sur la ligne sélectionnée pour ouvrir, molette pour changer de session.
- Panneau de statistiques : forfait 5 h et 7 j en pourcentage avec heure de réinitialisation et temps restant, modèles et agents les plus utilisés sur 7 jours en pourcentage.
- Commande `sem statusline` (et `--install`, qui affiche le bloc `statusLine` sans modifier `settings.json`) pour enregistrer les limites du forfait.
- Les mêmes blocs de statistiques dans `sem usage`.
- Chaîne CI GitLab : tests, publication du paquet NuGet, Release GitLab avec notes tirées du changelog.

### Modifié
- Barre d'état tmux sans le nom de la session courante (la fenêtre courante est déjà mise en évidence).

## [0.6.2] - 2026-11-26

### Modifié
- Le tableau de bord est relancé automatiquement quand sem est mis à jour.

## [0.6.1] - 2026-11-26

### Ajouté
- Souris activée pour la session tmux `sem` (jamais globalement).
- Aide du tableau de bord explicite sur plusieurs lignes, réduite à « ? aide » sous 20 lignes de hauteur.

### Modifié
- Le nom donné par Claude à une session (`/rename`) l'emporte dès qu'il est postérieur à celui posé par sem.
- Commande du tableau de bord : PATH réduit à l'essentiel.

### Corrigé
- Doublons de fenêtres d'attache : garde-fou et verrou fichier autour de « chercher puis créer ».

## [0.6.0] - 2026-11-26

### Ajouté
- `sem` ouvre le poste de pilotage : session tmux `sem` créée au besoin, tableau de bord en fenêtre 0 (jamais plus d'un).
- Dans le tableau de bord : `⏎` ouvre la session, `q` détache le client, `Q` quitte avec confirmation.
- Section « Utilisation » dans le README (raccourcis tmux).

### Modifié
- Raccourci de retour unique `Ctrl+b 0`, rappelé dans la barre d'état, le pied du tableau et `sem go`.
- La fenêtre du tableau de bord est exclue des sessions ; une fenêtre déjà en position 0 est déplacée, jamais fermée ; les nouvelles sessions prennent un index supérieur ou égal à 1.

## [0.5.1] - 2026-11-26

### Corrigé
- Renommage des fenêtres sensible à la casse.
- Barre d'état réglée dès le lancement du tableau de bord.

## [0.5.0] - 2026-11-26

### Ajouté
- `sem --version` / `-v`, version dans l'en-tête du tableau de bord et dans l'aide.
- Densité aérée ou compacte du tableau de bord (touche `d`, mémorisée).
- Barre d'état tmux de la session `sem` avec raccourci de retour et noms de fenêtres.
- Fenêtres nommées d'après la session ; `sem new -n` envoie `/rename` quand la session est prête.

### Modifié
- Tableau de bord aéré : sections « Sessions actives » et « Terminées », ligne sélectionnée surlignée, demande en attente dans un panneau, pied groupé par thème ; `sem ls` dans le même esprit.

## [0.4.0] - 2026-11-26

### Ajouté
- `sem close` et touche `f` : arrêt propre d'une session après confirmation, sans jamais envoyer de signal.
- Colonne « lieu » (`sem:N`) pour les sessions en arrière-plan affichées dans une fenêtre d'attache.
- État du démon (`state.json`) : demande en attente, détail et résultat dans `show` ; `ls --json` expose `needs`, `detail` et `result`.

### Modifié
- `go` bascule sur la fenêtre d'attache existante et relance un panneau mort.
- Une session en arrière-plan absente de `claude agents --all` est masquée.
- `send`, `compact` et `clear` autorisés vers une fenêtre d'attache dédiée, après vérification.

## [0.3.0] - 2026-11-26

### Ajouté
- Les sessions en arrière-plan terminées restent visibles (« terminée »), triées après les vivantes ; `go` ouvre une fenêtre `claude attach`.

### Modifié
- Filtre des sessions vides restreint : seules sont masquées les sessions hors tmux, inactives, sans token, hors arrière-plan et au nom automatique.

## [0.2.0] - 2026-11-26

### Ajouté
- Avertissement de `sem new` si le dossier n'est pas approuvé par Claude Code (jamais validé automatiquement).
- Tableau de bord lisible en 80x24 : une ligne par session, colonnes facultatives selon la largeur, défilement suivant la sélection.
- Sessions vides masquées par défaut (`--all`, touche `h`).

### Modifié
- Fenêtre de contexte : les modèles de la famille 5 (opus, sonnet, haiku, fable) comptent 1 M par défaut, configurable (`SEM_CONTEXT_1M_MODELS`).
- Le nom voulu d'une session est mémorisé dans l'option de fenêtre tmux `@sem-name` et préféré à l'affichage.

## [0.1.0] - 2026-11-26

### Ajouté
- Première version de l'outil console `sem` : tableau de bord interactif et commandes `ls`, `show`, `agents`, `usage`, `new`, `go`, `send`, `compact`, `clear`.
- Lecture des sessions, des transcriptions (incrémentale, dédoublonnée), des sous-agents ; usage sur 5 h, jour et 7 jours ; intégration tmux.
- Tests unitaires xUnit de la bibliothèque Core.

### Corrigé
- Envoi fiabilisé : vérification du panneau juste avant `send`, `compact` et `clear`, confirmation si la session attend une réponse, saisie vidée avant `/compact` et `/clear`.
- Association fenêtre/session : pid réutilisé détecté.
- Doublons de sessionId tolérés, état « inactive » corrigé.
- Tableau de bord : rafraîchissement en tâche de fond, erreurs affichées sans quitter.
- Sauvegarde de l'index d'usage espacée, lecture sans compteurs partiels.
- tmux : valeurs commençant par « - » rejetées, caractères de contrôle retirés.
