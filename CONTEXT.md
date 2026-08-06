# Enriched Panning — dossier de contexte

Mod Vintage Story qui enrichit l'orpaillage : loot différencié par catégorie géologique (applicable à la fois au panning manuel et au sluice), et une structure de sluice en mode rivière (traitement semi-automatique, sans coffre, craftable directement en bloc posable).

Version actuelle : voir `modinfo.json` (0.1.15 au moment de la rédaction).

## Structure du projet

```
modinfo.json                              métadonnées du mod (type "code")
EnrichedPanning.csproj                    projet C#, cible net10.0
src/
  EnrichedPanningModSystem.cs             point d'entrée, enregistre les classes de bloc et de block entity
  BlockSluice.cs                          placement (contrainte bout de courant), interaction (alimenter), aide HUD
  BlockEntitySluice.cs                    logique : détection d'eau, vitesse par palier, traitement, particules, rendu (mesh + texture métal + couches du rebord)
  BlockHandPan.cs                         override de game:pan-wooden (panning manuel), applique le modificateur de catégorie de loot
  PanningLootCategories.cs                classificateur statique (gros rebut / minerai) -> multiplicateur selon la méthode (main vs sluice)
assets/enrichedpanning/
  patches/pan-loot-by-rockgroup.json      patch JSON du loot de panning (brique 1), lu par les deux méthodes
  patches/pan-wooden-class-override.json  patch JSON qui bascule la classe de game:pan-wooden vers BlockHandPan
  blocktypes/wood/sluice.json             blocktype du sluice (une seule collisionSelectionBox, pas de coffre)
  shapes/block/sluice.json                modèle 3D du sluice (crible, rebord d'alimentation intégré, riffles)
  recipes/grid/sluice-metal-parts.json    recette de craft qui produit le bloc sluice directement
  textures/...                            textures copiées en local (voir gotcha domaine plus bas)
  lang/en.json, fr.json                   traductions
```

## Brique 1 — Loot de panning par catégorie géologique

Patch JSON pur (`assets/enrichedpanning/patches/pan-loot-by-rockgroup.json`), pas de code.

- Remplace la clé unique vanilla `@(sand|gravel|sandwavy)-.*` de `game:blocktypes/wood/pan.json` par 3 clés, une par profil géologique (igné / sédimentaire / métamorphique), couvrant les 14 roches du jeu.
- Chaque profil a : un socle commun (cailloux locaux, engrenage rouillé, pièces métal, débris de ruines — taux vanilla conservés), un silex redistribué par profil, et 3-4 items spécifiques au profil (cuivre natif, étain/cassitérite, or, limonite/hématite, argile, graphite selon le profil).
- Réutilisée par les deux méthodes : `BlockEntitySluice.LoadPanningDropsTable` (lit `game:pan-wooden`) et `BlockHandPan.OnLoaded` (lit ses propres `Attributes["panningDrops"]`, patchés sur le même bloc) rechargent chacun la même table depuis le JSON patché, chacun avec son propre domaine de résolution (`enrichedpanning-sluice` / `enrichedpanning-handpan`) pour ne pas se marcher dessus sur les `PanningDrop.Resolve` en cache.
- **`PanningLootCategories`** (statique, pas de state) catégorise ensuite les codes de drop en deux groupes (gros rebut : `gear-rusty`/`metal-scraps`/`metal-parts` ; minerai : nuggets/argile/graphite) et retourne un multiplicateur selon `PanningMethod.Hand` (favorise le gros rebut, x1.5/x0.7) ou `PanningMethod.Sluice` (favorise le minerai, x1.5/x0.7 inversé) — la table de base ne change jamais, seul le multiplicateur appliqué au moment du tirage diffère.

## Brique 2 — Panning manuel (BlockHandPan)

`assets/enrichedpanning/patches/pan-wooden-class-override.json` bascule la classe de `game:blocktypes/wood/pan.json` de `BlockPan` vers `BlockHandPan` (classe custom qui hérite de `BlockPan`).

