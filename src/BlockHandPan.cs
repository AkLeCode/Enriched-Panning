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

			PanningDropRateConfig.Current?.ApplyTo(ownDropsBySourceMat, api.World.Logger);

			if (!api.World.Config.GetAsBool("loreContent", true))
			{
				foreach (string key in new List<string>(ownDropsBySourceMat.Keys))
				{
					ownDropsBySourceMat[key] = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Where(ownDropsBySourceMat[key], d => !d.ManMade));
				}
			}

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
				if (block == null) api.World.Logger.Error("BlockHandPan: failed resolving panning block drop with code {0}. Will skip.", code);
				return block == null ? null : new ItemStack(block, 1);
			}
			Item item = api.World.GetItem(new AssetLocation(code));
			if (item == null) api.World.Logger.Error("BlockHandPan: failed resolving panning item drop with code {0}. Will skip.", code);
			return item == null ? null : new ItemStack(item, 1);
		}
	}
}
