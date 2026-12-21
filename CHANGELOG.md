# Journal des modifications

## À venir

- **Corral ne règle plus les ventilateurs.** Le pilotage de la carte graphique ajouté en 3.9.0 est retiré, avec sa stratégie de groupe `DisableFanControl` (la valeur de registre est ignorée). La carte gère seule ses ventilateurs. La page Refroidissement garde les profils d'alimentation, et les courbes de température et de vitesse en lecture seule.
- **Sécurité : dossier du service.** Si un compte standard a créé `C:\ProgramData\Corral` avant l'installation, le service l'écarte et en crée un protégé. Sans dossier protégé, il refuse les mises à jour.
- **Une mise à jour qui échoue ne bloque plus l'interface.** Elle est relancée, le code de l'installeur est noté dans le journal, et un téléchargement figé est abandonné après 15 minutes.
- **CPU max et RAM max ne visent que le programme de la règle.** Un jeu lancé par un lanceur limité n'est plus bridé. Pour un programme à plusieurs processus, chacun a son propre plafond.
- **Le plan d'alimentation d'origine n'est plus oublié** si Windows refuse de le rétablir : Corral réessaie chaque minute, puis au démarrage suivant.
- **Restauration plus sûre.** Un accès refusé sur un réglage n'empêche plus de restaurer les autres, et l'alerte « abaisser la priorité » retient la vraie priorité d'origine.
- **Modifier une règle n'écrase plus celle d'un autre profil** si le profil change pendant l'édition.
- **Le verrou des réglages vaut aussi pour la pause, le Mode Jeu et le refroidissement**, en ligne de commande comme dans l'interface. L'interface n'annonce plus une pause, une règle ou un profil que le service refuse.
- **Deux sessions Windows ouvertes ne s'écrasent plus.** Chaque interface reprend aussitôt les réglages changés dans l'autre.
- **Votre choix de carte graphique est rendu.** Quand une règle disparaît, Corral remet la préférence que vous aviez dans Windows au lieu de l'effacer.
- **Désinstallation : votre plan d'alimentation est rétabli** si un profil de refroidissement est actif, et les plans Corral sont supprimés.
- **Sécurité : compte standard malveillant.** Il ne peut plus noyer le journal, ni empêcher le service de démarrer en occupant son canal de communication.
- **`Export-CorralRule` accepte un chemin complet** comme `C:\temp\regles.json`.
- **Fenêtre réduite : l'affichage n'est plus rafraîchi** pour rien.

## 3.9.0

- **Vous réglez la vitesse des ventilateurs de la carte graphique.** Avec une carte NVIDIA, la page Refroidissement propose cinq choix : Automatique, Silencieux, Équilibré, Performance et Plein régime. Hors Automatique, la vitesse suit la température, jamais sous 20 % ni sous le minimum de la carte, et passe à 100 % dès 83 °C. Le réglage demande le service Corral (installation MSI) et un compte administrateur.
- **Corral rend la main à la carte dès qu'il le faut.** Il la rend quand le service s'arrête, pendant la veille, quand MSI Afterburner est ouvert, ou quand la vitesse relue ne suit pas la consigne. Après un plantage, Windows relance le service en 5 secondes, et Corral rend alors la main à la carte. Le choix revient à Automatique après un redémarrage du service ou du PC.
- **Température et vitesse des ventilateurs en courbes.** La page Refroidissement trace les 5 dernières minutes de la carte graphique, tant que la fenêtre est ouverte.
- **Nouvelle stratégie de groupe : interdire le pilotage des ventilateurs** (`DisableFanControl`). Elle est prise en compte sans redémarrer le service, et Corral rend alors la main à la carte.
- **Le verrou des réglages couvre le Mode Jeu.** Le menu, le raccourci et les boutons sont refusés sous verrou, comme le choix du Refroidissement dans la zone de notification. Sous verrou, les libellés ne sont plus grisés : seules les commandes le sont, avec un cadenas. Sur la page Règles, sélectionner une règle ne réactive plus les boutons verrouillés.

## 3.8.0

