using System;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using Vintagestory.GameContent.Mechanics;

namespace EnrichedPanning
{
	// Vanilla's handbook lists every liquid item for ILiquidInterface blocks; filter to water-only
	// to match TryPutLiquid's restriction.
	class HandbookInfoWaterOnly : CollectibleBehaviorHandbookTextAndExtraInfo
	{
		public HandbookInfoWaterOnly(CollectibleObject collObj) : base(collObj) { }

		public override RichTextComponentBase[] GetHandbookInfo(ItemSlot inSlot, ICoreClientAPI capi, ItemStack[] allStacks, ActionConsumable<string> openDetailPageFor)
		{
			ItemStack[] filteredStacks = Array.FindAll(allStacks, stack =>
				BlockLiquidContainerBase.GetContainableProps(stack) == null || BlockEntityMechanicalSluice.IsWaterStack(stack));
			return base.GetHandbookInfo(inSlot, capi, filteredStacks, openDetailPageFor);
		}
	}

	// Can't extend both BlockLiquidContainerBase (bucket-fill/reservoir) and BlockMPBase, so
	// IMechanicalPowerBlock is implemented directly here, forwarding like BlockMPBase's own methods do.
	public class BlockMechanicalSluice : BlockLiquidContainerBase, IMechanicalPowerBlock
	{
		readonly TexturedMeshGuiCache guiMeshCache = new TexturedMeshGuiCache();

		CollectibleBehaviorHandbookTextAndExtraInfo waterOnlyHandbookInfo;

		public override void OnLoaded(ICoreAPI api)
		{
			base.OnLoaded(api);
			waterOnlyHandbookInfo = new HandbookInfoWaterOnly(this);
			waterOnlyHandbookInfo.OnLoaded(api);
		}

		// GetBehavior<T>() looks up by exact type, so this override is the only way to swap in the
		// water-only handbook info instead of the default already attached.
		protected override CollectibleBehavior GetBehavior(CollectibleBehavior[] fromList, Type type, bool withInheritance)
		{
			if (type == typeof(CollectibleBehaviorHandbookTextAndExtraInfo) && waterOnlyHandbookInfo != null)
			{
				return waterOnlyHandbookInfo;
			}
			return base.GetBehavior(fromList, type, withInheritance);
		}

		// Shaft mesh is authored facing west at side=north; rotateYByType rotates it clockwise as side
		// goes N->E->S->W. So actual facing = side rotated one step CCW (N->W, E->N, S->E, W->S).
		public static BlockFacing GetGearFacing(Block block) => (BlockFacing.FromCode(block.Variant["side"]) ?? BlockFacing.NORTH).GetCCW();

		BlockFacing GearFacing => GetGearFacing(this);

		public MechanicalNetwork GetNetwork(IWorldAccessor world, BlockPos pos)
		{
			BlockEntity be = world.BlockAccessor.GetBlockEntity(pos);
			return be?.GetBehavior<BEBehaviorMPConsumer>()?.Network;
		}

		public bool HasMechPowerConnectorAt(IWorldAccessor world, BlockPos pos, BlockFacing face, BlockMPBase forBlock)
		{
			return face == GearFacing;
		}

		public void DidConnectAt(IWorldAccessor world, BlockPos pos, BlockFacing face)
		{
			BlockEntity be = world.BlockAccessor.GetBlockEntity(pos);
			be?.GetBehavior<BEBehaviorMPConsumer>()?.tryConnect(face);
		}

		// BlockContainer.OnBlockBroken picks up exactly one itemstack via OnPickBlock, then removes the
		// block - any fat already applied but not yet fused into a complete machine would otherwise just
		// vanish, so spawn it back loose alongside the base item. A finished machine drops its fused top
		// piece back too (the fat that fused it stays consumed, unlike the pre-fusion case).
		public override void OnBlockBroken(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, float dropQuantityMultiplier = 1f)
		{
			BlockEntityMechanicalSluice be = world.BlockAccessor.GetBlockEntity(pos) as BlockEntityMechanicalSluice;
			int greaseApplied = be?.GreaseApplied ?? 0;
			bool wasIncomplete = be != null && !be.IsComplete;
			bool wasComplete = be != null && be.IsComplete;
			string metalTexturePath = be?.MetalTexturePath;
			string woodTexturePath = be?.WoodTexturePath;

			base.OnBlockBroken(world, pos, byPlayer, dropQuantityMultiplier);

			if (world.Side != EnumAppSide.Server || (byPlayer != null && byPlayer.WorldData.CurrentGameMode == EnumGameMode.Creative)) return;

			if (wasIncomplete && greaseApplied > 0)
			{
				ItemStack fatStack = new ItemStack(world.GetItem(BlockEntityMechanicalSluice.FatCode), greaseApplied);
				world.SpawnItemEntity(fatStack, pos.ToVec3d().Add(0.5, 0.5, 0.5));
			}

			if (wasComplete)
			{
				Item topItem = world.GetItem(new AssetLocation("enrichedpanning", "mechanicalsluice-top"));
				if (topItem == null) return;

				ItemStack topStack = new ItemStack(topItem, 1);
				ITreeAttribute textures = topStack.Attributes.GetOrAddTreeAttribute("textures");
				textures.SetString("metal", metalTexturePath ?? BlockEntityMechanicalSluice.DefaultMetalTexturePath);
				textures.SetString("wood", woodTexturePath ?? BlockEntityMechanicalSluice.DefaultWoodTexturePath);
				world.SpawnItemEntity(topStack, pos.ToVec3d().Add(0.5, 0.5, 0.5));
			}
		}

