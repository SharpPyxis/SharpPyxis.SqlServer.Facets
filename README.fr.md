# SharpPyxis.SqlServer.Facets

[English](README.md) · Français

Serveur MCP local qui permet à un agent IA d'interroger une base SQL Server à travers des vues qu'il
agrège, jamais par du SQL à lui : l'agent nomme une vue, des dimensions, des mesures et des filtres,
le serveur compose le SQL depuis un dictionnaire et l'exécute sous un login dédié. Le résultat revient
au modèle, ou va dans un fichier que le modèle ne lit pas.

## L'idée

Un agent qui analyse des données a besoin des données. La question est ce qui en sort, et sous le
contrôle de qui. Facets répond par trois choses :

- **des vues**, écrites par qui connaît la base, dans un schéma à elles, `facets`. Une vue qui s'y
  trouve s'interroge ; tout le reste n'existe pas pour le serveur ;
- **un dictionnaire**, `facets_dict`, qui dit ce que chaque vue et chaque colonne signifie, et ce
  qu'une colonne est : un montant, une quantité, un taux, une date, un code, un libellé, un
  identifiant, un booléen ou du texte libre. Cette nature décide de ce que le serveur accepte sur la
  colonne, par exemple sommer un montant et jamais un taux ;
- **un login** qui lit les vues et le dictionnaire, écrit le dictionnaire par ses procédures, et ne
  peut rien d'autre. Les droits font la garantie ; le code du serveur est la seconde ligne.

L'agent ne fournit jamais un identifiant SQL. Il nomme des choses du dictionnaire ; le serveur y prend
les identifiants et passe les valeurs en paramètres.

