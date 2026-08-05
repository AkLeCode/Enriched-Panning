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
		public const int CollectorBoxIndex = 1;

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

			bool onBody = blockSel.SelectionBoxIndex != CollectorBoxIndex;

			if (onBody && byPlayer.Entity.Controls.CtrlKey)
			{
				if (be.TryRemoveMaterial(byPlayer)) return true;
			}

			// Feeding is the narrow case: holding pannable material AND not explicitly aiming at the
			// collector box. Everything else (empty hand, holding something else, or aiming at the
			// chest specifically) opens the collector - easy to hit since it's the default outcome,
			// rather than relying on a precise click on a thin hitbox.
			// NOTE: sneak+click was tried here as an "always open" shortcut, but sneaking while
			// holding a block item is vanilla's own "place this block" signal and conflicted with it
			// (caused blocks to get placed instead of opening the chest) - removed.
			if (onBody)
			{
				ItemSlot activeSlot = byPlayer.InventoryManager.ActiveHotbarSlot;
				ItemStack heldStack = activeSlot?.Itemstack;
				bool holdingPannable = heldStack?.Block != null && IsPannableMaterial(heldStack.Block);

				if (holdingPannable && be.TryAddMaterial(activeSlot))
				{
					return true;
				}
			}

			return be.OnPlayerRightClick(byPlayer, blockSel);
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
				},
				new WorldInteraction
				{
					ActionLangCode = "blockhelp-sluice-retrieve",
					HotKeyCode = "ctrl",
					MouseButton = EnumMouseButton.Right
				},
				new WorldInteraction
				{
					ActionLangCode = "blockhelp-sluice-open",
					MouseButton = EnumMouseButton.Right
				}
			};

			return interactions.Append(base.GetPlacedBlockInteractionHelp(world, selection, forPlayer));
		}
	}
}