- `CreateDrop` est **private** dans `BlockPan` vanilla → impossible de l'overrider proprement. `OnHeldInteractStop` est donc entièrement réimplémenté (seuil 3.4s, `RemoveMaterial`, `ConsumeSaturation(4f)`) avec une nouvelle méthode `CreateDropWithMethodModifier` qui applique `PanningLootCategories.GetMultiplier(..., PanningMethod.Hand)` en plus du `DropModbyStat` vanilla.
- Tout le reste (`OnHeldInteractStart/Step/Cancel`, `TryTakeMaterial`, `IsPannableMaterial`) reste hérité tel quel de `BlockPan`.
- Le champ `sound` (effet sonore du panning) est private côté vanilla → pas de coupure immédiate au relâchement anticipé ; le son (one-shot, `ShouldLoop=false`) finit juste de jouer seul. Cosmétique, sans impact fonctionnel.
- Parité volontaire avec vanilla : filtrage `loreContent` (retire les drops `ManMade` si la config monde le désactive) et logging `Api.World.Logger.Error(...)` en cas d'échec de résolution d'un code de drop — les deux ajoutés après coup (commit `0a1956f`) pour ne pas diverger silencieusement du comportement vanilla.

## Brique 3 — Sluice (mode rivière)

Bloc + BlockEntity en C#. Se pose obligatoirement au bout d'un courant d'eau, alimenté d'un bloc de sable/gravier à la fois, traite automatiquement charge par charge, dépose le loot au sol à la sortie (plus de coffre collecteur).

**Placement (`BlockSluice.CanPlaceBlock`)** : trois vérifications indépendantes, chacune avec son propre `failureCode`/message :
1. `requiresflowingwater` — la couche fluide à la position visée doit être `IBlockFlowing`, pas `IsStill`, pas de la lave, `LiquidCode == "water"`.
2. `requiresstreamtip` — `LiquidLevel != 1` rejette : le niveau descend de 7 (source) à 1 en s'éloignant de la source (`BlockBehaviorFiniteSpreadingLiquid`), donc `LiquidLevel == 1` est le tout dernier bloc que le moteur posera en s'éloignant — exactement le bout du courant qu'on veut imposer.
3. `requiresstraightflow` — le push vector doit être dominé par un axe (seuils calibrés sur les vraies magnitudes vanilla, voir gotcha ci-dessous). Vérification direction-agnostique à ce stade (l'orientation finale du bloc n'est pas encore résolue par `HorizontalOrientable`) ; la vérification *avec* la face du crible se refait à l'exécution dans `BlockEntitySluice.GetFlowSpeedMultiplier`.

**Détection d'eau et vitesse (`BlockEntitySluice.GetFlowSpeedMultiplier`)** : relit la couche fluide à chaque tick (500ms), même logique que le placement mais avec la face du crible (variant `side`) prise en compte pour exiger un flux qui rentre par le crible et sort par la sortie. Retourne `null` si pas de courant valide, sinon un multiplicateur par palier : magnitude de push ≤ 0.0025 → x1.5 (courant classique), > 0.0025 → x1.75 (courant rapide). Le cycle de référence est `ManualPanningSeconds = 3.4f` (celui du panning manuel) divisé par ce multiplicateur.

**Orientation** : variant `side` (nord/est/sud/ouest) via `HorizontalOrientable`, mesh rotaté via `rotateYByType` (blocktype) et manuellement en C# pour le mesh custom (`OnTesselation`) et les offsets de particules/couches.

**Interaction (`BlockSluice.OnBlockInteractStart`)** :
- Clic droit avec sable/gravier pannable en main → `TryAddMaterial` : le rebord ne tient qu'UN SEUL block-item à la fois, refusé si déjà occupé (même partiellement consommé). Un ajout accepté clone la stack entrante à `ChargesPerBlock = 8` (le bloc entier vaut 8 charges de traitement, plus d'unités incrémentales) et retire 1 exemplaire de la main du joueur.
- Plus aucune récupération manuelle : `TryRemoveMaterial` et l'interaction ctrl+clic droit ont été retirées — le matériau stocké ne part qu'en étant consommé charge par charge par `ProcessOneUnit`.
- Une seule zone de sélection dans le blocktype (`collisionSelectionBoxes`, un seul élément) — plus de distinction coffre/corps, plus de branche "ouvrir un inventaire".

