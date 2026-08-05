# Enriched Panning — dossier de contexte

Mod Vintage Story qui enrichit l'orpaillage : loot différencié par catégorie géologique, et une structure de sluice en mode rivière (traitement semi-automatique).

Version actuelle : voir `modinfo.json` (0.1.11 au moment de la rédaction).

## Structure du projet

```
modinfo.json                              métadonnées du mod (type "code")
EnrichedPanning.csproj                    projet C#, cible net10.0
src/
  EnrichedPanningModSystem.cs             point d'entrée, enregistre les classes de bloc
  BlockSluice.cs                          interaction (alimenter/retirer/ouvrir), aide HUD
  BlockEntitySluice.cs                    logique : détection d'eau, traitement, inventaire, particules
assets/enrichedpanning/
  patches/pan-loot-by-rockgroup.json      patch JSON du loot de panning (brique 1)
  blocktypes/wood/sluice.json             blocktype du sluice (brique 2+)
  shapes/block/sluice.json                modèle 3D du sluice
  textures/...                            textures copiées en local (voir gotcha domaine plus bas)
  lang/en.json, fr.json                   traductions
```

## Brique 1 — Loot de panning par catégorie géologique

Patch JSON pur (`assets/enrichedpanning/patches/pan-loot-by-rockgroup.json`), pas de code.

- Remplace la clé unique vanilla `@(sand|gravel|sandwavy)-.*` de `game:blocktypes/wood/pan.json` par 3 clés, une par profil géologique (igné / sédimentaire / métamorphique), couvrant les 14 roches du jeu.
- Chaque profil a : un socle commun (cailloux locaux, engrenage rouillé, pièces métal, débris de ruines — taux vanilla conservés), un silex redistribué par profil, et 3-4 items spécifiques au profil (cuivre natif, étain/cassitérite, or, limonite/hématite, argile, graphite selon le profil).
- Réutilisé tel quel par le sluice (voir brique 2) : le C# relit cette même table au lieu d'en définir une seconde.

## Brique 2 — Sluice (mode rivière)

Bloc + BlockEntity en C#. Se pose dans un courant d'eau, alimenté en sable/gravier, traite automatiquement, dépose le loot dans un coffre collecteur intégré.

**Détection d'eau** : lit la couche fluide (`BlockLayersAccess.Fluid`) à la position du bloc, vérifie `IBlockFlowing` + `!IsStill` + `LiquidCode == "water"`, puis compare le vecteur de courant (`GetPushVector`) à la direction requise (opposée à la face du crible, variant `side`) — exige un flux majoritairement droit (composante latérale < 35% de la composante axiale).

**Timing** : 2.55s par cycle (3.4s du panning manuel × 0.75, cf. `BlockPan.OnHeldInteractStop`), un seul jet par cycle via le même algorithme shuffle-puis-premier-succès que `BlockPan.CreateDrop`.

**Orientation** : variant `side` (nord/est/sud/ouest) via le behavior vanilla `HorizontalOrientable`, mesh rotaté via `rotateYByType`. Le crible fait face à `side`, l'eau doit couler dans le sens opposé.

**Interaction** (`BlockSluice.OnBlockInteractStart`) :
- Ctrl+clic droit sur le corps → retire tout le matériau stocké
- Clic droit + sable/gravier en main sur le corps → alimente
- Tout le reste (mains vides, autre objet, ou clic sur le coffre) → ouvre l'inventaire du coffre

**Deux zones de sélection** (`collisionSelectionBoxes` dans le blocktype) : index 0 = corps (alimentation), index 1 = coffre collecteur (ouverture). L'ordre du tableau JSON définit l'index.

