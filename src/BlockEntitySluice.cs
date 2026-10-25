using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnrichedPanning
{
	// Hand-off slot for hoppers/chutes: accepts one block only while the ledge is free and a screen is fitted, so nothing queues.
	class ItemSlotSluiceFeed : ItemSlot
	{
		readonly System.Func<bool> ledgeCanTakeBlock;

		public ItemSlotSluiceFeed(InventoryBase inventory, System.Func<bool> ledgeCanTakeBlock) : base(inventory)
		{
			this.ledgeCanTakeBlock = ledgeCanTakeBlock;
			MaxSlotStackSize = 1;
		}

		public override bool CanHold(ItemSlot sourceSlot)
		{
			return EnrichedPanningOptions.Current.SluiceAcceptHopperFeeding && ledgeCanTakeBlock()
				&& sourceSlot?.Itemstack?.Block != null && BlockSluice.IsPannableMaterial(sourceSlot.Itemstack.Block);
		}

		// TryPutInto (shift-click, hoppers) checks CanTakeFrom, not CanHold.
		public override bool CanTakeFrom(ItemSlot sourceSlot, EnumMergePriority priority = EnumMergePriority.AutoMerge)
		{
			return base.CanTakeFrom(sourceSlot, priority) && CanHold(sourceSlot);
		}
	}

	public class BlockEntitySluice : BlockEntityContainer
	{
		// Vanilla manual panning duration (BlockPan.OnHeldInteractStop).
		public const float ManualPanningSeconds = 3.4f;

		public const int ChargesPerBlock = 8;

		static readonly AssetLocation PanningSoundLocation = new AssetLocation("enrichedpanning:sounds/sluice/wash");

		static readonly AssetLocation SandPlaceSoundLocation = new AssetLocation("enrichedpanning:sounds/sluice/sand-place");
		static readonly AssetLocation GravelPlaceSoundLocation = new AssetLocation("enrichedpanning:sounds/sluice/gravel-place");

		// Dust area for the unrotated "north" orientation.
		static readonly Vec3d DustAreaNativeMin = new Vec3d(0.05, 0.25, -0.4);
		static readonly Vec3d DustAreaNativeMax = new Vec3d(0.95, 0.4, 0.8);
		bool dustAreaResolved;
		double dustMinX, dustMinZ, dustSizeX, dustSizeZ;

		// North/south are swapped from the naive 0/180 mapping so the model faces the right way.
		static readonly Dictionary<string, int> SideAngleDeg = new Dictionary<string, int>
		{
			{ "north", 180 }, { "east", 90 }, { "south", 0 }, { "west", 270 }
		};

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

		public readonly SluiceScreenHolder Screen = new SluiceScreenHolder();

		readonly InventoryGeneric inventory;
		public override InventoryBase Inventory => inventory;
		public override string InventoryClassName => "sluicefeed";

		public BlockEntitySluice()
		{
			// invId must stay null: the real id is set by LateInitialize in base.Initialize.
			inventory = new InventoryGeneric(1, null, null, (slotId, self) => new ItemSlotSluiceFeed(self, () => LedgeCanTakeBlock));
			// Without this delegate hoppers/chutes never push into the inventory.
			inventory.OnGetAutoPushIntoSlot = (atBlockFace, fromSlot) => inventory[0].CanHold(fromSlot) ? inventory[0] : null;
			inventory.OnGetAutoPullFromSlot = atBlockFace => null;
			inventory.SlotModified += slotId =>
			{
				if (Api != null && Api.Side == EnumAppSide.Server && EnrichedPanningOptions.Current.SluiceAcceptHopperFeeding) PullFromFeedBuffer();
			};
		}

		bool LedgeCanTakeBlock => Screen.Has && (storedMaterial == null || storedMaterial.StackSize <= 0);

		public override void Initialize(ICoreAPI api)
		{
			base.Initialize(api);
			LoadPanningDropsTable();
			// Not named OnTick: BlockEntityContainer already declares one.
			RegisterGameTickListener(OnSluiceTick, 500);

			if (Api.Side == EnumAppSide.Client)
			{
				InitDustParticles();
			}
		}

		public override void OnBlockPlaced(ItemStack byItemStack = null)
		{
			base.OnBlockPlaced(byItemStack);
			textureState.ReadFromCraftingStack(byItemStack);

			// Items crafted before swappable screens carry their metal: they come with that screen fitted.
			string legacyMetal = byItemStack?.Attributes?.GetTreeAttribute("textures")?.GetString("metal");
			if (legacyMetal != null && Api.Side == EnumAppSide.Server) Screen.SetLegacy(Api.World, legacyMetal);

			MarkDirty(true);
		}

		void InitDustParticles()
		{
			dustParticles = new SimpleParticleProperties(
				5f, 8f, 0, new Vec3d(), new Vec3d(),
				new Vec3f(-0.05f, 0f, -0.05f), new Vec3f(0.05f, 0.1f, 0.05f),
				1.4f, 0f, 0.22f, 0.5f, EnumParticleModel.Quad)
			{
				// Low on purpose: at 1f wind would scatter the dust instead of letting it follow the current.
				WindAffectednes = 0.2f,
				OpacityEvolve = EvolvingNatFloat.create(EnumTransformFunction.LINEAR, -8f),
				SelfPropelled = false
			};
		}

		void LoadPanningDropsTable()
		{
			dropsBySourceMat = PanningDropTable.BuildResolvedTable(Api.World, "enrichedpanning-sluice");
		}

		public bool TryAddMaterial(ItemSlot fromSlot)
		{
			ItemStack incoming = fromSlot.Itemstack;
			if (incoming?.Block == null) return false;
			if (!Screen.Has) return false;

			// One block at a time, even if the current one is partially used.
			if (storedMaterial != null && storedMaterial.StackSize > 0) return false;

			storedMaterial = incoming.Clone();
			storedMaterial.StackSize = ChargesPerBlock;

			// Server-only: PlaySoundAt already broadcasts to clients.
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

		static AssetLocation GetMaterialPlaceSound(string blockCodePath)
		{
			if (blockCodePath.StartsWith("sand")) return SandPlaceSoundLocation;
			if (blockCodePath.StartsWith("gravel") || blockCodePath.StartsWith("muddygravel")) return GravelPlaceSoundLocation;
			return null;
		}

		void OnSluiceTick(float dt)
		{
			if (Api.Side == EnumAppSide.Server && EnrichedPanningOptions.Current.SluiceAcceptHopperFeeding) PullFromFeedBuffer();

			bool hasMaterial = storedMaterial != null && storedMaterial.StackSize > 0;
			float? speedMultiplier = hasMaterial ? GetFlowSpeedMultiplier() : null;
			bool actuallyProcessing = hasMaterial && speedMultiplier.HasValue;

			// Client only renders; all state changes below stay on the server.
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

			// Played at cycle start for immediate feedback.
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

		void PullFromFeedBuffer()
		{
			if (storedMaterial != null && storedMaterial.StackSize > 0) return;

			ItemSlot feedSlot = inventory[0];
			if (feedSlot.Empty || feedSlot.Itemstack.Block == null || !BlockSluice.IsPannableMaterial(feedSlot.Itemstack.Block)) return;

			TryAddMaterial(feedSlot);
		}

		void SpawnProcessingParticles()
		{
			if (storedMaterial == null || dustParticles == null) return;

			if (!dustAreaResolved)
			{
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

			const float jitter = 0.04f;
			dustParticles.MinVelocity.Set(-jitter / 2f, 0.02f, -jitter / 2f);
			dustParticles.AddVelocity.Set(jitter, 0.1f, jitter);

			Api.World.SpawnParticles(dustParticles);
		}

		// "side" = direction the intake screen faces.
		BlockFacing GetIntakeFacing()
		{
			string side = Block?.Variant["side"];
			return BlockFacing.FromCode(side) ?? BlockFacing.NORTH;
		}

		// Null if not processing. Classic water (push ~0.0015/axis) and rapid water (~0.004/axis) are split at 0.0025.
		float? GetFlowSpeedMultiplier()
		{
			if (!Screen.Has) return null;

			// Re-checked every tick in case the stream recedes.
			PanningSluiceSpeedConfig speedConfig = PanningSluiceSpeedConfig.Current ?? new PanningSluiceSpeedConfig();

			if (!BlockSluice.TryGetStraightFlowState(Api.World.BlockAccessor, Pos, GetIntakeFacing(), out float forward, out _))
			{
				// Modded water (e.g. Realistic Water) can fail the straight-flow test.
				if (EnrichedPanningOptions.Current.SluiceAcceptAnyAdjacentWater && BlockSluice.HasWaterContact(Api.World.BlockAccessor, Pos))
				{
					return speedConfig.ClassicWaterSpeedMultiplier;
				}
				return null;
			}

			return forward > 0.0025f ? speedConfig.RapidWaterSpeedMultiplier : speedConfig.ClassicWaterSpeedMultiplier;
		}

		bool IsInFlowingWater() => GetFlowSpeedMultiplier().HasValue;

		// Rotates an offset authored for "side=north" around the block center.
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

			float screenMultiplier = Screen.DropMultiplier;
			ItemStack resultStack = PanningDropTable.RollDrop(candidates, Api.World, PanningMethod.Sluice, rockVariant, Api.World.Logger, drop => screenMultiplier);
			if (resultStack != null)
			{
				SpawnLootAtOutlet(resultStack);
			}

			Screen.Wear(Api, Pos, 1);
			MarkDirty(true);
		}

		// Outlet is the intake-facing side (NOT .Opposite); falls back to the block itself if that spot is obstructed.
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
			// Saves from before the feed slot existed have no "inventory" subtree.
			if (!tree.HasAttribute("inventory"))
			{
				ITreeAttribute emptyInventory = new TreeAttribute();
				inventory.ToTreeAttributes(emptyInventory);
				tree["inventory"] = emptyInventory;
			}

			base.FromTreeAttributes(tree, worldForResolving);
			storedMaterial = tree.GetItemstack("storedMaterial");
			storedMaterial?.ResolveBlockOrItem(worldForResolving);
			accumSeconds = tree.GetDouble("accumSeconds", 0);
			textureState.FromTreeAttributes(tree);
			Screen.FromTreeAttributes(tree, worldForResolving, textureState.MetalTexturePath, true);
		}

		public override void ToTreeAttributes(ITreeAttribute tree)
		{
			base.ToTreeAttributes(tree);
			tree.SetItemstack("storedMaterial", storedMaterial);
			tree.SetDouble("accumSeconds", accumSeconds);
			textureState.ToTreeAttributes(tree);
			Screen.ToTreeAttributes(tree);
		}

		public override void GetBlockInfo(IPlayer forPlayer, System.Text.StringBuilder dsc)
		{
			base.GetBlockInfo(forPlayer, dsc);
			if (storedMaterial != null && storedMaterial.StackSize > 0)
			{
				dsc.AppendLine(storedMaterial.StackSize + "x " + storedMaterial.GetName());
			}
			dsc.AppendLine(Screen.Describe());
			if (Screen.Has) dsc.AppendLine(IsInFlowingWater() ? "Flowing water detected" : "No flowing water");
		}

		public override bool OnTesselation(ITerrainMeshPool mesher, ITesselatorAPI tesselator)
		{
			ICoreClientAPI capi = (ICoreClientAPI)Api;
			MeshData sluiceMesh = GenSluiceMesh(capi, tesselator, Block, Screen.TexturePath ?? DefaultMetalTexturePath, WoodTexturePath, !Screen.Has);
			if (sluiceMesh == null) return false;

			mesher.AddMeshData(sluiceMesh);
			AddStoredMaterialLayers(mesher, tesselator);
			return true;
		}

		// hideScreen drops the mesh_screen elements (empty chassis, also the item icon).
		public static MeshData GenSluiceMesh(ICoreClientAPI capi, ITesselatorAPI tesselator, Block block, string metalTexturePath, string woodTexturePath, bool hideScreen)
		{
			return TexturedBlockMeshBuilder.GenTexturedBlockMesh(capi, tesselator, block, metalTexturePath, woodTexturePath,
				"enrichedpanning-sluice-shape", "shapes/block/sluice.json", "sluice",
				new Vec3f(0.5f, 0.5f, 0.5f), GetSideAngleDeg(block), hideScreen ? "mesh_screen" : null);
		}

		// One pile scaled by the fill fraction (stacked copies banded the texture). The constants below come from the
		// shape's feed_ledge_floor; the mesh is rebuilt on every MarkDirty(true), uncached.
		void AddStoredMaterialLayers(ITerrainMeshPool mesher, ITesselatorAPI tesselator)
		{
			if (storedMaterial?.Block == null || storedMaterial.StackSize <= 0) return;

			int unitCount = System.Math.Min(storedMaterial.StackSize, ChargesPerBlock);
			tesselator.TesselateBlock(storedMaterial.Block, out MeshData pileMesh);

			const float floorTopY = 3.0f / 16f;
			const float maxPileHeight = 7 * 0.03f + 0.08f;
			// Sized to the area inside the ledge rims (X 2-14, Z -6.5..0.5), not its full footprint.
			const float layerScaleX = 0.75f;
			const float layerScaleZ = 0.4375f;
			const float ledgeZOffset = -0.6875f;

			float pileHeight = maxPileHeight * (unitCount / (float)ChargesPerBlock);

			// Crop the UVs too, otherwise Scale stretches the whole texture over the smaller pile.
			CropUvToScale(pileMesh, layerScaleX, pileHeight, layerScaleZ);
			pileMesh.Scale(new Vec3f(0.5f, 0f, 0.5f), layerScaleX, pileHeight, layerScaleZ);
			pileMesh.Translate(0f, floorTopY, ledgeZOffset);

			int angleDeg = GetSideAngleDeg(Block);
			pileMesh.Rotate(new Vec3f(0.5f, 0.5f, 0.5f), 0f, angleDeg * GameMath.DEG2RAD, 0f);
			mesher.AddMeshData(pileMesh);
		}

		// Crops UVs toward their center per face (up/down X/Z, north/south X/Y, east/west Z/Y); needs mesh.XyzFaces, so cube meshes from TesselateBlock only.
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