**Traitement (`ProcessOneUnit`)** : même algorithme shuffle-puis-premier-succès-avec-roll que `BlockPan.CreateDrop`, mais lit `dropsBySourceMat` (chargé depuis `game:pan-wooden`) et applique `PanningLootCategories.GetMultiplier(drop.Code, PanningMethod.Sluice)` sur la chance avant le tirage. Consomme 1 charge de `storedMaterial.StackSize` par cycle réussi ; quand `StackSize` atteint 0, `storedMaterial` repasse à `null` et le rebord est de nouveau libre pour un nouveau block-item.

**Sortie du loot (`SpawnLootAtOutlet`)** : dépose l'`ItemStack` au sol à la position opposée à la face du crible (`GetIntakeFacing().Opposite`) si cette case est remplaçable ; sinon fallback sur la position du bloc lui-même, décalée à `y+0.95` (au-dessus de la propre collision box du sluice — `y+0.3` initial atterrissait *dans* la box et coinçait visuellement l'item, corrigé par `04b13ca`).

**Rendu (`OnTesselation`)** :
- Le `Shape` du bloc (`shapes/block/sluice.json`) est parsé une seule fois et mis en cache via `ObjectCacheUtil.GetOrCreate` (clé `"enrichedpanning-sluice-shape"`) — partagé entre toutes les instances.
- `SluiceMetalTextureSource` (classe interne) substitue la texture `#metal` par `metalTexturePath` (attribut par-instance, voir brique 4) ; tout le reste retombe sur la texture source par défaut du bloc. Pattern identique à celui utilisé par `BlockEntityGenericTypedContainer` pour ses propres textures par-instance.
- `AddStoredMaterialLayers` rend `storedMaterial.StackSize` couches empilées (1 charge restante = 1 couche, jusqu'à `ChargesPerBlock = 8`) sur le rebord d'alimentation (`feed_ledge_floor`), en réutilisant le mesh par défaut du bloc stocké, aplati (`Scale(..., 0.08f, ...)`) et translaté verticalement par couche.
- **Tradeoff perf assumé** : contrairement au `Shape` (caché), les meshes des couches sont reconstruits à chaque `MarkDirty(true)` — pas de cache, car un cache correct devrait invalider sur `metalTexturePath` ET sur l'identité/quantité de `storedMaterial` simultanément. Acceptable tant que peu de sluices sont actifs/visibles en même temps ; à revoir si ça remonte en profiling.

**Particules** : poussière `SimpleParticleProperties`, `WindAffectednes` bas (0.2, voir gotcha vélocité/vent), vélocité dominée par la direction du courant (voir gotcha vélocité constante plus bas), colorée selon `storedMaterial`.

## Brique 4 — Craft du sluice (sortie bloc directe)

Plus d'item intermédiaire ni de classe custom pour faire le pont craft -> pose : la recette produit directement le bloc `enrichedpanning:sluice-north`, et le moteur de craft vanilla sait déjà transformer un output de type `"block"` en itemstack posable (convention standard, aucune classe `Item` custom n'est nécessaire). Le blocktype du sluice garde par ailleurs son propre `creativeinventory` (`{ "general": ["*-north"], "items": ["*-north"], "tools": ["*-north"] }` dans `assets/enrichedpanning/blocktypes/wood/sluice.json`) — un joueur en creative peut donc toujours poser le bloc brut directement, en plus du chemin craft. Dans ce cas, `metalTexturePath` retombe sur `DefaultMetalTexturePath` (pas d'attribut `textures.metal` sur l'itemstack posé).

