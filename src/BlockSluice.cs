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
		// Vanilla plank.json's own species list (assets/survival/worldproperties/block/wood.json) -
		// mirrored here because only these 12 have a texture copied into our own domain (see
		// BlockEntitySluice.DefaultWoodTexturePath gotcha: AssetLocation.Create defaults to the block's
		// own domain, so referencing a vanilla-only path would resolve to a missing texture). Rare/
		// decorative plank variants (aged, veryaged, agedebony, from ruins loot) aren't in this set and
		// fall through to the default texture instead of a broken one.
		static readonly HashSet<string> KnownPlankWoodTypes = new HashSet<string>
		{
			"birch", "oak", "maple", "pine", "acacia", "kapok",
			"baldcypress", "larch", "redwood", "ebony", "walnut", "purpleheart"
		};

		// Every metalplate-* texture actually copied into assets/enrichedpanning/textures/block/metal/
		// ingot/ (see CONTEXT.md gotcha 12) - anything else falls back to DefaultMetalTexturePath
		// instead of a broken texture reference.
		static readonly HashSet<string> KnownMetalPlateTypes = new HashSet<string>
		{
			"bismuth", "bismuthbronze", "blackbronze", "brass", "chromium", "copper", "cupronickel",
			"electrum", "gold", "iron", "lead", "meteoriciron", "molybdochalkos", "nickel", "platinum",
			"silver", "stainlesssteel", "steel", "tin", "tinbronze", "titanium", "uranium", "zinc"
		};

		// Keyed by "metalPath|woodPath" - bounded by the known metal/wood texture combos (a few hundred
		// worst case), so an unbounded cache is acceptable rather than adding eviction complexity.
		Dictionary<string, MultiTextureMeshRef> guiMeshRefsByTextures;

		public bool IsPannableMaterial(Block block)
		{
			JsonObject attributes = block.Attributes;
			if (attributes == null) return false;
			if (!attributes.IsTrue("pannable")) return false;

			// Reject partial accumulation layers - sand-layered/gravel-layered (vanilla
			// survival:blocktypes/stone/*-layered.json) share the same "pannable: true" attribute
			// across their whole "layer" variant group (states "1".."6" = a partial pile, "7" = a full
			// block), and creative mode's inventory exposes every one of those as a placeable block.
			// Only "7" (or blocks with no "layer" variant at all, e.g. plain sand/gravel/sandwavy) count
			// as a complete block worth feeding the sluice.
			string layer = block.Variant["layer"];
			return layer == null || layer == "7";
		}

		// Reverted back to requiring placement directly on the stream tip, mesh_screen facing the water
		// source - the earlier "place anywhere, only process at the tip" version made the water check's
		// sampling position ambiguous (own tile vs. neighboring tile) and broke direction detection for
		// some orientations. Matches BlockEntitySluice.GetFlowSpeedMultiplier's runtime check exactly -
		// each needs to validate this independently at a different point in the block's lifecycle: here
		// once at placement time, there every tick at runtime.
		public override bool CanPlaceBlock(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, ref string failureCode)
		{
			Block fluidBlock = world.BlockAccessor.GetBlock(blockSel.Position, BlockLayersAccess.Fluid);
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
			// facing-correct variant, so Variant["side"] is reliable here. Same calibrated thresholds as
			// BlockEntitySluice's flow-direction check: vanilla water.json pushVector magnitude is
			// ~0.0015/axis vs rapidwater.json's ~0.004/axis - see that file for the full derivation.
			// requiredFlowFacing == intakeFacing (NOT .Opposite): confirmed backwards by user testing -
			// the accepted orientation had the screen facing away from the water instead of into it.
			// GetIntakeFacing() itself is untouched (particle drift / loot outlet placement still rely
			// on its current meaning), only the direction the water must flow to accept placement here.
			string side = Variant["side"];
			BlockFacing intakeFacing = BlockFacing.FromCode(side) ?? BlockFacing.NORTH;
			BlockFacing requiredFlowFacing = intakeFacing;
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

		// Preserves the crafted metal/wood textures onto the dropped itemstack when the sluice is
		// broken - without this, GetDrops falls back to the blocktype's plain "drops" config (no
		// attributes), so breaking and re-placing a copper-and-oak sluice would silently reset it to
		// the default look.
		public override ItemStack[] GetDrops(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, float dropQuantityMultiplier = 1f)
		{
			ItemStack[] drops = base.GetDrops(world, pos, byPlayer, dropQuantityMultiplier);
			if (drops == null) return null;

			BlockEntitySluice be = world.BlockAccessor.GetBlockEntity(pos) as BlockEntitySluice;
			if (be == null) return drops;

			foreach (ItemStack drop in drops)
			{
				if (!(drop?.Block is BlockSluice)) continue;
				ITreeAttribute textures = drop.Attributes.GetOrAddTreeAttribute("textures");
				textures.SetString("metal", be.MetalTexturePath);
				textures.SetString("wood", be.WoodTexturePath);
			}

			return drops;
		}

		// Stamps the crafted sluice's metal/wood textures from the ingredients actually used, entirely
		// in code rather than via the recipe JSON's output.attributes: baking a static "textures"
		// attribute into the recipe's own resolved output (an earlier version did this for metal, via
		// output.attributes.textures.metal + a wildcard-named "M" ingredient) gives that resolved
		// stack a non-empty top-level attribute that the plain block reference never has. The handbook's
		// "Created by" lookup (ItemStack.Satisfies -> TreeAttribute.IsSubSetOf) short-circuits to false
		// on a raw attribute-COUNT mismatch before it ever consults GlobalConstants.IgnoredStackAttributes
		// (confirmed by decompiling VintagestoryAPI.dll) - so the recipe silently never matched its own
		// block's handbook page. Setting the attribute here instead means the recipe's static resolved
		// output stays attribute-free and matches fine; only the actually-crafted itemstack differs.
		public override void OnCreatedByCrafting(ItemSlot[] allInputSlots, ItemSlot outputSlot, IRecipeBase byRecipe)
		{
			base.OnCreatedByCrafting(allInputSlots, outputSlot, byRecipe);

			ITreeAttribute textures = null;

			// Metal appears once in the grid, so whichever metalplate-* is found is the one used.
			foreach (ItemSlot slot in allInputSlots)
			{
				AssetLocation code = slot.Itemstack?.Collectible?.Code;
				if (code == null || code.Domain != "game" || !code.Path.StartsWith("metalplate-")) continue;

				string metalType = code.Path.Substring("metalplate-".Length);
				if (KnownMetalPlateTypes.Contains(metalType))
				{
					textures ??= outputSlot.Itemstack.Attributes.GetOrAddTreeAttribute("textures");
					textures.SetString("metal", "block/metal/ingot/" + metalType);
				}
				break;
			}

			// Planks appear 5 times, matched independently (see CONTEXT.md gotcha 13 for why they
			// aren't a named wildcard) - only stamp a wood texture when every one used is the same
			// known species; mixed species leave the attribute unset, falling back to
			// BlockEntitySluice.DefaultWoodTexturePath (the original chest-plank look).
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

		// Without this, the GUI/hotbar/held/dropped icon always shows the block's default baked mesh -
		// the metal/wood the player actually crafted with is invisible until the block gets placed
		// (only BlockEntitySluice.OnTesselation, which runs on placed blocks, read those attributes).
		public override void OnBeforeRender(ICoreClientAPI capi, ItemStack itemstack, EnumItemRenderTarget target, ref ItemRenderInfo renderinfo)
		{
			base.OnBeforeRender(capi, itemstack, target, ref renderinfo);

			ITreeAttribute textures = itemstack.Attributes?.GetTreeAttribute("textures");
			string metalTexturePath = textures?.GetString("metal") ?? BlockEntitySluice.DefaultMetalTexturePath;
			string woodTexturePath = textures?.GetString("wood") ?? BlockEntitySluice.DefaultWoodTexturePath;

			guiMeshRefsByTextures ??= new Dictionary<string, MultiTextureMeshRef>();
			string cacheKey = metalTexturePath + "|" + woodTexturePath;
			if (!guiMeshRefsByTextures.TryGetValue(cacheKey, out MultiTextureMeshRef meshRef))
			{
				MeshData mesh = BlockEntitySluice.GenSluiceMesh(capi, capi.Tesselator, this, metalTexturePath, woodTexturePath);
				if (mesh == null) return;
				meshRef = capi.Render.UploadMultiTextureMesh(mesh);
				guiMeshRefsByTextures[cacheKey] = meshRef;
			}

			renderinfo.ModelRef = meshRef;
		}

		// guiMeshRefsByTextures holds live GPU mesh refs (one per metal/wood combo actually seen) -
		// without disposing them here, each world/server reconnect within the same client session would
		// recreate this Block instance and its dictionary from scratch, leaking the previous instance's
		// uploaded meshes since nothing else references or frees them.
		public override void OnUnloaded(ICoreAPI api)
		{
			base.OnUnloaded(api);
			if (guiMeshRefsByTextures == null) return;
			foreach (MultiTextureMeshRef meshRef in guiMeshRefsByTextures.Values)
			{
				meshRef?.Dispose();
			}
			guiMeshRefsByTextures.Clear();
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
					// Lang.Get(ActionLangCode) defaults an unprefixed key to the "game" domain (unlike
					// block name/desc lookups, which the engine itself prefixes with Code.Domain) - without
					// this prefix it silently misses our own lang file and falls back to showing the raw key.
					ActionLangCode = Code.Domain + ":blockhelp-sluice-feed",
					MouseButton = EnumMouseButton.Right,
					Itemstacks = pannableStacks.ToArray()
				}
			};

			return interactions.Append(base.GetPlacedBlockInteractionHelp(world, selection, forPlayer));
		}
	}
}