- **Une interface refaite.** La barre latérale range Corral en sept sections, avec Réglages épinglé en bas. Mettre en pause et Mode Jeu sont dans l'en-tête de chaque page, et chaque page a un court sous-titre. Boutons plus grands (44 px), contrastes et marges revus, et les textes ne sont plus coupés en 1280 × 800.
- **Refroidissement a sa page.** Les profils Silencieux, Équilibré et Performance se choisissent dans la fenêtre, et « Aucun » rétablit votre plan. Les courbes des ventilateurs s'affichent en lecture seule. Avec une carte NVIDIA, la page affiche aussi sa température et la vitesse de ses ventilateurs. Corral ne pilote aucun ventilateur dans cette version.
- **Processus : Disque et GPU masqués par défaut.** Pour réafficher ces colonnes, passez par le menu « Colonnes ». Le panneau de droite et la page Démarrage sont allégés.
- **Règles : le sélecteur de profil en haut de page.** Il passe en tête, avec un panneau de détail plus court.
- **Performances et Mode Jeu plus clairs.** Performances s'ouvre sur trois cartes de résumé, avec « Tout » en bouton secondaire. Mode Jeu tient en quatre blocs, et le Journal a ses filtres au-dessus de la liste.
- **Réglages en six rubriques** : Apparence, Démarrage, Mises à jour, Aide, Raccourcis et Données. Un interrupteur « Avancé » montre les réglages rares : menu Démarrer, message d'accueil, déclenchement et restauration de ProBalance. Aucun réglage n'est supprimé et leurs valeurs par défaut ne changent pas.
- **Plus de gel à l'ouverture des réglages d'alimentation.** Le plan d'alimentation se lit en arrière-plan.
- **Le verrou des réglages couvre le Refroidissement.** Dans la fenêtre, le Refroidissement suit la stratégie de verrouillage des réglages.
- **Sécurité : mise à jour réservée aux administrateurs.** Elle le reste même quand les comptes standard sont autorisés. Les valeurs de session hors limites sont bornées.
- **Le fichier de configuration n'est plus écrasé par erreur.** S'il ne se lit pas au démarrage (verrouillé ou abîmé), Corral réessaie, puis reprend la dernière sauvegarde lisible (`.bak`), et sinon démarre avec les réglages par défaut sans rien écrire. Une copie du fichier illisible est gardée et un avertissement s'affiche.

## 3.7.0

- **Refroidissement : profils Silencieux, Équilibré et Performance.** Menu de la zone de notification, à côté du Mode Jeu. Chaque profil est un plan d'alimentation Corral dédié ; le plan de l'utilisateur n'est jamais modifié, et « Aucun » le rétablit.

## 3.6.1

- **Graphique : la grande courbe ne clignote plus.** Une image fantôme apparaissait chaque seconde : la courbe repassait brièvement par sa taille minimale avant de reprendre toute la hauteur.

## 3.6.0

- **Une vraie appli de surveillance en plein écran.** Corral s'ouvre en plein écran, sur la page Graphique, désormais la première. Les cartes se répartissent en colonnes selon la largeur au lieu de s'arrêter à 900 px, et la grande courbe occupe toute la hauteur libre.
- **Graphique : bouton « Tout ».** Les cinq mesures en grand en même temps, avec les plus gourmands ; un clic sur une courbe revient à son détail. Le choix est mémorisé.
- **Processus : programmes regroupés et panneau de détail.** Un programme à plusieurs processus (navigateur, Discord…) tient sur une ligne qui se déplie (double-clic, ou flèches droite et gauche). À droite, la sélection en continu : activité sur 5 minutes, priorité, cœurs, règle, état ProBalance, et les actions (créer une règle, détails, exclure de ProBalance).
- **Règles : colonne « En cours » et panneau de la règle.** Combien de processus chaque règle touche en ce moment ; à droite, tous ses réglages, les processus concernés, et les actions Modifier, Activer ou Désactiver, Dupliquer.
- **ProBalance : son activité d'abord.** Chiffres du jour, de 7 et 30 jours et seuil, frise des interventions sur 24 heures, programmes les plus souvent abaissés, puis les réglages.
- **Mode Jeu : la session en cours.** Le jeu, depuis combien de temps, ce que Corral a changé (plan, ProBalance réactif, programmes de fond calmés), les courbes du PC pendant la session, et les sessions récentes.
- **Optimisations** : le dernier effet de chaque automatisme (nettoyage mémoire, économie au repos).
- **Démarrage : résumé et impact.** Combien de programmes se lancent, combien pèsent lourd, la mémoire qu'ils utilisent ; les plus lourds en tête. L'impact est estimé d'après la mémoire utilisée en ce moment, Windows ne publiant pas sa propre mesure.
- **Options** : rubriques à gauche, une affichée à la fois.
- **Journal** : filtres avec leur nombre d'événements (Alimentation ajouté), recherche, et frise des événements par heure ; un clic sur une heure n'affiche qu'elle.

