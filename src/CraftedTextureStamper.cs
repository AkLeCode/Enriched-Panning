using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;

namespace EnrichedPanning
{
	// Stamps crafted metal/wood textures onto output/dropped itemstacks (shared by BlockSluice, BlockSolderStation).
	// Done in code, not recipe JSON output.attributes - a static attribute there breaks the handbook's "Created by" match.
	static class CraftedTextureStamper
	{
		// Only species with a texture copied into our own domain (AssetLocation.Create defaults to the block's
		// domain, so an unlisted vanilla path would resolve to a missing texture); others fall back to default.
		public static readonly HashSet<string> KnownPlankWoodTypes = new HashSet<string>
		{
			"birch", "oak", "maple", "pine", "acacia", "kapok",
			"baldcypress", "larch", "redwood", "ebony", "walnut", "purpleheart"
		};

		// Stamps the first matching "{domain}:{prefix}{metalType}" ingredient's metal texture onto output.
		// `textures` is lazily created (shared with TryStampWood) so a non-matching craft stays attribute-free.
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

		// Only stamps a wood texture when every plank ingredient is the same known species; mixed or
		// unknown species leave the attribute unset, falling back to the default wood look.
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

		// Preserves a broken block's crafted metal/wood textures onto its dropped itemstack - without this
		// the plain blocktype "drops" config resets it to the default look.
		public static void PreserveOnDrops<TBlock>(ItemStack[] drops, string metalPath, string woodPath) where TBlock : Block
		{
			foreach (ItemStack drop in drops)
			{
				if (!(drop?.Block is TBlock)) continue;
				ITreeAttribute textures = drop.Attributes.GetOrAddTreeAttribute("textures");
				textures.SetString("metal", metalPath);
				textures.SetString("wood", woodPath);
			}
		}
	}
}
