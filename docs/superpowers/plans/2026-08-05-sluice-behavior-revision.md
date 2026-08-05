# Révision comportementale du sluice — Plan d'implémentation

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Remplacer le sluice actuel (coffre GUI, cycle fixe, table de loot brute) par la version révisée : sans coffre, contraint au bout du courant, vitesse par palier, loot modulé par méthode, rebord d'alimentation intégré avec rendu par couches, et craft `sluice-riffle` avec texture de métal par instance.

**Architecture:** Modifications localisées à `BlockSluice`/`BlockEntitySluice` existants + 3 nouvelles classes C# (`PanningLootCategories`, `BlockHandPan`, `ItemSluiceRiffle`) + assets JSON (blocktype, shape, itemtype, recette, patch de classe, lang). Aucune nouvelle block entity, aucune détection de bloc voisin.

**Tech Stack:** C# / .NET 10, Vintage Story Mod API (VintagestoryAPI.dll, VSSurvivalMod.dll), JSON assets (blocktypes, itemtypes, recipes, patches).

**Référence de conception :** [`docs/superpowers/specs/2026-08-05-sluice-behavior-revision-design.md`](../specs/2026-08-05-sluice-behavior-revision-design.md)

**Méthode de vérification** (pas de client graphique disponible, cf. `CONTEXT.md`) : après chaque tâche qui compile, lancer :
```bash
dotnet build "EnrichedPanning.csproj"
```
Expected: `Build succeeded.` — aucune erreur. En fin de plan (Task 16), un test headless complet est fait. Les aspects visuels (texture par métal, rendu des couches, orientation) ne peuvent PAS être vérifiés dans cet environnement — chaque tâche qui les concerne le signale explicitement et devra être confirmée par l'utilisateur en jeu.

---

### Task 1: Retrait de l'héritage coffre/inventaire

**Files:**
- Modify: `src/BlockEntitySluice.cs:1-67` (usings, déclaration de classe, champs, `Initialize`)

- [ ] **Step 1: Changer la classe de base et retirer les membres liés au coffre**

