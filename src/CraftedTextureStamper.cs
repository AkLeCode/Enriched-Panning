using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;

namespace EnrichedPanning
{
	// Done in code, not in the recipe output attributes: a static attribute there breaks the handbook's "Created by" match.
	static class CraftedTextureStamper
	{
		// Only species whose texture is copied into our domain; others would resolve to a missing texture.
		public static readonly HashSet<string> KnownPlankWoodTypes = new HashSet<string>
		{
			"birch", "oak", "maple", "pine", "acacia", "kapok",
			"baldcypress", "larch", "redwood", "ebony", "walnut", "purpleheart"
		};

		// `textures` is created lazily so a non-matching craft stays attribute-free.
		public static void TryStampMetal(ItemSlot[] allInputSlots, ItemSlot outputSlot, string domain, string prefix, ref ITreeAttribute textures)
		{
			foreach (ItemSlot slot in allInputSlots)
			{
				AssetLocation code = slot.Itemstack?.Collectible?.Code;
				if (code == null || code.Domain != domain || !code.Path.StartsWith(prefix)) continue;

				string metalType = code.Path.Substring(prefix.Length);
				textures ??= outputSlot.Itemstack.Attributes.GetOrAddTreeAttribute("textures");
				textures.SetString("metal", "block/metal/ingot/" + metalType);
				break;
			}
		}

		// Only when every plank is the same known species; otherwise the default wood look stays.
		public static void TryStampWood(ItemSlot[] allInputSlots, ItemSlot outputSlot, ref ITreeAttribute textures)
		{
			string woodType = null;
			foreach (ItemSlot slot in allInputSlots)
			{
				AssetLocation code = slot.Itemstack?.Collectible?.Code;
				if (code == null || code.Domain != "game" || !code.Path.StartsWith("plank-")) continue;

				string thisWoodType = code.Path.Substring("plank-".Length);
				if (woodType == null)
				{
					woodType = thisWoodType;
				}
				else if (woodType != thisWoodType)
				{
					woodType = null;
					break;
				}
			}

			if (woodType != null && KnownPlankWoodTypes.Contains(woodType))
			{
				textures ??= outputSlot.Itemstack.Attributes.GetOrAddTreeAttribute("textures");
				textures.SetString("wood", "block/wood/debarked/" + woodType);
			}
		}

		// Without this the plain "drops" config resets the crafted look on break.
		public static void PreserveOnDrops<TBlock>(ItemStack[] drops, string metalPath, string woodPath) where TBlock : Block
		{
			foreach (ItemStack drop in drops)
			{
				if (!(drop?.Block is TBlock)) continue;
				ITreeAttribute textures = drop.Attributes.GetOrAddTreeAttribute("textures");
				if (metalPath != null) textures.SetString("metal", metalPath);
				textures.SetString("wood", woodPath);
			}
		}
	}
}