## 3.5.0

- **Page Graphique : toutes les mesures en détail.** À gauche, le processeur, la mémoire, la carte graphique, les disques et le réseau ont chacun leur ligne avec leur valeur et une petite courbe. Un clic (ou Tab puis Entrée) affiche à droite le détail de la mesure :
  - processeur : nom du modèle, fréquence, nombre de processus, de threads et de handles, et charge de chaque processeur logique ;
  - mémoire : utilisée, disponible, validée, en cache, compressée, défauts de page, et répartition entre programmes, cache et mémoire libre ;
  - carte graphique : nom du modèle, mémoire vidéo dédiée et partagée, et charge par type de moteur (3D, décodage vidéo…) ;
  - disques : lecture et écriture en deux courbes, activité, file d'attente, et pour chaque disque son activité et sa place libre ;
  - réseau : reçu et envoyé en deux courbes, utilisation, et le détail de chaque carte avec son débit nominal.
- **Les plus gourmands suivent la mesure affichée** : processeur, mémoire, carte graphique ou lectures et écritures (réseau compris). Windows ne donne pas le débit réseau de chaque programme sans traçage ; la page l'indique.
- Les mesures de détail (par cœur, par disque, par carte réseau) ne sont lues que lorsque la page est affichée.

## 3.4.0

- **Page Graphique : carte graphique, disques et réseau.** Trois petites courbes s'ajoutent sous le processeur et la mémoire, sur la même période (1, 5 ou 15 min) : l'usage de la carte graphique (son moteur le plus chargé, comme le Gestionnaire des tâches), le débit des disques avec le détail lecture et écriture, et le débit réseau avec le détail reçu et envoyé. La carte graphique n'est mesurée que lorsque la fenêtre de Corral est au premier plan, car la lecture de ces compteurs est coûteuse ; sa courbe est coupée le reste du temps.

## 3.3.1

- **Finitions de l'interface.** Plus de texte tronqué dans les colonnes Cœurs (« 8 (CPU Sets) ») des règles et Disque des processus. La phrase d'explication en haut de chaque page passe sous les boutons, sur toute la largeur : sur la page Règles, elle se tassait sur cinq lignes. Les libellés sans description (« Après », « Seuil ») sont alignés sur leur champ, les listes Thème et Langue ont la même largeur, et la fiche d'un processus ne s'ouvre plus avec le nom sélectionné.
- **Conditions d'une règle : « de 09:00 à 18:00 ».** La plage horaire s'écrivait « 09:00-18:00 » et pouvait se couper au tiret.
- Import de règles : l'option CPU Sets est retirée d'une règle dont le masque de cœurs est invalide.
- Documentation : captures de la fenêtre de règle, de ProBalance et du Mode Jeu refaites.

## 3.3.0

- **CPU Sets : réserver des cœurs sans enfermer le programme.** Nouvelle option « Mode souple (CPU Sets) » sous le choix des cœurs d'une règle. Windows place alors le programme de préférence sur ces cœurs, mais peut en utiliser d'autres en cas de besoin, là où l'affinité classique l'interdit. Le programme voit toujours tous les cœurs, ce que préfèrent les jeux récents. Comme le reste, les CPU Sets d'origine sont rétablis à la fermeture de Corral, en pause ou au changement de règle. Ligne de commande : `--cpu-sets` (avec `--affinity`) ; PowerShell : `Add-CorralRule -CpuSets`.
- **Le modèle Jeu utilise les CPU Sets** pour les cœurs performants (Intel hybride) ou le CCD avec V-Cache (Ryzen X3D). Les règles existantes ne changent pas.
- Développement : `tools/update-translations.py` régénère les catalogues de traduction sans SDK .NET.

