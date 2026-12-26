# Quartz Supervisor · démarrage rapide

Décompressez l’archive, puis choisissez l’un des deux exemples. Les applications sont compilées pour le [runtime ASP.NET Core 11](https://dotnet.microsoft.com/fr-fr/download/dotnet/11.0). Le SDK .NET 11 convient aussi.

## Essayer sur un poste local

Sur macOS, ouvrez `Demo.command` ou `Multi-API.command`. Depuis le Terminal, macOS et Linux acceptent aussi les commandes suivantes à la racine du dossier.

| Commande | Démonstration |
| --- | --- |
| `bash launch.sh demo` | Un tableau de bord embarqué avec quatre jobs Quartz 4 et leurs contrôles |
| `bash launch.sh multi` | Deux API distinctes, Quartz 3 avec commandes pour `stock` et Quartz 4 en lecture seule pour `orders` |

Le terminal affiche le lien local avec un port libre. Le navigateur s’ouvre automatiquement sur Mac. Le mode multi-API utilise OpenSSL pour créer deux jetons éphémères. Il n’envoie rien à vos services.

Dans la démo simple, ouvrez **Overview** puis lancez `daily-summary` depuis **Jobs** pour suivre sa progression. Basculez le graphique entre le nombre d’exécutions et la durée p95. Cliquez sur une barre pour explorer la période correspondante. Le job `validation-example` échoue volontairement pour illustrer le diagnostic. Les données de ces exemples sont en mémoire et les commandes ouvertes en local. Arrêtez les processus avec **Ctrl+C**.

Sous Windows, ouvrez PowerShell dans le dossier décompressé et lancez la démo avec les deux commandes suivantes.

```powershell
cd Embedded
dotnet Embedded.dll --environment Development --urls http://127.0.0.1:5284
```

Ouvrez [la démo](http://127.0.0.1:5284/quartz-supervisor/). Gardez ces exemples sur la machine locale.

## Connecter vos propres services

Une API Quartz.NET 4 peut exposer l’API HTTP officielle. Un service Quartz.NET 3 peut exposer le connecteur `QuartzSupervisor.Quartz3`. L’URL doit inclure le préfixe de la route. L’observateur autonome démarre en lecture seule à [cette adresse locale](http://127.0.0.1:5210/).

```sh
bash launch.sh viewer --Api https://orders.example/quartz-api
```

Sur Windows ou sans Bash, lancez la DLL depuis son dossier.

```sh
cd Standalone
dotnet QuartzSupervisor.Standalone.dll --Api https://orders.example/quartz-api
```

Pour une API, fournissez le jeton via la variable d’environnement `Token`. Pour plusieurs API, configurez par exemple `Apis__orders__Url`, `Apis__orders__Token`, `Apis__stock__Url` et `Apis__stock__Token`, puis lancez l’observateur sans `--Api`. Utilisez HTTPS pour chaque service distant. Les jetons restent côté serveur. Les paramètres `--Logs:MinimumLevel Warning` et `--Logs:Enabled false` permettent de limiter les journaux.

Le mode autonome est réservé à un opérateur local. Pour un accès partagé, intégrez le tableau de bord à votre application ASP.NET Core et configurez vos politiques d’accès avant d’activer les commandes.

[Installation dans une API](https://github.com/nathan5580/QuartzSupervisor#embed-beside-your-scheduler) · [Droits, journaux et compatibilité](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/configuration.md) · [Projet n8](https://n8.lu/fr/apps/quartz-supervisor/)
