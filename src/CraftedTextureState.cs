using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;

namespace EnrichedPanning
{
	// Per-instance metal/wood texture paths, set at crafting time (see CraftedTextureStamper) rather than fixed in the blocktype JSON.
	// Shared by BlockEntitySluice and BlockEntitySolderStation, which only differ in default paths.
	class CraftedTextureState
	{
		readonly string defaultMetalTexturePath;
		readonly string defaultWoodTexturePath;
		string metalTexturePath;
		string woodTexturePath;

		public string MetalTexturePath => metalTexturePath ?? defaultMetalTexturePath;
		public string WoodTexturePath => woodTexturePath ?? defaultWoodTexturePath;

		public CraftedTextureState(string defaultMetalTexturePath, string defaultWoodTexturePath)
		{
			this.defaultMetalTexturePath = defaultMetalTexturePath;
			this.defaultWoodTexturePath = defaultWoodTexturePath;
		}

		public void ReadFromCraftingStack(ItemStack byItemStack)
		{
			ITreeAttribute textures = byItemStack?.Attributes?.GetTreeAttribute("textures");
			metalTexturePath = textures?.GetString("metal") ?? defaultMetalTexturePath;
			woodTexturePath = textures?.GetString("wood") ?? defaultWoodTexturePath;
		}

		public void FromTreeAttributes(ITreeAttribute tree)
		{
			metalTexturePath = tree.GetString("metalTexturePath", defaultMetalTexturePath);
			woodTexturePath = tree.GetString("woodTexturePath", defaultWoodTexturePath);
		}

		public void ToTreeAttributes(ITreeAttribute tree)
		{
			tree.SetString("metalTexturePath", metalTexturePath ?? defaultMetalTexturePath);
			tree.SetString("woodTexturePath", woodTexturePath ?? defaultWoodTexturePath);
		}
	}
}
