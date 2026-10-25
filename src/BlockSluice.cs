using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;

namespace EnrichedPanning
{
	public class BlockSluice : Block
	{
		readonly TexturedMeshGuiCache guiMeshCache = new TexturedMeshGuiCache();

		ItemStack[] cachedPannableStacks;
		ItemStack[] cachedScreenStacks;

		// Not flagged "pannable" (classed as soil) but accepted anyway; needs a profile in config/pan-profiles.json.
		static readonly HashSet<string> ExtraPannableCodes = new HashSet<string> { "muddygravel" };

		public static bool IsPannableMaterial(Block block)
		{
			if (block.Code != null && block.Code.Domain == "game" && ExtraPannableCodes.Contains(block.Code.Path)) return true;

			JsonObject attributes = block.Attributes;
			if (attributes == null) return false;
			if (!attributes.IsTrue("pannable")) return false;

			// "pannable" is shared by every "layer" variant ("1".."6" partial, "7" full): only a full block counts.
			string layer = block.Variant["layer"];
			return layer == null || layer == "7";
		}

		public override bool CanPlaceBlock(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, ref string failureCode)
		{
			// The orientable behavior already resolved `this` to the facing variant, so Variant["side"] is reliable here.
			string side = Variant["side"];
			BlockFacing intakeFacing = BlockFacing.FromCode(side) ?? BlockFacing.NORTH;

			if (!TryGetStraightFlowState(world.BlockAccessor, blockSel.Position, intakeFacing, out _, out string flowFailureCode)
				&& !(EnrichedPanningOptions.Current.SluiceAcceptAnyAdjacentWater && HasWaterContact(world.BlockAccessor, blockSel.Position)))
			{
				failureCode = flowFailureCode;
				return false;
			}

			return base.CanPlaceBlock(world, byPlayer, blockSel, ref failureCode);
		}

		// Water (still or flowing, any level) on the sluice's tile or one of its four horizontal neighbours.
		public static bool HasWaterContact(IBlockAccessor blockAccessor, BlockPos pos)
		{
			if (IsWater(blockAccessor, pos)) return true;
			foreach (BlockFacing face in BlockFacing.HORIZONTALS)
			{
				if (IsWater(blockAccessor, pos.AddCopy(face))) return true;
			}
			return false;
		}

		static bool IsAcceptedWater(Block fluidBlock) => fluidBlock.LiquidCode == "water" || fluidBlock.LiquidCode == "saltwater";

		static bool IsWater(IBlockAccessor blockAccessor, BlockPos pos)
		{
			Block fluidBlock = blockAccessor.GetBlock(pos, BlockLayersAccess.Fluid);
			return fluidBlock != null && IsAcceptedWater(fluidBlock);
		}

		// Flowing water at the stream tip (LiquidLevel 1) running straight along requiredFacing - pass the intake facing, NOT .Opposite.
		public static bool TryGetStraightFlowState(IBlockAccessor blockAccessor, BlockPos pos, BlockFacing requiredFacing, out float forward, out string failureCode)
		{
			forward = 0f;
			failureCode = null;

			Block fluidBlock = blockAccessor.GetBlock(pos, BlockLayersAccess.Fluid);
			if (!(fluidBlock is IBlockFlowing flowing) || flowing.IsStill || flowing.IsLava || !IsAcceptedWater(fluidBlock))
			{
				failureCode = "requiresflowingwater";
				return false;
			}

			if (fluidBlock.LiquidLevel != 1)
			{
				failureCode = "requiresstreamtip";
				return false;
			}

			FastVec3f push = flowing.GetPushVector(pos);
			forward = push.X * requiredFacing.Normalf.X + push.Z * requiredFacing.Normalf.Z;
			float lateral = push.X * requiredFacing.Normalf.Z - push.Z * requiredFacing.Normalf.X;
			if (forward <= 0.0005f || Math.Abs(lateral) >= forward * 0.35f)
			{
				failureCode = "requiresstraightflow";
				return false;
			}

			return true;
		}

		// Without this the plain "drops" config resets the crafted wood look on break.
		public override ItemStack[] GetDrops(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, float dropQuantityMultiplier = 1f)
		{
			ItemStack[] drops = base.GetDrops(world, pos, byPlayer, dropQuantityMultiplier);
			if (drops == null) return null;

			BlockEntitySluice be = world.BlockAccessor.GetBlockEntity(pos) as BlockEntitySluice;
			if (be == null) return drops;

			CraftedTextureStamper.PreserveOnDrops<BlockSluice>(drops, null, be.WoodTexturePath);
			return drops;
		}

		// Stamped in code: a static "textures" attribute in the recipe output breaks the handbook's recipe match.
		public override void OnCreatedByCrafting(ItemSlot[] allInputSlots, ItemSlot outputSlot, IRecipeBase byRecipe)
		{
			base.OnCreatedByCrafting(allInputSlots, outputSlot, byRecipe);

			ITreeAttribute textures = null;
			CraftedTextureStamper.TryStampWood(allInputSlots, outputSlot, ref textures);
		}

