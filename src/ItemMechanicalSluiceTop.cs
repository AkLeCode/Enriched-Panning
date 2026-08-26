using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Util;

namespace EnrichedPanning
{
	// Crafted top piece for the mechanical sluice - held and consumed via right-click to finish an
	// in-progress assembly (see BlockEntityMechanicalSluice.TryAdvanceAssembly). Never placed itself.
	public class ItemMechanicalSluiceTop : Item
	{
		readonly TexturedMeshGuiCache guiMeshCache = new TexturedMeshGuiCache();

		// Metal comes from the mesh-screen ingredient (enrichedpanning:mesh-screen-*), always present in
		// the top recipe - the attached metal/wood must match the base's own for TryAdvanceAssembly's
		// equality check to ever succeed.
		public override void OnCreatedByCrafting(ItemSlot[] allInputSlots, ItemSlot outputSlot, IRecipeBase byRecipe)
		{
			base.OnCreatedByCrafting(allInputSlots, outputSlot, byRecipe);

			ITreeAttribute textures = null;
			CraftedTextureStamper.TryStampMetal(allInputSlots, outputSlot, "enrichedpanning", "mesh-screen-", ref textures);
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

		// Mirrors TexturedBlockMeshBuilder.GenTexturedBlockMesh, but ITesselatorAPI.GetTextureSource has a
		// separate Item overload (different signature from the Block one), so this isn't shared with it.
		MeshData GenTopMesh(ICoreClientAPI capi, string metalTexturePath, string woodTexturePath)
		{
			AssetLocation shapeLoc = new AssetLocation(Code.Domain, "shapes/item/resource/mechanicalsluice-top.json");
			// Fully qualified: CollectibleObject.Shape (a CompositeShape field) would otherwise hide the Shape type here.
			Vintagestory.API.Common.Shape shape = ObjectCacheUtil.GetOrCreate(capi, "enrichedpanning-mechanicalsluice-top-shape",
				() => Vintagestory.API.Common.Shape.TryGet(capi, shapeLoc));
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