Remplacer les lignes 14-67 (de `public class BlockEntitySluice : BlockEntityOpenableContainer` jusqu'à la fin de `InitDustParticles`) :

```csharp
namespace EnrichedPanning
{
	public class BlockEntitySluice : BlockEntity
	{
		// Manual panning reference cycle is 3.4s (BlockPan.OnHeldInteractStop). River mode speed is a
		// multiplier on top of this reference, tiered by the current's strength (see GetFlowSpeedMultiplier).
		public const float ManualPanningSeconds = 3.4f;

		public const int MaxStoredUnits = 16;

		// Screen sits at local (x:1-15, y:9-9.5, z:1-6)/16 - center, used for processing particles.
		static readonly Vec3d ScreenParticleOffsetNative = new Vec3d(0.5, 0.58, 0.22);

		static readonly Dictionary<string, int> SideAngleDeg = new Dictionary<string, int>
		{
			{ "north", 0 }, { "east", 90 }, { "south", 180 }, { "west", 270 }
		};

		ItemStack storedMaterial;
		double accumSeconds;

		string metalTexturePath;
		public const string DefaultMetalTexturePath = "block/metal/ingot/leadsolder";

		Dictionary<string, PanningDrop[]> dropsBySourceMat;

		SimpleParticleProperties dustParticles;

		public override void Initialize(ICoreAPI api)
		{
			base.Initialize(api);
			LoadPanningDropsTable();
			RegisterGameTickListener(OnTick, 500);

			if (Api.Side == EnumAppSide.Client)
			{
				InitDustParticles();
			}
		}

		void InitDustParticles()
		{
			// Same style as the falling sand/gravel dust (FallingBlockParticlesModSystem.dustParticles),
			// but wind-affected and floaty instead of falling, since this is a lingering mote, not debris.
			dustParticles = new SimpleParticleProperties(
				5f, 8f, 0, new Vec3d(), new Vec3d(),
				new Vec3f(-0.05f, 0f, -0.05f), new Vec3f(0.05f, 0.1f, 0.05f),
				1.4f, 0f, 0.22f, 0.5f, EnumParticleModel.Quad)
			{
				// Low wind affectedness on purpose: at 1f the wind fully took over within a fraction
				// of a second (this pit is open to the sky, so real ambient wind applies there),
				// completely swamping the water-direction velocity below and making the dust look
				// like it scatters sideways at random instead of following the current. A shorter
				// life span also means less time for wind to accumulate displacement.
				WindAffectednes = 0.2f,
				OpacityEvolve = EvolvingNatFloat.create(EnumTransformFunction.LINEAR, -8f),
				SelfPropelled = false
			};
		}
```

Retirer entièrement : `Inventory`/`InventoryClassName` (l'override `InventoryBase Inventory`), `CollectorSlots`, `CollectorOverflowOffsetNative`, `inventory` field, `OnMyInventoryClosed`, `OnPlayerRightClick` (le remplacement GUI). `OnPlayerRightClick` est appelé par `BlockSluice.OnBlockInteractStart` (Task 2 le retire aussi).

- [ ] **Step 2: Retirer les usings devenus inutiles et builder**

`Vintagestory.API.Server` n'est plus utilisé (il servait à `ICoreServerAPI` dans `OnPlayerRightClick`) — le retirer de la liste `using` en haut du fichier si aucune autre référence ne subsiste (vérifier par une recherche de `ICoreServerAPI`/`IServerPlayer` dans le fichier après les retraits suivants).

Run: `dotnet build "EnrichedPanning.csproj"`
Expected: échoue à ce stade (des méthodes plus loin dans le fichier référencent encore `inventory`/`CollectLoot` — normal, corrigé aux tâches suivantes). Ne pas s'inquiéter des erreurs dans `ProcessOneUnit`/`CollectLoot`/`TryRemoveMaterial`/`FromTreeAttributes`/`ToTreeAttributes`/`GetBlockInfo` à ce stade — elles seront résolues dans les tâches 9-11.

- [ ] **Step 3: Commit**

```bash
git add src/BlockEntitySluice.cs
git commit -m "Remove chest/inventory inheritance from BlockEntitySluice"
```

---

### Task 2: Retrait du coffre côté interaction (`BlockSluice`)

**Files:**
- Modify: `src/BlockSluice.cs:10-53`

- [ ] **Step 1: Simplifier `OnBlockInteractStart` et retirer `CollectorBoxIndex`**

Remplacer les lignes 10-53 :

```csharp
	public class BlockSluice : Block
	{
		public bool IsPannableMaterial(Block block)
		{
			JsonObject attributes = block.Attributes;
			if (attributes == null) return false;
			return attributes.IsTrue("pannable");
		}

		public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel)
		{
			BlockEntitySluice be = world.BlockAccessor.GetBlockEntity(blockSel.Position) as BlockEntitySluice;
			if (be == null) return base.OnBlockInteractStart(world, byPlayer, blockSel);

			if (byPlayer.Entity.Controls.CtrlKey)
			{
				if (be.TryRemoveMaterial(byPlayer)) return true;
			}

			ItemSlot activeSlot = byPlayer.InventoryManager.ActiveHotbarSlot;
			ItemStack heldStack = activeSlot?.Itemstack;
			bool holdingPannable = heldStack?.Block != null && IsPannableMaterial(heldStack.Block);

			if (holdingPannable && be.TryAddMaterial(activeSlot))
			{
				return true;
			}

			return false;
		}
```

- [ ] **Step 2: Retirer la clé d'aide "open" et son gestionnaire dans `GetPlacedBlockInteractionHelp`**

Dans le tableau `interactions` (lignes ~66-85), retirer l'entrée `blockhelp-sluice-open` (plus de coffre à ouvrir) :

```csharp
			WorldInteraction[] interactions = new WorldInteraction[]
			{
				new WorldInteraction
				{
					ActionLangCode = "blockhelp-sluice-feed",
					MouseButton = EnumMouseButton.Right,
					Itemstacks = pannableStacks.ToArray()
				},
				new WorldInteraction
				{
					ActionLangCode = "blockhelp-sluice-retrieve",
					HotKeyCode = "ctrl",
					MouseButton = EnumMouseButton.Right
				}
			};
```

- [ ] **Step 3: Build**

Run: `dotnet build "EnrichedPanning.csproj"`
Expected: toujours des erreurs dans `BlockEntitySluice.cs` (tâches suivantes) — vérifier que `BlockSluice.cs` lui-même ne produit plus de nouvelle erreur (pas de référence résiduelle à `CollectorBoxIndex`).

- [ ] **Step 4: Commit**

```bash
git add src/BlockSluice.cs
git commit -m "Remove collector chest interaction branch from BlockSluice"
```

---

### Task 3: Blocktype et shape — une seule box, nouveau modèle sans coffre

**Files:**
- Modify: `assets/enrichedpanning/blocktypes/wood/sluice.json`
- Modify: `assets/enrichedpanning/shapes/block/sluice.json` (remplacé intégralement)

- [ ] **Step 1: Mettre à jour le blocktype**

Remplacer le contenu de `assets/enrichedpanning/blocktypes/wood/sluice.json` :

```json
{
	code: "sluice",
	class: "BlockSluice",
	entityClass: "Sluice",
	behaviors: [ {name: "HorizontalOrientable"} ],
	attributes: {
		mapColorCode: "settlement",
		handbook: {
			groupBy: ["sluice-*"]
		}
	},
	variantgroups: [
		{ code: "side", loadFromProperties: "abstract/horizontalorientation" }
	],
	creativeinventory: { "general": ["*-north"], "items": ["*-north"], "tools": ["*-north"] },
	shape: {
		base: "block/sluice",
		rotateYByType: { "*-north": 0, "*-east": 90, "*-south": 180, "*-west": 270 }
	},
	drops: [
		{ type: "block", code: "sluice-north" }
	],
	blockmaterial: "Wood",
	materialDensity: 450,
	durability: 300,
	sidesolid: { all: false, down: true },
	sideopaque: { all: false },
	lightAbsorption: 0,
	resistance: 1.5,
	replaceable: 0,
	collisionSelectionBoxes: [
		{ x1: 0, y1: 0, z1: -0.46875, x2: 1, y2: 0.875, z2: 1.25 }
	],
	combustibleProps: {
		burnTemperature: 600,
		burnDuration: 30
	},
	sounds: {
		"place": "block/planks",
		"hit": "block/planks",
		"break": "block/planks",
		"walk": "walk/wood"
	}
}
```

Note : la box couvre maintenant aussi le rebord d'alimentation (`feed_ledge_floor` s'étend jusqu'à `z: -7.5/16 = -0.46875` dans le nouveau shape) — `z1` étendu de `-0.25` à `-0.46875` en conséquence.

- [ ] **Step 2: Remplacer le shape**

Remplacer intégralement `assets/enrichedpanning/shapes/block/sluice.json` par le contenu du fichier de référence `sluice-valide.json` fourni par l'utilisateur (déjà lu dans cette conversation — éléments `base_plank`, `rail_left`, `rail_right_seg1-4`, `mesh_screen`, `riffle_1-3`, `feed_ledge_floor` avec enfants `support_right`/`support_left`, `feed_ledge_rim_back`/`left`/`right` ; textures `leadsolder`, `metal`, `sides`, `wood` ; aucune animation).

- [ ] **Step 3: Build + vérification manuelle du JSON**

Run: `dotnet build "EnrichedPanning.csproj"` (le JSON n'est pas compilé mais vérifier qu'aucune erreur C# n'a régressé).

Vérifier aussi que le JSON est syntaxiquement valide (le format blocktype VS tolère les clés non-quotées et commentaires `//`, mais le shape JSON standard ne les tolère pas — s'assurer que le contenu collé est du JSON strict, sans commentaires résiduels).

- [ ] **Step 4: Commit**

```bash
git add assets/enrichedpanning/blocktypes/wood/sluice.json assets/enrichedpanning/shapes/block/sluice.json
git commit -m "Replace sluice blocktype/shape: single selection box, no collector chest, integrated feed ledge"
```

---

### Task 4: Contrainte de placement — bout du courant

**Files:**
- Modify: `src/BlockSluice.cs` (ajout d'un override)

- [ ] **Step 1: Ajouter l'override `CanPlaceBlock`**

Ajouter dans `BlockSluice` (après `IsPannableMaterial`, avant `OnBlockInteractStart`) :

```csharp
		public override bool CanPlaceBlock(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, ref string failureCode)
		{
			Block fluidBlock = world.BlockAccessor.GetBlock(blockSel.Position, BlockLayersAccess.Fluid);
			if (!(fluidBlock is IBlockFlowing flowing) || flowing.IsStill || flowing.IsLava || fluidBlock.LiquidCode != "water")
			{
				failureCode = "requiresflowingwater";
				return false;
			}

			// LiquidLevel counts down from 7 (source) to 1 as flowing water spreads away from its
			// source (BlockBehaviorFiniteSpreadingLiquid); level 1 is the last block the engine will
			// ever place going outward - i.e. the tip of the stream, exactly what we need to require.
			if (fluidBlock.LiquidLevel != 1)
			{
				failureCode = "requiresstreamtip";
				return false;
			}

			// Direction-agnostic straightness check (the sluice's own facing isn't resolved yet at this
			// point - HorizontalOrientable picks it during placement - so this only rejects messy/
			// diagonal confluence flow, not a specific facing mismatch; that's still caught at runtime
			// by BlockEntitySluice.IsInFlowingWater once the final orientation is known).
			FastVec3f push = flowing.GetPushVector(blockSel.Position);
			float dominant = Math.Max(Math.Abs(push.X), Math.Abs(push.Z));
			float minor = Math.Min(Math.Abs(push.X), Math.Abs(push.Z));
			if (dominant <= 0.0005f || minor >= dominant * 0.35f)
			{
				failureCode = "requiresstraightflow";
				return false;
			}

			return base.CanPlaceBlock(world, byPlayer, blockSel, ref failureCode);
		}

```

- [ ] **Step 2: Ajouter le using manquant**

En haut de `src/BlockSluice.cs`, ajouter `using System;` (pour `Math.Max`/`Math.Abs`) si absent.

- [ ] **Step 3: Ajouter les clés de langue de refus**

Dans `assets/enrichedpanning/lang/en.json`, ajouter :
```json
	"placefailure-requiresflowingwater": "The sluice needs flowing water, not still water",
	"placefailure-requiresstreamtip": "This isn't the end of the stream yet - the water source can still extend further here",
	"placefailure-requiresstraightflow": "The current here is too messy/diagonal for the sluice to work",
```

Dans `assets/enrichedpanning/lang/fr.json` :
```json
	"placefailure-requiresflowingwater": "Le sluice a besoin d'eau qui coule, pas d'eau immobile",
	"placefailure-requiresstreamtip": "Ce n'est pas encore le bout du courant - la source peut encore s'étendre ici",
	"placefailure-requiresstraightflow": "Le courant est trop désordonné/diagonal ici pour que le sluice fonctionne",
```

**Vérification en jeu requise** (non testable en headless) : confirmer que le préfixe `placefailure-<code>` est bien celui utilisé par l'overlay client de refus de pose. Si le message n'apparaît pas ou affiche la clé brute, chercher le bon préfixe dans un fichier `lang/en.json` vanilla contenant déjà une clé `placefailure-*` (grep dans les assets du jeu) et ajuster.

- [ ] **Step 4: Build**

Run: `dotnet build "EnrichedPanning.csproj"`
Expected: pas de nouvelle erreur liée à ce changement (les erreurs de `BlockEntitySluice.cs` en attente des tâches suivantes persistent).

- [ ] **Step 5: Commit**

```bash
git add src/BlockSluice.cs assets/enrichedpanning/lang/en.json assets/enrichedpanning/lang/fr.json
git commit -m "Restrict sluice placement to the tip of a flowing water source"
```

---

### Task 5: Vitesse par palier (courant classique / rapide)

**Files:**
- Modify: `src/BlockEntitySluice.cs`

- [ ] **Step 1: Remplacer `IsInFlowingWater` par `GetFlowSpeedMultiplier`**

Remplacer la méthode `IsInFlowingWater` (originellement lignes 248-268) :

```csharp
		// Returns null if this position isn't valid flowing water for the sluice (wrong liquid, still
		// water, or flow not straight-through enough). Otherwise returns the processing speed
		// multiplier for the current's strength: classic water pushVector magnitude ~0.0015/axis -> 1.5x
		// manual panning speed, rapid water ~0.004/axis -> 1.75x. Threshold 0.0025 is the midpoint
		// between the two vanilla values (water.json vs rapidwater.json) - a starting point to tune by
		// testing, like the loot modifiers in loot-tables-complete.md.
		float? GetFlowSpeedMultiplier()
		{
			Block fluidBlock = Api.World.BlockAccessor.GetBlock(Pos, BlockLayersAccess.Fluid);
			if (!(fluidBlock is IBlockFlowing flowing) || flowing.IsStill || flowing.IsLava || fluidBlock.LiquidCode != "water")
			{
				return null;
			}

			// Water must run straight through the sluice (intake -> outlet), not diagonally / leak out
			// the sides: the sideways (lateral) component of the flow must stay small relative to the
			// straight-through (forward) component.
			BlockFacing requiredFlowFacing = GetIntakeFacing().Opposite;
			FastVec3f push = flowing.GetPushVector(Pos);
			float forward = push.X * requiredFlowFacing.Normalf.X + push.Z * requiredFlowFacing.Normalf.Z;
			float lateral = push.X * requiredFlowFacing.Normalf.Z - push.Z * requiredFlowFacing.Normalf.X;
			if (forward <= 0.0005f || Math.Abs(lateral) >= forward * 0.35f) return null;

			return forward > 0.0025f ? 1.75f : 1.5f;
		}

		bool IsInFlowingWater() => GetFlowSpeedMultiplier().HasValue;
```

- [ ] **Step 2: Utiliser le multiplicateur dynamique dans `OnTick`**

Remplacer le corps de `OnTick` (lignes 186-212) :

```csharp
		void OnTick(float dt)
		{
			bool hasMaterial = storedMaterial != null && storedMaterial.StackSize > 0;
			float? speedMultiplier = GetFlowSpeedMultiplier();
			bool actuallyProcessing = hasMaterial && speedMultiplier.HasValue;

			// Particles are a client-only visual (the server has no renderer) - storedMaterial is
			// kept in sync to the client via the normal BlockEntity tree sync, so this check works
			// there too. State mutation (below) stays server-authoritative only.
			if (Api.Side == EnumAppSide.Client)
			{
				if (actuallyProcessing) SpawnProcessingParticles();
				return;
			}

			if (!actuallyProcessing)
			{
				accumSeconds = 0;
				return;
			}

			accumSeconds += dt;
			float cycleSeconds = ManualPanningSeconds / speedMultiplier.Value;
			if (accumSeconds >= cycleSeconds)
			{
				accumSeconds = 0;
				ProcessOneUnit();
			}
		}
```

- [ ] **Step 3: Corriger `GetBlockInfo`**

La ligne `dsc.AppendLine(IsInFlowingWater() ? "Flowing water detected" : "No flowing water");` reste valide (elle appelle la nouvelle méthode `IsInFlowingWater()` inchangée en signature) — aucun changement nécessaire ici, seulement vérifier que ça compile toujours après les steps précédents (Task 11 la modifiera de nouveau pour le rebord d'alimentation).

- [ ] **Step 4: Build**

Run: `dotnet build "EnrichedPanning.csproj"`
Expected: plus d'erreur liée à `RiverModeProcessingSeconds` (constante supprimée en Task 1 — vérifier qu'aucune autre référence n'y subsiste dans le fichier).

- [ ] **Step 5: Commit**

```bash
git add src/BlockEntitySluice.cs
git commit -m "Tier sluice processing speed by current strength (1.5x classic, 1.75x rapid)"
```

---

### Task 6: Classification du loot par méthode

**Files:**
- Create: `src/PanningLootCategories.cs`

- [ ] **Step 1: Écrire la classe**

```csharp
using System.Collections.Generic;
using Vintagestory.API.Common;

namespace EnrichedPanning
{
	public enum PanningMethod
	{
		Hand,
		Sluice
	}

	// Categorizes the shared panningDrops table (assets/enrichedpanning/patches/pan-loot-by-rockgroup.json)
	// by how the panning method should modulate its odds. The table itself keeps its "base" values
	// unchanged - hand panning and the sluice each apply their own multiplier at roll time, never by
	// editing the table. See loot-tables-complete.md "Logique de lecture" for the source classification.
	public static class PanningLootCategories
	{
		// "Big junk" - decorative/mechanical refuse, boosted when panning by hand, reduced at the sluice.
		static readonly HashSet<string> BigJunkPaths = new HashSet<string>
		{
			"gear-rusty", "metal-scraps", "metal-parts"
		};

		// Metals/mineral matter - boosted at the sluice, reduced when panning by hand.
		static readonly HashSet<string> MineralPaths = new HashSet<string>
		{
			"nugget-nativecopper", "nugget-cassiterite", "nugget-nativegold",
			"nugget-limonite", "nugget-hematite", "clay-blue", "ore-graphite"
		};

		public static float GetMultiplier(AssetLocation code, PanningMethod method)
		{
			string path = code.Path;
			if (BigJunkPaths.Contains(path)) return method == PanningMethod.Hand ? 1.5f : 0.7f;
			if (MineralPaths.Contains(path)) return method == PanningMethod.Hand ? 0.7f : 1.5f;
			return 1f;
		}
	}
}
```

- [ ] **Step 2: Build**

Run: `dotnet build "EnrichedPanning.csproj"`
Expected: ce nouveau fichier compile seul sans erreur (classe autonome, pas encore référencée).

- [ ] **Step 3: Commit**

```bash
git add src/PanningLootCategories.cs
git commit -m "Add static loot category classifier for the hand/sluice method modifier"
```

---

### Task 7: Appliquer le modificateur côté sluice

**Files:**
- Modify: `src/BlockEntitySluice.cs:286-332` (`ProcessOneUnit`)

- [ ] **Step 1: Insérer le multiplicateur dans la boucle de tir**

Dans `ProcessOneUnit`, remplacer :

```csharp
			candidates.Shuffle(Api.World.Rand);
			foreach (PanningDrop drop in candidates)
			{
				double roll = Api.World.Rand.NextDouble();
				float chance = drop.Chance.nextFloat();
```

par :

```csharp
			candidates.Shuffle(Api.World.Rand);
			foreach (PanningDrop drop in candidates)
			{
				double roll = Api.World.Rand.NextDouble();
				float categoryMultiplier = PanningLootCategories.GetMultiplier(drop.Code, PanningMethod.Sluice);
				float chance = drop.Chance.nextFloat() * categoryMultiplier;
```

Le reste de la méthode (résolution `{rocktype}`, `CollectLoot`, `break`) reste inchangé pour cette tâche (Task 11 remplacera `CollectLoot` par le drop au sol).

- [ ] **Step 2: Build**

Run: `dotnet build "EnrichedPanning.csproj"`
Expected: pas de nouvelle erreur (les erreurs restantes viennent de `CollectLoot`/`TryRemoveMaterial`/tree attributes, résolues en Task 11).

- [ ] **Step 3: Commit**

```bash
git add src/BlockEntitySluice.cs
git commit -m "Apply sluice loot category multiplier before the drop roll"
```

---

### Task 8: Override du panning manuel vanilla (`BlockHandPan`)

**Files:**
- Create: `src/BlockHandPan.cs`

- [ ] **Step 1: Écrire la classe**

```csharp
using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace EnrichedPanning
{
	// Overrides game:pan-wooden's class (see assets/enrichedpanning/patches/pan-wooden-class-override.json)
	// to apply the hand-panning loot category modifier. CreateDrop is private in vanilla BlockPan, so
	// OnHeldInteractStop is reimplemented in full here rather than overridden piecemeal - everything
	// else (OnHeldInteractStart/Step/Cancel, TryTakeMaterial, IsPannableMaterial) is inherited unchanged.
	// Known gap: BlockPan's own `sound` field (the panning sound effect) is private, so this override
	// can't stop it early on release - it's a one-shot (ShouldLoop=false, DisposeOnFinish=true) so it
	// just finishes playing on its own instead of cutting off immediately. Cosmetic only.
	// Risk to re-check if the game updates BlockPan: the exact 3.4f completion threshold and the
	// RemoveMaterial/ConsumeSaturation(4f) sequence below must stay in sync with vanilla.
	public class BlockHandPan : BlockPan
	{
		Dictionary<string, PanningDrop[]> ownDropsBySourceMat;

		public override void OnLoaded(ICoreAPI api)
		{
			base.OnLoaded(api);

			ownDropsBySourceMat = Attributes["panningDrops"]?.AsObject<Dictionary<string, PanningDrop[]>>(null);
			if (ownDropsBySourceMat == null) return;

			foreach (PanningDrop[] drops in ownDropsBySourceMat.Values)
			{
				foreach (PanningDrop drop in drops)
				{
					if (!drop.Code.Path.Contains("{rocktype}"))
					{
						drop.Resolve(api.World, "enrichedpanning-handpan");
					}
				}
			}
		}

		public override void OnHeldInteractStop(float secondsUsed, ItemSlot slot, EntityAgent byEntity, BlockSelection blockSel, EntitySelection entitySel)
		{
			if (secondsUsed < 3.4f) return;

			string blockMaterialCode = GetBlockMaterialCode(slot.Itemstack);
			if (api.Side == EnumAppSide.Server && blockMaterialCode != null)
			{
				CreateDropWithMethodModifier(byEntity, blockMaterialCode);
			}
			RemoveMaterial(slot);
			slot.MarkDirty();
			byEntity.GetBehavior<EntityBehaviorHunger>()?.ConsumeSaturation(4f);
		}

		void CreateDropWithMethodModifier(EntityAgent byEntity, string fromBlockCode)
		{
			if (ownDropsBySourceMat == null) return;

			IPlayer player = (byEntity as EntityPlayer)?.Player;

			PanningDrop[] candidates = null;
			foreach (string key in ownDropsBySourceMat.Keys)
			{
				if (WildcardUtil.Match(key, fromBlockCode)) candidates = ownDropsBySourceMat[key];
			}
			if (candidates == null)
			{
				throw new InvalidOperationException("Coding error, no drops defined for source mat " + fromBlockCode);
			}

			string rockVariant = api.World.GetBlock(new AssetLocation(fromBlockCode))?.Variant["rock"];
			candidates.Shuffle(api.World.Rand);

			foreach (PanningDrop drop in candidates)
			{
				double roll = api.World.Rand.NextDouble();
				float statMultiplier = drop.DropModbyStat != null ? byEntity.Stats.GetBlended(drop.DropModbyStat) : 1f;
				float categoryMultiplier = PanningLootCategories.GetMultiplier(drop.Code, PanningMethod.Hand);
				float chance = drop.Chance.nextFloat() * statMultiplier * categoryMultiplier;

				ItemStack resultStack = drop.ResolvedItemstack;
				if (drop.Code.Path.Contains("{rocktype}") && rockVariant != null)
				{
					resultStack = ResolveDrop(drop.Type, drop.Code.Path.Replace("{rocktype}", rockVariant));
				}

				if (roll < chance && resultStack != null)
				{
					ItemStack clone = resultStack.Clone();
					if (player == null || !player.InventoryManager.TryGiveItemstack(clone, true))
					{
						api.World.SpawnItemEntity(clone, byEntity.Pos.XYZ);
					}
					break;
				}
			}
		}

		ItemStack ResolveDrop(EnumItemClass type, string code)
		{
			if (type == EnumItemClass.Block)
			{
				Block block = api.World.GetBlock(new AssetLocation(code));
				return block == null ? null : new ItemStack(block, 1);
			}
			Item item = api.World.GetItem(new AssetLocation(code));
			return item == null ? null : new ItemStack(item, 1);
		}
	}
}
```

**Note de vérification** : `api`, `GetBlockMaterialCode`, `RemoveMaterial` sont supposés `protected`/`public` sur `BlockPan`/`Block` (confirmé par la recherche décompilée : `GetBlockMaterialCode`/`RemoveMaterial` sont `public`, `api` est le champ protégé standard de `Block`/`CollectibleObject`). Si le compilateur signale `api` inaccessible, remplacer par `Api` (propriété publique équivalente sur `Block`) partout dans ce fichier.

- [ ] **Step 2: Build**

Run: `dotnet build "EnrichedPanning.csproj"`
Expected: `Build succeeded.` Si erreur sur `api`/`Api`, appliquer la correction notée au step 1 et rebuild.

- [ ] **Step 3: Commit**

```bash
git add src/BlockHandPan.cs
git commit -m "Add BlockHandPan overriding vanilla hand panning with the loot category modifier"
```

---

### Task 9: Enregistrement des classes + patch de classe sur `pan-wooden`

**Files:**
- Modify: `src/EnrichedPanningModSystem.cs`
- Create: `assets/enrichedpanning/patches/pan-wooden-class-override.json`

- [ ] **Step 1: Enregistrer `BlockHandPan` et `ItemSluiceRiffle`**

Remplacer le contenu de `src/EnrichedPanningModSystem.cs` :

```csharp
using Vintagestory.API.Common;

namespace EnrichedPanning
{
	public class EnrichedPanningModSystem : ModSystem
	{
		public override void Start(ICoreAPI api)
		{
			base.Start(api);
			api.RegisterBlockClass("BlockSluice", typeof(BlockSluice));
			api.RegisterBlockEntityClass("Sluice", typeof(BlockEntitySluice));
			api.RegisterBlockClass("BlockHandPan", typeof(BlockHandPan));
			api.RegisterItemClass("ItemSluiceRiffle", typeof(ItemSluiceRiffle));
		}
	}
}
```

(`ItemSluiceRiffle` est créé en Task 13 — cette référence ne compilera qu'à partir de là ; c'est attendu pour cette étape.)

- [ ] **Step 2: Créer le patch de classe**

Créer `assets/enrichedpanning/patches/pan-wooden-class-override.json` :

```json
[
	{
		"op": "replace",
		"path": "/class",
		"file": "game:blocktypes/wood/pan.json",
		"value": "BlockHandPan"
	}
]
```

Note domaine (cf. `CONTEXT.md` gotcha #1/#2) : `pan.json` vit physiquement sous `assets/survival/` mais son domaine de patch-cible est `game` — confirmé déjà par `pan-loot-by-rockgroup.json` existant qui cible le même fichier avec succès.

- [ ] **Step 3: Build**

Run: `dotnet build "EnrichedPanning.csproj"`
Expected: échoue — `ItemSluiceRiffle` n'existe pas encore (résolu Task 13). C'est attendu à ce stade ; ne pas commit tant que Task 13 n'est pas faite, OU commiter cette étape après Task 13 groupée. Pour garder des commits atomiques et buildables, **reporter le commit de ce Task 9 à la fin de Task 13** (garder les deux fichiers modifiés/créés non commités jusque-là).

- [ ] **Step 4: Commit (différé après Task 13)**

```bash
git add src/EnrichedPanningModSystem.cs assets/enrichedpanning/patches/pan-wooden-class-override.json
git commit -m "Register BlockHandPan/ItemSluiceRiffle and patch pan-wooden to use the hand-panning override"
```

---

### Task 10: Rebord d'alimentation — capacité et granularité

**Files:**
- Modify: `src/BlockEntitySluice.cs` (`TryAddMaterial`, `TryRemoveMaterial`)

- [ ] **Step 1: Un seul ajout par clic**

Remplacer `TryAddMaterial` (lignes 159-184) :

```csharp
		public bool TryAddMaterial(ItemSlot fromSlot)
		{
			ItemStack incoming = fromSlot.Itemstack;
			if (incoming?.Block == null) return false;

			if (storedMaterial != null && storedMaterial.Block.Code != incoming.Block.Code)
			{
				return false;
			}

			int currentUnits = storedMaterial?.StackSize ?? 0;
			if (currentUnits >= MaxStoredUnits) return false;

			if (storedMaterial == null)
			{
				storedMaterial = incoming.Clone();
				storedMaterial.StackSize = 0;
			}
			storedMaterial.StackSize += 1;

			fromSlot.TakeOut(1);
			fromSlot.MarkDirty();
			MarkDirty(true);
			return true;
		}
```

`TryRemoveMaterial` (lignes 143-157) n'a pas besoin de changer de logique — elle retire déjà la totalité de `storedMaterial` en un coup, ce qui correspond exactement au comportement voulu ("tout retirer en un ctrl+clic") une fois `MaxStoredUnits` abaissé à 16 (déjà fait en Task 1).

- [ ] **Step 2: Build**

Run: `dotnet build "EnrichedPanning.csproj"`
Expected: pas de nouvelle erreur sur ce changement.

- [ ] **Step 3: Commit**

```bash
git add src/BlockEntitySluice.cs
git commit -m "Cap feed ledge additions to exactly 1 unit per click"
```

---

### Task 11: Drop au sol côté sortie (remplace le coffre)

**Files:**
- Modify: `src/BlockEntitySluice.cs` (`CollectLoot`, `TryRemoveMaterial`, `FromTreeAttributes`, `ToTreeAttributes`, `GetBlockInfo`)

- [ ] **Step 1: Remplacer `CollectLoot` par un jet au sol côté sortie**

Remplacer la méthode `CollectLoot` (lignes 349-372) :

```csharp
		// Loot is spawned on the ground at the outlet side (opposite the intake screen) instead of
		// going into an inventory - no more collector chest. If that spot is obstructed, fall back to
		// the block's own position (still a normal ground item drop, just less precisely placed).
		void SpawnLootAtOutlet(ItemStack stack)
		{
			BlockFacing outletFacing = GetIntakeFacing().Opposite;
			BlockPos outletPos = Pos.AddCopy(outletFacing);
			Vec3d spawnPos = Api.World.BlockAccessor.GetBlock(outletPos).IsReplacableBy(Block)
				? outletPos.ToVec3d().Add(0.5, 0.3, 0.5)
				: Pos.ToVec3d().Add(0.5, 0.3, 0.5);

			Api.World.SpawnItemEntity(stack, spawnPos);
		}
```

Dans `ProcessOneUnit`, remplacer l'appel `CollectLoot(resultStack.Clone());` par `SpawnLootAtOutlet(resultStack.Clone());`.

- [ ] **Step 2: Corriger `TryRemoveMaterial`**

`TryRemoveMaterial` (lignes 143-157) référence encore potentiellement l'ancien style — vérifier qu'elle compile telle quelle (elle n'a jamais dépendu de `inventory`, seulement de `storedMaterial` et `player.InventoryManager` — aucun changement nécessaire, seulement s'assurer qu'elle build après le retrait de l'héritage container en Task 1).

- [ ] **Step 3: Ajouter la persistance de `metalTexturePath` et retirer les traces de `CollectorSlots`**

Remplacer `FromTreeAttributes`/`ToTreeAttributes` (lignes 374-396) :

```csharp
		public override void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor worldForResolving)
		{
			base.FromTreeAttributes(tree, worldForResolving);
			storedMaterial = tree.GetItemstack("storedMaterial");
			storedMaterial?.ResolveBlockOrItem(worldForResolving);
			accumSeconds = tree.GetDouble("accumSeconds", 0);
			metalTexturePath = tree.GetString("metalTexturePath", DefaultMetalTexturePath);
		}

		public override void ToTreeAttributes(ITreeAttribute tree)
		{
			base.ToTreeAttributes(tree);
			tree.SetItemstack("storedMaterial", storedMaterial);
			tree.SetDouble("accumSeconds", accumSeconds);
			tree.SetString("metalTexturePath", metalTexturePath ?? DefaultMetalTexturePath);
		}
```

Note : le garde défensif "créer l'inventaire avant `base.FromTreeAttributes`" (gotcha #4 de `CONTEXT.md`) n'est plus nécessaire — il n'y a plus d'`Inventory` du tout depuis Task 1.

- [ ] **Step 4: Corriger `GetBlockInfo`**

```csharp
		public override void GetBlockInfo(IPlayer forPlayer, System.Text.StringBuilder dsc)
		{
			base.GetBlockInfo(forPlayer, dsc);
			if (storedMaterial != null && storedMaterial.StackSize > 0)
			{
				dsc.AppendLine(storedMaterial.StackSize + "x " + storedMaterial.GetName());
			}
			dsc.AppendLine(IsInFlowingWater() ? "Flowing water detected" : "No flowing water");
		}
```

(Inchangé en substance — confirmé qu'il ne référence plus rien lié au coffre.)

- [ ] **Step 5: Build**

Run: `dotnet build "EnrichedPanning.csproj"`
Expected: `Build succeeded.` (en supposant `ItemSluiceRiffle` déjà résolu par Task 13, ou temporairement commenté si exécuté dans cet ordre — voir note d'ordonnancement en fin de plan).

- [ ] **Step 6: Commit**

```bash
git add src/BlockEntitySluice.cs
git commit -m "Drop sluice loot on the ground at the outlet instead of a collector chest"
```

---

### Task 12: Craft `sluice-riffle` + recette

**Files:**
- Create: `assets/enrichedpanning/recipes/grid/sluice-metal-parts.json`

- [ ] **Step 1: Ajouter la recette**

Créer `assets/enrichedpanning/recipes/grid/sluice-metal-parts.json` avec le contenu du fichier de référence `recipe-sluice-metal-parts.json` fourni par l'utilisateur (recette 3×3, `WSW/PMP/PPP`, résine + scie-outil + planches ×2 + plaque métal wildcard nommée `metal`, sortie item `enrichedpanning:sluice-riffle` avec attributs `shape: "enrichedpanning:item/sluice-riffle"` et `textures: {"metal": "block/metal/ingot/{metal}"}`).

- [ ] **Step 2: Build**

Run: `dotnet build "EnrichedPanning.csproj"` — un fichier JSON de recette n'affecte pas la compilation C#, ce step confirme juste l'absence de régression.

- [ ] **Step 3: Commit**

```bash
git add assets/enrichedpanning/recipes/grid/sluice-metal-parts.json
git commit -m "Add sluice-riffle crafting recipe"
```

---

### Task 13: Item `sluice-riffle` — pose le bloc sluice

**Files:**
- Create: `src/ItemSluiceRiffle.cs`
- Create: `assets/enrichedpanning/itemtypes/tool/sluice-riffle.json`

- [ ] **Step 1: Écrire la classe Item**

```csharp
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;

namespace EnrichedPanning
{
	// A plain Item (not a Block) can't place a different-coded block by default - the vanilla
	// convention is that block-placing items ARE the block's own auto-generated item (same code).
	// Since sluice-riffle is a distinct item code (see recipe-sluice-metal-parts.json / Task 12),
	// this override bridges the two by calling TryPlaceBlock on the sluice block directly, passing
	// the riffle's own ItemStack through so BlockEntitySluice.OnBlockPlaced (Task 14) can read the
	// crafted metal texture off its Attributes. No position offset is needed: the player targets the
	// water's fluid-layer surface, and the sluice (solid layer) is placed at that same BlockPos.
	public class ItemSluiceRiffle : Item
	{
		public override void OnHeldInteractStart(ItemSlot slot, EntityAgent byEntity, BlockSelection blockSel, EntitySelection entitySel, bool firstEvent, ref EnumHandHandling handling)
		{
			if (!firstEvent || blockSel == null)
			{
				base.OnHeldInteractStart(slot, byEntity, blockSel, entitySel, firstEvent, ref handling);
				return;
			}

			IPlayer byPlayer = (byEntity as EntityPlayer)?.Player;
			if (byPlayer == null) return;

			Block sluiceBlock = api.World.GetBlock(new AssetLocation("enrichedpanning:sluice-north"));
			if (sluiceBlock == null) return;

			string failureCode = "";
			if (sluiceBlock.TryPlaceBlock(api.World, byPlayer, slot.Itemstack, blockSel, ref failureCode))
			{
				handling = EnumHandHandling.PreventDefault;
				if (byPlayer.WorldData.CurrentGameMode != EnumGameMode.Creative)
				{
					slot.TakeOut(1);
					slot.MarkDirty();
				}
			}
		}
	}
}
```

Note de vérification (même remarque que Task 8) : si `api` n'est pas accessible depuis `Item`, remplacer par `Api`.

- [ ] **Step 2: Créer l'itemtype**

Créer `assets/enrichedpanning/itemtypes/tool/sluice-riffle.json` :

```json
{
	code: "sluice-riffle",
	class: "ItemSluiceRiffle",
	shape: { base: "item/sluice-riffle" },
	textures: {
		metal: "block/metal/ingot/leadsolder",
		sides: "block/wood/chest/sides",
		wood: "block/wood/chest/sides"
	},
	creativeinventory: { "general": ["*"], "items": ["*"], "tools": ["*"] },
	maxstacksize: 1,
	combustibleProps: {
		burnTemperature: 600,
		burnDuration: 30
	}
}
```

**Dépendance d'asset manquante** : ce fichier référence `shapes/item/sluice-riffle.json`, qui n'a **pas** été fourni parmi les fichiers de référence de cette conversation (seul le shape du bloc, `sluice-valide.json`, a été fourni). Avant de tester le rendu en main de cet item, vérifier que ce fichier shape existe ; s'il est absent, le jeu affichera une erreur de chargement de shape (visible dans `Logs/server-main.log` même en headless, via un avertissement "shape not found" — donc vérifiable par la Task 16). En attendant un shape définitif, un placeholder minimal (ex: dupliquer un item vanilla simple à une échelle réduite) peut être créé pour ne pas bloquer le test headless.

- [ ] **Step 3: Build + registration**

Run: `dotnet build "EnrichedPanning.csproj"`
Expected: `Build succeeded.` — ceci résout enfin la référence à `ItemSluiceRiffle` laissée en attente depuis Task 9.

- [ ] **Step 4: Commit (regroupe Task 9 + Task 13)**

```bash
git add src/EnrichedPanningModSystem.cs assets/enrichedpanning/patches/pan-wooden-class-override.json src/ItemSluiceRiffle.cs assets/enrichedpanning/itemtypes/tool/sluice-riffle.json
git commit -m "Add ItemSluiceRiffle placing the sluice block, register it alongside BlockHandPan"
```

---

### Task 14: Persistance du métal choisi à la fabrication

**Files:**
- Modify: `src/BlockEntitySluice.cs` (ajout `OnBlockPlaced`)

- [ ] **Step 1: Lire l'attribut métal au placement**

Ajouter dans `BlockEntitySluice` (près de `Initialize`) :

```csharp
		public override void OnBlockPlaced(ItemStack byItemStack = null)
		{
			base.OnBlockPlaced(byItemStack);
			metalTexturePath = byItemStack?.Attributes?.GetTreeAttribute("textures")?.GetString("metal") ?? DefaultMetalTexturePath;
			MarkDirty(true);
		}
```

Ceci fonctionne parce que la substitution `{metal}` → code réel du métal (ex. `"copper"`) dans `textures.metal` de la recette (Task 12) est faite automatiquement par le moteur au moment de la résolution de la recette (`RecipeBase.GenerateRecipesForAllIngredientCombinations` → `FillPlaceHolder`), avant même que le joueur ne pose l'item — `byItemStack.Attributes` contient donc déjà le chemin de texture entièrement résolu (ex. `"block/metal/ingot/copper"`), pas un placeholder.

- [ ] **Step 2: Build**

Run: `dotnet build "EnrichedPanning.csproj"`
Expected: `Build succeeded.`

- [ ] **Step 3: Commit**

```bash
git add src/BlockEntitySluice.cs
git commit -m "Persist the crafted riffle metal texture path on block placement"
```

---

### Task 15: Rendu — texture métal par instance + couches du rebord

**Files:**
- Modify: `src/BlockEntitySluice.cs` (ajout `OnTesselation`, classe `SluiceMetalTextureSource`)

**Zone d'incertitude explicite** : cette tâche est la plus profonde en interne moteur de tout le plan. Les signatures utilisées ci-dessous sont vérifiées (décompilation `ITesselatorAPI`, `MeshData`, `ITextureAtlasAPI`), mais le placement exact des couches (offsets numériques) est un premier jet à ajuster visuellement en jeu — non vérifiable en headless (cf. `CONTEXT.md`, section "Méthode de test").

- [ ] **Step 1: Ajouter la classe `SluiceMetalTextureSource`**

Ajouter en fin de `src/BlockEntitySluice.cs`, dans le même fichier mais hors de la classe `BlockEntitySluice` (namespace `EnrichedPanning`) :

```csharp
	// Resolves the "metal" texture code to whatever path is stored on the owning BlockEntity
	// (metalTexturePath), everything else falls back to the block's own default texture source.
	// Mirrors the item->block per-instance attribute pattern used by BlockEntityGenericTypedContainer.
	class SluiceMetalTextureSource : ITexPositionSource
	{
		readonly ITexPositionSource defaultSource;
		readonly ITextureAtlasAPI atlas;
		readonly AssetLocation metalTextureLoc;

		public SluiceMetalTextureSource(ITexPositionSource defaultSource, ITextureAtlasAPI atlas, string metalTexturePath, string domain)
		{
			this.defaultSource = defaultSource;
			this.atlas = atlas;
			metalTextureLoc = AssetLocation.Create(metalTexturePath, domain);
		}

		public TextureAtlasPosition this[string textureCode]
		{
			get
			{
				if (textureCode == "metal")
				{
					atlas.GetOrInsertTexture(metalTextureLoc, out _, out TextureAtlasPosition texPos, null, 0f);
					return texPos;
				}
				return defaultSource[textureCode];
			}
		}

		public Size2i AtlasSize => atlas.Size;
	}
```

- [ ] **Step 2: Ajouter `OnTesselation` dans `BlockEntitySluice`**

```csharp
		public override bool OnTesselation(ITerrainMeshPool mesher, ITesselatorAPI tesselator)
		{
			ICoreClientAPI capi = (ICoreClientAPI)Api;
			AssetLocation shapeLoc = new AssetLocation(Block.Code.Domain, "shapes/block/sluice.json");
			Shape shape = Shape.TryGet(capi, shapeLoc);
			if (shape == null) return false;

			ITexPositionSource defaultSource = tesselator.GetTextureSource(Block, 0, false);
			SluiceMetalTextureSource texSource = new SluiceMetalTextureSource(
				defaultSource, capi.BlockTextureAtlas, metalTexturePath ?? DefaultMetalTexturePath, Block.Code.Domain);

			TesselationMetaData meta = new TesselationMetaData
			{
				TexSource = texSource,
				TypeForLogging = "sluice"
			};
			tesselator.TesselateShape(meta, shape, out MeshData sluiceMesh);

			string side = Block?.Variant["side"] ?? "north";
			int angleDeg = SideAngleDeg.TryGetValue(side, out int a) ? a : 0;
			sluiceMesh.Rotate(new Vec3f(0.5f, 0.5f, 0.5f), 0f, angleDeg * GameMath.DEG2RAD, 0f);
			mesher.AddMeshData(sluiceMesh);

			AddStoredMaterialLayers(mesher, tesselator);
			return true;
		}

		// Renders storedMaterial.StackSize distinct stacked layers on feed_ledge_floor (1 unit = 1
		// layer, no banding - up to MaxStoredUnits=16), reusing the stored block's own default mesh
		// scaled flat and offset upward per layer. FIRST-PASS OFFSETS: floorTopY/ledgeZOffset/
		// layerHeight below are derived from the shape's authored coordinates (feed_ledge_floor spans
		// local y:2-3, z:-7.5..0.5 of 16 units) but not yet visually confirmed in-game - adjust after
		// testing per CONTEXT.md's "Non résolu" testing constraints.
		void AddStoredMaterialLayers(ITerrainMeshPool mesher, ITesselatorAPI tesselator)
		{
			if (storedMaterial == null || storedMaterial.StackSize <= 0) return;

			int layerCount = System.Math.Min(storedMaterial.StackSize, MaxStoredUnits);
			tesselator.TesselateBlock(storedMaterial.Block, out MeshData baseLayerMesh);

			const float floorTopY = 3.0f / 16f;
			const float layerHeight = 0.03f;
			const float ledgeZOffset = -0.71875f; // recenters the default cube (centered at z=0.5) onto feed_ledge_floor's own z-center (~0.21875 upstream of block center)

			string side = Block?.Variant["side"] ?? "north";
			int angleDeg = SideAngleDeg.TryGetValue(side, out int a) ? a : 0;

			for (int i = 0; i < layerCount; i++)
			{
				MeshData layerMesh = baseLayerMesh.Clone();
				layerMesh.Scale(new Vec3f(0.5f, 0f, 0.5f), 0.75f, 0.08f, 0.75f);
				layerMesh.Translate(0f, floorTopY + i * layerHeight, ledgeZOffset);
				layerMesh.Rotate(new Vec3f(0.5f, 0.5f, 0.5f), 0f, angleDeg * GameMath.DEG2RAD, 0f);
				mesher.AddMeshData(layerMesh);
			}
		}
```

- [ ] **Step 3: Re-tesséler quand `metalTexturePath` ou `storedMaterial` changent**

Le moteur ne rappelle `OnTesselation` que lors du (re)chargement du chunk, pas à chaque changement d'état. Ajouter un appel à invalider/redemander le mesh du chunk après un changement pertinent — dans `OnBlockPlaced` (Task 14), `TryAddMaterial`, `TryRemoveMaterial`, et `ProcessOneUnit`, après le `MarkDirty(true)` déjà présent dans chacune, ajouter :

```csharp
			MarkDirty(true, null); // redemande aussi le remesh du chunk côté client (couches/texture)
```

**Vérification en jeu requise** : confirmer que `MarkDirty(true)` (variante à un seul booléen `redrawOnClient`, déjà utilisée partout dans ce fichier) suffit à déclencher un nouveau `OnTesselation` — c'est le comportement attendu du paramètre `redrawOnClient`, mais seul un test visuel en jeu peut le confirmer. Si le mesh ne se met pas à jour après un ajout/retrait, vérifier `BlockEntity.MarkDirty` dans les sources décompilées pour la bonne surcharge à appeler.

- [ ] **Step 4: Build**

Run: `dotnet build "EnrichedPanning.csproj"`
Expected: `Build succeeded.`

- [ ] **Step 5: Commit**

```bash
git add src/BlockEntitySluice.cs
git commit -m "Render per-instance riffle metal texture and feed ledge material layers"
```

---

### Task 16: Lang, description, et vérification headless complète

**Files:**
- Modify: `assets/enrichedpanning/lang/en.json`, `assets/enrichedpanning/lang/fr.json`

- [ ] **Step 1: Nettoyer et compléter les fichiers de langue**

Remplacer `assets/enrichedpanning/lang/en.json` :

```json
{
	"block-sluice-*": "Sluice",
	"blockdesc-sluice-*": "A river-mode sluice. Feed it sand or gravel a layer at a time, place it at the tip of a flowing water source, and collect the washed loot from the outlet.",
	"blockhelp-sluice-feed": "Feed sand/gravel",
	"blockhelp-sluice-retrieve": "Retrieve stored material",
	"item-sluice-riffle": "Sluice riffle kit",
	"placefailure-requiresflowingwater": "The sluice needs flowing water, not still water",
	"placefailure-requiresstreamtip": "This isn't the end of the stream yet - the water source can still extend further here",
	"placefailure-requiresstraightflow": "The current here is too messy/diagonal for the sluice to work"
}
```

Remplacer `assets/enrichedpanning/lang/fr.json` :

```json
{
	"block-sluice-*": "Sluice d'orpaillage",
	"blockdesc-sluice-*": "Un sluice en mode rivière. Alimente-le en sable ou en gravier une couche à la fois, place-le au bout d'une source d'eau qui coule, et récupère le loot lavé à la sortie.",
	"blockhelp-sluice-feed": "Alimenter en sable/gravier",
	"blockhelp-sluice-retrieve": "Retirer le matériau stocké",
	"item-sluice-riffle": "Kit de riffle pour sluice",
	"placefailure-requiresflowingwater": "Le sluice a besoin d'eau qui coule, pas d'eau immobile",
	"placefailure-requiresstreamtip": "Ce n'est pas encore le bout du courant - la source peut encore s'étendre ici",
	"placefailure-requiresstraightflow": "Le courant est trop désordonné/diagonal ici pour que le sluice fonctionne"
}
```

- [ ] **Step 2: Incrémenter la version du mod**

Dans `modinfo.json`, incrémenter le patch de version (cf. `CONTEXT.md` "Process de livraison").

- [ ] **Step 3: Build complet**

Run: `dotnet build "EnrichedPanning.csproj"`
Expected: `Build succeeded.` — 0 erreur.

- [ ] **Step 4: Test headless serveur**

Suivre la méthode déjà établie dans `CONTEXT.md` ("Méthode de test") :
1. Copier `EnrichedPanning.dll` + `modinfo.json` + `assets/` dans un dossier de test isolé.
2. Lancer `VintagestoryServer.exe --dataPath <test>` en headless.
3. Vérifier l'absence d'exception dans `Logs/server-main.log` (en particulier : chargement du blocktype `sluice`, de l'itemtype `sluice-riffle`, du patch `pan-wooden-class-override.json`, de la recette `sluice-metal-parts.json`, du shape `block/sluice.json`, et tout avertissement "shape not found" concernant `item/sluice-riffle.json` — cf. la dépendance manquante notée en Task 13).
4. Confirmer `Dedicated Server now running`.
5. Tuer le processus et nettoyer le dossier de test.

- [ ] **Step 5: Mettre à jour `CONTEXT.md`**

Ajouter dans la section "Gotchas découverts" les nouveaux points appris pendant l'implémentation (au minimum) :
- Le pattern `BlockHandPan` dupliquant `BlockPan.OnHeldInteractStop`/`CreateDrop` — risque de désynchronisation si le jeu met à jour `BlockPan`.
- Le shape `item/sluice-riffle.json` potentiellement manquant (à confirmer/résoudre selon ce que révèle le test headless).
- Tout ajustement fait aux offsets de `AddStoredMaterialLayers` après confirmation visuelle par l'utilisateur.

Retirer les points devenus obsolètes (coffre, animation `chestopen`, comportement "coffre plein").

- [ ] **Step 6: Commit final**

```bash
git add assets/enrichedpanning/lang/en.json assets/enrichedpanning/lang/fr.json modinfo.json CONTEXT.md
git commit -m "Update lang files, bump mod version, refresh CONTEXT.md for the sluice revision"
```

---

## Note d'ordonnancement

Tasks 9 et 13 sont interdépendantes (`EnrichedPanningModSystem.cs` référence `ItemSluiceRiffle` avant qu'il n'existe) — le plan les traite dans l'ordre en laissant intentionnellement un état non-buildable entre les deux (documenté à chaque étape). Si exécuté par des sous-agents indépendants (subagent-driven-development), fusionner Tasks 9 et 13 en une seule unité de travail pour éviter de livrer un état intermédiaire cassé à un reviewer.

## Hors périmètre de ce plan (rappel du design doc)

- Pas de vérification continue post-placement de la contrainte "bout du courant" (uniquement à la pose).
- Le bug HUD préexistant (`GetPlacedBlockInteractionHelp` affichant les clés brutes) n'est pas traité, sauf s'il régresse visiblement après le retrait des hints liés au coffre.
- Les seuils numériques (0.0025 pour la vitesse, ×1.5/×0.7 pour le loot) sont des points de départ à ajuster en testant, pas des valeurs finales.