		// Both overloads write via SetContent, bypassing the slot's CanHold/CanTakeFrom - reject
		// non-water liquids here instead.
		public override int TryPutLiquid(BlockPos pos, ItemStack liquidStack, float desiredLitres)
		{
			return BlockEntityMechanicalSluice.IsWaterStack(liquidStack) ? base.TryPutLiquid(pos, liquidStack, desiredLitres) : 0;
		}

		public override int TryPutLiquid(ItemStack containerStack, ItemStack liquidStack, float desiredLitres)
		{
			return BlockEntityMechanicalSluice.IsWaterStack(liquidStack) ? base.TryPutLiquid(containerStack, liquidStack, desiredLitres) : 0;
		}

		// Falls through to opening the GUI when nothing liquid-related happened, instead of vanilla's
		// no-op default.
		public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel)
		{
			BlockEntityMechanicalSluice be = world.BlockAccessor.GetBlockEntity(blockSel.Position) as BlockEntityMechanicalSluice;
			if (be != null && !be.IsComplete)
			{
				return be.TryAdvanceAssembly(byPlayer);
			}

			if (base.OnBlockInteractStart(world, byPlayer, blockSel))
			{
				// TryPutLiquid only marks the ItemSlot dirty, not the BlockEntity - force a resync so
				// other clients see the new water content.
				(world.BlockAccessor.GetBlockEntity(blockSel.Position) as BlockEntityMechanicalSluice)?.MarkDirty(true);
				return true;
			}

			return be != null && be.OnPlayerRightClick(byPlayer, blockSel);
		}

		// While assembly isn't finished, show only the item currently needed (grease or the top piece)
		// via the engine's own crosshair interaction hint - same mechanism vanilla uses for multi-stage
		// builds (e.g. rollers) - instead of the liquid-transfer hints, which don't apply yet.
		public override WorldInteraction[] GetPlacedBlockInteractionHelp(IWorldAccessor world, BlockSelection selection, IPlayer forPlayer)
		{
			BlockEntityMechanicalSluice be = world.BlockAccessor.GetBlockEntity(selection.Position) as BlockEntityMechanicalSluice;
			if (be == null || be.IsComplete) return base.GetPlacedBlockInteractionHelp(world, selection, forPlayer);

			if (be.AssemblyStage == MechanicalSluiceAssemblyStage.AwaitingGrease)
			{
				int remaining = BlockEntityMechanicalSluice.GreaseRequired - be.GreaseApplied;
				return new[]
				{
					new WorldInteraction
					{
						ActionLangCode = "enrichedpanning:mechanicalsluice-add-grease",
						MouseButton = EnumMouseButton.Right,
						Itemstacks = new[] { new ItemStack(world.GetItem(BlockEntityMechanicalSluice.FatCode), remaining) }
					}
				};
			}

			Item topItem = world.GetItem(new AssetLocation("enrichedpanning", "mechanicalsluice-top"));
			return new[]
			{
				new WorldInteraction
				{
					ActionLangCode = "enrichedpanning:mechanicalsluice-add-top",
					MouseButton = EnumMouseButton.Right,
					Itemstacks = topItem != null ? new[] { new ItemStack(topItem, 1) } : System.Array.Empty<ItemStack>()
				}
			};
		}

