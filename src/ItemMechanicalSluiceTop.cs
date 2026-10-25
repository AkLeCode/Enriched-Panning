using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Util;

namespace EnrichedPanning
{
	// Consumed by right-clicking an in-progress assembly (BlockEntityMechanicalSluice.TryAdvanceAssembly); never placed itself.
	public class ItemMechanicalSluiceTop : Item
	{
		readonly TexturedMeshGuiCache guiMeshCache = new TexturedMeshGuiCache();

		// Metal/wood must match the base's for TryAdvanceAssembly to accept the piece.
		public override void OnCreatedByCrafting(ItemSlot[] allInputSlots, ItemSlot outputSlot, IRecipeBase byRecipe)
		{
			base.OnCreatedByCrafting(allInputSlots, outputSlot, byRecipe);

			ITreeAttribute textures = null;
			CraftedTextureStamper.TryStampMetal(allInputSlots, outputSlot, "game", "metalnailsandstrips-", ref textures);
			CraftedTextureStamper.TryStampWood(allInputSlots, outputSlot, ref textures);
		}

		public override void OnBeforeRender(ICoreClientAPI capi, ItemStack itemstack, EnumItemRenderTarget target, ref ItemRenderInfo renderinfo)
		{
			base.OnBeforeRender(capi, itemstack, target, ref renderinfo);

			ITreeAttribute textures = itemstack.Attributes?.GetTreeAttribute("textures");
			string metalTexturePath = textures?.GetString("metal") ?? BlockEntityMechanicalSluice.DefaultMetalTexturePath;
			string woodTexturePath = textures?.GetString("wood") ?? BlockEntityMechanicalSluice.DefaultWoodTexturePath;

			MultiTextureMeshRef meshRef = guiMeshCache.GetOrCreate(capi, metalTexturePath, woodTexturePath,
				() => GenTopMesh(capi, metalTexturePath, woodTexturePath));
			if (meshRef == null) return;

			renderinfo.ModelRef = meshRef;
		}

		// Not shared with TexturedBlockMeshBuilder: GetTextureSource has a separate Item overload.
		MeshData GenTopMesh(ICoreClientAPI capi, string metalTexturePath, string woodTexturePath)
		{
			AssetLocation shapeLoc = new AssetLocation(Code.Domain, "shapes/item/resource/mechanicalsluice-top.json");
			// Fully qualified: CollectibleObject.Shape (a field) hides the Shape type. The "Top grid" bars are the screen, not part of this item.
			Vintagestory.API.Common.Shape shape = TexturedBlockMeshBuilder.LoadShape(capi, "enrichedpanning-mechanicalsluice-top-shape", shapeLoc, "Top grid");
			if (shape == null) return null;

			ITexPositionSource defaultSource = capi.Tesselator.GetTextureSource(this);
			MetalWoodTextureSource texSource = new MetalWoodTextureSource(defaultSource, capi.BlockTextureAtlas, metalTexturePath, woodTexturePath, Code.Domain);

			TesselationMetaData meta = new TesselationMetaData
			{
				TexSource = texSource,
				TypeForLogging = "mechanicalsluice-top"
			};
			capi.Tesselator.TesselateShape(meta, shape, out MeshData mesh);
			return mesh;
		}

		public override void OnUnloaded(ICoreAPI api)
		{
			base.OnUnloaded(api);
			guiMeshCache.Dispose();
		}
	}
}