		// Without this the item icon shows the default mesh; only placed blocks read the crafted textures.
		public override void OnBeforeRender(ICoreClientAPI capi, ItemStack itemstack, EnumItemRenderTarget target, ref ItemRenderInfo renderinfo)
		{
			base.OnBeforeRender(capi, itemstack, target, ref renderinfo);

			ITreeAttribute textures = itemstack.Attributes?.GetTreeAttribute("textures");
			string metalTexturePath = BlockEntitySluice.DefaultMetalTexturePath;
			string woodTexturePath = textures?.GetString("wood") ?? BlockEntitySluice.DefaultWoodTexturePath;

			MultiTextureMeshRef meshRef = guiMeshCache.GetOrCreate(capi, metalTexturePath, woodTexturePath,
				() => BlockEntitySluice.GenSluiceMesh(capi, capi.Tesselator, this, metalTexturePath, woodTexturePath, true));
			if (meshRef == null) return;

			renderinfo.ModelRef = meshRef;
		}

		public override void OnUnloaded(ICoreAPI api)
		{
			base.OnUnloaded(api);
			guiMeshCache.Dispose();
		}

		public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel)
		{
			BlockEntitySluice be = world.BlockAccessor.GetBlockEntity(blockSel.Position) as BlockEntitySluice;
			if (be == null) return base.OnBlockInteractStart(world, byPlayer, blockSel);

			ItemSlot activeSlot = byPlayer.InventoryManager.ActiveHotbarSlot;
			ItemStack heldStack = activeSlot?.Itemstack;

			if (SluiceScreenHolder.IsScreen(heldStack))
			{
				return be.Screen.TryInstall(world.Api, activeSlot) && Commit(be);
			}
			if (heldStack == null && byPlayer.Entity.Controls.ShiftKey && be.Screen.Has)
			{
				be.Screen.TakeOut(world.Api, byPlayer, blockSel.Position);
				return Commit(be);
			}

			bool holdingPannable = heldStack?.Block != null && IsPannableMaterial(heldStack.Block);

			if (holdingPannable && !be.Screen.Has)
			{
				(byPlayer as IServerPlayer)?.SendIngameError("nosluicescreen", Lang.Get("enrichedpanning:sluice-needs-screen"));
				return true;
			}

			if (holdingPannable && be.TryAddMaterial(activeSlot))
			{
				return true;
			}

			return false;
		}

		static bool Commit(BlockEntitySluice be)
		{
			be.MarkDirty(true);
			return true;
		}

		public override void OnBlockBroken(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, float dropQuantityMultiplier = 1f)
		{
			BlockEntitySluice be = world.BlockAccessor.GetBlockEntity(pos) as BlockEntitySluice;
			ItemStack screen = be?.Screen.Stack?.Clone();

			base.OnBlockBroken(world, pos, byPlayer, dropQuantityMultiplier);

			if (screen == null || world.Side != EnumAppSide.Server) return;
			if (byPlayer != null && byPlayer.WorldData.CurrentGameMode == EnumGameMode.Creative) return;

			world.SpawnItemEntity(screen, pos.ToVec3d().Add(0.5, 0.5, 0.5));
		}

		public override WorldInteraction[] GetPlacedBlockInteractionHelp(IWorldAccessor world, BlockSelection selection, IPlayer forPlayer)
		{
			if (cachedPannableStacks == null)
			{
				List<ItemStack> pannableStacks = new List<ItemStack>();
				foreach (Block b in world.Blocks)
				{
					if (!b.IsMissing && IsPannableMaterial(b) && b.CreativeInventoryTabs != null && b.CreativeInventoryTabs.Length != 0)
					{
						pannableStacks.Add(new ItemStack(b));
					}
				}
				cachedPannableStacks = pannableStacks.ToArray();
			}

			if (cachedScreenStacks == null)
			{
				List<ItemStack> screenStacks = new List<ItemStack>();
				foreach (Item item in world.Items)
				{
					if (item?.Code != null && !item.IsMissing && SluiceScreenHolder.IsScreen(new ItemStack(item))) screenStacks.Add(new ItemStack(item));
				}
				cachedScreenStacks = screenStacks.ToArray();
			}

			WorldInteraction[] interactions = new WorldInteraction[]
			{
				new WorldInteraction
				{
					ActionLangCode = Code.Domain + ":blockhelp-sluice-screen",
					MouseButton = EnumMouseButton.Right,
					Itemstacks = cachedScreenStacks
				},
				new WorldInteraction
				{
					// Lang.Get defaults an unprefixed key to the "game" domain, so the domain must be explicit.
					ActionLangCode = Code.Domain + ":blockhelp-sluice-feed",
					MouseButton = EnumMouseButton.Right,
					Itemstacks = cachedPannableStacks
				}
			};

			return interactions.Append(base.GetPlacedBlockInteractionHelp(world, selection, forPlayer));
		}
	}
}