## 3.2.2

- **Sécurité : mise à jour par le service plus sûre.** Le service téléchargeait l'installeur dans un fichier qui pouvait déjà exister ; son propriétaire pouvait alors le modifier entre la vérification de la signature et l'installation. Le service supprime désormais ce fichier et le recrée lui-même.

## 3.2.1

- **Le Mode Jeu affiche le nom du jeu.** Un jeu reconnu sans règle apparaissait sous le nom de son exe, parfois celui de son anti-triche (« start_protected_game » pour Elden Ring). La bulle, l'interface et `corral status` affichent désormais le dossier du jeu (« ELDEN RING »).

## 3.2.0

- **Les jeux sont reconnus sans règle.** Le Mode Jeu s'active tout seul pour les jeux des bibliothèques Steam (sur tous les disques), Epic, GOG, EA, Ubisoft, Xbox, Riot, Rockstar, Amazon et itch.io, pour les jeux qu'Epic, GOG Galaxy, Ubisoft Connect et EA ont installés ailleurs, et pour ceux que Windows a reconnus (Game Bar). Les lanceurs, rapports de plantage, installeurs et anti-triche rangés dans ces dossiers sont écartés. Un jeu reconnu déclenche le Mode Jeu quand il passe au premier plan, et le garde tant qu'il tourne et qu'il a été au premier plan dans les 10 dernières minutes. Une règle a toujours le dernier mot : un programme qui a sa propre règle n'est un jeu que si elle est marquée « C'est un jeu ». Option « Reconnaître les jeux installés » sur la page Mode Jeu.
- **ProBalance n'abaisse plus un jeu**, même quand il passe en arrière-plan : il saccadait au retour.
- **Plus de réglage perdu sans prévenir.** Si le service n'arrivait pas à enregistrer la configuration (disque plein, fichier verrouillé…), le changement s'appliquait mais disparaissait au redémarrage suivant, sans autre trace qu'une ligne dans le journal. La ligne de commande renvoie maintenant l'erreur, et les interfaces ouvertes affichent « Configuration appliquée mais non enregistrée ».
- **Les limites CPU et mémoire sont levées comme le reste.** Un programme bridé par une règle (par exemple 20 % du processeur) le restait après la suppression de la règle, la pause de Corral ou l'arrêt du service, jusqu'à sa fermeture. Les limites sont désormais retirées à chaque restauration, et une nouvelle limite s'applique sans relancer le programme.
- **Sécurité : pas de retour à une ancienne version par la mise à jour.** L'exe portable refuse désormais une mise à jour dont le fichier est plus ancien que la version installée, même signé. L'installeur MSI le refusait déjà.
- **Sécurité : un compte standard ne peut plus bloquer les connexions au service.** En ouvrant les 32 connexions possibles, il empêchait toute interface de se connecter ; il est désormais limité à 8.
- **Sécurité : le nettoyage de la mémoire est réservé aux administrateurs.** Il vide le cache et allège les programmes de toutes les sessions ; un compte standard pouvait le déclencher en boucle par la ligne de commande.
- **Configuration de parc : le service démarre même si la source ne répond pas.** Un partage réseau pas encore joignable au démarrage du PC pouvait retenir le service au-delà du délai de Windows (30 s). Au bout de 5 s, la dernière version reçue s'applique et la lecture se termine en arrière-plan. Même chose pour le fichier de règles imposées (stratégie « Règles imposées ») : au-delà de 5 s, les règles locales sont gardées.
- Interface : le cache des icônes de processus est borné (il grossissait sans limite les jours de marche).

## 3.1.4

- **Plus d'interface fantôme après une mise à jour.** Quand l'installeur (ou la fermeture de session) demandait à l'interface de se fermer, elle restait bloquée en mémoire sans icône, et il fallait la fermer à la main. Elle se ferme désormais normalement.

## 3.1.3

