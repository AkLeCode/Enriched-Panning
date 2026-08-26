using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnrichedPanning
{
	public class BlockEntitySluice : BlockEntity
	{
		// Manual cycle is 3.4s (BlockPan.OnHeldInteractStop); river mode multiplies it by current strength.
		public const float ManualPanningSeconds = 3.4f;

		public const int ChargesPerBlock = 8;

		// Own copy of vanilla's panning sound under our domain; PlaySoundAt takes the path without the file extension.
		static readonly AssetLocation PanningSoundLocation = new AssetLocation("enrichedpanning:sounds/sluice/wash");

		// Own copies of vanilla's sand/gravel placement sounds; played here since dropping material onto the ledge isn't a real block placement.
		static readonly AssetLocation SandPlaceSoundLocation = new AssetLocation("enrichedpanning:sounds/sluice/sand-place");
		static readonly AssetLocation GravelPlaceSoundLocation = new AssetLocation("enrichedpanning:sounds/sluice/gravel-place");

		// Dust spawn area for the unrotated "north" orientation, covering the feed ledge through the riffles, not a single point.
		static readonly Vec3d DustAreaNativeMin = new Vec3d(0.05, 0.25, -0.4);
		static readonly Vec3d DustAreaNativeMax = new Vec3d(0.95, 0.4, 0.8);
		// Rotated corners, resolved once on first use - "side" never changes after placement, so redoing this every tick is wasted work.
		bool dustAreaResolved;
		double dustMinX, dustMinZ, dustSizeX, dustSizeZ;

		// North/south are swapped from the naive 0/180 mapping so the model faces the right way; east/west map straight through.
		static readonly Dictionary<string, int> SideAngleDeg = new Dictionary<string, int>
		{
			{ "north", 180 }, { "east", 90 }, { "south", 0 }, { "west", 270 }
		};

		// Falls back to "north" instead of throwing KeyNotFoundException if "side"/block is missing; shared by every rotation call site here.
		static int GetSideAngleDeg(Block block)
		{
			string side = block?.Variant["side"] ?? "north";
			return SideAngleDeg.TryGetValue(side, out int a) ? a : 0;
		}

		ItemStack storedMaterial;
		double accumSeconds;

		public const string DefaultMetalTexturePath = "block/metal/ingot/leadsolder";
		public const string DefaultWoodTexturePath = "block/wood/chest/sides";
		readonly CraftedTextureState textureState = new CraftedTextureState(DefaultMetalTexturePath, DefaultWoodTexturePath);
		public string MetalTexturePath => textureState.MetalTexturePath;
		public string WoodTexturePath => textureState.WoodTexturePath;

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
			textureState.ReadFromCraftingStack(byItemStack);
			MarkDirty(true);
		}

		void InitDustParticles()
		{
			// Same style as the falling sand/gravel dust (FallingBlockParticlesModSystem.dustParticles), but wind-affected and floaty - a mote, not debris.
			dustParticles = new SimpleParticleProperties(
				5f, 8f, 0, new Vec3d(), new Vec3d(),
				new Vec3f(-0.05f, 0f, -0.05f), new Vec3f(0.05f, 0.1f, 0.05f),
				1.4f, 0f, 0.22f, 0.5f, EnumParticleModel.Quad)
			{
				// Low on purpose: at 1f wind would override the water-direction velocity below, scattering dust randomly instead of following the current.
				WindAffectednes = 0.2f,
				OpacityEvolve = EvolvingNatFloat.create(EnumTransformFunction.LINEAR, -8f),
				SelfPropelled = false
			};
		}

		void LoadPanningDropsTable()
		{
			Block panBlock = Api.World.GetBlock(new AssetLocation("game", "pan-wooden"));
			dropsBySourceMat = PanningDropTable.LoadAndResolve(panBlock?.Attributes?["panningDrops"], Api.World, "enrichedpanning-sluice");
		}

		public bool TryAddMaterial(ItemSlot fromSlot)
		{
			ItemStack incoming = fromSlot.Itemstack;
			if (incoming?.Block == null) return false;

			// Only one block fits on the ledge at a time - reject if already occupied, even partially depleted.
			if (storedMaterial != null && storedMaterial.StackSize > 0) return false;

			storedMaterial = incoming.Clone();
			storedMaterial.StackSize = ChargesPerBlock;

			// Server-only: World.PlaySoundAt already broadcasts to clients, so client-side prediction would double it.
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

		// Matches PanningDropRateConfig.ProfileToTableKey's sand/gravel split; anything else plays no sound rather than guessing.
		static AssetLocation GetMaterialPlaceSound(string blockCodePath)
		{
			if (blockCodePath.StartsWith("sand")) return SandPlaceSoundLocation;
			if (blockCodePath.StartsWith("gravel")) return GravelPlaceSoundLocation;
			return null;
		}

		void OnTick(float dt)
		{
			bool hasMaterial = storedMaterial != null && storedMaterial.StackSize > 0;
			float? speedMultiplier = hasMaterial ? GetFlowSpeedMultiplier() : null;
			bool actuallyProcessing = hasMaterial && speedMultiplier.HasValue;

			// Client-only rendering; storedMaterial syncs via the normal BlockEntity tree sync so this check works there too.
			// State mutation below stays server-authoritative.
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

			// Played at cycle START (accumSeconds still 0), not on completion, for immediate feedback.
			// Pitch randomized since this repeats every cycle, unlike the single-attempt manual case.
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

		void SpawnProcessingParticles()
		{
			if (storedMaterial == null || dustParticles == null) return;

			if (!dustAreaResolved)
			{
				// Rotates both diagonal corners and re-derives min/max rather than hand-picking 4 boxes - exact, since 90-degree yaw keeps an axis-aligned box axis-aligned.
				Vec3d rotatedMin = RotateOffsetForSide(DustAreaNativeMin);
				Vec3d rotatedMax = RotateOffsetForSide(DustAreaNativeMax);
				dustMinX = Math.Min(rotatedMin.X, rotatedMax.X);
				dustMinZ = Math.Min(rotatedMin.Z, rotatedMax.Z);
				dustSizeX = Math.Abs(rotatedMax.X - rotatedMin.X);
				dustSizeZ = Math.Abs(rotatedMax.Z - rotatedMin.Z);
				dustAreaResolved = true;
			}

			Vec3d pos = Pos.ToVec3d();
			dustParticles.MinPos.Set(pos.X + dustMinX, pos.Y + DustAreaNativeMin.Y, pos.Z + dustMinZ);
			dustParticles.AddPos.Set(dustSizeX, DustAreaNativeMax.Y - DustAreaNativeMin.Y, dustSizeZ);
			dustParticles.Color = storedMaterial.Collectible.GetRandomColor((ICoreClientAPI)Api, storedMaterial);

			// Ambient upward drift with symmetric horizontal jitter, not a directional stream - independent of orientation.
			const float jitter = 0.04f;
			dustParticles.MinVelocity.Set(-jitter / 2f, 0.02f, -jitter / 2f);
			dustParticles.AddVelocity.Set(jitter, 0.1f, jitter);

			Api.World.SpawnParticles(dustParticles);
		}

		// "side" variant = direction the intake screen faces; water must flow the opposite way (in through the screen) to be accepted.
		BlockFacing GetIntakeFacing()
		{
			string side = Block?.Variant["side"];
			return BlockFacing.FromCode(side) ?? BlockFacing.NORTH;
		}

		// Null if this isn't valid flowing water. Otherwise the speed multiplier for current strength: classic water
		// (pushVector ~0.0015/axis) uses ClassicWaterSpeedMultiplier, rapid water (~0.004/axis) uses RapidWaterSpeedMultiplier,
		// split at threshold 0.0025; both multipliers are configurable via PanningSluiceSpeedConfig.
		float? GetFlowSpeedMultiplier()
		{
			// Checks the sluice's own tile since placement requires sitting on the stream tip (BlockSluice.CanPlaceBlock); re-checked every tick in case the stream recedes.
			if (!BlockSluice.TryGetStraightFlowState(Api.World.BlockAccessor, Pos, GetIntakeFacing(), out float forward, out _))
			{
				return null;
			}

			PanningSluiceSpeedConfig speedConfig = PanningSluiceSpeedConfig.Current ?? new PanningSluiceSpeedConfig();
			return forward > 0.0025f ? speedConfig.RapidWaterSpeedMultiplier : speedConfig.ClassicWaterSpeedMultiplier;
		}

		bool IsInFlowingWater() => GetFlowSpeedMultiplier().HasValue;

		// Rotates a local offset (authored for "side=north") around the block center by the current variant's angle; flip sign if mirrored vs shape rotateY.
		Vec3d RotateOffsetForSide(Vec3d nativeOffset)
		{
			int angleDeg = GetSideAngleDeg(Block);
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

			PanningDrop[] candidates = PanningDropTable.FindCandidates(dropsBySourceMat, fromBlockCode);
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

			ItemStack resultStack = PanningDropTable.RollDrop(candidates, Api.World, PanningMethod.Sluice, rockVariant, Api.World.Logger);
			if (resultStack != null)
			{
				SpawnLootAtOutlet(resultStack);
			}
		}

		// Spawns loot at GetIntakeFacing() itself (NOT .Opposite) - no inventory/collector chest anymore.
		// Falls back to the block's own position if the outlet spot is obstructed.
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
			textureState.FromTreeAttributes(tree);
		}

		public override void ToTreeAttributes(ITreeAttribute tree)
		{
			base.ToTreeAttributes(tree);
			tree.SetItemstack("storedMaterial", storedMaterial);
			tree.SetDouble("accumSeconds", accumSeconds);
			textureState.ToTreeAttributes(tree);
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

		// Shared with BlockSluice.OnBeforeRender's GUI/held/dropped icon mesh - same shape+texture logic, different metal/wood paths.
		public static MeshData GenSluiceMesh(ICoreClientAPI capi, ITesselatorAPI tesselator, Block block, string metalTexturePath, string woodTexturePath)
		{
			return TexturedBlockMeshBuilder.GenTexturedBlockMesh(capi, tesselator, block, metalTexturePath, woodTexturePath,
				"enrichedpanning-sluice-shape", "shapes/block/sluice.json", "sluice",
				new Vec3f(0.5f, 0.5f, 0.5f), GetSideAngleDeg(block));
		}

		// Single pile mesh on feed_ledge_floor, scaled by the ChargesPerBlock fill fraction - not one stacked copy per unit, which banded the texture across overlapping cubes.
		// floorTopY/maxPileHeight/ledgeZOffset are derived from the shape's authored feed_ledge_floor coordinates.
		// PERF: mesh rebuilds on every MarkDirty(true) rather than being cached - fine while few sluices are active; revisit if profiling shows otherwise.
		void AddStoredMaterialLayers(ITerrainMeshPool mesher, ITesselatorAPI tesselator)
		{
			if (storedMaterial?.Block == null || storedMaterial.StackSize <= 0) return;

			int unitCount = System.Math.Min(storedMaterial.StackSize, ChargesPerBlock);
			tesselator.TesselateBlock(storedMaterial.Block, out MeshData pileMesh);

			const float floorTopY = 3.0f / 16f;
			const float maxPileHeight = 7 * 0.03f + 0.08f;
			// X/Z sized to the area feed_ledge_floor leaves open inside its rims, not its full footprint: X:2-14 (0.75 wide), Z:-6.5..0.5 (0.4375 deep).
			// ledgeZOffset is that interior's center Z (-0.1875) minus 0.5.
			const float layerScaleX = 0.75f;
			const float layerScaleZ = 0.4375f;
			const float ledgeZOffset = -0.6875f;

			float pileHeight = maxPileHeight * (unitCount / (float)ChargesPerBlock);

			// Crops UV to the same fractions instead of letting Scale stretch the full texture over the shrunk footprint - keeps pixel density instead of squashing it.
			CropUvToScale(pileMesh, layerScaleX, pileHeight, layerScaleZ);
			pileMesh.Scale(new Vec3f(0.5f, 0f, 0.5f), layerScaleX, pileHeight, layerScaleZ);
			pileMesh.Translate(0f, floorTopY, ledgeZOffset);

			int angleDeg = GetSideAngleDeg(Block);
			pileMesh.Rotate(new Vec3f(0.5f, 0.5f, 0.5f), 0f, angleDeg * GameMath.DEG2RAD, 0f);
			mesher.AddMeshData(pileMesh);
		}

		// Crops mesh UVs toward their own center by the same X/Y/Z fractions as the matching Scale call, per face: up/down->X/Z, north/south->X/Y, east/west->Z/Y.
		// Relies on mesh.XyzFaces (set by TesselateBlock for a plain cube) - only works on cube meshes tesselated that way, not arbitrary shapes.
		internal static void CropUvToScale(MeshData mesh, float scaleX, float scaleY, float scaleZ)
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
}
