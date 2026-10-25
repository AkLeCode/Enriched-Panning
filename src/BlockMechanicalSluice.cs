using System;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using Vintagestory.GameContent.Mechanics;

namespace EnrichedPanning
{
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

		// Connector faces were found by in-game testing; no single rule fits shaft mesh and rotation.
		public static BlockFacing GetGearFacing(Block block)
		{
			BlockFacing side = BlockFacing.FromCode(block.Variant["side"]) ?? BlockFacing.NORTH;
			if (side == BlockFacing.NORTH) return BlockFacing.WEST;
			if (side == BlockFacing.SOUTH) return BlockFacing.EAST;
			if (side == BlockFacing.EAST) return BlockFacing.SOUTH;
			return BlockFacing.NORTH;
		}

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

		// OnBlockBroken picks up one stack via OnPickBlock, so applied-but-unfused fat is respawned loose; a finished machine returns bare base plus top piece.
		public override void OnBlockBroken(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, float dropQuantityMultiplier = 1f)
		{
			BlockEntityMechanicalSluice be = world.BlockAccessor.GetBlockEntity(pos) as BlockEntityMechanicalSluice;
			int greaseApplied = be?.GreaseApplied ?? 0;
			bool wasIncomplete = be != null && !be.IsComplete;
			bool wasComplete = be != null && be.IsComplete;
			string metalTexturePath = be?.MetalTexturePath;
			string woodTexturePath = be?.WoodTexturePath;
			ItemStack screen = be?.Screen.Stack?.Clone();

			base.OnBlockBroken(world, pos, byPlayer, dropQuantityMultiplier);

			if (world.Side != EnumAppSide.Server || (byPlayer != null && byPlayer.WorldData.CurrentGameMode == EnumGameMode.Creative)) return;

			if (screen != null) world.SpawnItemEntity(screen, pos.ToVec3d().Add(0.5, 0.5, 0.5));

			if (wasComplete)
			{
				Item topItem = world.GetItem(new AssetLocation("enrichedpanning", "mechanicalsluice-top"));
				if (topItem != null)
				{
					ItemStack topStack = new ItemStack(topItem, 1);
					ITreeAttribute textures = topStack.Attributes.GetOrAddTreeAttribute("textures");
					textures.SetString("metal", metalTexturePath ?? BlockEntityMechanicalSluice.DefaultMetalTexturePath);
					textures.SetString("wood", woodTexturePath ?? BlockEntityMechanicalSluice.DefaultWoodTexturePath);
					world.SpawnItemEntity(topStack, pos.ToVec3d().Add(0.5, 0.5, 0.5));
				}
			}

			if (wasIncomplete && greaseApplied > 0)
			{
				ItemStack fatStack = new ItemStack(world.GetItem(BlockEntityMechanicalSluice.FatCode), greaseApplied);
				world.SpawnItemEntity(fatStack, pos.ToVec3d().Add(0.5, 0.5, 0.5));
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

		public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel)
		{
			BlockEntityMechanicalSluice be = world.BlockAccessor.GetBlockEntity(blockSel.Position) as BlockEntityMechanicalSluice;
			if (be != null && !be.IsComplete)
			{
				return be.TryAdvanceAssembly(byPlayer);
			}

			if (be != null)
			{
				ItemSlot activeSlot = byPlayer.InventoryManager.ActiveHotbarSlot;
				if (SluiceScreenHolder.IsScreen(activeSlot?.Itemstack))
				{
					if (be.Screen.TryInstall(world.Api, activeSlot, allowFiber: false)) { be.MarkDirty(true); return true; }
					if (!be.Screen.Has) (byPlayer as IServerPlayer)?.SendIngameError("nofiberscreen", Lang.Get("enrichedpanning:mechanicalsluice-no-fiber"));
					return true;
				}
				else if (activeSlot?.Itemstack == null && byPlayer.Entity.Controls.ShiftKey && be.Screen.Has)
				{
					be.Screen.TakeOut(world.Api, byPlayer, blockSel.Position);
					be.MarkDirty(true);
					return true;
				}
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

		// Incomplete machine shows only the currently needed item as the crosshair hint.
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

		public override void OnCreatedByCrafting(ItemSlot[] allInputSlots, ItemSlot outputSlot, IRecipeBase byRecipe)
		{
			base.OnCreatedByCrafting(allInputSlots, outputSlot, byRecipe);

			ITreeAttribute textures = null;
			CraftedTextureStamper.TryStampMetal(allInputSlots, outputSlot, "enrichedpanning", "bande-", ref textures);
			CraftedTextureStamper.TryStampWood(allInputSlots, outputSlot, ref textures);
		}

		static MeshData GenMechanicalSluiceMesh(ICoreClientAPI capi, ITesselatorAPI tesselator, Block block, string metalTexturePath, string woodTexturePath)
		{
			return TexturedBlockMeshBuilder.GenTexturedBlockMesh(capi, tesselator, block, metalTexturePath, woodTexturePath,
				"enrichedpanning-mechanicalsluice-base-shape", "shapes/block/mechanical-sluice-base.json", "mechanicalsluice",
				new Vec3f(0.5f, 0.5f, 0.5f), block.Shape?.rotateY ?? 0f);
		}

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