		// GetPlacedBlockInfo doesn't call the block entity's own GetBlockInfo, so append it explicitly
		// for the hover tooltip.
		public override string GetPlacedBlockInfo(IWorldAccessor world, BlockPos pos, IPlayer forPlayer)
		{
			string baseInfo = base.GetPlacedBlockInfo(world, pos, forPlayer);
			if (!(world.BlockAccessor.GetBlockEntity(pos) is BlockEntityMechanicalSluice be)) return baseInfo;

			StringBuilder dsc = new StringBuilder();
			be.GetBlockInfo(forPlayer, dsc);
			return string.IsNullOrEmpty(baseInfo) ? dsc.ToString() : baseInfo + "\n" + dsc;
		}

		// Fallback for break paths that call GetDrops directly (e.g. explosions); normal player breaks
		// use OnPickBlock below instead.
		public override ItemStack[] GetDrops(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, float dropQuantityMultiplier = 1f)
		{
			ItemStack[] drops = base.GetDrops(world, pos, byPlayer, dropQuantityMultiplier);
			if (drops == null) return null;

			BlockEntityMechanicalSluice be = world.BlockAccessor.GetBlockEntity(pos) as BlockEntityMechanicalSluice;
			if (be == null) return drops;

			CraftedTextureStamper.PreserveOnDrops<BlockMechanicalSluice>(drops, be.MetalTexturePath, be.WoodTexturePath);
			return drops;
		}

		// Normal breaks use OnPickBlock, not GetDrops above. Strip the water slot (index 0) so it
		// doesn't persist, and stamp textures here since GetDrops doesn't run for this path.
		public override ItemStack OnPickBlock(IWorldAccessor world, BlockPos pos)
		{
			ItemStack stack = base.OnPickBlock(world, pos);
			if (stack == null) return stack;

			ItemStack[] contents = GetContents(world, stack);
			if (contents != null && contents.Length > 0)
			{
				contents[0] = null;
				SetContents(stack, contents);
			}

			if (world.BlockAccessor.GetBlockEntity(pos) is BlockEntityMechanicalSluice be)
			{
				CraftedTextureStamper.PreserveOnDrops<BlockMechanicalSluice>(new[] { stack }, be.MetalTexturePath, be.WoodTexturePath);
				be.StampAssemblyProgress(stack);
			}

			return stack;
		}

		// Metal comes from the bande ingredient (enrichedpanning:bande-*), always present in the base recipe.
		public override void OnCreatedByCrafting(ItemSlot[] allInputSlots, ItemSlot outputSlot, IRecipeBase byRecipe)
		{
			base.OnCreatedByCrafting(allInputSlots, outputSlot, byRecipe);

			ITreeAttribute textures = null;
			CraftedTextureStamper.TryStampMetal(allInputSlots, outputSlot, "enrichedpanning", "bande-", ref textures);
			CraftedTextureStamper.TryStampWood(allInputSlots, outputSlot, ref textures);
		}

		// Builds the GUI/hotbar/held/dropped icon mesh; the in-world mesh comes from
		// BlockEntityMechanicalSluice's animUtil rendering instead.
		static MeshData GenMechanicalSluiceMesh(ICoreClientAPI capi, ITesselatorAPI tesselator, Block block, string metalTexturePath, string woodTexturePath)
		{
			return TexturedBlockMeshBuilder.GenTexturedBlockMesh(capi, tesselator, block, metalTexturePath, woodTexturePath,
				"enrichedpanning-mechanicalsluice-base-shape", "shapes/block/mechanical-sluice-base.json", "mechanicalsluice",
				new Vec3f(0.5f, 0.5f, 0.5f), block.Shape?.rotateY ?? 0f);
		}

		// Without this override, the icon shows the block's default baked mesh instead of the crafted
		// textures - same as BlockSluice.OnBeforeRender.
		public override void OnBeforeRender(ICoreClientAPI capi, ItemStack itemstack, EnumItemRenderTarget target, ref ItemRenderInfo renderinfo)
		{
			base.OnBeforeRender(capi, itemstack, target, ref renderinfo);

			ITreeAttribute textures = itemstack.Attributes?.GetTreeAttribute("textures");
			string metalTexturePath = textures?.GetString("metal") ?? BlockEntityMechanicalSluice.DefaultMetalTexturePath;
			string woodTexturePath = textures?.GetString("wood") ?? BlockEntityMechanicalSluice.DefaultWoodTexturePath;

			MultiTextureMeshRef meshRef = guiMeshCache.GetOrCreate(capi, metalTexturePath, woodTexturePath,
				() => GenMechanicalSluiceMesh(capi, capi.Tesselator, this, metalTexturePath, woodTexturePath));
			if (meshRef == null) return;

			renderinfo.ModelRef = meshRef;
		}

		public override void OnUnloaded(ICoreAPI api)
		{
			base.OnUnloaded(api);
			guiMeshCache.Dispose();
		}
	}
}
