# WattValue — EEX : récupération dynamique N+1 à N+4

Version adaptée au ZIP transmis le 31/12/2026, .NET 8 / Selenium 4.40, GitHub Actions et Google Apps Script.

## 1. Règle métier

- L'année N vient de l'heure **Europe/Paris**, au démarrage du programme.
- En 2026 : 202701, 202801, 202901, 203001.
- En 2027 : 202801, 202901, 203001, 203101.
- Les dates de cotation lues dans le tableau EEX (format ISO observé sur le site)
  doivent appartenir à l'année N et ne peuvent pas être dans le futur.
- Les prix sont ceux du marché, jamais datés arbitrairement avec la date de scraping.
- Lundi à vendredi, hors 11 jours fériés nationaux de France métropolitaine.
  Ce choix correspond à la demande de jours fériés ; ce n'est pas le calendrier
  exact des séances de toutes les places EEX. Les fermetures supplémentaires
  confirmées peuvent être ajoutées à Eex:AdditionalClosedDates, avec les mêmes
  dates dans EEX_CONFIG.ADDITIONAL_CLOSED_DATES côté Apps Script.
  Si l'employeur veut inclure toutes les séances EEX même un jour férié français,
  mettre ExcludeFrenchPublicHolidays=false et EXCLUDE_FRENCH_HOLIDAYS=false,
  puis renseigner les fermetures effectives du marché. Les anciennes lignes
  déjà archivées ou présentes dans Sheets ne sont pas supprimées.
- 8 séries électriques FR Base/Peak et 4 séries gaz PEG Physical. Gaz exporté
  avec product:null pour compatibilité. Un contrat indisponible ne sera jamais
  remplacé par N+5.
- Les jours non ouvrés ne déclenchent pas de récupération ordinaire de prix.
  Un rattrapage explicite reste possible, y compris un jour non ouvré.
- Le programme conserve les prix déjà enregistrés ; les valeurs contradictoires
  sont signalées. Aucun remplissage avec 0 ou une valeur inventée. Un vrai zéro
  EEX est conservé. Un prix négatif est valide.

## 2. Source et historique : limite importante

EEX annonce sur https://www.eex.com/en/market-data une fenêtre de 45 jours pour
les prix du Market Data Hub. Le calendrier du tableau montre une semaine et
permet de sélectionner des dates accessibles. Le code quotidien conserve les
cotations publiées à chaque passage, mais ne télécharge pas magiquement
les 365 jours antérieurs. Le mode historique GitHub récupère les lignes qui
avaient vraiment été stockées dans les anciens commits. Une date absente du
site accessible et des anciennes versions nécessite une source historique
autorisée EEX. Le rapport eex_coverage.json liste les absences (pas nécessairement
des erreurs : certaines séances ou certains contrats peuvent ne pas être cotés).
Il mesure **le JSON**, pas les éventuelles données supplémentaires déjà dans Sheets.

Voir le calendrier EEX : https://www.eex.com/en/trading-resources/trading-information/calendar
Jours fériés 2027 France : https://www.service-public.gouv.fr/particuliers/actualites/A19019

**Droits d'utilisation** : le message EEX « Use of Market Data » impose une
autorisation pour la republication systématique de volumes substantiels.
Avant d'alimenter un dépôt public et les graphiques WordPress, faire confirmer
par WattValue les droits/licences pour ce mode de publication et de récupération.
Ne pas transmettre le token GitHub dans un fichier versionné.

## 3. Fichiers à remplacer / ajouter

Conserver le projet, le logo, le fichier solution et le record EexPriceRow.cs.

- WebScrapingHub/Program.cs : archive cumulative, lecture GitHub avant écriture,
  SHA de protection, code de sortie non nul en cas d'échec.
- WebScrapingHub/Services/EexScraper.cs : échéances exactes, tableaux et mode
  calendrier récent.
