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
		readonly TexturedMeshGuiCache guiMeshCache = new TexturedMeshGuiCache();

		// Cached for GetPlacedBlockInteractionHelp - world.Blocks is fixed once loading finishes, so this only needs scanning once.
		ItemStack[] cachedPannableStacks;

		public static bool IsPannableMaterial(Block block)
		{
			JsonObject attributes = block.Attributes;
			if (attributes == null) return false;
			if (!attributes.IsTrue("pannable")) return false;

			// Sand/gravel-layered blocks share "pannable: true" across the whole "layer" variant group
			// ("1".."6" = partial pile, "7" = full block) - only "7" or no "layer" variant counts as complete.
			string layer = block.Variant["layer"];
			return layer == null || layer == "7";
		}

		// Must be placed directly on the stream tip, mesh_screen facing the water source. Matches
		// BlockEntitySluice.GetFlowSpeedMultiplier's runtime check - see TryGetStraightFlowState below.
		public override bool CanPlaceBlock(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, ref string failureCode)
		{
			// BlockBehaviorHorizontalOrientable has already resolved `this` to the facing-correct variant here, so Variant["side"] is reliable.
			string side = Variant["side"];
			BlockFacing intakeFacing = BlockFacing.FromCode(side) ?? BlockFacing.NORTH;

			if (!TryGetStraightFlowState(world.BlockAccessor, blockSel.Position, intakeFacing, out _, out string flowFailureCode))
			{
				failureCode = flowFailureCode;
				return false;
			}

			return base.CanPlaceBlock(world, byPlayer, blockSel, ref failureCode);
		}

		// True if real flowing water sits at the stream tip (LiquidLevel 1), flowing straight along
		// requiredFacing - pass the intake facing itself, NOT .Opposite.
		public static bool TryGetStraightFlowState(IBlockAccessor blockAccessor, BlockPos pos, BlockFacing requiredFacing, out float forward, out string failureCode)
		{
			forward = 0f;
			failureCode = null;

			Block fluidBlock = blockAccessor.GetBlock(pos, BlockLayersAccess.Fluid);
			if (!(fluidBlock is IBlockFlowing flowing) || flowing.IsStill || flowing.IsLava || fluidBlock.LiquidCode != "water")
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

		// Preserves the crafted metal/wood textures on the dropped itemstack - without this, GetDrops
		// falls back to the blocktype's plain "drops" config and breaking/re-placing resets the look.
		public override ItemStack[] GetDrops(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, float dropQuantityMultiplier = 1f)
		{
			ItemStack[] drops = base.GetDrops(world, pos, byPlayer, dropQuantityMultiplier);
			if (drops == null) return null;

			BlockEntitySluice be = world.BlockAccessor.GetBlockEntity(pos) as BlockEntitySluice;
			if (be == null) return drops;

			CraftedTextureStamper.PreserveOnDrops<BlockSluice>(drops, be.MetalTexturePath, be.WoodTexturePath);
			return drops;
		}

		// Stamped here in code, not via the recipe's output.attributes - a static "textures" attribute
		// there breaks the handbook's recipe-match check.
		public override void OnCreatedByCrafting(ItemSlot[] allInputSlots, ItemSlot outputSlot, IRecipeBase byRecipe)
		{
			base.OnCreatedByCrafting(allInputSlots, outputSlot, byRecipe);

			ITreeAttribute textures = null;
			// Recipe's "B"/"G" ingredients share a "name": "metal" binding, so this only matches when the
			// bandes and mesh screen are already the same metal. No whitelist needed - bande.json's allowedVariants already guarantees a real ingot texture.
			CraftedTextureStamper.TryStampMetal(allInputSlots, outputSlot, "enrichedpanning", "bande-", ref textures);
			CraftedTextureStamper.TryStampWood(allInputSlots, outputSlot, ref textures);
		}

		// Without this, the GUI/hotbar/held icon shows the default baked mesh - the crafted metal/wood
		// is invisible until placed (only BlockEntitySluice.OnTesselation reads those attributes, and only for placed blocks).
		public override void OnBeforeRender(ICoreClientAPI capi, ItemStack itemstack, EnumItemRenderTarget target, ref ItemRenderInfo renderinfo)
		{
			base.OnBeforeRender(capi, itemstack, target, ref renderinfo);

			ITreeAttribute textures = itemstack.Attributes?.GetTreeAttribute("textures");
			string metalTexturePath = textures?.GetString("metal") ?? BlockEntitySluice.DefaultMetalTexturePath;
			string woodTexturePath = textures?.GetString("wood") ?? BlockEntitySluice.DefaultWoodTexturePath;

			MultiTextureMeshRef meshRef = guiMeshCache.GetOrCreate(capi, metalTexturePath, woodTexturePath,
				() => BlockEntitySluice.GenSluiceMesh(capi, capi.Tesselator, this, metalTexturePath, woodTexturePath));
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
			bool holdingPannable = heldStack?.Block != null && IsPannableMaterial(heldStack.Block);

			if (holdingPannable && be.TryAddMaterial(activeSlot))
			{
				return true;
			}

			return false;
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

			WorldInteraction[] interactions = new WorldInteraction[]
			{
				new WorldInteraction
				{
					// Lang.Get(ActionLangCode) defaults an unprefixed key to the "game" domain (unlike block
					// name/desc lookups) - needs Code.Domain prefixed explicitly or it misses our lang file.
					ActionLangCode = Code.Domain + ":blockhelp-sluice-feed",
					MouseButton = EnumMouseButton.Right,
					Itemstacks = cachedPannableStacks
				}
			};

			return interactions.Append(base.GetPlacedBlockInteractionHelp(world, selection, forPlayer));
		}
	}
}
