using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;

namespace EnrichedPanning
{
	public class BlockSluice : Block
	{
		public bool IsPannableMaterial(Block block)
		{
			JsonObject attributes = block.Attributes;
			if (attributes == null) return false;
			return attributes.IsTrue("pannable");
		}

		public override bool CanPlaceBlock(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, ref string failureCode)
		{
			Block fluidBlock = world.BlockAccessor.GetBlock(blockSel.Position, BlockLayersAccess.Fluid);
			// Mirrors BlockEntitySluice.IsInFlowingWater's own "is this actually flowing water" check,
			// by design: each needs to validate this independently at a different point in the block's
			// lifecycle - here once at placement time, there every tick at runtime.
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

			// Facing-aware check, matching BlockEntitySluice.GetFlowSpeedMultiplier exactly: by the time
			// CanPlaceBlock runs, BlockBehaviorHorizontalOrientable has already resolved `this` to the
			// facing-correct variant (confirmed via decompiled BlockBehaviorHorizontalOrientable.TryPlaceBlock,
			// which calls CanPlaceBlock on the already-reoriented block), so Variant["side"] is reliable here -
			// unlike an earlier version of this check which wrongly assumed it wasn't and used a direction-
			// agnostic axis check instead, silently allowing backwards placement that would never process.
			// Same calibrated thresholds as BlockEntitySluice's flow-direction check: vanilla water.json
			// pushVector magnitude is ~0.0015/axis vs rapidwater.json's ~0.004/axis - see that file for
			// the full derivation. Not arbitrary, and not an accidental/forgotten duplication.
			string side = Variant["side"];
			BlockFacing intakeFacing = BlockFacing.FromCode(side) ?? BlockFacing.NORTH;
			BlockFacing requiredFlowFacing = intakeFacing.Opposite;
			FastVec3f push = flowing.GetPushVector(blockSel.Position);
			float forward = push.X * requiredFlowFacing.Normalf.X + push.Z * requiredFlowFacing.Normalf.Z;
			float lateral = push.X * requiredFlowFacing.Normalf.Z - push.Z * requiredFlowFacing.Normalf.X;
			if (forward <= 0.0005f || Math.Abs(lateral) >= forward * 0.35f)
			{
				failureCode = "requiresstraightflow";
				return false;
			}

			return base.CanPlaceBlock(world, byPlayer, blockSel, ref failureCode);
		}

		public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel)
		{
			BlockEntitySluice be = world.BlockAccessor.GetBlockEntity(blockSel.Position) as BlockEntitySluice;
			if (be == null) return base.OnBlockInteractStart(world, byPlayer, blockSel);

			ItemSlot activeSlot = byPlayer.InventoryManager.ActiveHotbarSlot;
			ItemStack heldStack = activeSlot?.Itemstack;
			bool holdingPannable = heldStack?.Block != null && IsPannableMaterial(heldStack.Block);

			if (holdingPannable && be.TryAddMaterial(activeSlot))
			{
				return true;
			}

			return false;
		}

		public override WorldInteraction[] GetPlacedBlockInteractionHelp(IWorldAccessor world, BlockSelection selection, IPlayer forPlayer)
		{
			List<ItemStack> pannableStacks = new List<ItemStack>();
			foreach (Block b in world.Blocks)
			{
				if (!b.IsMissing && IsPannableMaterial(b) && b.CreativeInventoryTabs != null && b.CreativeInventoryTabs.Length != 0)
				{
					pannableStacks.Add(new ItemStack(b));
				}
			}

			WorldInteraction[] interactions = new WorldInteraction[]
			{
				new WorldInteraction
				{
					ActionLangCode = "blockhelp-sluice-feed",
					MouseButton = EnumMouseButton.Right,
					Itemstacks = pannableStacks.ToArray()
				}
			};

			return interactions.Append(base.GetPlacedBlockInteractionHelp(world, selection, forPlayer));
		}
	}
}