- WebScrapingHub/Services/EexCalendar.cs : calendrier annuel et jours ouvrés.
- WebScrapingHub/Services/PriceArchive.cs : fusion, dédoublonnage, rapport.
- WebScrapingHub/Services/GitHubArchive.cs : lecture/écriture et anciens commits.
- WebScrapingHub/Services/SelfTests.cs : vérifications sans navigateur.
- WebScrapingHub/appsettings.json : configuration annuelle, token vide.
- WebScrapingHub/WebScrapingHub.csproj : configuration copiée en publication.
- .github/workflows/main.yml : tests, déclencheurs, récupération manuelle et
  exclusion d'exécutions concurrentes. Plage habituelle conservée ; deux
  tentatives de fin de journée du 26 au 31 décembre pour clôturer l'année.
- .gitignore : inclut la configuration sans secret, exclut output/.
- GoogleAppsScript/Code.gs : code complet à copier dans Extensions > Apps Script.
- tests/test-appscript.cjs : test avec classeur simulé, sans Google ni GitHub.

**Ne supprimer ni l'ancien dépôt de données ni les onglets Google Sheets.**
Faire une copie du classeur et sauvegarder le dépôt de code avant déploiement.
L'archive conserve les dates historiques qui existent déjà, même si les règles
métier nouvelles ne les admettraient pas à l'import.

## 4. Test local Visual Studio

Ouvrir WebScrapingHub.sln. Restaurer les packages NuGet. Dans un terminal à la
racine du projet, exécuter :

    dotnet build --configuration Release
    dotnet run --project WebScrapingHub/WebScrapingHub.csproj --configuration Release -- --self-test
    dotnet run --project WebScrapingHub/WebScrapingHub.csproj --configuration Release -- --local-only

