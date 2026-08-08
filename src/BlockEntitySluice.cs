using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace EnrichedPanning
{
	public class BlockEntitySluice : BlockEntity
	{
		// Manual panning reference cycle is 3.4s (BlockPan.OnHeldInteractStop). River mode speed is a
		// multiplier on top of this reference, tiered by the current's strength (see GetFlowSpeedMultiplier).
		public const float ManualPanningSeconds = 3.4f;

		public const int ChargesPerBlock = 8;

		// Own copy of vanilla's "sounds/player/panning.ogg" (the same clip BlockPan.OnHeldInteractStep
		// plays once per manual panning attempt), under the mod's own domain at
		// assets/enrichedpanning/sounds/sluice/wash.ogg - swap that file to change the sound, no code
		// change needed. Domain prefix is required here (unlike a bare "sounds/..." path, which would
		// default to the "game" domain) since this now lives under our own domain instead. PlaySoundAt
		// takes the path WITHOUT the file extension.
		static readonly AssetLocation PanningSoundLocation = new AssetLocation("enrichedpanning:sounds/sluice/wash");

		// Own copies of vanilla's "sounds/block/sand.ogg" / "sounds/block/gravel.ogg" (the same clips
		// BlockBehaviorFallSounds/BlockSounds.Place play when those blocks are placed normally), under
		// enrichedpanning:sounds/sluice/ - played here instead when feeding the sluice, since dropping
		// material onto the ledge is never itself a real block placement.
		static readonly AssetLocation SandPlaceSoundLocation = new AssetLocation("enrichedpanning:sounds/sluice/sand-place");
		static readonly AssetLocation GravelPlaceSoundLocation = new AssetLocation("enrichedpanning:sounds/sluice/gravel-place");

		// Spawn area for processing dust, in the unrotated "north" orientation - covers the working
		// stretch of the model (feed ledge through the riffles) rather than a single fixed point near
		// the screen, and sits lower (Y 0.25-0.4) than the original single-point offset (Y 0.58) did.
		static readonly Vec3d DustAreaNativeMin = new Vec3d(0.05, 0.25, -0.4);
		static readonly Vec3d DustAreaNativeMax = new Vec3d(0.95, 0.4, 0.8);

		// North/south swapped from the naive 0/180 mapping - confirmed backwards by user testing (east/
		// west were correct as authored, north/south had the model facing the wrong way). East/west
		// left untouched.
		static readonly Dictionary<string, int> SideAngleDeg = new Dictionary<string, int>
		{
			{ "north", 180 }, { "east", 90 }, { "south", 0 }, { "west", 270 }
		};

		ItemStack storedMaterial;
		double accumSeconds;

		string metalTexturePath;
		public const string DefaultMetalTexturePath = "block/metal/ingot/leadsolder";
		public string MetalTexturePath => metalTexturePath ?? DefaultMetalTexturePath;

		string woodTexturePath;
		public const string DefaultWoodTexturePath = "block/wood/chest/sides";
		public string WoodTexturePath => woodTexturePath ?? DefaultWoodTexturePath;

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

		public override void OnBlockPlaced(ItemStack byItemStack = null)
		{
			base.OnBlockPlaced(byItemStack);
			ITreeAttribute textures = byItemStack?.Attributes?.GetTreeAttribute("textures");
			metalTexturePath = textures?.GetString("metal") ?? DefaultMetalTexturePath;
			woodTexturePath = textures?.GetString("wood") ?? DefaultWoodTexturePath;
			MarkDirty(true);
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

		void LoadPanningDropsTable()
		{
			Block panBlock = Api.World.GetBlock(new AssetLocation("game", "pan-wooden"));
			JsonObject attr = panBlock?.Attributes?["panningDrops"];
			if (attr == null || !attr.Exists) return;

			dropsBySourceMat = attr.AsObject<Dictionary<string, PanningDrop[]>>();
			if (dropsBySourceMat == null) return;

			PanningDropRateConfig.Current?.ApplyTo(dropsBySourceMat, Api.World.Logger);

			if (!Api.World.Config.GetAsBool("loreContent", true))
			{
				foreach (string key in new List<string>(dropsBySourceMat.Keys))
				{
					dropsBySourceMat[key] = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Where(dropsBySourceMat[key], d => !d.ManMade));
				}
			}

			foreach (PanningDrop[] drops in dropsBySourceMat.Values)
			{
				foreach (PanningDrop drop in drops)
				{
					if (!drop.Code.Path.Contains("{rocktype}"))
					{
						drop.Resolve(Api.World, "enrichedpanning-sluice");
					}
				}
			}
		}

		public bool TryAddMaterial(ItemSlot fromSlot)
		{
			ItemStack incoming = fromSlot.Itemstack;
			if (incoming?.Block == null) return false;

			// Only one block fits on the ledge at a time - reject if it's already occupied (even
			// partially depleted), rather than topping up/stacking multiple charges.
			if (storedMaterial != null && storedMaterial.StackSize > 0) return false;

			storedMaterial = incoming.Clone();
			storedMaterial.StackSize = ChargesPerBlock;

			// Server-only, same reasoning as the wash sound in OnTick: World.PlaySoundAt already
			// broadcasts to nearby clients, so playing it again from client-side prediction would double it.
			if (Api.Side == EnumAppSide.Server)
			{
				AssetLocation placeSound = GetMaterialPlaceSound(incoming.Block.Code.Path);
				if (placeSound != null) Api.World.PlaySoundAt(placeSound, Pos, 0, null, true, 16f, 1f);
			}

			fromSlot.TakeOut(1);
			fromSlot.MarkDirty();
			MarkDirty(true);
			return true;
		}

		// Sand/sandwavy variants get the sand thud, gravel variants get the gravel one - matches the
		// same source-material split the panningDrops wildcard keys use (see PanningDropRateConfig.
		// ProfileToTableKey). Anything else pannable but neither (mod-added material) plays no sound
		// rather than guessing wrong.
		static AssetLocation GetMaterialPlaceSound(string blockCodePath)
		{
			if (blockCodePath.StartsWith("sand")) return SandPlaceSoundLocation;
			if (blockCodePath.StartsWith("gravel")) return GravelPlaceSoundLocation;
			return null;
		}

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

			// Played at the START of each cycle (accumSeconds still 0, i.e. this is the first tick of a
			// fresh cycle) rather than when it completes - gives immediate feedback the moment material
			// starts being washed instead of a silent wait until the first unit drops. Same volume/range
			// as BlockPan's own one-shot (0.5f/8f); randomizePitch=true since this repeats every cycle
			// while processing, unlike the single-attempt manual case.
			if (accumSeconds == 0)
			{
				Api.World.PlaySoundAt(PanningSoundLocation, Pos, 0, null, true, 8f, 0.5f);
			}

			accumSeconds += dt;
			float cycleSeconds = ManualPanningSeconds / speedMultiplier.Value;
			if (accumSeconds >= cycleSeconds)
			{
				accumSeconds = 0;
				ProcessOneUnit();
			}
		}

		// Wind-affected dust motes drifting off the screen while material is being washed, colored to
		// match the actual material being processed.
		void SpawnProcessingParticles()
		{
			if (storedMaterial == null || dustParticles == null) return;

			// Spawn area is DustAreaNativeMin/Max rotated per orientation - rotate both diagonal corners
			// around the block center (matches RotateOffsetForSide's own convention) and re-derive
			// min/max, rather than hand-picking 4 separate boxes: a 90-degree-increment yaw rotation of
			// an axis-aligned box is still axis-aligned, so this is exact, not an approximation.
			Vec3d rotatedMin = RotateOffsetForSide(DustAreaNativeMin);
			Vec3d rotatedMax = RotateOffsetForSide(DustAreaNativeMax);
			double minX = Math.Min(rotatedMin.X, rotatedMax.X);
			double minZ = Math.Min(rotatedMin.Z, rotatedMax.Z);
			double sizeX = Math.Abs(rotatedMax.X - rotatedMin.X);
			double sizeZ = Math.Abs(rotatedMax.Z - rotatedMin.Z);

			Vec3d pos = Pos.ToVec3d();
			dustParticles.MinPos.Set(pos.X + minX, pos.Y + DustAreaNativeMin.Y, pos.Z + minZ);
			dustParticles.AddPos.Set(sizeX, DustAreaNativeMax.Y - DustAreaNativeMin.Y, sizeZ);
			dustParticles.Color = storedMaterial.Collectible.GetRandomColor((ICoreClientAPI)Api, storedMaterial);

			// No imposed flow direction anymore (ambient dust rising off the material, not a directional
			// stream) - just a gentle upward drift with symmetric horizontal jitter, independent of
			// orientation entirely.
			const float jitter = 0.04f;
			dustParticles.MinVelocity.Set(-jitter / 2f, 0.02f, -jitter / 2f);
			dustParticles.AddVelocity.Set(jitter, 0.1f, jitter);

			Api.World.SpawnParticles(dustParticles);
		}

		// "side" variant = the direction the intake screen faces. Water must flow the opposite way
		// (in through the screen, out past the collector chest) for the sluice to accept it.
		BlockFacing GetIntakeFacing()
		{
			string side = Block?.Variant["side"];
			return BlockFacing.FromCode(side) ?? BlockFacing.NORTH;
		}

		// Returns null if this position isn't valid flowing water for the sluice (wrong liquid, still
		// water, or flow not straight-through enough). Otherwise returns the processing speed
		// multiplier for the current's strength: classic water pushVector magnitude ~0.0015/axis ->
		// PanningSluiceSpeedConfig.Current.ClassicWaterSpeedMultiplier (default 1.25x) manual panning
		// speed, rapid water ~0.004/axis -> RapidWaterSpeedMultiplier (default 1.5x). Threshold 0.0025
		// between the two vanilla values (water.json vs rapidwater.json) - a starting point to tune by
		// testing, like the loot modifiers in loot-tables-complete.md. Multipliers themselves
		// are user-configurable via PanningSluiceSpeedConfig.Filename.
		float? GetFlowSpeedMultiplier()
		{
			// Reverted back to checking the sluice's own tile - placement now requires the sluice to sit
			// directly on the stream tip (BlockSluice.CanPlaceBlock), matching this exactly. An earlier
			// version checked the neighboring tile on the intake side instead (to support placing the
			// sluice dry next to a stream), but that made direction detection wrong for some orientations.
			Block fluidBlock = Api.World.BlockAccessor.GetBlock(Pos, BlockLayersAccess.Fluid);
			if (!(fluidBlock is IBlockFlowing flowing) || flowing.IsStill || flowing.IsLava || fluidBlock.LiquidCode != "water")
			{
				return null;
			}

			// LiquidLevel counts down from 7 (source) to 1 as flowing water spreads away from its
			// source (BlockBehaviorFiniteSpreadingLiquid); level 1 is the last block the engine will
			// ever place going outward - i.e. the tip of the stream, exactly what BlockSluice.
			// CanPlaceBlock already required, re-checked every tick in case the stream recedes.
			if (fluidBlock.LiquidLevel != 1)
			{
				return null;
			}

			// Water must run straight through the sluice (intake -> outlet), not diagonally / leak out
			// the sides: the sideways (lateral) component of the flow must stay small relative to the
			// straight-through (forward) component. requiredFlowFacing == GetIntakeFacing() (NOT
			// .Opposite) - matches BlockSluice.CanPlaceBlock's own fix, confirmed backwards by user
			// testing (the accepted orientation had the screen facing away from the water).
			BlockFacing requiredFlowFacing = GetIntakeFacing();
			FastVec3f push = flowing.GetPushVector(Pos);
			float forward = push.X * requiredFlowFacing.Normalf.X + push.Z * requiredFlowFacing.Normalf.Z;
			float lateral = push.X * requiredFlowFacing.Normalf.Z - push.Z * requiredFlowFacing.Normalf.X;
			if (forward <= 0.0005f || Math.Abs(lateral) >= forward * 0.35f) return null;

			PanningSluiceSpeedConfig speedConfig = PanningSluiceSpeedConfig.Current ?? new PanningSluiceSpeedConfig();
			return forward > 0.0025f ? speedConfig.RapidWaterSpeedMultiplier : speedConfig.ClassicWaterSpeedMultiplier;
		}

		bool IsInFlowingWater() => GetFlowSpeedMultiplier().HasValue;

		// Rotates a local offset (authored for the unrotated "side=north" variant) around the
		// block's center by the current variant's angle. Sign/direction matches shape rotateY -
		// flip if it looks mirrored in-game.
		Vec3d RotateOffsetForSide(Vec3d nativeOffset)
		{
			string side = Block?.Variant["side"] ?? "north";
			int angleDeg = SideAngleDeg.TryGetValue(side, out int a) ? a : 0;
			double rad = angleDeg * GameMath.DEG2RAD;
			double cx = nativeOffset.X - 0.5;
			double cz = nativeOffset.Z - 0.5;
			double cos = Math.Cos(rad), sin = Math.Sin(rad);
			double rx = cx * cos - cz * sin;
			double rz = cx * sin + cz * cos;
			return new Vec3d(rx + 0.5, nativeOffset.Y, rz + 0.5);
		}

		void ProcessOneUnit()
		{
			if (dropsBySourceMat == null || storedMaterial == null) return;

			string fromBlockCode = storedMaterial.Block.Code.ToShortString();

			PanningDrop[] candidates = null;
			foreach (string key in dropsBySourceMat.Keys)
			{
				if (WildcardUtil.Match(key, fromBlockCode))
				{
					candidates = dropsBySourceMat[key];
				}
			}

			if (candidates == null)
			{
				Api.World.Logger.Warning("BlockEntitySluice: no panningDrops entry matches source material {0}, skipping.", fromBlockCode);
				return;
			}

			storedMaterial.StackSize -= 1;
			if (storedMaterial.StackSize <= 0) storedMaterial = null;
			MarkDirty(true);

			Block sourceBlock = Api.World.GetBlock(new AssetLocation(fromBlockCode));
			string rockVariant = sourceBlock?.Variant["rock"];

			candidates.Shuffle(Api.World.Rand);
			foreach (PanningDrop drop in candidates)
			{
				double roll = Api.World.Rand.NextDouble();
				float categoryMultiplier = PanningLootCategories.GetMultiplier(drop.Code, PanningMethod.Sluice);
				float chance = drop.Chance.nextFloat() * categoryMultiplier;

				ItemStack resultStack = drop.ResolvedItemstack;
				if (drop.Code.Path.Contains("{rocktype}") && rockVariant != null)
				{
					resultStack = ResolveRockType(drop, rockVariant);
				}

				if (roll < chance && resultStack != null)
				{
					SpawnLootAtOutlet(resultStack.Clone());
					break;
				}
			}
		}

		ItemStack ResolveRockType(PanningDrop drop, string rockVariant)
		{
			string code = drop.Code.Path.Replace("{rocktype}", rockVariant);
			if (drop.Type == EnumItemClass.Block)
			{
				Block block = Api.World.GetBlock(new AssetLocation(code));
				return (block == null) ? null : new ItemStack(block, 1);
			}
			Item item = Api.World.GetItem(new AssetLocation(code));
			return (item == null) ? null : new ItemStack(item, 1);
		}

		// Loot is spawned on the ground at the outlet side - downstream, i.e. GetIntakeFacing() itself
		// (NOT .Opposite; confirmed backwards by user testing, loot was ejecting toward the water
		// instead of away from it - same direction fix as GetFlowSpeedMultiplier/particle drift above)
		// instead of going into an inventory - no more collector chest. If that spot is obstructed,
		// fall back to the block's own position (still a normal ground item drop, just less precisely placed).
		void SpawnLootAtOutlet(ItemStack stack)
		{
			BlockFacing outletFacing = GetIntakeFacing();
			BlockPos outletPos = Pos.AddCopy(outletFacing);
			Vec3d spawnPos = Api.World.BlockAccessor.GetBlock(outletPos).IsReplacableBy(Block)
				? outletPos.ToVec3d().Add(0.5, 0.3, 0.5)
				: Pos.ToVec3d().Add(0.5, 0.95, 0.5);

			Api.World.SpawnItemEntity(stack, spawnPos);
		}

		public override void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor worldForResolving)
		{
			base.FromTreeAttributes(tree, worldForResolving);
			storedMaterial = tree.GetItemstack("storedMaterial");
			storedMaterial?.ResolveBlockOrItem(worldForResolving);
			accumSeconds = tree.GetDouble("accumSeconds", 0);
			metalTexturePath = tree.GetString("metalTexturePath", DefaultMetalTexturePath);
			woodTexturePath = tree.GetString("woodTexturePath", DefaultWoodTexturePath);
		}

		public override void ToTreeAttributes(ITreeAttribute tree)
		{
			base.ToTreeAttributes(tree);
			tree.SetItemstack("storedMaterial", storedMaterial);
			tree.SetDouble("accumSeconds", accumSeconds);
			tree.SetString("metalTexturePath", metalTexturePath ?? DefaultMetalTexturePath);
			tree.SetString("woodTexturePath", woodTexturePath ?? DefaultWoodTexturePath);
		}

		public override void GetBlockInfo(IPlayer forPlayer, System.Text.StringBuilder dsc)
		{
			base.GetBlockInfo(forPlayer, dsc);
			if (storedMaterial != null && storedMaterial.StackSize > 0)
			{
				dsc.AppendLine(storedMaterial.StackSize + "x " + storedMaterial.GetName());
			}
			dsc.AppendLine(IsInFlowingWater() ? "Flowing water detected" : "No flowing water");
		}

		public override bool OnTesselation(ITerrainMeshPool mesher, ITesselatorAPI tesselator)
		{
			ICoreClientAPI capi = (ICoreClientAPI)Api;
			MeshData sluiceMesh = GenSluiceMesh(capi, tesselator, Block, MetalTexturePath, WoodTexturePath);
			if (sluiceMesh == null) return false;

			mesher.AddMeshData(sluiceMesh);
			AddStoredMaterialLayers(mesher, tesselator);
			return true;
		}

		// Shared between the in-world block-entity mesh (above) and BlockSluice.OnBeforeRender's GUI/
		// held/dropped icon mesh - both need the exact same shape+texture-source logic, just fed
		// different metal/wood paths (BlockEntity fields vs. an itemstack's baked craft attributes).
		public static MeshData GenSluiceMesh(ICoreClientAPI capi, ITesselatorAPI tesselator, Block block, string metalTexturePath, string woodTexturePath)
		{
			AssetLocation shapeLoc = new AssetLocation(block.Code.Domain, "shapes/block/sluice.json");
			Shape shape = ObjectCacheUtil.GetOrCreate(capi, "enrichedpanning-sluice-shape", () => Shape.TryGet(capi, shapeLoc));
			if (shape == null) return null;

			ITexPositionSource defaultSource = tesselator.GetTextureSource(block, 0, false);
			SluiceMetalTextureSource texSource = new SluiceMetalTextureSource(
				defaultSource, capi.BlockTextureAtlas, metalTexturePath, woodTexturePath, block.Code.Domain);

			TesselationMetaData meta = new TesselationMetaData
			{
				TexSource = texSource,
				TypeForLogging = "sluice"
			};
			tesselator.TesselateShape(meta, shape, out MeshData sluiceMesh);

			string side = block.Variant["side"] ?? "north";
			int angleDeg = SideAngleDeg.TryGetValue(side, out int a) ? a : 0;
			sluiceMesh.Rotate(new Vec3f(0.5f, 0.5f, 0.5f), 0f, angleDeg * GameMath.DEG2RAD, 0f);
			return sluiceMesh;
		}

		// Renders storedMaterial.StackSize as a SINGLE pile mesh on feed_ledge_floor, height scaled
		// proportionally to the fraction of ChargesPerBlock=8 filled - not one stacked copy per unit
		// (that produced 8 overlapping flattened cubes, each with its own cropped texture, so the
		// steps between them repeated/banded the texture instead of reading as one pile). MaxPileHeight
		// is chosen so a full 8-unit charge lands at the same world-space top (floorTopY + 0.29) the old
		// per-unit stack topped out at (7 steps * 0.03 + one 0.08-tall mesh) - same overall silhouette
		// at full, just one continuous surface instead of 8 sliced ones in between.
		// FIRST-PASS OFFSETS: floorTopY/ledgeZOffset below are derived from the shape's authored
		// coordinates (feed_ledge_floor spans local y:2-3, z:-7.5..0.5 of 16 units) but not yet visually
		// confirmed in-game - adjust after testing per CONTEXT.md's "Non résolu" testing constraints.
		// PERF NOTE: unlike the shape (cached above via ObjectCacheUtil), the tesselated mesh here is
		// rebuilt from scratch on every MarkDirty(true) - deliberately not cached yet, since a correct cache
		// would need to invalidate on metalTexturePath AND storedMaterial identity/count changes. Acceptable
		// for now (few sluices are typically active/visible at once); revisit if it shows up in profiling.
		void AddStoredMaterialLayers(ITerrainMeshPool mesher, ITesselatorAPI tesselator)
		{
			if (storedMaterial?.Block == null || storedMaterial.StackSize <= 0) return;

			int unitCount = System.Math.Min(storedMaterial.StackSize, ChargesPerBlock);
			tesselator.TesselateBlock(storedMaterial.Block, out MeshData pileMesh);

			const float floorTopY = 3.0f / 16f;
			const float maxPileHeight = 7 * 0.03f + 0.08f;
			// X/Z sized to the area feed_ledge_floor actually leaves open between its own rims, not its
			// full footprint: rim_back eats the first 1/16 of Z (-7.5 to -6.5), rim_left/rim_right each
			// eat 1/16 of X (1-2 and 14-15) - leaving X:2-14 (12/16=0.75 wide) by Z:-6.5..0.5 (7/16=0.4375
			// deep), open only on the screen-facing side. Center Z of that interior is -3/16=-0.1875, so
			// the translate below is (-0.1875 - 0.5) = -0.6875, not the floor's own (wider) -0.71875.
			const float layerScaleX = 0.75f;
			const float layerScaleZ = 0.4375f;
			const float ledgeZOffset = -0.6875f;

			float pileHeight = maxPileHeight * (unitCount / (float)ChargesPerBlock);

			// Crop the UV to the same X/Y/Z fractions instead of letting the geometry scale stretch the
			// full texture over the shrunk footprint - keeps the sand texture's own pixel density
			// instead of squashing the whole image into a smaller quad (including on the pile's sides,
			// which shrink by pileHeight rather than layerScaleX/Z).
			CropUvToScale(pileMesh, layerScaleX, pileHeight, layerScaleZ);
			pileMesh.Scale(new Vec3f(0.5f, 0f, 0.5f), layerScaleX, pileHeight, layerScaleZ);
			pileMesh.Translate(0f, floorTopY, ledgeZOffset);

			string side = Block?.Variant["side"] ?? "north";
			int angleDeg = SideAngleDeg.TryGetValue(side, out int a) ? a : 0;
			pileMesh.Rotate(new Vec3f(0.5f, 0.5f, 0.5f), 0f, angleDeg * GameMath.DEG2RAD, 0f);
			mesher.AddMeshData(pileMesh);
		}

		// Crops (rather than stretches) a mesh's UVs toward its own UV-space center, by the same X/Y/Z
		// fractions used for the matching geometry Scale call - one crop factor per world axis, applied
		// per face according to which axes that face's U/V actually map to. Assumes the whole mesh
		// shares one texture region across all faces (true for simple resource blocks like sand/gravel -
		// no separate top/side texture): up/down faces map U/V to world X/Z (confirmed against this
		// shape's own authored "uv" rects, e.g. feed_ledge_floor's up face spans match its X/Z spans
		// exactly), north/south faces map U/V to world X/Y, east/west map U/V to world Z/Y. Cropping
		// side faces' V by scaleY (instead of reusing scaleZ, as an earlier version did) is what actually
		// keeps the texture's pixel density on the pile's sides instead of squashing it vertically -
		// with a fixed 0.08-tall layer that error was invisible, but AddStoredMaterialLayers now scales
		// height per unit count (down to ~0.036 at 1/8), where it wasn't.
		// Relies on mesh.XyzFaces (1..6 = N/E/S/W/U/D per BlockFacing.ALLFACES, 0 = none, one entry per
		// 4-vertex face) - populated by TesselateBlock for a plain cube, so this only works on meshes
		// tesselated that way, not arbitrary shapes.
		static void CropUvToScale(MeshData mesh, float scaleX, float scaleY, float scaleZ)
		{
			float[] uv = mesh.Uv;
			byte[] xyzFaces = mesh.XyzFaces;
			if (uv == null || uv.Length == 0 || xyzFaces == null) return;

			float minU = uv[0], maxU = uv[0], minV = uv[1], maxV = uv[1];
			for (int i = 0; i < uv.Length; i += 2)
			{
				if (uv[i] < minU) minU = uv[i];
				if (uv[i] > maxU) maxU = uv[i];
				if (uv[i + 1] < minV) minV = uv[i + 1];
				if (uv[i + 1] > maxV) maxV = uv[i + 1];
			}

			float centerU = (minU + maxU) / 2f;
			float centerV = (minV + maxV) / 2f;

			const int vertsPerFace = 4;
			int faceCount = System.Math.Min(uv.Length / 2 / vertsPerFace, xyzFaces.Length);
			for (int face = 0; face < faceCount; face++)
			{
				int faceIndex = xyzFaces[face] - 1;
				if (faceIndex < 0) continue;

				// BlockFacing.ALLFACES order: N=0, E=1, S=2, W=3, U=4, D=5.
				float scaleU, scaleV;
				if (faceIndex == 4 || faceIndex == 5) { scaleU = scaleX; scaleV = scaleZ; }
				else if (faceIndex == 0 || faceIndex == 2) { scaleU = scaleX; scaleV = scaleY; }
				else { scaleU = scaleZ; scaleV = scaleY; }

				for (int v = 0; v < vertsPerFace; v++)
				{
					int idx = (face * vertsPerFace + v) * 2;
					if (idx + 1 >= uv.Length) break;
					uv[idx] = centerU + scaleU * (uv[idx] - centerU);
					uv[idx + 1] = centerV + scaleV * (uv[idx + 1] - centerV);
				}
			}
		}
	}

	// Resolves the "metal"/"wood" texture codes to whatever paths are stored on the owning BlockEntity
	// (metalTexturePath/woodTexturePath), everything else falls back to the block's own default texture
	// source. Mirrors the item->block per-instance attribute pattern used by BlockEntityGenericTypedContainer.
	class SluiceMetalTextureSource : ITexPositionSource
	{
		readonly ITexPositionSource defaultSource;
		readonly ITextureAtlasAPI atlas;
		readonly AssetLocation metalTextureLoc;
		readonly AssetLocation woodTextureLoc;

		public SluiceMetalTextureSource(ITexPositionSource defaultSource, ITextureAtlasAPI atlas, string metalTexturePath, string woodTexturePath, string domain)
		{
			this.defaultSource = defaultSource;
			this.atlas = atlas;
			metalTextureLoc = AssetLocation.Create(metalTexturePath, domain);
			woodTextureLoc = AssetLocation.Create(woodTexturePath, domain);
		}

		public TextureAtlasPosition this[string textureCode]
		{
			get
			{
				AssetLocation loc = textureCode switch
				{
					"metal" => metalTextureLoc,
					"wood" => woodTextureLoc,
					_ => null
				};
				if (loc != null)
				{
					atlas.GetOrInsertTexture(loc, out _, out TextureAtlasPosition texPos, null, 0f);
					return texPos;
				}
				return defaultSource[textureCode];
			}
		}

		public Size2i AtlasSize => atlas.Size;
	}
}