Ce serveur est le pendant de [SharpPyxis.SqlServer.SchemaMcp](https://github.com/SharpPyxis/SharpPyxis.SqlServer.SchemaMcp),
qui lit la structure d'une base et jamais ses données. Les deux s'emploient ensemble : SchemaMcp pour
écrire les vues, Facets pour les interroger. Ils ne partagent rien sur le poste : chacun a son login
et son fichier de connexions.

## Où ça tourne

Le serveur MCP est un programme sur le poste de la personne qui dialogue avec l'agent. Le client MCP,
l'application d'IA, le lance et lui parle par son entrée et sa sortie standard. Par défaut, le serveur
MCP n'ouvre aucun port réseau ; sa seule connexion est celle qu'il établit vers l'instance SQL Server,
avec le login que vous avez déclaré. Rien n'est installé sur l'instance en dehors des deux schémas et
du login.

Le serveur MCP peut aussi tourner derrière une passerelle MCP, sur une machine que ses utilisateurs
n'ont pas sous la main. Il peut alors [donner ses fichiers par un lien](#des-fichiers-donnés-par-un-lien),
comme il peut le faire sur votre poste. Il ouvre pour cela un port, que seule la machine où il tourne
peut atteindre.

## Ce qui garantit ce que l'agent lit

Deux protections, et une seule fait la garantie.

La première est le code de ce serveur : aucun outil n'accepte de SQL, et chaque requête est composée
depuis le dictionnaire, les identifiants pris dedans et les valeurs passées en paramètres. Une colonne
entre au dictionnaire en export seulement : l'agent voit son nom, jamais ses valeurs, tant que le
concepteur de la base ne l'a pas ouverte. Ses valeurs peuvent être écrites dans un fichier exporté,
jamais rendues au modèle. Une colonne sans nature n'est jamais interrogée.

La seconde est faite des droits du login, et celle-là tient même si le code avait un défaut ou avait
été modifié. Le login de `Create-FacetsLogin.sql` détient `SELECT` sur le schéma `facets`, `SELECT` et
`EXECUTE` sur le schéma `facets_dict`, et rien d'autre. Il lit les tables derrière les vues par la
chaîne de propriétaires, sans droit dessus ; il écrit le dictionnaire par ses procédures, sans droit
sur ses tables. `Verify-FacetsRights.sql`, passé sous ce login, le prouve en six contrôles.

Les procédures ferment et n'ouvrent jamais : par elles, l'agent peut cacher une vue ou passer une
colonne en export seulement, jamais l'inverse. Ouvrir une colonne aux requêtes, ou montrer de nouveau
une vue cachée, est une mise à jour du dictionnaire sous le login du concepteur, que le login du
serveur n'a pas le droit de faire.

Un login administrateur, `sysadmin` ou `db_owner`, lit tout : le serveur le dit quand un tel login est
déclaré, et encore dans le premier résultat qui vient de chaque base. Interrogé sur une base, l'outil
`list_connections` dit toujours ce qu'il sait des droits : le login est administrateur, rien ne montre
qu'il l'est, ou la vérification n'a pas pu se faire.

## La base

Cinq scripts, dans le dossier `db/`, à passer dans cet ordre dans la base à exposer. Chacun est
commenté en détail et dit ce qu'il attend avant de tourner.

1. `Create-FacetsDictionary.sql` crée les deux schémas, `facets` vide et `facets_dict` avec ses six
   tables et les neuf natures. Une fois, en administrateur ; il refuse de tourner deux fois.
2. `Create-FacetsDictionaryProcedures.sql` crée les sept procédures par lesquelles le dictionnaire
   s'écrit : `refresh_catalog`, qui aligne le dictionnaire sur les vues de `facets` et met en
   quarantaine ce qui a disparu sans rien supprimer, `annotate_view`, `annotate_column`,
   `annotate_value`, `write_domain_note`, `ask_question` et `answer_question`. À repasser à chaque
   version du produit.
3. `Create-DemoDatabase.sql`, facultatif, pour essayer le serveur sans une base qui compte : une
   petite boutique avec des lignes, trois vues qui couvrent les neuf natures, et le dictionnaire
   annoté par les procédures, comme un agent le ferait. Ses colonnes sont ouvertes comme un
   concepteur le ferait, toutes sauf un e-mail.
4. `Create-FacetsLogin.sql` crée le login, en mode SQLCMD, et accorde à son rôle les trois droits
   ci-dessus. Il demande deux valeurs, la base et le mot de passe, et nomme le login d'après la base :
   pour une base nommée `demo`, le login est `facets_mcp_demo`.
5. `Verify-FacetsRights.sql` tourne **sous ce login** et rend six verdicts : il voit les vues de
   `facets`, lit une vue et aucune table, lit le dictionnaire, ne l'écrit que par les procédures,
   n'écrit rien d'autre, et n'est pas administrateur. À passer après une première vue dans `facets`.

Un login appartient à toute l'instance, et il n'entre que dans les bases où il a un utilisateur.
`Create-FacetsLogin.sql` crée cet utilisateur dans une seule base. Pour exposer une deuxième base, passez
les mêmes scripts pour elle : `Create-FacetsLogin.sql` crée un deuxième login, qui ne peut pas entrer dans
la première. Une connexion déclarée avec la mauvaise base est alors refusée par SQL Server.

Écrivez ensuite vos vues dans le schéma `facets`, une par question que l'agent doit savoir traiter,
avec ou sans SchemaMcp ; passez `refresh_catalog` ; et annotez-les, en SQL ou en disant à l'agent ce
que chacune est.

Enfin, ouvrez les colonnes que l'agent peut interroger. Chaque colonne entre au dictionnaire en export
seulement, et une annotation n'y change rien. Une colonne ajoutée plus tard à une vue est donc à ouvrir
elle aussi, après `refresh_catalog`. Une colonne que l'agent ne doit pas voir du tout n'a pas sa place
dans la vue. Ouvrir est votre geste, sous votre propre login :

```sql
update c set is_export_only = 0, modified_at = sysdatetimeoffset(), modified_by = suser_sname()
from facets_dict.columns as c join facets_dict.views as v on v.view_id = c.view_id
where v.view_name = N'sales' and c.column_name <> N'email';
```

Vous pouvez aussi fixer combien de lignes une requête sur une vue rend au modèle. Sans valeur, la vue
prend le défaut du serveur, 200 lignes sauf si `FACETS_MAX_ROWS` en décide autrement. Une valeur
remplace ce défaut, au-dessus comme au-dessous : une vue de quelques centaines de familles de produits
peut toutes les rendre, une vue d'une ligne par client peut en rendre moins. C'est aussi votre geste,
sous votre propre login ; les procédures n'y touchent jamais.

```sql
update facets_dict.views set max_rows = 500, modified_at = sysdatetimeoffset(), modified_by = suser_sname()
where view_name = N'product_families';
```

Cette borne limite ce qu'une réponse apporte dans la conversation. Elle ne limite pas ce que l'agent
peut lire : un agent qui découpe sa demande, par période ou en triant dans les deux sens, la
contourne, au prix de plus d'appels. Ce que l'agent lit est décidé par les vues, les colonnes en
export seulement et les droits du login.

### Mettre à jour

Une version ne fonctionne qu'avec le dictionnaire qu'elle attend : passez les scripts de mise à jour
qui vous séparent d'elle et remplacez l'exécutable en même temps. Les scripts s'arrêtent, sans rien
changer, sur un dictionnaire qui n'est pas à la version qu'ils attendent ; chacun tourne dans une seule
transaction.

- Depuis la 0.3.0, la 0.4.0 ou la 0.4.1 : arrêtez le serveur MCP, puis remplacez l'exécutable. Le
  dictionnaire reste tel quel, comme les connexions et les logins. Depuis la 0.5.0, `use_connection`
  s'appelle `list_connections`, et `use_export_folder` s'appelle `list_export_folders`. Votre client peut
  vous demander de les autoriser à nouveau.
- Depuis la 0.2.0 : passez `Upgrade-0.3.0.sql` une fois, en administrateur. Il ajoute `max_rows` aux
  vues, vide, donc chaque vue garde le défaut du serveur. Les procédures restent telles quelles.
- Depuis la 0.1.0 : passez `Upgrade-0.2.0.sql`, puis `Create-FacetsDictionaryProcedures.sql`, puis
  `Upgrade-0.3.0.sql`. Une colonne ouverte le reste ; une colonne sensible ou cachée passe en export
  seulement.

## Ce que l'agent obtient

Quinze outils, ou quatorze quand les fichiers sont donnés par un lien. Chaque résultat nomme la base
dont il vient.

| Outil | Ce qu'il fait |
| --- | --- |
| `list_connections` | Liste les connexions déclarées. Pour une connexion qui ne nomme qu'un serveur, liste les bases que le login peut ouvrir, sans celles du système. |
| `server_info` | L'exécutable, sa version, où sont les connexions, les commandes qui les gèrent. Il dit aussi si les exports sont des fichiers ou des liens, et si ces liens répondent. Derrière une passerelle, il ne donne ni chemin ni commande. |
| `read_domain_note` | Ce que le propriétaire a écrit sur les données dans leur ensemble, et les questions générales avec leurs réponses. |
| `list_views` | Les vues que l'agent peut interroger, avec ce que chacune est et les questions auxquelles elle répond. |
| `describe_view` | Les colonnes d'une vue : nature, libellé, description, unité, ce que le serveur permet sur chacune, les valeurs de ses codes, le nombre maximal de lignes d'une requête sur elle, les questions posées dessus. |
| `query` | Une requête agrégée : une vue, des dimensions, des mesures, des filtres, un tri sur une ou plusieurs colonnes, un top. Les lignes viennent séparées par des tabulations, les montants dans leur unité et au centime, bornées par la vue. |
| `list_export_folders` | Liste les dossiers déjà présents sous la racine d'export d'une connexion. Absent quand les fichiers sont donnés par un lien. |
| `query_to_file` | La même demande que `query`, écrite en entier dans un fichier CSV. Le modèle reçoit le chemin ou le lien, le nombre de lignes et une description du fichier, jamais les lignes. |
| `refresh_catalog` | Aligne le dictionnaire sur les vues de `facets` : ajoute ce qui est nouveau, met en quarantaine ce qui a disparu, ne supprime rien. |
| `annotate_view`, `annotate_column`, `annotate_value` | Écrivent ce qu'une vue, une colonne ou une valeur d'un code signifie. Un paramètre omis ne change rien. Elles peuvent cacher une vue ou passer une colonne en export seulement, jamais l'inverse. |
| `write_domain_note` | Remplace la note sur les données dans leur ensemble. |
| `ask_question`, `answer_question` | Enregistrent ce que le dictionnaire ne disait pas, et la réponse quand le propriétaire la donne. |

Une requête ne nomme que ce que `describe_view` a montré. Tout le reste, ou tout ce qu'une nature
n'autorise pas, revient comme un refus qui nomme toutes les fautes d'un coup : l'agent corrige la
requête au lieu de la réessayer. Chaque écriture enregistre qui a écrit : le client MCP, tel qu'il
s'est présenté au serveur.

Les filtres sont égal, dans, entre, inférieur, inférieur ou égal, supérieur, supérieur ou égal,
contient, vide et non vide, chacun là où la nature de la colonne l'autorise ; ils s'écrivent en
anglais dans la requête (`equals`, `not empty`…). Non vide est le seul opérateur négatif.

## Des fichiers sur le poste

`query_to_file` prend la même demande que `query` et écrit le résultat entier dans un fichier, sans
borne de lignes. Il sert pour une analyse que l'utilisateur veut garder ou partager, pour une liste à
importer dans un autre outil, ou pour un résultat que `query` a coupé à la borne de la vue. Une
colonne en export seulement peut être écrite dans le fichier, en dimension ou en mesure. En filtre,
elle n'accepte que vide et non vide : sinon, le nombre de lignes rendu dirait si une valeur donnée,
comme une adresse e-mail, figure dans les données.

Un fichier est un résultat groupé, comme celui de `query`. Pour obtenir une ligne par ligne de la vue,
l'agent groupe par l'identifiant et par les colonnes à écrire. Leur nature doit permettre de grouper :
un nom ou une adresse s'annote `label`, car une colonne annotée `text` est refusée en dimension.

### Où vont les fichiers

Chaque connexion a une racine d'export, déclarée par `configure add` ou `configure set-export-root`.
Sans racine déclarée, les fichiers vont dans `%USERPROFILE%\Facets\<libellé de la connexion>`, ou le
nom du serveur quand la connexion n'a pas de libellé. Pour une connexion qui ne nomme qu'un serveur,
chaque base a son dossier sous la racine.

La racine par défaut est hors de `Documents`, à dessein. Windows propose de synchroniser `Documents`
avec OneDrive, et les postes gérés par une entreprise le font souvent : les données exportées
partiraient alors vers un stockage en ligne sans que personne l'ait choisi. Si vous choisissez
vous-même un dossier synchronisé, les fichiers y vont aussi.

Sous la racine, l'agent nomme un dossier à chaque export, d'après le sujet en quelques mots. Le serveur
MCP ne retient aucun dossier d'un export à l'autre : chaque réponse rappelle le nom, et l'agent le
redonne pour le fichier suivant sur le même sujet. Sans dossier, les fichiers vont à la racine. L'agent
retrouve les dossiers d'une conversation antérieure avec `list_export_folders`. Il ne peut écrire nulle
part ailleurs : ses noms perdent tout caractère que Windows refuse dans un nom de fichier, et un nom
fait de points est refusé. Le serveur ne supprime jamais un fichier : le rangement des dossiers vous
revient.

### Ce que le modèle voit, et ce qu'il peut lire

Le modèle reçoit le chemin du fichier, le nombre de lignes et une description du fichier. Il ne reçoit
jamais les lignes. Le serveur choisit où il écrit ; que l'agent puisse ouvrir le fichier ensuite
dépend de l'accès que son client lui donne aux dossiers de la machine. Certains clients n'ouvrent que
les dossiers que vous leur confiez, d'autres demandent votre accord, certains peuvent recevoir un
accès complet. Gardez la racine d'export hors des dossiers ouverts à l'agent, sauf si l'agent peut lire
ce qui est exporté.

### Le fichier

Chaque fichier s'appelle `aaaa-MM-jj_HH-mm_<libellé>.csv`, le libellé étant les quelques mots donnés
par l'agent. Un nom déjà pris reçoit `-2`, `-3` : un fichier n'est jamais écrasé. À côté, un fichier
`.json` de même nom le décrit : la vue, les colonnes avec leur libellé, les filtres, le nombre de
lignes, la date, la connexion et le client MCP. C'est la description que le modèle a reçue : vous
savez ce que contient un fichier sans l'ouvrir.

Le CSV est fait pour s'ouvrir dans Excel tel quel, en français comme en anglais :

- des colonnes séparées par `;`, du texte en UTF-8 avec marque d'ordre des octets (BOM), pour que les
  accents soient bien lus ;
- les noms des colonnes du résultat en première ligne ;
- une valeur qui contient `;`, un guillemet ou un saut de ligne entre guillemets, et gardée entière ;
- des dates en `2026-01-31`, et `2026-01-31 14:30:00` avec une heure, qu'Excel lit comme des dates ;
- des booléens en `1` ou `0`, qu'Excel compte et filtre comme des nombres ;
- des nombres décimaux avec un point. Un Excel en français les lit comme du texte ; remplacer le point
  par une virgule dans la colonne en fait des nombres.

Un texte qui commence par `=`, `+`, `-` ou `@` est lu par Excel comme une formule. Le fichier garde les
valeurs telles que la base les contient : une valeur saisie sous cette forme, comme un numéro de
téléphone écrit `+33…`, est calculée par Excel à l'ouverture du fichier.

Les lignes s'écrivent à mesure qu'elles sont lues dans la base : leur nombre n'est borné que par le
disque. Le fichier s'écrit sous un nom provisoire et n'apparaît sous le sien qu'une fois complet. Une
requête peut durer dix minutes. Un client qui demande les notifications de progression en reçoit une
toutes les 5 000 lignes ; qu'il les affiche dépend du client. Un résultat sans ligne n'écrit aucun
fichier.

## Des fichiers donnés par un lien

`query_to_file` peut rendre un lien au lieu d'un chemin. Il écrit le fichier là où Facets tourne, et
donne une adresse à ouvrir dans un navigateur pour le télécharger.

Derrière une passerelle MCP, ce lien est nécessaire : Facets tourne sur une autre machine que celle de
l'utilisateur, et le chemin d'un fichier de cette machine ne lui sert à rien. Sur votre propre poste, il
est un choix : vous téléchargez le fichier depuis la conversation, au lieu d'aller le chercher dans son
dossier.

Deux variables d'environnement activent ce mode, et se déclarent ensemble :

- `FACETS_LISTEN_URL`, l'adresse où Facets écoute, par exemple `http://127.0.0.1:5190` ;
- `FACETS_PUBLIC_URL`, l'adresse que portent les liens, par exemple
  `https://passerelle.example/files/facets` derrière une passerelle. Facets s'en sert pour composer les
  liens et pour reconnaître les requêtes qui lui sont destinées.

Le mode vaut pour toute l'instance : chaque export devient un lien, l'outil `list_export_folders`
disparaît, et un export ne prend pas de dossier. Sans ces deux variables, les fichiers vont sur le
poste et Facets n'ouvre aucun port.

### Des liens sur votre poste

Donnez aux deux variables la même adresse, par exemple `http://127.0.0.1:5190`. Le port est à votre
choix, pourvu qu'aucun autre programme ne l'emploie.

Ces liens ne s'ouvrent que sur votre poste. Pour partager un export avec un collègue, envoyez-lui le
fichier téléchargé, car le lien ne le mènerait nulle part. Les fichiers ne sont plus rangés dans un
dossier par sujet, ni accompagnés de leur description en `.json`. Facets supprime les siens au bout de
quelques jours ; ceux que vous avez téléchargés restent à vous.

### Ce que la passerelle prend en charge

Facets n'authentifie personne. Il n'écoute donc que sur la machine où il tourne, et refuse de démarrer
sur une adresse que d'autres machines pourraient atteindre. La passerelle, ou tout relais HTTP placé
devant lui, authentifie les personnes et relaie leurs requêtes. Avec les adresses de l'exemple,
`https://passerelle.example/files/facets/<identifiant>` se relaie vers
`http://127.0.0.1:5190/<identifiant>`. Le code de réponse et les en-têtes sont à transmettre tels
quels : ils distinguent un fichier à télécharger d'une page à afficher. L'en-tête `Host` doit porter
l'une des deux adresses déclarées, sinon Facets refuse la requête.

Le protocole MCP ne passe pas par cette adresse. La passerelle lance l'exécutable et lui parle par son
entrée et sa sortie standard, comme un client le fait sur un poste.

Chaque lien se termine par un identifiant de 128 bits tiré au hasard, et Facets ne donne aucune liste
des fichiers. Un lien n'est pas attaché à la personne qui l'a demandé : l'utilisateur peut le
transmettre à un collègue. Le fichier est donc accessible à toute personne qui a le lien et que la
passerelle laisse passer. Sur la machine elle-même, les programmes des autres comptes peuvent
atteindre l'adresse locale, et seul l'identifiant les arrête.

### La vie d'un export

`query_to_file` attend l'export cinq secondes. Un export plus long continue sans l'appel, et l'agent
reçoit le lien aussitôt. Ouvert trop tôt, le lien affiche une page qui annonce la préparation, puis le
téléchargement démarre de lui-même. Quand il n'y a pas de fichier à donner, la page dit pourquoi, en
français ou en anglais selon le navigateur. Chaque instance de Facets exécute trois exports à la fois, et
les suivants attendent leur tour. Un export en cours s'arrête avec l'instance qui l'exécute : le lien
annonce alors une préparation interrompue, et le fichier est à redemander.

Un fichier est gardé sept jours, puis supprimé. Son lien indique pendant encore trente jours que le
fichier n'est plus disponible. Les fichiers disposent ensemble de 5 Go. Quand cet espace est plein,
Facets refuse un nouvel export : effacer un fichier avant son échéance casserait un lien déjà donné.
`FACETS_PUBLISH_DAYS` et `FACETS_PUBLISH_MAX_GB` changent la durée et l'espace.

Les fichiers sont dans `%LOCALAPPDATA%\SharpPyxis.SqlServer.Facets\published\<port>`, sous le compte
Windows qui lance Facets. Une instance [limitée à une connexion](#limiter-le-serveur-mcp-à-une-connexion)
a son propre dossier, `<port>-<empreinte>`, et son propre espace de 5 Go. Les fichiers ne sont pas chiffrés. Facets supprime les fichiers échus à son démarrage,
puis toutes les heures. Tant qu'aucune instance ne tourne, ils restent sur le disque.

### Plusieurs instances sur une machine

Un client MCP peut lancer plusieurs instances de Facets avec la même configuration, par exemple une par
conversation. Une seule peut écouter sur le port. Elle donne les fichiers de toutes les autres, qui
écrivent les leurs dans le même dossier. Quand elle s'arrête, une autre prend le port dans les dix
secondes, ou dès qu'un export lui est demandé. Un lien ouvert dans cet intervalle ne répond pas, et
répond de nouveau ensuite.

Ce partage demande que les deux variables soient les mêmes et, avec `--connection`, que la connexion soit
la même. Des instances limitées à des connexions différentes ne donnent jamais les fichiers l'une de
l'autre : donnez à chacune son port et son adresse publique. Il en va de même pour deux instances dont les
fichiers doivent rester séparés, par exemple quand une passerelle sert deux entreprises.

Si le port est tenu par un autre programme, ou par une instance avec laquelle le partage n'est pas
possible, Facets démarre quand même. Tous ses outils répondent, sauf `query_to_file` : il refuse l'export sans
lancer la requête, puisque le lien ne mènerait nulle part. Facets le signale sur sa sortie d'erreur,
avec la commande PowerShell qui trouve le processus en cause : `Get-NetTCPConnection -LocalPort 5190`.

### Ce que le modèle reçoit

Le modèle reçoit le lien et la description du fichier, jamais les lignes. Il est instruit de ne pas
ouvrir le lien, mais cette consigne n'est pas une protection : un agent à qui la passerelle donne accès
aux fichiers, ou qui peut ouvrir une adresse de votre poste, pourrait lire celui-ci. La description
n'accompagne pas le fichier, qui se télécharge seul.

## Ce que ça coûte

Au modèle d'IA : une requête rend des lignes séparées par des tabulations avec une ligne d'en-tête,
au plus la borne de la vue, que `describe_view` donne ; l'agent ne peut pas la relever. Un export ne
rend que sa description, quelques lignes par colonne. `describe_view` coûte une ligne par colonne.

À l'instance SQL Server : une requête par appel, sur une vue, groupée et filtrée comme la demande le
dit, sous le login que vous avez déclaré. Le dictionnaire est relu à chaque appel, un aller-retour. Un
export lit le résultat entier, ce qui prend sur une grande vue le temps de la même requête lancée
directement.

## Installation

Le serveur MCP est un exécutable unique, `facets-mcp.exe`, d'environ 112 Mo, pour Windows x64. Il
contient les runtimes .NET et ASP.NET Core : rien d'autre n'est à installer sur la machine. `THIRD-PARTY-NOTICES.md`
liste ce qu'il contient.

### Depuis une release

Chaque release de ce dépôt publie l'exécutable, un fichier contenant son empreinte SHA-256, et les avis
des runtimes qu'il contient. Le bloc suivant, exécuté dans PowerShell, télécharge l'exécutable de
la dernière release dans `C:\Tools\Facets`, puis vérifie son empreinte. Changez le dossier si vous en
préférez un autre.

```powershell
$folder = 'C:\Tools\Facets'
$release = 'https://github.com/SharpPyxis/SharpPyxis.SqlServer.Facets/releases/latest/download'
New-Item -ItemType Directory -Force $folder | Out-Null
Invoke-WebRequest "$release/facets-mcp.exe" -OutFile "$folder\facets-mcp.exe"
Invoke-WebRequest "$release/facets-mcp.exe.sha256" -OutFile "$folder\facets-mcp.exe.sha256"
$expected = (Get-Content "$folder\facets-mcp.exe.sha256").Split(' ')[0]
$actual = (Get-FileHash "$folder\facets-mcp.exe" -Algorithm SHA256).Hash
if ($actual -ne $expected) { Remove-Item "$folder\facets-mcp.exe"; throw 'Fingerprint mismatch: the executable was removed.' }
"Fingerprint verified: $actual"
```

L'exécutable et son empreinte viennent de la même release. La vérification prouve donc que le
téléchargement est complet et intact. Elle ne prouve pas qui a construit le fichier.

L'exécutable n'est pas encore signé. Sur une machine où le Contrôle intelligent des applications
(*Smart App Control*) est activé, Windows peut le bloquer.

### Depuis les sources

L'exécutable se construit avec la commande suivante :

```powershell
dotnet publish src/SharpPyxis.SqlServer.Facets.Mcp -c Release -r win-x64 --self-contained `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o C:\Tools\Facets
```

Le résultat est le même exécutable unique que celui publié dans les releases.

### Les connexions

Les connexions se déclarent dans une console, avec l'exécutable lui-même. Vous y tapez le nom de
l'instance, la base, le login et le mot de passe. Le serveur MCP ne les demande jamais pendant une
conversation, et l'agent ne les voit jamais.

```text
facets-mcp configure add                    record a new connection, testing it first
facets-mcp configure list                   show what is recorded
facets-mcp configure test [id]              test one recorded connection, or all of them
facets-mcp configure set-password <id>      replace the password of one connection
facets-mcp configure set-export-root <id>   choose the folder the exports of one connection go to
facets-mcp configure remove <id>            delete one connection
```

`configure add` demande aussi la racine d'export de la connexion. Une réponse vide garde le défaut,
qu'il affiche. Une connexion enregistrée avant la version 0.3.0 a le défaut.

Les connexions sont rangées dans un fichier chiffré par DPAPI, le mécanisme de chiffrement de
Windows, pour le compte Windows courant. Ce chiffrement protège le fichier s'il est volé, ou exposé
par accident : copié ailleurs, pris dans une sauvegarde, montré pendant un partage d'écran. Un
programme qui tourne sous le même compte Windows peut en revanche le déchiffrer, exactement comme le
serveur MCP le fait. Ce niveau de protection est proportionné à ce que le mot de passe permet : lire
les vues que le propriétaire a choisi d'exposer, et écrire leur dictionnaire.

Le fichier ne se déchiffre ni depuis un autre compte Windows, ni sur une autre machine. Si vous
changez de poste, les connexions sont à redéclarer.

Par défaut, le fichier est dans le dossier `%APPDATA%` de votre compte. L'option `--config` en donne
un autre, par exemple pour séparer les connexions de chaque client. La même option se donne à
`configure` et au serveur MCP, pour que les deux travaillent sur le même fichier :

```text
facets-mcp configure add --config "C:\Clients\north.dat"
facets-mcp serve --config "C:\Clients\north.dat"
```

La première commande enregistre une connexion dans ce fichier. La seconde est la commande que le
client déclare. Le serveur MCP propose alors toutes les connexions de ce fichier, et vous pouvez
passer de l'une à l'autre pendant une conversation.

### Limiter le serveur MCP à une connexion

L'option `--connection` limite le serveur MCP à une seule connexion, désignée par son libellé :

```text
facets-mcp serve --connection "North sales"
```

Sans cette option, l'agent travaille sur la connexion que vous demandez, et en change quand vous le lui
demandez. Cela convient à un poste de travail, où vous travaillez sur plusieurs bases. Avec l'option,
l'outil `list_connections` n'existe pas, et l'agent n'a pas connaissance des autres connexions. Cela
convient à un serveur MCP que plusieurs personnes atteignent par une passerelle : un serveur MCP est
déclaré pour chaque base, et la passerelle décide qui atteint lequel.

La connexion doit nommer sa base. Si elle ne nomme qu'une instance, si le libellé est inconnu, ou si
deux connexions le partagent, le serveur MCP refuse de démarrer et en écrit la raison sur sa sortie
d'erreur. Le numéro affiché par `configure list` fonctionne aussi, pour une connexion sans libellé.

L'option évite une erreur de cible. Les autres bases sont protégées par le login : donnez à chaque
connexion un login qui n'a accès qu'à sa base. Sur un poste de travail, toute personne qui peut modifier
la déclaration peut aussi en retirer l'option.

### Le client

Le client est l'application d'IA qui lance le serveur MCP. Chaque client déclare ses serveurs MCP dans
un fichier de configuration à lui, dont le format diffère d'un client à l'autre, et parfois d'une
version à la suivante. Ce README le décrit donc pour aucun client en particulier. La déclaration
dépend de l'application, quel que soit le modèle d'IA qu'elle fait tourner.

La déclaration tient en trois informations, les mêmes pour tous les clients :

- un nom pour le serveur MCP, par exemple `sqlserver-facets`. Le client s'en sert pour désigner les
  outils du serveur ;
- la commande qui lance le serveur MCP : le chemin complet de l'exécutable, par exemple
  `C:\Tools\Facets\facets-mcp.exe` ;
- les arguments de cette commande. Ils sont facultatifs : après `serve`, `--config` donne un fichier de
  connexions autre que celui par défaut, et `--connection` limite le serveur MCP à une connexion.

Le plus simple est de demander à l'agent de votre client d'écrire cette déclaration. Donnez-lui ces
trois informations, et demandez-lui où son application déclare les serveurs MCP locaux. L'agent
connaît généralement l'application dans laquelle il tourne, et il sait lire son fichier de
configuration. Ce qu'il sait peut dater d'une version antérieure, comme la documentation en ligne : le
contrôle ci-dessous tranche.

La plupart des clients lisent leur configuration au démarrage. Relancez le vôtre après la déclaration,
puis demandez à l'agent quelle version du serveur MCP tourne. Pour répondre, l'agent appelle l'outil
`server_info`, qui rend le chemin de l'exécutable et sa version. Si l'agent ne trouve pas cet outil, le
client n'a pas chargé le serveur MCP.

Le serveur MCP refuse de démarrer quand il reçoit un argument qu'il ne connaît pas, comme une option
mal orthographiée. Il en écrit la raison sur sa sortie d'erreur, que la plupart des clients conservent
dans un journal.

Si vous avez déclaré plusieurs connexions, l'agent en nomme une dans chacune de ses demandes : celle que
vous avez demandée, par son libellé ou son numéro. Vous passez d'une base à une autre en le demandant, et
une même conversation peut en comparer deux. Le serveur MCP ne retient aucun choix d'une demande à la
suivante, car une application d'IA peut le partager entre plusieurs conversations. Une demande qui ne
nomme aucune connexion est refusée, avec la liste de celles qui sont déclarées, et l'agent vous demande
laquelle utiliser. Rien n'est lu ni écrit en attendant. Chaque résultat nomme la base dont il vient : une
mauvaise cible se voit tout de suite.

Si vous avez déclaré une seule connexion, et qu'elle nomme sa base, l'agent n'a rien à choisir.

Huit variables d'environnement règlent le serveur MCP, toutes facultatives. Les quatre dernières ne
servent qu'à [donner les fichiers par un lien](#des-fichiers-donnés-par-un-lien). Une valeur
inutilisable empêche le démarrage :

| Variable | Rôle |
| --- | --- |
| `FACETS_CONFIG_PATH` | Où est le fichier de connexions. L'option `--config` fait de même, et l'emporte quand les deux sont données. |
| `FACETS_MAX_ROWS` | Le nombre maximal de lignes d'une réponse, 200 par défaut, pour une vue qui ne fixe pas sa propre borne. L'agent ne peut pas le changer. |
| `CONNECTION_STRING` | Une connexion unique, déclarée sans le fichier. Elle sert là où DPAPI n'existe pas, hors de Windows. Le mot de passe est alors en clair dans la configuration du client, et ses fichiers vont à la racine par défaut. |
| `FACETS_DESCRIPTION` | Un libellé pour cette connexion unique, en mots. |
| `FACETS_LISTEN_URL` | L'adresse où Facets écoute, en `http` et sur cette machine seulement. Va avec la suivante. |
| `FACETS_PUBLIC_URL` | L'adresse que portent les liens, en `http` ou en `https`. La même que la précédente pour des liens sur votre poste. |
| `FACETS_PUBLISH_DAYS` | Combien de jours un fichier est gardé, 7 par défaut. |
| `FACETS_PUBLISH_MAX_GB` | L'espace que les fichiers peuvent occuper ensemble, en gigaoctets, 5 par défaut. |

## Tests

```powershell
dotnet test --solution SharpPyxis.SqlServer.Facets.slnx -c Release
```

Les tests d'intégration ont besoin de LocalDB. Ils créent la base de démonstration depuis les scripts
de `db/`, font tourner le moteur et les outils dessus, puis la suppriment. Ils tournent en
authentification Windows : les droits du login sont prouvés par `Verify-FacetsRights.sql`, pas par
les tests.

## Licence

MIT. Voir `LICENSE`.