**Inventaire** : `BlockEntitySluice` hérite de `BlockEntityOpenableContainer`, 8 emplacements. Coffre plein → le loot est éjecté au sol à côté plutôt que perdu silencieusement (comportement à reconfirmer avec l'utilisateur si pas satisfaisant).

**Particules** : en cours d'ajustement — poussière `SimpleParticleProperties` avec `WindAffectednes`, vélocité dominée par la direction du courant (voir gotcha "vélocité constante" plus bas).

**Animation d'ouverture du coffre** : retirée pour l'instant (`entityBehaviors: Animatable` commenté dans le blocktype) — le modèle fourni n'était pas encore propre, à refaire plus tard.

## Gotchas découverts (à ne pas re-découvrir la prochaine fois)

1. **Préfixe de domaine incohérent selon le sous-système.** Le champ `"file"` d'un patch JSON (`op: add/remove`) ne supporte PAS le préfixe `domaine:` de façon fiable — il faut placer le fichier de patch physiquement dans le domaine cible. À l'inverse, les références de texture/shape (`"texture": "domaine:chemin"`) supportent bien le préfixe cross-domaine. Ne pas supposer qu'une convention vue à un endroit s'applique partout.

2. **Le domaine réel de `pan.json` est `game`, pas `survival`**, même s'il est physiquement rangé sous `assets/survival/blocktypes/`. Vérifié empiriquement via deux mods tiers (`expanded_matter`, `BetterRuins`) qui patchent ce même fichier avec `"file": "game:blocktypes/wood/pan.json"`.

3. **`BlockEntityOpenableContainer` ne nettoie pas `invDialog` à la fermeture.** Seules ses sous-classes plus riches (`BlockEntityGenericContainer`) le font dans leur propre `OnInvClosed`. Sans ce nettoyage, `invDialog` reste non-null après un Échap, et la requête d'ouverture suivante tombe dans la branche "déjà ouvert, donc fermer" du moteur au lieu d'ouvrir → bug du double-clic. Fix : nettoyer `invDialog` nous-mêmes dans notre propre handler `OnInventoryClosed`.

4. **`FromTreeAttributes` s'exécute avant `Initialize()` au chargement d'un chunk depuis le disque.** Si l'inventaire n'est créé que dans `Initialize`, `base.FromTreeAttributes` (qui accède à `Inventory`) plante en NullReferenceException, et le jeu jette le BlockEntity entier (perte de son contenu) à chaque redémarrage. Fix : créer l'inventaire paresseusement en tout début de `FromTreeAttributes` aussi (même garde que `BlockEntityGenericContainer`).

5. **Magnitudes réelles de `pushVector`** (dans les blocktypes d'eau vanilla) : `water.json` = 0.0015 par axe, `rapidwater.json` = 0.004. Un seuil de détection de courant "qui a l'air raisonnable" sans vérifier ces valeurs (ex: 0.05f) rejette silencieusement TOUT courant réel. Toujours vérifier les vraies valeurs JSON plutôt que deviner un ordre de grandeur.

6. **`quantityframes` d'une animation de shape doit être strictement supérieur à l'indice de la dernière keyframe.** Une keyframe à la frame 21 avec `quantityframes: 21` lève `Invalid animation... QuantityFrames always must be higher than frame number` — silencieusement à chaque frame de rendu (pas un crash, juste un log d'erreur en boucle et un rendu cassé).

7. **Ne pas injecter un décalage de vélocité fixe indépendant de l'orientation** pour un effet qui doit suivre une direction dynamique (ex: sens du courant) — ça produit un biais latéral constant qui domine visuellement la direction voulue. Calculer la vélocité de base à partir du vecteur de direction réel, puis n'ajouter qu'un jitter symétrique en plus.

8. **Sneak(shift)+clic droit avec un bloc en main est un signal vanilla réservé** ("pose ce bloc directement"), pas disponible comme raccourci libre pour une interaction custom — testé, ça pose un bloc bugué au lieu d'exécuter notre logique.

## Non résolu / à surveiller

- **Textes du HUD d'interaction flottant** (`GetPlacedBlockInteractionHelp`) affichent la clé de langue brute (`enrichedpanning-sluice-feed`) au lieu du texte traduit, malgré des clés lang.json valides et un format identique à un mod tiers fonctionnel (CarryOn). Un diagnostic (`Lang.Get` loggé au chargement du bloc) a été ajouté dans `BlockEntitySluice.Initialize` pour isoler si c'est un problème de chargement de lang en général ou spécifique à ce widget HUD — pas encore de résultat confirmé.
- **Particules** : vélocité corrigée (voir gotcha 7) mais pas encore revérifiée visuellement par l'utilisateur.
- **Comportement coffre plein** : éjection au sol par défaut, jamais explicitement confirmé comme le comportement désiré par rapport à une alternative (mettre le traitement en pause).

## Méthode de test (pas de client graphique disponible)

Impossible de piloter le client Vintage Story depuis cet environnement. Vérification systématique :
1. `dotnet build EnrichedPanning.csproj` — doit être sans erreur.
2. Copier `EnrichedPanning.dll` + `modinfo.json` + `assets/` dans un dossier de test isolé (`--dataPath` custom).
3. Lancer `VintagestoryServer.exe --dataPath <test>` en headless, vérifier l'absence d'exception dans `Logs/server-main.log`, confirmer `Dedicated Server now running`.
4. Toujours tuer le processus et nettoyer le dossier de test après (`Stop-Process -Force`).

Ça valide le chargement et l'absence de crash, mais **pas le rendu visuel côté client** (textures, particules, HUD, animations) — ces aspects nécessitent un retour de l'utilisateur, idéalement avec le fichier `client-main.log` (`%appdata%\stellarclient\profiles\e856099f-c216-496b-834f-828712be8495\data\Logs\client-main.log`) en cas de problème visuel.

## Process de livraison

À chaque changement : incrémenter le patch de version dans `modinfo.json`, rebuild, tester en headless (étape ci-dessus), reconditionner en zip nommé `enrichedpanning_<version>.zip`, retirer l'ancien zip du dossier Mods du client (`%appdata%\stellarclient\profiles\e856099f-c216-496b-834f-828712be8495\data\Mods`), déposer le nouveau.