- **L'interface retrouve toujours le service.** Si une interface se fermait au moment précis où elle se connectait (pendant une mise à jour, par exemple), le service n'acceptait plus aucune connexion jusqu'au redémarrage du PC : l'icône disparaissait et l'interface affichait « Le service Corral ne répond pas ». La connexion perdue est désormais remplacée aussitôt.
- **Journal du service fiable.** Depuis la 3.1.0, après la vérification des droits d'un utilisateur, le service pouvait ne plus réussir à écrire dans son journal ; les erreurs passaient alors inaperçues.

## 3.1.2

- **Journal allégé avec les jeux protégés.** Les programmes protégés par un anti-triche (lanceurs, Rocket League…) refusent toute modification : Corral réessayait à chaque seconde et remplissait le journal d'avertissements « Accès refusé » (des centaines par jour). Le refus n'est désormais noté qu'une fois, et Corral laisse ce programme tranquille jusqu'à sa fermeture.

## 3.1.1

- **Plus de saccades en jeu dues à Corral.** L'usage du GPU par processus n'est plus mesuré chaque seconde en permanence, mais seulement quand la fenêtre de Corral est au premier plan : interroger ces compteurs pendant une partie provoquait des micro-freezes réguliers.
- **Plan d'alimentation stable au lancement d'un jeu.** Quand le Mode Jeu s'active, Corral ne remet plus le plan habituel entre deux changements (jusqu'à 4 bascules en une seconde) : le plan du jeu puis celui du Mode Jeu, c'est tout. Le plan habituel revient toujours à la fermeture du jeu.

## 3.1.0

- **Sécurité : réglages réservés aux administrateurs.** Le service agit avec les droits du système sur les processus de toutes les sessions ; il acceptait jusqu'ici les modifications de n'importe quel utilisateur connecté. Désormais, seuls les administrateurs du PC (y compris sans élévation UAC) peuvent modifier les règles, ProBalance, le Mode Jeu et les optimisations, changer la priorité d'un processus ou mettre Corral en pause. Les comptes standard consultent l'interface en lecture seule (bandeau « Réservé aux administrateurs de ce PC ») ; la ligne de commande leur répond par une erreur explicite.
- **Nouvelle stratégie « Autoriser les comptes standard à modifier les réglages »** (`AllowStandardUsers`) pour retrouver l'ancien comportement sur un poste dont tous les utilisateurs sont de confiance. « Verrouiller les réglages » reste prioritaire. Pensez à mettre à jour les modèles ADMX (`Corral-ADMX.zip`).

## 3.0.2

- Une interface ouverte pendant une mise à jour par le service se ferme aussitôt, puis est relancée par la nouvelle version (elle continuait sinon sur un exe remplacé, avec des erreurs sans message).
- Les erreurs sans message indiquent au moins leur type dans le journal.

## 3.0.1

- Journal plus lisible : une règle appliquée à un programme qui lance beaucoup de processus (navigateur…) n'est notée qu'une fois toutes les 10 minutes, avec le nombre d'applications entre-temps.
- Plus d'avertissement quand un programme se ferme pendant que Corral le règle.

## 3.0.0

