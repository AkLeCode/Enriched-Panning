# Révision majeure du sluice — conception

Date : 2026-08-05
Statut : validé par l'utilisateur en brainstorming, prêt pour plan d'implémentation.

## Contexte

`BlockSluice`/`BlockEntitySluice` existent déjà (voir `CONTEXT.md`) avec un coffre collecteur (GUI, inventaire 8 slots), une détection d'eau au tick, un cycle de traitement fixe (2.55s = 3.4s panning manuel × 0.75), et une table de loot par catégorie géologique déjà en place (`assets/enrichedpanning/patches/pan-loot-by-rockgroup.json`, patchant `game:blocktypes/wood/pan.json`).

Ce document remplace les prompts précédents sur l'eau en mouvement et l'animation du coffre. Le système de coffre/inventaire est abandonné. Trois fichiers de référence ont servi d'entrée : `sluice-valide.json` (nouveau shape, sans coffre, avec rebord d'alimentation intégré `feed_ledge_floor`), `recipe-sluice-metal-parts.json` (craft de l'item `sluice-riffle`), `loot-tables-complete.md` (valeurs finales par profil géologique × méthode).

## Mécaniques moteur déjà exploitables (pas de détection maison)

- **Étendue d'une source d'eau** : `Block.LiquidLevel` (0-7), stocké dans le variant du bloc d'eau. Source immobile = 7. `BlockBehaviorFiniteSpreadingLiquid` décrémente de 1 à chaque étape de propagation ; au-delà de `LiquidLevel == 1`, rien n'est posé. **Le bout du courant = un bloc d'eau non-immobile avec `LiquidLevel == 1`**, lisible via `blockAccessor.GetBlock(pos, BlockLayersAccess.Fluid).LiquidLevel`.
- **Vitesse du courant** : déjà distinguée au niveau JSON vanilla — `water.json` (classique) : pas de `flowSpeed` (défaut 1), magnitude `pushVector` ≈ 0.0015/axe. `rapidwater.json` (rapide) : `flowSpeed: 2`, magnitude ≈ 0.004/axe. Le sluice actuel lit déjà `GetPushVector` pour valider la direction ; sa magnitude (composante `forward` déjà calculée) sert aussi de palier de vitesse, seuil médian `forward > 0.0025` ⇒ rapide. Ce seuil est un point de départ à ajuster en testant, comme les modificateurs de loot (cf. `loot-tables-complete.md`), pas une valeur figée.

## Changements

### 1. Retrait complet du coffre

- `BlockEntitySluice` n'hérite plus de `BlockEntityOpenableContainer`. Suppression de `Inventory`, `InventoryClassName`, `OnMyInventoryClosed`, `OnPlayerRightClick` (ouverture GUI), `CollectorSlots`.
- `BlockSluice.OnBlockInteractStart` : suppression de `CollectorBoxIndex` et de la branche "sinon → ouvre le coffre". Seules restent : ctrl+clic droit sur le corps → retire le matériau stocké ; clic droit avec matériau pannable en main → alimente.
- Blocktype (`assets/enrichedpanning/blocktypes/wood/sluice.json`) : `collisionSelectionBoxes` passe à une seule box (plus de distinction box 0/1). Suppression de la ligne `Animatable` déjà commentée. Le shape source (`sluice-valide.json`) n'a plus `collector_chest_base`/`collector_chest_lid`.

### 2. Contrainte de placement

`BlockSluice` override la validation de placement (`CanPlaceBlock`/équivalent). Conditions requises à la position visée, lues sur la couche fluide :
- Implémente `IBlockFlowing`, `!IsStill`, `LiquidCode == "water"`.
- `LiquidLevel == 1` (bout du courant, pas n'importe où dans le cours d'eau).
- Alignement directionnel déjà existant (`forward > seuil`, `|lateral| < 0.35 × forward` par rapport à `GetIntakeFacing().Opposite`).

Échec → refus de pose avec un message distinct selon la raison (pas d'eau qui coule / mauvaise orientation / pas le bout du courant). Vérifié uniquement à la pose ; le tick de traitement continue de vérifier seulement "eau qui coule dans le bon sens" comme aujourd'hui — pas de retrait forcé si la source s'étend plus tard.

### 3. Vitesse recalée

`RiverModeProcessingSeconds` n'est plus une constante fixe. `cycleSeconds = ManualPanningSeconds / speedMultiplier` où `speedMultiplier` vaut :
- `1.5` si le courant à la position du sluice est classique (magnitude `pushVector` proche de 0.0015, `forward ≤ 0.0025`).
- `1.75` si c'est une source rapide (`forward > 0.0025`).

Remplace le facteur fixe `× 0.75` actuel.

### 4. Modificateur de loot main / sluice

La table JSON (`pan-loot-by-rockgroup.json`) **reste inchangée** — valeurs "base" neutres. Une classification statique (nouvelle méthode/classe, ex. `PanningLootCategories.GetCategory(string code)`) associe chaque code d'item/bloc de la table à une catégorie :

| Catégorie | Items | Modif. main | Modif. sluice |
|---|---|---|---|
| BigJunk | engrenage rouillé, morceau de métal, pièce de métal | ×1.5 | ×0.7 |
| Mineral | cuivre natif, cassiterite, or natif, limonite, hématite, argile, graphite | ×0.7 | ×1.5 |
| Neutral | cailloux, silex, engrenage temporel, vêtements décoratifs, cylindre d'accordage, tout item non listé | ×1 | ×1 |

Chaque méthode applique son multiplicateur au moment du tir (`Rand.NextDouble() < chance.nextFloat() * categoryMultiplier`), jamais en modifiant la table.

- **Sluice** : `ProcessOneUnit` applique le multiplicateur avant le roll — changement localisé.
- **Main (vanilla `BlockPan`)** : patch JSON (`op: replace` sur `/class` de `game:pan-wooden`) vers une nouvelle classe `BlockHandPan : BlockPan`, enregistrée dans `EnrichedPanningModSystem`. `CreateDrop` étant privée côté vanilla, `BlockHandPan` réimplémente entièrement `OnHeldInteractStart`/`OnHeldInteractStop` (logique portée du vanilla décompilé : `FeetInLiquid`, timer 3.4s, consommation de saturation, retrait de matériau) avec le multiplicateur inséré dans la boucle de tir. **Risque assumé et documenté** : à resynchroniser si une future version du jeu change `BlockPan`.

### 5. Rebord d'alimentation intégré (remplace le bloc support séparé abandonné)

Tout est géré dans `BlockEntitySluice`/`BlockSluice` — pas de détection de bloc voisin, pas de seconde block entity.

- **Capacité** : `MaxStoredUnits = 16`.
- **Ajout** (`TryAddMaterial`, clic droit avec matériau pannable) : ajoute exactement **1 unité par clic**, quelle que soit la taille du stack en main (le surplus est ignoré, jamais consommé) ; refuse silencieusement si déjà à 16.
- **Retrait** (`TryRemoveMaterial`, ctrl+clic droit) : retire la totalité du matériau restant en un coup, rend un itemstack de la quantité exacte alors stockée.
- **Rendu par couches — granularité 1:1** : `layerCount = storedUnits` (pas de regroupement en bandes), jusqu'à 16 couches. Mesh généré dynamiquement (empile des copies du mesh de l'item stocké sur `feed_ledge_floor`, principe du ground storage vanilla), pas de nouvelles variantes de shape/bloc. Mis à jour à chaque ajout, chaque cycle de traitement, et au ctrl+clic.
- **Consommation** : chaque cycle de traitement réussi consomme exactement 1 couche/unité, jusqu'à épuisement (`hasMaterial` redevient faux, cycle s'arrête comme aujourd'hui).

### 6. Drop au sol côté sortie

Remplace le dépôt en inventaire. À chaque cycle réussi, le loot produit est spawné comme un jet d'item classique (petite impulsion physique) à `Pos` décalé vers `GetIntakeFacing().Opposite` — la même direction déjà validée pour l'écoulement (le bout ouvert, opposé au crible d'entrée). Si la position cible est obstruée, repli sur la logique déjà existante pour l'ancien cas "coffre plein" (recherche d'un point libre proche), redirigée vers ce nouveau côté.

### 7. Craft `sluice-riffle` + texture métal dynamique

- Nouveau fichier recette `recipe-sluice-metal-parts.json` (3×3, resin + scie-outil + planches + plaque métal wildcard) → item `sluice-riffle`.
- Nouvel itemtype `sluice-riffle` : le clic droit au sol pose le bloc `sluice` (variant `side` selon orientation du joueur), soumis à la même contrainte de placement que le point 2.
- Le code du métal choisi à la fabrication (`M` dans la recette) est lu depuis les attributs de l'itemstack posé et stocké dans les tree attributes du `BlockEntitySluice`. La texture des riffles (`#metal`, actuellement fixée à `leadsolder`) est résolue dynamiquement à partir de ce code stocké par instance, plutôt que fixe — nécessite une résolution de texture par instance côté rendu du bloc (tesselation/texture atlas custom).

## Fichiers impactés (vue d'ensemble, détail dans le plan)

- `src/BlockSluice.cs` — placement, interaction (retrait branche coffre), messages d'erreur.
- `src/BlockEntitySluice.cs` — retrait héritage container, cycle/vitesse, rebord d'alimentation + rendu par couches, drop au sol, résolution texture métal.
- `src/EnrichedPanningModSystem.cs` — enregistrement `BlockHandPan`.
- Nouveau : `src/BlockHandPan.cs` (ou fichier équivalent) — override panning manuel avec modificateur de catégorie.
- Nouveau : `src/PanningLootCategories.cs` (ou équivalent) — classification statique des codes d'items.
- `assets/enrichedpanning/blocktypes/wood/sluice.json` — une seule `collisionSelectionBoxes`, suppression ligne `Animatable`.
- `assets/enrichedpanning/shapes/block/sluice.json` — remplacé par le contenu de `sluice-valide.json`.
- Nouveau : `assets/enrichedpanning/patches/pan-wooden-class-override.json` (ou intégré à un patch existant) — `op: replace` sur `/class` de `game:pan-wooden`.
- Nouveau : `assets/enrichedpanning/recipes/grid/sluice-metal-parts.json` — contenu de `recipe-sluice-metal-parts.json`.
- Nouveau : `assets/enrichedpanning/itemtypes/.../sluice-riffle.json` — itemtype plaçant le bloc sluice.
- `assets/enrichedpanning/lang/en.json`, `fr.json` — nouveaux messages de refus de placement, retrait des clés liées au coffre.

## Hors périmètre / dette assumée

- La réimplémentation de `BlockHandPan` duplique une partie du panning manuel vanilla ; à resurveiller si le jeu met à jour `BlockPan`.
- Le bug HUD existant (`GetPlacedBlockInteractionHelp` affichant les clés brutes, voir `CONTEXT.md` "Non résolu") n'est pas traité ici sauf régression directe introduite par le retrait des hints liés au coffre.
- Pas de vérification continue post-placement de la contrainte "bout du courant" — seulement à la pose.
