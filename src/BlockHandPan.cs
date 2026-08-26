using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace EnrichedPanning
{
	// Overrides game:pan-wooden to apply the hand-panning loot category modifier; CreateDrop is private in vanilla
	// BlockPan, so OnHeldInteractStop is reimplemented here in full rather than overridden piecemeal.
	// The 3.4f completion threshold and ConsumeSaturation(4f) below must stay in sync with vanilla.
	public class BlockHandPan : BlockPan
	{
		Dictionary<string, PanningDrop[]> ownDropsBySourceMat;

		public override void OnLoaded(ICoreAPI api)
		{
			base.OnLoaded(api);
			ownDropsBySourceMat = PanningDropTable.LoadAndResolve(Attributes["panningDrops"], api.World, "enrichedpanning-handpan");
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

			PanningDrop[] candidates = PanningDropTable.FindCandidates(ownDropsBySourceMat, fromBlockCode);
			if (candidates == null)
			{
				api.World.Logger.Warning("EnrichedPanning: no panningDrops entry matches source material {0}, skipping.", fromBlockCode);
				return;
			}

			string rockVariant = api.World.GetBlock(new AssetLocation(fromBlockCode))?.Variant["rock"];

			ItemStack resultStack = PanningDropTable.RollDrop(candidates, api.World, PanningMethod.Hand, rockVariant, api.World.Logger,
				drop => drop.DropModbyStat != null ? byEntity.Stats.GetBlended(drop.DropModbyStat) : 1f);

			if (resultStack != null)
			{
				if (player == null || !player.InventoryManager.TryGiveItemstack(resultStack, true))
				{
					api.World.SpawnItemEntity(resultStack, byEntity.Pos.XYZ);
				}
			}
		}
	}
}