- **Équité entre les sessions** (serveurs RDS, VDI multi-session) : quand le processeur sature, une session qui prend plus d'une fois et demie sa part voit ses programmes abaissés, jusqu'à ce qu'elle revienne dans sa part. La page ProBalance affiche la charge de chaque session ouverte. Désactivée par défaut ; réglable aussi par la configuration de parc (`"ProBalance": { "SessionFairness": true }`).
- **Site de documentation** : [captain-vii.github.io/Corral](https://captain-vii.github.io/Corral/), guide d'utilisation et d'administration en français.
- **winget** : chaque release fournit les manifestes winget (`Corral-winget.zip`), à soumettre au dépôt `microsoft/winget-pkgs` pour `winget install CaptainVII.Corral`.

## 2.3.0

- **Ligne de commande** : `Corral status`, `processes`, `rules` (add, remove, enable, disable, import, export), `pause`, `resume`, `game on|off`, `clean`, `priority`, avec sortie `--json` et codes de sortie. Le MSI ajoute Corral au PATH.
- **Configuration de parc signée** (stratégie `ConfigFile` + `ConfigPublicKey`) : fichier JSON sur un partage ou en https, signé avec la clé de l'organisation (`Corral fleet keygen|sign|check`). Ses sections remplacent la configuration locale, en lecture seule ; relu toutes les 15 minutes, avec cache hors réseau et refus des versions plus anciennes.
- **Module PowerShell** `Corral` installé avec le MSI : `Get-CorralStatus`, `Get-CorralProcess`, `Get-CorralRule`, `Add-CorralRule`, `Set-CorralPriority`…
- **Règles conditionnelles** : une règle peut ne s'appliquer que sur secteur ou sur batterie, dans une plage horaire (même de nuit, 22:00 → 06:00) et certains jours. Quand la condition cesse, Corral annule ses effets.

## 2.2.0

- **Accessibilité** : noms et rôles pour les lecteurs d'écran (Narrateur, NVDA) sur tous les réglages, la navigation entre pages, les graphiques et les classements ; prise en charge du contraste élevé de Windows.
- **Traductions** : catalogues `translations/*.json` générés depuis le code ; toute nouvelle langue s'ajoute par un fichier JSON, sans toucher au code.
- **ARM64** : `Corral-arm64.exe` et `Corral-arm64.msi` pour les PC ARM (Snapdragon…) ; chaque PC se met à jour avec les fichiers de son architecture.
- Bouton « Signaler un problème » (Options › Aide) : ouvre le formulaire GitHub avec les versions de Corral et de Windows déjà remplies.
- Analyse de sécurité CodeQL et note OpenSSF Scorecard.

## 2.1.1

- Corrige l'interface qui ne se connectait pas au service pour un utilisateur sans droits administrateur (« Le service Corral ne répond pas »).
- La configuration de l'exe portable est bien reprise par le service, même s'il a déjà redémarré.
- Réinstaller la même version du MSI remplace l'installation existante.

## 2.1.0

- **Service Windows** (installation MSI) : le moteur tourne dans le service « Corral » ; l'interface s'y connecte par un pipe nommé protégé, sans droits administrateur ni invite UAC. Elle se relance seule après une mise à jour.
- **Stratégies de groupe** : modèles ADMX/ADML (français, anglais) pour verrouiller les réglages, imposer des règles depuis un fichier, forcer ProBalance, désactiver les mises à jour, la fin de processus ou la gestion du démarrage.
- **Observateur d'événements** : avertissements, erreurs et événements importants dans le journal Application (source « Corral »).
- Mises à jour par l'installeur MSI signé pour les installations MSI.
- L'exe portable demande lui-même les droits administrateur (invite UAC) au lieu de les exiger dans son manifeste.

## 2.0.0

- **Open source** sous licence GPL-3.0, avec guide de contribution, politique de sécurité et modèles d'issues.
- **Installeur MSI** (Program Files, raccourci du menu Démarrer pour tous les utilisateurs, installation silencieuse `msiexec /i Corral.msi /qn`). La désinstallation retire aussi le démarrage automatique.
- **Mises à jour signées** : en plus de la somme SHA-256, chaque mise à jour est signée (ECDSA P-256) par le workflow de release et vérifiée avant installation.
- **Attestations de provenance** GitHub pour l'exe et le MSI.
- Tests automatiques à chaque push et pull request.

## 1.8.0 — 2026-10-06

Profils de règles, mini-fenêtre toujours visible, charge du processeur dans l'icône de notification, interface en anglais.

## 1.7.0 — 2026-10-06

Disque et GPU par processus, historique de 5 minutes dans la fiche d'un processus, gestion des programmes au démarrage.

## 1.6.0 — 2026-10-06

Optimisations : boost de la fenêtre au premier plan, plan économique au repos, nettoyage de la mémoire, carte graphique par programme.

## 1.5.0 — 2026-10-06

Suivi de la mémoire, programmes les plus gourmands, fiche détaillée d'un processus, statistiques ProBalance.

## 1.3.0 — 2026-10-05

Mode efficacité, choix de cœurs adaptés au processeur, priorités disque et mémoire, Mode Jeu.

## 1.2.0 — 2026-10-05

Infobulles et explications, modèles de règles, import/export, journal filtrable, raccourcis clavier, préréglages ProBalance.

## 1.1.0 — 2026-10-05

Nouveau design et nouveau logo.

## 1.0.0 — 2026-10-05

Première version : règles par application, ProBalance, restauration à l'arrêt, mises à jour automatiques.
