# Changelog

Toutes les évolutions notables de Sémaphore sont consignées ici.
Format inspiré de [Keep a Changelog](https://keepachangelog.com/fr/1.1.0/), versionnement [SemVer](https://semver.org/lang/fr/).

## [0.12.2] - 2026-12-01

### Corrigé
- **Sessions bg rattachées à la mauvaise fenêtre** : les sessions en arrière-plan sont des processus du démon Claude, enfant du premier `claude attach` ; remonter leurs ancêtres les affichait toutes dans cette fenêtre. Une session bg n'est plus associée qu'à la fenêtre qui exécute `claude attach <son job>` (ou `claude attach <id court>` tant que le job n'était pas connu) ; une session bg attachée à la main dans un panneau tmux hors sem n'est plus rattachée à ce panneau (seules les fenêtres `claude attach` sont reconnues).
- **Fenêtres mortes `claude attach` empilées** : la recherche d'une fenêtre existante utilise la même clé que l'ouverture (`JobId`, à défaut l'id de la session), au lieu de créer une nouvelle fenêtre à chaque tentative quand le `JobId` est inconnu.
- **Session bg terminée dont le dossier n'existe plus** (worktree supprimé) : sem n'ouvre plus de panneau voué à mourir et explique que Claude ne peut pas rouvrir la session.

## [0.12.1] - 2026-11-30

### Modifié
- **`sem statusline` n'imprime plus rien** : la ligne « 5 h … · 7 j … » affichée par Claude Code au-dessus du mode faisait doublon avec le forfait de la dernière ligne du panneau de sem. La commande continue d'enregistrer le forfait (`ratelimits.json`) ; sortie vide, donc pas de ligne d'état. Aucun changement à faire dans `settings.json` ; les sessions déjà ouvertes prennent l'effet à la prochaine actualisation de la ligne d'état (au plus 60 s) une fois sem mis à jour.

## [0.12.0] - 2026-11-28

### Ajouté
- **Questions à choix depuis le tableau de bord.** Une session bloquée sur l'outil `AskUserQuestion` (appel d'outil sans résultat dans la transcription, repéré avec le format réel : `questions[]` de `question`, `header`, `multiSelect`, `options[]` de `label`/`description`) est signalée sur sa ligne (`question : …`). `r` (ou `⏎` dans le détail `v`) affiche la question et ses options ; le choix est envoyé par flèche bas × (n − 1) puis Entrée (`SessionActions.AnswerChoice`, touches `SessionKey` envoyées par `send-keys` sous tmux ou en octets bruts par le backend natif, avec une courte pause entre deux touches). Une seule question à choix unique (9 options au plus) ; plusieurs questions, choix multiple ou « Autre » : sem propose d'ouvrir la session. **La question est relue dans la transcription juste avant l'envoi** (`IPendingProbe`) : déjà répondue, interrompue ou remplacée, rien n'est envoyé. La question se clôt dès qu'un résultat d'outil, un nouveau message de l'assistant ou un message de l'utilisateur la suit.
- **Question en texte libre** : l'envoi (`s`) affiche d'abord la dernière réponse de Claude au-dessus du champ de saisie (fin du texte, au plus 14 lignes et 1 500 caractères, coupée sur une ligne entière ou un mot, séquences d'échappement neutralisées).
- **Demandes de permission** : commande **`sem hook <événement>`** pour les hooks Claude Code `PermissionRequest` (`tool_name`, `tool_input`) et `Notification` (`notification_type` : `permission_prompt`, `idle_prompt`, `agent_needs_input`…, `message`). Elle lit le JSON sur stdin, écrit de façon atomique un fichier d'attente par session dans `~/.cache/semaphore/pending/` (dossier privé 0700, identifiant de session validé), ne renvoie **aucune décision** (sortie vide, code 0), ne bloque jamais (lecture de stdin bornée à 1 s et 8 Mo, aucune exception ne sort) et passe par le chemin rapide de `Program.cs` comme `sem statusline` ; elle ne dépend que de stdin et de fichiers. Hook `Stop` (une fois par tour, jamais par outil) : efface l'attente en fin de tour. La ligne du tableau affiche `` permission : Bash `git push…` ``. **Demande périmée** : la demande n'est retenue que si la session n'est pas « en cours » (permission acceptée dans la session + outil long : le fichier du hook reste mais la session travaille) ; `AnswerPermission` relit l'état de la session (`IPendingProbe.CurrentState`) et refuse si elle n'est pas « attend » (« la session ne présente plus cette demande »), sans envoyer ni Entrée (qui validerait le brouillon) ni Échap (qui interromprait le tour). Pas de vérification de la boîte par capture du panneau tmux (dépendrait du texte de l'interface). **Oui / Non seulement pour un outil connu au détail complet** (`PendingRequest.CanAnswerHere` : Bash, PowerShell, Edit, Write, MultiEdit, Read, NotebookEdit, WebFetch, WebSearch, Glob, Grep ; détail de 1 500 caractères au plus, affiché en entier et tenant à l'écran ; nom d'outil borné à 60 caractères) ; sinon seule l'ouverture de la session est proposée. Réponses : **Oui = Entrée** (valide l'option sélectionnée de la boîte, « Oui » par défaut), **Non = Échap** (annule), après relecture de la demande ; « Annuler » est sélectionné d'emblée dans le choix de `r`. L'attente est effacée quand la transcription avance (nouvelle entrée, résultats d'outils compris, ou fichier d'un sous-agent écrit, plus d'une seconde après la demande) ou à l'envoi d'une réponse ; la notification `permission_prompt` qui suit une `PermissionRequest` ne la remplace pas et ne notifie pas une seconde fois (dans l'autre ordre, la demande détaillée remplace l'entrée générique, toujours une seule notification : fichier-témoin créé en exclusivité). Fichiers de plus de 2 jours purgés.
- **Notifications système** depuis `sem hook` (permission, attente de l'utilisateur) : macOS `osascript` (texte passé en arguments), Windows notification toast par Windows PowerShell (script encodé, texte en variables d'environnement, aucun module tiers ; non testé hors Windows), Linux `notify-send` s'il existe. Processus lancé et abandonné, entrées et sorties redirigées (il n'hérite pas des tuyaux de Claude Code), jamais d'échec. **`sem notifications [on|off]`** (préférence `notifications` de `prefs.json`).
- **Artefacts claude.ai** : les liens `https://claude.ai/…artifact(s)/<id>` des textes et résultats d'outils sont relevés pendant la lecture incrémentale de la transcription (dédoublonnés, titre pris au lien Markdown `[titre](url)` s'il existe). Indicateur `◆2` après le nom de la session, artefacts listés dans le détail, touche **`o`** : liste de la session puis ouverture dans le navigateur (macOS `open`, Windows `explorer.exe`, Linux `xdg-open` ; seuls les liens `https://claude.ai/…` à caractères simples sont ouverts, l'URL est passée en argument). La touche `a` reste celle des sous-agents ; le clic sur l'indicateur n'est pas pris en charge.
- **Configuration de Claude Code au lancement** : au lancement du tableau de bord, si la ligne d'état `sem statusline` ou les hooks `sem hook` manquent dans `settings.json`, sem demande « Configurer Claude Code pour sem (ligne d'état, hooks permission/notification) ? `o` oui · `p` plus tard · `j` ne plus demander » (`j` : préférence `askSetup`) ; `o` ne compte que seul (touches tapées d'avance ou collées vidées), Entrée, Échap et fin de fichier ne modifient jamais rien. Commande **`sem setup [--yes] [--dry-run] [--remove] [--sem-path]`** : différences affichées puis confirmation (`--yes` pour la passer, `--dry-run` pour ne rien écrire), `--remove` ne retire que nos commandes **nues** (`"<chemin>/sem" hook …`, `"<chemin>/sem" statusline`) ; une commande composée qui appelle sem est laissée et signalée. Les trois hooks sont `PermissionRequest`, `Notification` et `Stop`. Règles (`ClaudeSettingsFile`) : sauvegarde `settings.json.sem-<horodatage>.bak` avant écriture ; fusion JSON qui conserve toutes les autres clés et les hooks des autres ; ajout idempotent (entrées reconnues à leur commande `sem hook …` / `sem statusline`, une entrée dont le programme n'existe plus est mise à jour, une commande qui marche n'est jamais réécrite) ; écriture atomique (droits conservés, lien symbolique suivi) ; JSON invalide ou structure inattendue : rien n'est touché et l'erreur est dite ; `statusLine` étrangère jamais remplacée, avec la marche à suivre pour appeler `sem statusline` depuis le script existant. Chemin de sem écrit comme celui de `StatusLine.InstallBlock` (règles Windows partagées dans `SemCommandLine`). Les sessions déjà ouvertes ne prennent les hooks et la ligne d'état qu'au redémarrage : sem le dit.

### Sécurité et robustesse
- Fichiers d'attente et fichiers de `settings.json` créés en 0600 dès leur création (fichier temporaire, puis remplacement atomique). Chemin de sem écrit sous Unix avec `\`, `"`, `$` et `` ` `` protégés (relu correctement par `sem setup`) ; un chemin en `~`, `$VAR` ou `%VAR%` n'est jamais jugé périmé.
- Notification Linux : `&`, `<`, `>` échappés (`notify-send` interprète le balisage Pango). Ouverture d'un lien : sorties de `xdg-open`/`open` redirigées **et vidées en continu** (elles n'écrivent pas sur le tableau de bord et ne bloquent pas le navigateur).

### Modifié
- La garde « session en attente » (`WaitingGuard`, `SessionActions.Send/Compact/Clear/Close`) suit `SessionView.IsWaitingForAnswer` : état « attend une réponse » **ou** question à choix **ou** permission en attente, même si l'état affiché a du retard. Son message nomme l'attente (question à choix, autorisation) et indique la touche `r`.
- Aide du tableau de bord : `o` artefacts, `r` répondre. Panneau « Demande en attente » et ligne d'état sous le tableau suivent (`r répondre · s envoyer`).
- `ISessionBackend` gagne `SendKey` (et `ITmux.SendKey`). `SessionCatalog` accepte un `PendingStore` et implémente `IPendingProbe` ; `SessionView` porte `Choice`, `Request`, `Artifacts`, `LastReply`. `TranscriptState` suit `LastEntryAt` (résultats d'outils compris, `LastAt` inchangé), `PendingChoice` et `Artifacts`. `sem statusline --install` mentionne `sem setup`.

## [0.11.0] - 2026-11-28

### Ajouté
- **Panneau d'attache : onglet « tableau de bord » et onglets cliquables** (backend natif). Ligne 1 : ` 0 ⌂ tableau ` en tête, toujours visible même quand les onglets sont tronqués (cohérent avec `Ctrl+b 0`). Un clic gauche sur un onglet de session y bascule (comme `Ctrl+b N`), un clic sur l'onglet du tableau de bord y revient (comme `Ctrl+b 0`), un clic sur la session courante ne fait rien. Les zones cliquables (colonnes en cellules) sont produites par le rendu du panneau (`AttachPanelFrame`, `PanelZone`).
- **sem pilote la souris du terminal tant que le panneau est affiché** : suivi SGR (`?1000h` `?1006h`) demandé au terminal, événements isolés de l'entrée (`MouseInputRouter`, séquences coupées entre deux lectures reconstituées). Sur le panneau, les événements sont à sem (relâchement, molette et autres boutons sans effet) ; ailleurs ils vont à la session seulement si elle a elle-même demandé un mode souris (`?9`, `?1000`, `?1002`, `?1003`), dans l'encodage demandé (SGR `?1006`, sinon X10 ou UTF-8 `?1005` si les coordonnées le permettent ; urxvt `?1015` ignoré), mouvements seulement s'ils sont demandés, sinon ils sont ignorés (molette comprise). Le filtre de sortie intercepte les demandes de mode souris de la session (au lieu de les relayer) et en suit l'état ; si elle demande les glissés ou les mouvements, sem les demande au terminal pour elle. Panneau masqué (`Ctrl+b s`) ou terminal trop petit : relais direct des modes souris de la session, comme avant ; masquer le panneau rend au terminal exactement les modes que la session avait demandés. Tous les modes souris sont coupés à la fin de chaque attache (`n`/`p`/`1`-`9`/clic, sortie, `Ctrl+b d`) et sur les sorties anormales (SIGTERM, exception non gérée).
- **Maj + glisser** sélectionne du texte pendant qu'une session est ouverte (Windows Terminal, iTerm2), puisque la souris est à sem. Conséquence à connaître : la molette n'est pas transmise à une session qui n'a pas demandé la souris.
- **`Ctrl+b m`** désactive ou réactive la capture de la souris par le panneau (préférence `attachMouse` de `prefs.json`, activée par défaut). Désactivée : onglets non cliquables, aucun mode souris demandé au terminal, modes de la session relayés directement (comportement d'avant la 0.11.0) ; les événements souris encore en route juste après le réglage sont jetés (pas d'événement brut vers la session).
- `PrefixParser` reconnaît aussi le préfixe et les commandes en win32-input-mode de Windows Terminal (`CSI Vk;Sc;Uc;Kd;Cs;Rc _` : appui de `Ctrl+b`, touches modificatrices seules et relâchements intercalés ignorés, `Ctrl+b Ctrl+b` renvoie la séquence d'origine, relâchement de la touche de commande avalé) ; le reste est relayé tel quel.

### Modifié
- **Ligne 2 du panneau sans le nom de la session** (déjà mis en évidence dans les onglets) : action attendue, modèle, contexte, agents, forfait, rappel. Le rappel est explicite : « Ctrl+b puis : 0 tableau · n/p · d quitter · u usage · s masquer » (le préfixe se tape d'abord), puis version moyenne, puis « Ctrl+b d : quitter » quand la largeur manque ; `m souris` s'ajoute au rappel long.
- **Tableau de bord en densité aérée : une ligne par session**, sans interligne ; le reste de la mise en page aérée (sections, bordures, surlignage) est inchangé. La carte des clics et le calcul de hauteur (`RoomyLines`, choix automatique de la densité) suivent : plus de sessions tiennent par page.
- Le panneau lit la souris (zones cliquables, modes de la session) sans prendre le verrou d'écriture : une sortie bloquée ne bloque plus la saisie, `Ctrl+b d` compris. Les octets qu'un filtre retenait au moment où le panneau apparaît sont écrits au lieu d'être jetés ; le filtre ne retient plus rien (modes, marges) tant qu'il n'a rien à retirer ou à réécrire. Le relâchement de la touche de commande win32 (`Ctrl+b n`) qui arrive après le changement de session n'est pas relayé à la nouvelle session. `TableStyle.RowSeparators` (code mort) est supprimé.
- `IAttachPanel.Render` devient `RenderFrame` (lignes + zones cliquables) ; le filtre de sortie est toujours actif pendant une attache (sans panneau, rien n'est réécrit hormis le suivi des modes souris).

## [0.10.2] - 2026-11-27

### Corrigé
- **Les clics et la molette ne fonctionnaient pas au tableau de bord sous Windows** : sem demandait le suivi de la souris (`?1000h` `?1006h`) mais l'entrée de la console Windows n'était pas en mode « VT input » hors attache ; les clics arrivaient en événements console que `Console.ReadKey` ignore. Pendant l'affichage du tableau de bord, l'entrée console passe en VT input (`ENABLE_VIRTUAL_TERMINAL_INPUT`) avec `ENABLE_EXTENDED_FLAGS` et sans sélection rapide (`QUICK_EDIT`, qui capturerait les clics) ; `ENABLE_PROCESSED_INPUT` est gardé (Ctrl+C reste une interruption). Le mode d'origine est restitué exactement en quittant la boucle, avant toute invite ou action, et sur les sorties anormales (Ctrl+C, SIGTERM, exception non gérée). Aucun changement sous macOS, Linux et tmux.
- En VT input, les touches arrivent en séquences : l'assemblage de l'entrée du tableau de bord les traduit en touches (flèches, Home/End sous leurs variantes `H`/`F`, `1~`/`4~`, `7~`/`8~`, PageUp/PageDown, Inser/Suppr, F1 à F12, Maj+Tab, modificateurs Maj/Alt/Ctrl) ; Entrée, Tab et Retour arrière sont reconnus même sans nom de touche, Échap seul reste Échap. Une séquence en `~` ne colle plus la touche suivante.
- À la sortie du tableau de bord (Windows), l'ordre est : souris coupée, entrée vidée pendant 50 ms (le relâchement du clic qui ouvre une session ne part plus en texte dans l'invite ou la session), puis mode d'entrée de la console restitué. La portée du mode est enregistrée avant le changement (Ctrl+C juste après le restitue) ; si le changement de mode échoue, la souris n'est pas activée et rien n'est restitué.
- Entrée : `ESC [ [ A`-`E` (touches de fonction de la console Linux) ne devient plus la touche « A » ; une réponse de position du curseur (`ESC[12;5R`) n'est plus prise pour F3 (les finales lettres n'ont de sens qu'avec le paramètre 1) ; une séquence arrivée en plusieurs morceaux est assemblée après une courte attente ; Alt+lettre est ignoré proprement.

## [0.10.1] - 2026-11-27

### Ajouté
- **Quitter vraiment** (backend natif) : en quittant par `q`, `Q` ou `Ctrl+b d`, si l'hôte a des sessions, sem demande « Quitter sem : ⏎/g garder les N sessions en arrière-plan (dont celles au travail) · t tout arrêter · Échap annuler » (défaut : garder). Garder : message « sem quitté — N sessions continuent en arrière-plan (sem host stop pour tout arrêter) ». Tout arrêter : arrêt propre de l'hôte et de ses sessions, en attendant la fin réelle du processus de l'hôte (15 s au plus) ; les conversations restent reprenables (`sem go`, `claude --resume`). Échap : retour au tableau de bord, ou à la session pour `Ctrl+b d` (la question est posée avant de quitter l'écran alternatif). Sans session, rien n'est demandé ; sous tmux, rien n'est demandé non plus.
- **`sem host stop`** (alias visible `sem stop`) : arrête l'hôte natif et ses sessions, avec confirmation s'il en reste (`--yes` pour la passer ; sans terminal, `--yes` est exigé) ; « Aucun hôte en cours. » sinon. À faire avant `dotnet tool update` : sous Windows, le processus de l'hôte garde ouverts les fichiers de l'outil (`.dotnet\tools\.store\semaphore.tool\<version>`) et la mise à jour échoue avec « Access to the path … is denied ». Voir le README.
- Le tableau de bord signale un hôte encore actif lancé par une autre version de sem (« hôte 0.8.0 encore actif (sem 0.10.1) : sem host stop pour passer à la nouvelle version »).

### Corrigé
- **Après avoir quitté sem sous Windows Terminal, le shell recevait les touches en win32-input-mode** (`ESC[72;0;0;1;0;1_` pour une flèche), jusqu'à l'ouverture d'un nouvel onglet : le conhost d'une session hébergée active `ESC[?9001h`, la sortie est relayée telle quelle au terminal du client et sem ne le coupait jamais. `ESC[?9001l` est maintenant écrit à la fin de chaque attache (`ResetModes`), à la sortie définitive (écran du shell rétabli) et sur les sorties anormales (SIGTERM, Ctrl+C, exception non gérée, fermeture).
- La question de sortie ne peut plus tout arrêter par accident : touches tapées d'avance ou collées vidées avant la question, `t` accepté seulement seul (ni Alt, ni Ctrl, aucune touche en attente derrière) sinon ignoré et question reposée, fin de fichier = garder.
- `sem host stop` peut arrêter un hôte d'un autre protocole (ping et arrêt acceptés quel que soit le protocole, nombre de sessions « inconnu » signalé) ; un hôte qui ne répond pas comme prévu est quand même proposé à l'arrêt en quittant. Le délai de 15 s couvre aussi les échanges avec l'hôte ; connexion coupée pendant l'arrêt = on attend sa fin ; pid réutilisé ou accès refusé gérés ; « hôte déjà arrêté » est distinct de « hôte arrêté ».
- `sem go` / `sem new` : écran du shell rétabli si la question ou le retour à la session échoue, ou sur Ctrl+C / SIGTERM ; l'indication des sessions « au travail » ne retarde plus la question.

### Modifié
- `NativeSessionBackend` implémente `IHostLifecycle` (`Status` : version, pid, sessions en vie ; `Stop` : arrêt et attente de la fin du processus, délai borné). `AttachClient` peut laisser l'écran alternatif à l'appelant à `Ctrl+b d` (`leaveAlternateScreenOnQuit`) : le backend natif le fait pour poser la question avant de rendre son écran au shell.

## [0.10.0] - 2026-11-27

### Ajouté
- **Mode usage du panneau d'attache** (`Ctrl+b u`, backend natif) : les blocs du tableau de bord (`StatsPanel` : Forfait 5 h / 7 j avec heure de réinitialisation, Modèles, Agents sur 7 jours) s'affichent au-dessus des deux lignes habituelles, côte à côte comme sous le tableau (moins de colonnes si la largeur manque : les Agents d'abord, puis les Modèles). Hauteur fixe de 8 lignes (séparateur discret, 5 lignes de blocs, onglets, session courante) : le pseudo-terminal de la session perd ces lignes en un seul redimensionnement par bascule. Mode mémorisé dans `prefs.json` (`attachPanelUsage`), comme `Ctrl+b s` pour l'affichage du panneau (qui masque ou réaffiche aussi le mode usage). Terminal de moins de 30 lignes : mode usage refusé, panneau normal gardé avec l'indication « u : fenêtre trop basse » dans la ligne de la session.
- L'usage global (`UsageIndex`, lecture des transcriptions) n'est calculé que dans ce mode, sur le fil de fond de l'attache, au plus une fois par minute, avec l'index incrémental du tableau de bord (désormais protégé par un verrou) ; le forfait est relu à chaque collecte. Rien de lourd sur le fil de sortie.

- En mode usage, trois modèles et trois agents au plus puis une ligne « autres » (les parts totalisent 100 % dans les 5 lignes de blocs). Le dernier usage et le dernier forfait connus sont gardés d'une collecte, d'une bascule ou d'une session à l'autre (`Ctrl+b n`/`p`/`1`-`9`) : plus de « aucune donnée » pendant 2 s. Le calcul de l'usage (plusieurs secondes) ne bloque jamais le dessin du panneau ni la sortie de la session ; un échec compte comme une tentative (pas de recalcul toutes les 2 s) et garde le rapport précédent.
- `Ctrl+b u` sur un panneau masqué l'affiche en mode usage ; sur un terminal trop bas pour le mode usage, la taille du pseudo-terminal ne change pas (aucun redimensionnement, donc aucun redessin de la session).

### Modifié
- La hauteur du panneau est variable : marge de défilement, taille du pseudo-terminal, redimensionnement du terminal et effacement des lignes que le panneau libère suivent la hauteur courante.
- `PrefixParser` : `Ctrl+b u` (y compris sous les protocoles clavier kitty et `modifyOtherKeys`) ; `Ctrl+b Ctrl+b` est inchangé.

## [0.9.1] - 2026-11-27

### Modifié
- **Tableau de bord : rendu différentiel** (lenteurs sous Windows Terminal). Spectre Live réécrivait tout l'écran à chaque touche ; l'image est maintenant rendue hors écran, comparée à la précédente, et seules les lignes modifiées sont écrites (positionnement, ligne, effacement de fin de ligne) en un seul appel d'écriture ; rien n'est écrit si l'image est identique. Toutes les entrées disponibles sont traitées avant un seul rendu (rafale de flèches). Chaque ligne est effacée avant d'être écrite, le retour à la ligne automatique est coupé pendant l'affichage (rétabli avant toute invite, à la sortie, sur SIGTERM et sur exception), le curseur est placé sous l'image à la sortie (les invites sans effacement ne s'impriment plus sur le tableau) et une image de rattrapage (toutes les lignes, sans effacer l'écran) est faite au plus toutes les 10 s. Image complète après un effacement, un changement de taille ou le retour d'une action. Ordre de grandeur (120x40, 12 sessions) : image complète ≈ 5 Ko, changement de ligne sélectionnée ≈ 0,4 Ko.
- **Attache : un seul redimensionnement du pseudo-terminal** (Claude Code redessine tout à chaque redimensionnement). L'hôte indique la taille actuelle de chaque pseudo-terminal ; s'il n'a pas la taille voulue (y compris l'ajustement « lignes − 2 » du panneau), l'attache à la bonne taille suffit ; le coup de colonnes − 1 n'est conservé que si la taille est déjà la bonne (ou inconnue). La liste n'est crue que si elle est cohérente avec les tailles que ce client a lui-même demandées ; sinon, ou si la session reste muette 300 ms après une attache sans coup de colonnes − 1, ce coup est donné. L'hôte n'est plus interrogé qu'une fois à l'attache (taille, titre, panneau).
- **Panneau d'attache : `claude agents` au plus toutes les 15 s** (l'appel est coûteux sous Windows) ; l'état vient des fichiers de session et des transcriptions le reste du temps (l'état « attend une réponse » des autres sessions peut donc être en retard de 15 s). Le tableau de bord garde son délai de 5 s.

## [0.9.0] - 2026-11-27

### Ajouté
- **Panneau d'information pendant l'attache** (backend natif, Windows par défaut) : deux lignes en bas du terminal, comme la barre d'état de tmux. Ligne 1 : onglets numérotés des sessions du groupe (même ordre que `Ctrl+b n`/`p`), la courante en évidence (fg 235 / bg 180), pastille d'état (en cours, attend une réponse, inactive, terminée), troncature en gardant la courante visible. Ligne 2 : action attendue (`Needs`), nom, modèle, contexte (barre, pourcentage, tokens/max), agents actifs/total, forfait 5 h et 7 j, rappel des raccourcis ; ces éléments disparaissent par priorité quand la largeur manque.
- Raccourcis `Ctrl+b 1` à `Ctrl+b 9` (aller à la session N) et `Ctrl+b s` (masquer / afficher le panneau, préférence `attachPanel` de `prefs.json`).
- Le pseudo-terminal de la session reçoit `lignes − 2` ; sur le terminal du client, marge de défilement `CSI 1;n r` et panneau dessiné sur les deux dernières lignes. Filtre de sortie à état (`PanelOutputFilter`) : DECSTBM réécrit pour ne pas recouvrir le panneau, redessin après un effacement d'écran, `ESC c` ou un changement d'écran alternatif, jamais d'injection au milieu d'une séquence (coupée entre deux trames ou non), d'un caractère UTF-8, d'une mise à jour synchronisée (`?2026`) ni tant que le programme a un curseur sauvegardé non restauré. Les informations sont collectées toutes les 2 s sur un fil de fond ; une erreur de collecte laisse l'ancienne valeur. À la sortie, marge pleine et panneau effacé.
- Panneau absent sous 12 lignes ou 40 colonnes (comportement précédent).
- Robustesse du panneau : délais de garde (mise à jour synchronisée 1 s, curseur sauvegardé, séquence ou chaîne inachevées 3 s), `CAN`/`SUB`, marge rétablie après un changement d'écran alternatif (marges propres à chaque tampon), remise à zéro des attributs et du jeu de caractères avant chaque effacement de ligne, panneau non redessiné si son contenu ne change pas, collecte limitée aux sessions des onglets, lectures du catalogue sérialisées, marge remise aussi à la réception de SIGTERM ou d'une exception non gérée. Sans panneau affiché, la sortie n'est plus filtrée.

### Modifié
- `PrefixParser` : `Ctrl+b` suivi de `1`-`9` ou `s` (y compris sous les protocoles clavier kitty et `modifyOtherKeys`).
- Les préférences (`prefs.json`) conservent aussi l'état du panneau.

## [0.8.0] - 2026-11-26

### Ajouté
- **Windows natif** (lots W1 à W4 du plan `docs/plan-windows.md`) : sem fonctionne sous Windows 10/11 sans tmux ni WSL, avec Windows Terminal (Git Bash, PowerShell, zsh MSYS). Voir la section Windows du README.
- Hôte de sessions (`sem host`, commande cachée) : un démon par utilisateur, démarré à la demande, qui possède un pseudo-terminal par session (ConPTY sous Windows, pty Unix par `posix_spawn` ailleurs) et s'arrête seul 30 s sans session ni client. Communication par socket de domaine Unix (droits 0600), trames préfixées par leur longueur, messages JSON versionnés ; journal dans `~/.cache/semaphore/host.log`.
- Backend natif (`NativeSessionBackend`) : liste, création, écriture, redimensionnement, renommage, déplacement, relance (une session terminée reste listée), fermeture, attache. Fermer une session tue aussi ses petits-enfants (job object sous Windows, groupe de processus sous Unix).
- Choix du backend : variable `SEM_BACKEND` (`tmux` ou `native`), sinon préférence enregistrée par la nouvelle commande `sem backend [tmux|native|auto]`, sinon Windows : natif, ailleurs : tmux. Le backend natif est aussi utilisable sous macOS et Linux.
- Attache dans le terminal courant (mode brut, relais entrée/sortie, redimensionnement, redessin forcé à l'attache) avec le préfixe `Ctrl+b` : `0` tableau de bord, `n`/`p` session suivante/précédente, `d` quitter en laissant tout tourner, `Ctrl+b Ctrl+b` envoie un vrai `Ctrl+b`. Les modes laissés par un programme (souris, collage entre crochets, écran alternatif, curseur) sont réinitialisés au retour. Une session terminée ou reprise par un autre terminal ramène au tableau de bord avec un message.
- sem reste en écran alternatif tant qu'il tourne : à la sortie, l'écran du shell réapparaît, comme avec tmux.
- Préfixe `Ctrl+b` reconnu aussi quand le programme hébergé active le protocole clavier kitty (`CSI u`) ou `modifyOtherKeys` ; ces modes, et le suivi du focus, sont réinitialisés au retour.
- Robustesse de l'hôte : socket dans un dossier privé vérifié (propriétaire, droits 0700, pas de lien symbolique ; repli `$XDG_RUNTIME_DIR` ou `/tmp/sem-<uid>`), file de sortie bornée par client (un terminal figé n'arrête plus la session), écritures avec échéance, relance et fermeture sérialisées, requêtes limitées à 1 Mo, préférences écrites de façon atomique.
- Socle Windows (lot W1 du plan `docs/plan-windows.md`) : `ls`, `show`, `usage`, `agents` et `statusline` fonctionnent sans tmux.
- Abstraction `ISessionBackend` (lister, créer, écrire une ligne, renommer, fermer, aller à, détacher) : l'implémentation tmux est conservée (`TmuxSessionBackend`), `UnavailableSessionBackend` est choisi sous Windows.
- Table des processus Windows (`WindowsProcessTable`, toolhelp32) : pid, pid parent, exécutable et date de démarrage, lue à la demande.
- Chemins Windows : `~\` dans `SEM_PROJECTS` et pour un projet, séparateurs `\` et `/` pour les worktrees et les dossiers approuvés, recherche de `claude` par `PATHEXT` (`claude.exe`, `claude.cmd`) et dans `~\.local\bin`.
- CI : job `qualite-windows` (runner Windows partagé GitLab) qui compile sans avertissement et exécute les tests.

### Modifié
- `sem statusline --install` : sous Windows, le chemin de `sem.exe` est écrit avec des barres obliques et sans guillemets quand il n'a pas d'espace (valable sous Git Bash comme sous PowerShell) ; entre guillemets s'il en contient.
- Les préférences (`prefs.json`) conservent la densité et le backend quand l'un des deux change.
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