- **Recette (`recipes/grid/sluice-metal-parts.json`)** : résine + scie (outil) + planches + plaque métal (`metalplate-*`, wildcard nommé `metal`), sortie `type: "block", code: "enrichedpanning:sluice-north"` avec `output.attributes.textures.metal = "block/metal/ingot/{metal}"` — le `{metal}` est substitué par le moteur de craft avec le nom réel du métal utilisé (via `"name": "metal"` sur l'ingrédient `M`). Le joueur pose ensuite normalement ce bloc-item craft comme n'importe quel bloc (contraintes de placement de la brique 3 inchangées).
- **Persistance de la texture (`BlockEntitySluice.OnBlockPlaced`)** : lit `byItemStack.Attributes.GetTreeAttribute("textures").GetString("metal")` et le stocke dans `metalTexturePath` (persisté via `ToTreeAttributes`/`FromTreeAttributes`), avec fallback sur `DefaultMetalTexturePath = "block/metal/ingot/leadsolder"` si l'item n'a pas cet attribut (ex: sluice posé en creative sans passer par le craft). Ce mécanisme (attribut baked sur l'itemstack craft, lu à la pose) est inchangé par rapport à avant — seul le chemin pour amener le joueur jusqu'à cet appel de `OnBlockPlaced` a changé (placement de bloc standard au lieu du `TryPlaceBlock` explicite d'un item custom).

## Gotchas découverts (à ne pas re-découvrir la prochaine fois)

1. **Préfixe de domaine incohérent selon le sous-système.** Le champ `"file"` d'un patch JSON (`op: add/remove/replace`) ne supporte PAS le préfixe `domaine:` de façon fiable — il faut placer le fichier de patch physiquement dans le domaine cible. À l'inverse, les références de texture/shape (`"texture": "domaine:chemin"`) supportent bien le préfixe cross-domaine. Ne pas supposer qu'une convention vue à un endroit s'applique partout.

2. **Le domaine réel de `pan.json` est `game`, pas `survival`**, même s'il est physiquement rangé sous `assets/survival/blocktypes/`. Vérifié empiriquement via deux mods tiers (`expanded_matter`, `BetterRuins`) qui patchent ce même fichier avec `"file": "game:blocktypes/wood/pan.json"`.

3. **`BlockEntityOpenableContainer` ne nettoie pas `invDialog` à la fermeture.** Obsolète pour ce mod (le sluice n'hérite plus de `BlockEntityOpenableContainer` depuis le retrait du coffre collecteur), mais gardé en mémoire si un futur inventaire est réintroduit : seules les sous-classes plus riches (`BlockEntityGenericContainer`) nettoient `invDialog` dans leur propre `OnInvClosed`. Sans ce nettoyage, la requête d'ouverture suivante tombe dans la branche "déjà ouvert, donc fermer" du moteur au lieu d'ouvrir → bug du double-clic.

4. **`FromTreeAttributes` s'exécute avant `Initialize()` au chargement d'un chunk depuis le disque.** Si un état ne peut être résolu qu'après `Initialize` (ex: un inventaire), `base.FromTreeAttributes` plante en NullReferenceException et le jeu jette le BlockEntity entier (perte de son contenu) à chaque redémarrage. `BlockEntitySluice` n'a plus d'inventaire donc n'est plus directement exposé, mais `storedMaterial` reste résolu correctement dans `FromTreeAttributes` via `ResolveBlockOrItem(worldForResolving)` (qui ne dépend pas d'`Initialize`) — rester vigilant si un futur champ dépend d'un état construit dans `Initialize`.

5. **Magnitudes réelles de `pushVector`** (dans les blocktypes d'eau vanilla) : `water.json` = 0.0015 par axe, `rapidwater.json` = 0.004 par axe. Un seuil de détection de courant "qui a l'air raisonnable" sans vérifier ces valeurs (ex: 0.05f) rejette silencieusement TOUT courant réel. Ces deux valeurs sont maintenant dupliquées à trois endroits (`BlockSluice.CanPlaceBlock`, `BlockEntitySluice.GetFlowSpeedMultiplier` pour la validité, et son propre calcul du palier de vitesse) — vérifié intentionnel (commit `83ed4d4`), pas une duplication oubliée. Toujours vérifier les vraies valeurs JSON plutôt que deviner un ordre de grandeur si ces fichiers vanilla changent un jour.

6. **`quantityframes` d'une animation de shape doit être strictement supérieur à l'indice de la dernière keyframe.** Une keyframe à la frame 21 avec `quantityframes: 21` lève `Invalid animation... QuantityFrames always must be higher than frame number` — silencieusement à chaque frame de rendu (pas un crash, juste un log d'erreur en boucle et un rendu cassé). Non-applicable au sluice actuel (plus d'animation d'ouverture de coffre), gardé si une animation est réintroduite plus tard.

7. **Ne pas injecter un décalage de vélocité fixe indépendant de l'orientation** pour un effet qui doit suivre une direction dynamique (ex: sens du courant) — ça produit un biais latéral constant qui domine visuellement la direction voulue. Calculer la vélocité de base à partir du vecteur de direction réel, puis n'ajouter qu'un jitter symétrique en plus.

8. **Sneak(shift)+clic droit avec un bloc en main est un signal vanilla réservé** ("pose ce bloc directement"), pas disponible comme raccourci libre pour une interaction custom — testé, ça pose un bloc bugué au lieu d'exécuter notre logique.

9. **`CreateDrop` est `private` dans `BlockPan` vanilla**, donc `BlockHandPan.OnHeldInteractStop` est une réimplémentation complète, pas un override piecemeal. Risque de désynchronisation si le jeu met à jour `BlockPan` : le seuil `3.4f`, l'appel `RemoveMaterial(slot)` et `ConsumeSaturation(4f)` doivent rester en phase avec la version vanilla à chaque mise à jour du jeu — pas de garde-fou automatique (pas d'héritage réel du comportement, juste de la classe).

10. **Deux bugs JSON silencieux trouvés uniquement par le test headless de la Task 16, invisibles à `dotnet build`** (aucun des deux ne casse le chargement ni ne produit de warning "shape not found" attendu — les deux étaient de vraies erreurs de contenu) :
    - `recipes/grid/sluice-metal-parts.json` utilisait `/` comme séparateur de ligne dans `ingredientPattern` (`"WSW/PMP/PPP"`). Le format vanilla attend une **virgule** (`"WSW,PMP,PPP"`, voir n'importe quelle recette vanilla, ex. `assets/survival/recipes/grid/anchor.json`) — avec `/`, le moteur traite toute la chaîne comme une seule ligne trop longue et logue en boucle `Grid Recipe with output '...' has and incorrect ingredient pattern length.` (une fois par combinaison de wildcards testée), sans planter, la recette devenant simplement injouable.
    - `itemtypes/tool/sluice-riffle.json` (fichier depuis supprimé, voir Brique 4 — la recette produit maintenant le bloc directement) déclarait `"textures": { "metal": "block/metal/ingot/leadsolder", ... }` avec des **chaînes brutes**. Le désérialiseur d'itemtype attend un objet `CompositeTexture` (au minimum `{ "base": "chemin" }`, voir n'importe quel itemtype vanilla avec des textures, ex. `assets/survival/itemtypes/resource/burnedbrick.json`) — une chaîne brute lève une `ArgumentException` interceptée par le moteur ("*Will ignore most of the attributes*"), ce qui invalide silencieusement une bonne partie du reste de l'itemtype (shape, autres attributs). Les deux corrigés dans ce même commit.
    - Leçon : pour tout nouveau fichier JSON de ce genre (recette, itemtype/blocktype), comparer la syntaxe à un fichier vanilla réel du même type avant de supposer un format — ces erreurs ne remontent ni en erreur de build ni en crash serveur, seulement en lignes `[Error]` noyées dans le log au chargement.

## Non résolu / à surveiller

- **Offsets numériques d'`AddStoredMaterialLayers`** (`floorTopY`, `layerHeight = 0.03f`, `ledgeZOffset = -0.71875f`) dérivés des coordonnées du shape mais jamais confirmés visuellement en jeu (voir le commentaire "FIRST-PASS OFFSETS" dans `BlockEntitySluice.cs`). À ajuster après un retour visuel si les couches empilées ne s'alignent pas sur le rebord.
- **Convention de préfixe `placefailure-<code>`** pour les messages d'échec de placement (`requiresflowingwater`, `requiresstreamtip`, `requiresstraightflow`) : le préfixe `placefailure-` est affirmé par la doc du moteur pour l'overlay visuel au clic-échoué, mais jamais confirmé visuellement — seule la clé lang existe et est testée par lecture de code, pas par capture d'écran en jeu.
- **Textes du HUD d'interaction flottant** (`GetPlacedBlockInteractionHelp`) : un ancien diagnostic (`Lang.Get` loggé au chargement) avait été ajouté pour isoler un éventuel bug d'affichage de clé brute au lieu du texte traduit ; ce diagnostic a depuis disparu du code (nettoyage lors du retrait du coffre), sans confirmation explicite que le problème sous-jacent était résolu. La clé `blockhelp-sluice-feed` (seule interaction restante, la récupération manuelle ayant été retirée) existe et est au même format qu'un mod tiers fonctionnel (CarryOn) — a priori bon, mais pas revérifié visuellement depuis.
- **Particules** : vélocité corrigée (voir gotcha 7) mais pas encore revérifiée visuellement par l'utilisateur.
- **Casser un sluice posé détruit le matériau stocké (jusqu'à `ChargesPerBlock = 8` charges restantes) et réinitialise le choix de métal** (retour à `DefaultMetalTexturePath`) — ni `BlockSluice` ni `BlockEntitySluice` ne préservent ces attributs dans le drop. Accepté comme limitation pour cette révision ; implémenter la préservation (via `GetDrops`/`OnBlockBroken`) serait un nouveau périmètre, pas juste un correctif.

## Méthode de test (pas de client graphique disponible)

Impossible de piloter le client Vintage Story depuis cet environnement. Vérification systématique :
1. `dotnet build EnrichedPanning.csproj` — doit être sans erreur.
2. Copier `EnrichedPanning.dll` (sortie dans `bin/`, voir `<OutputPath>` du csproj) + `modinfo.json` + `assets/` dans un dossier de mod isolé (`<dataPath custom>/Mods/<NomDuMod>/`).
3. Lancer `VintagestoryServer.exe --dataPath <dataPath custom>` en headless (le binaire est dans le dossier d'install du jeu, voir `VSGameDir` du csproj), vérifier l'absence d'exception dans `Logs/server-main.log`, confirmer `Dedicated Server now running`.
4. **Ne pas se fier uniquement à l'absence d'exception/crash** : grep aussi les lignes `[Error]`/`[Warning]` du log même quand le serveur démarre normalement — deux bugs JSON réels (recette + itemtype, voir gotcha 10) ne cassaient rien mais logguaient en boucle. Comparer chaque warning/error obtenu à ce qui est *attendu* plutôt que de supposer que "pas de crash" = "propre".
5. Toujours tuer le processus et nettoyer le dossier de test après (`Stop-Process -Force`).

Ça valide le chargement et l'absence de crash/erreur JSON, mais **pas le rendu visuel côté client** (textures, particules, HUD, animations, shapes d'item) — ces aspects nécessitent un retour de l'utilisateur, idéalement avec le fichier `client-main.log` (`%appdata%\stellarclient\profiles\e856099f-c216-496b-834f-828712be8495\data\Logs\client-main.log`) en cas de problème visuel.

## Process de livraison

À chaque changement : incrémenter le patch de version dans `modinfo.json`, rebuild, tester en headless (étape ci-dessus), reconditionner en zip nommé `enrichedpanning_<version>.zip`, retirer l'ancien zip du dossier Mods du client (`%appdata%\stellarclient\profiles\e856099f-c216-496b-834f-828712be8495\data\Mods`), déposer le nouveau.