La dernière commande scrape sans publier sur GitHub ; le fichier output/eex_prices.json
est local (il est fusionné s'il existe déjà). Pour voir Chrome en local,
Eex:Headless peut être mis à false. Pour un vrai envoi local, utiliser le secret
GitHub dans une variable d'environnement GitHub__Token ; ne pas le placer dans
appsettings.json ni dans un script versionné.

Pour le rattrapage récent en local, sans publication :

    dotnet run --project WebScrapingHub/WebScrapingHub.csproj --configuration Release -- --local-only --recover-recent

Pour contrôler une année précédente dans la fenêtre encore accessible, ajouter
`--reference-year 2026`. Le site doit proposer les échéances de cette année ;
aucune substitution n'est faite si le contrat a expiré.

## 5. GitHub Actions

1. Créer une branche de test à partir du dépôt de code WebScrapingHub.
2. Copier les fichiers du ZIP (y compris les nouveaux fichiers et tests) dans
   les mêmes chemins. Vérifier la compilation.
3. Vérifier sur le dépôt de CODE : Settings > Secrets and variables > Actions >
   EEX_WEBSCRAPING (le secret existant doit pouvoir lire/écrire uniquement le
   dépôt de données autorisé webscraping, Contents read/write).
4. Faire Run workflow sur la branche de test avec dry_run=true,
   recover_history=false, recover_recent=false. Les tests tournent avant Selenium.
   Sur le 1er janvier ou avant la première séance terminée, le programme peut
   terminer normalement sans nouvelle cotation.
5. Contrôler les logs de chaque série et le rapport eex-coverage dans Artifacts.
   Faire un test du mode calendrier en cochant recover_recent=true et dry_run=true.
   Ce mode utilise le vrai contrôle de calendrier identifié dans le DOM EEX,
   mais les interactions Selenium complètes doivent être validées sur votre runner.
6. Si ces tests réussissent, fusionner la branche de code dans main après
   confirmation des droits de publication. Les déclencheurs existants restent.
7. Lancer une fois recover_history=true, dry_run=false, recover_recent=false,
   reference_year=2026 pour reconstruire les cotations disponibles dans les anciens
   commits du dépôt de données. Le plafond de 500 commits est configurable
   (GitHub:MaxHistoryCommits), et le rapport indique les lacunes restantes.
8. Si nécessaire, lancer recover_recent=true, dry_run=false, recover_history=false
   pour combler les semaines disponibles du calendrier EEX. En fin d'année, lancer
   avec reference_year=2026 pour examiner les séances de décembre, si les contrats
   de cette année sont encore présents dans EEX. En cas d'échec, l'archive
   existante n'est pas remplacée.
9. Après validation du rattrapage récent, activer
   `"AutoRecoverRecentGaps": true` dans Eex pour tenter automatiquement le
   rattrapage des trous des 45 derniers jours lorsqu'une nouvelle cotation
   quotidienne est ajoutée. Désactivé par défaut pour éviter de perturber le
   scraper courant avant la validation du calendrier. Une erreur de ce mode
   automatique secondaire n'annule pas l'extraction quotidienne validée.
10. Examiner l'artefact eex-coverage chaque fois que des dates manquent.
    Un échec de scraping ou de lecture/écriture GitHub retourne le code 1.

Les runs quotidiens n'utilisent pas de verrou local éphémère. Le groupe de
concurrence empêche les publications simultanées depuis ce workflow ; le SHA
protège aussi contre une modification concurrente du fichier du dépôt de données.
GitHub Actions n'offre pas de garantie de lancement à la minute exacte.
L'ancienne plage UTC est conservée ; les deux essais du soir autour du 31/12
visent à limiter les données de fin d'année non captées, sans garantie de
publication EEX avant minuit.

## 6. Google Sheets

D'abord utiliser une **copie** du classeur de production.
Dans cette copie : Extensions > Apps Script > Code.gs. Copier intégralement
GoogleAppsScript/Code.gs et enregistrer. Lancer updateEexData.
Le format JSON et l'URL de données restent les mêmes. Le script :

- crée Future 2031 lors de la première cotation correspondante ;
- crée la colonne 2031 dans Gaz Future PEG, sans supprimer les années 2025–2030 ;
- conserve les valeurs déjà présentes et les formules (zéro compris) ;
- insère les dates historiques manquantes à leur position chronologique si
  les dates existantes sont en ordre, sans effacer/trier globalement le tableau ;
- si une date est déjà dupliquée, ne la modifie pas et journalise l'anomalie ;
- ajoute autant de nouvelles dates valides que disponibles (plus de limite à 5) ;
- ne crée aucune ligne pour un jour non ouvré ou un prix absent ;
- ne touche pas aux autres onglets.

L'ancienne exportation XLSX montre les en-têtes Future 2027/28/29/30 et
Gaz Future PEG correspondants ; l'intitulé de colonne A de Future 2029 est
« / », accepté et conservé. Une date gaz dupliquée préexistait déjà dans cette
exportation : le script ne supprime pas automatiquement les doublons anciens.

Tester en lançant updateEexData deux fois (aucune nouvelle ligne au 2e passage).
Dans le classeur de production, remplacer le code seulement après validation.
Conserver le déclencheur existant updateEexData ; ne pas créer un doublon.
Les graphiques WordPress déjà liés aux anciennes séries restent à vérifier.
Un graphique lié à une plage fixe ne s'étend pas forcément aux nouvelles dates
ou à la colonne 2031 : vérifier/ajouter ces séries dans Google Sheets/WordPress.
Les insertions de lignes peuvent déplacer des annotations ancrées à des lignes,
raison pour laquelle le test sur copie est indispensable.

## 7. Import autorisé d'un historique indépendant

Si WattValue dispose d'un export historique EEX autorisé, convertir ses lignes
au **format JSON plat existant**, avec la date réelle de cotation, puis importer :

    dotnet run --project WebScrapingHub/WebScrapingHub.csproj --configuration Release -- --local-only --import-json historique.json

Lancer sans --local-only uniquement après validation et autorisation
de publication, avec GitHub__Token configuré. Le fichier importé est validé
et fusionné sans écraser un prix existant, dans son périmètre N+1..N+4.

## 8. Vérifications

Le test JavaScript (Node) a été exécuté avec succès sur une simulation Sheets :
calendrier, quatre colonnes gaz, passage à 2031, insertion 06/11, protection
des valeurs/formules, conservation de notes, absence de doublons et blocage
d'un JSON incohérent. Le 06/11 est une donnée **de test**, pas une récupération
de prix réel.

Le SDK .NET n'est pas installé dans cet environnement de préparation.
Les tests C# inclus sont à exécuter dès le premier build ; aucun test Selenium
complet du projet ni envoi GitHub / modification Google Sheets n'a été exécuté.
Les contrôles DOM du tableau et du calendrier EEX ont été observés sur la page
publique en direct ; le rattrapage calendrier reste à valider sur le runner.
