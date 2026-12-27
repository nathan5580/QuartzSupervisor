# Quartz Supervisor · démarrage rapide

Décompressez l’archive, puis choisissez l’un des deux exemples. Les applications sont compilées pour le [runtime ASP.NET Core 11](https://dotnet.microsoft.com/fr-fr/download/dotnet/11.0). Le SDK .NET 11 convient aussi.

## Essayer sur un poste local

Le lanceur choisit la langue du navigateur. Les commandes suivantes imposent le français et fonctionnent sur macOS, Windows et Linux, à la racine du dossier décompressé.

| Commande | Démonstration |
| --- | --- |
| `dotnet QuartzSupervisor.Demo.dll demo fr` | Un tableau de bord intégré et quatre tâches Quartz 4 |
| `dotnet QuartzSupervisor.Demo.dll multi fr` | Deux API distinctes, Quartz 3 avec commandes pour `stock` et Quartz 4 en lecture seule pour `orders` |

Sur macOS, ouvrez `Demo.command` ou `Multi-API.command`. Sur Windows, ouvrez `Demo.cmd` ou `Multi-API.cmd`. Sur macOS et Linux, vous pouvez aussi utiliser `bash launch.sh demo fr` et `bash launch.sh multi fr`.

Le terminal affiche le lien local avec un port libre. Le navigateur s’ouvre automatiquement sur Mac et Windows, sauf si vous définissez `QS_OPEN=0`. Ajoutez `--check` à la commande pour vérifier le démarrage puis arrêter les services. Le mode multi-API crée deux jetons éphémères en mémoire. Les exemples autorisent les commandes anonymes et doivent rester sur votre poste.

Dans la démo simple, lancez `daily-summary` depuis **Tâches**. Ouvrez **Accueil** pour suivre sa progression. Basculez le graphique entre le nombre d’exécutions et la durée p95. Cliquez sur une barre pour explorer la période correspondante. La tâche `validation-example` échoue volontairement pour illustrer le diagnostic.

Avec les deux API, mettez `stock` en veille et vérifiez que `orders` continue à fonctionner. Les deux planificateurs portent le même nom. Arrêtez tous les processus de démonstration avec **Ctrl+C**.

## Connecter vos propres services

Une API Quartz.NET 4 peut exposer l’API HTTP officielle. Un service Quartz.NET 3 peut exposer le connecteur `QuartzSupervisor.Quartz3`. L’URL doit inclure le préfixe de la route. L’observateur autonome démarre en lecture seule à [cette adresse locale](http://127.0.0.1:5210/).

```sh
bash launch.sh viewer --api https://orders.example/quartz-api
```

Sur Windows ou sans Bash, lancez la DLL depuis son dossier.

```sh
cd Standalone
dotnet QuartzSupervisor.Standalone.dll --api https://orders.example/quartz-api
```

Pour une API, fournissez le jeton via la variable d’environnement `Token`. Pour plusieurs API, configurez par exemple `Apis__orders__Url`, `Apis__orders__Token`, `Apis__stock__Url` et `Apis__stock__Token`, puis lancez l’observateur sans `--Api`. Utilisez HTTPS pour chaque service distant. Les jetons restent côté serveur. Les paramètres `--Logs:MinimumLevel Warning` et `--Logs:Enabled false` permettent de limiter les journaux.

Le mode autonome est réservé à un opérateur local. Pour un accès partagé, intégrez le tableau de bord à votre application ASP.NET Core et configurez vos politiques d’accès avant d’activer les commandes.

[Installation dans une API](https://github.com/nathan5580/QuartzSupervisor#embed-beside-your-scheduler) · [Droits, journaux et compatibilité](https://github.com/nathan5580/QuartzSupervisor/blob/main/docs/configuration.md) · [Projet n8](https://n8.lu/fr/apps/quartz-supervisor/)
