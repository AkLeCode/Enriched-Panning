using System.Text;
using EnrichedPanning.Soldering;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnrichedPanning
{
	// BlockEntityForge.OnPlayerInteract rejects game:solderingiron and isn't virtual, so interception
	// happens in the virtual BlockForge.OnBlockInteractStart instead.
	//
	// Implements IMultiBlockInteract so the secondary cell's interactions route through
	// MBOnBlockInteractStart. Torch ignition has no such forwarding, so firebox shift-click is
	// restricted to the controller cell to match.
	public class BlockSolderStation : BlockForge, IMultiBlockInteract
	{
		public static readonly AssetLocation SolderingIronCode = new AssetLocation("game", "solderingiron");
		// Number of welds a single solder bar lasts before being consumed.
		public const int SolderChargesPerBar = 4;
		// The consumable fed into a joint to weld it, not the raw ingot.
		public static readonly AssetLocation[] SolderBarCodes = new AssetLocation[]
		{
			new AssetLocation("game", "solderbar-tin"),
			new AssetLocation("game", "solderbar-silver")
		};

		readonly TexturedMeshGuiCache guiMeshCache = new TexturedMeshGuiCache();

		// Stamps crafted metal/wood textures onto the itemstack itself, not via output.attributes, which
		// would break the handbook's "Created by" lookup - same as BlockSluice.OnCreatedByCrafting.
		public override void OnCreatedByCrafting(ItemSlot[] allInputSlots, ItemSlot outputSlot, IRecipeBase byRecipe)
		{
			base.OnCreatedByCrafting(allInputSlots, outputSlot, byRecipe);

			ITreeAttribute textures = null;
			// Metal appears once in the recipe grid, so whichever metalplate-* is found is the one used.
			CraftedTextureStamper.TryStampMetal(allInputSlots, outputSlot, "game", "metalplate-", ref textures);
			CraftedTextureStamper.TryStampWood(allInputSlots, outputSlot, ref textures);
		}

		// Preserves the crafted metal/wood textures on the dropped itemstack - same as BlockSluice.GetDrops.
		public override ItemStack[] GetDrops(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, float dropQuantityMultiplier = 1f)
		{
			ItemStack[] drops = base.GetDrops(world, pos, byPlayer, dropQuantityMultiplier);
			if (drops == null) return null;

			BlockEntitySolderStation be = world.BlockAccessor.GetBlockEntity(pos) as BlockEntitySolderStation;
			if (be == null) return drops;

			CraftedTextureStamper.PreserveOnDrops<BlockSolderStation>(drops, be.MetalTexturePath, be.WoodTexturePath);
			return drops;
		}

		// Without this, GUI/hotbar/held/dropped icons show the default mesh instead of the crafted
		// metal/wood - only placed blocks read those attributes otherwise. Same as BlockSluice.OnBeforeRender.
		public override void OnBeforeRender(ICoreClientAPI capi, ItemStack itemstack, EnumItemRenderTarget target, ref ItemRenderInfo renderinfo)
		{
			base.OnBeforeRender(capi, itemstack, target, ref renderinfo);

			ITreeAttribute textures = itemstack.Attributes?.GetTreeAttribute("textures");
			string metalTexturePath = textures?.GetString("metal") ?? BlockEntitySolderStation.DefaultMetalTexturePath;
			string woodTexturePath = textures?.GetString("wood") ?? BlockEntitySolderStation.DefaultWoodTexturePath;

			MultiTextureMeshRef meshRef = guiMeshCache.GetOrCreate(capi, metalTexturePath, woodTexturePath,
				() => BlockEntitySolderStation.GenSolderStationMesh(capi, capi.Tesselator, this, metalTexturePath, woodTexturePath));
			if (meshRef == null) return;

			renderinfo.ModelRef = meshRef;
		}

		// Holds live GPU mesh refs - same leak concern/fix as BlockSluice.OnUnloaded.
		public override void OnUnloaded(ICoreAPI api)
		{
			base.OnUnloaded(api);
			guiMeshCache.Dispose();
		}

		// BlockEntityForge.renderer is protected with no public accessor, and only the (bypassed) vanilla
		// OnPlayerInteract path triggers a mesh regen - reflection is the only way to force one here.
		static void RegenForgeRenderer(BlockEntityForge forge)
		{
			(BlockEntitySolderStation.ForgeRendererField?.GetValue(forge) as ForgeContentsRenderer)?.SetContents(forge.WorkItemStack, forge.FuelLevel, forge.IsBurning, true, 0f);
		}

		// Not using RegistryObject.CodeWithVariant/FirstCodePart: they split on the first dash to find
		// the "base" code, which breaks for "solder-station" (already has one) and crashes placement.
		public override bool TryPlaceBlock(IWorldAccessor world, IPlayer byPlayer, ItemStack itemstack, BlockSelection blockSel, ref string failureCode)
		{
			BlockFacing[] facings = SuggestedHVOrientation(byPlayer, blockSel);
			AssetLocation targetCode = new AssetLocation(Code.Domain, "solder-station-" + facings[0].Code);
			Block targetBlock = world.BlockAccessor.GetBlock(targetCode);
			if (targetBlock == null) return base.TryPlaceBlock(world, byPlayer, itemstack, blockSel, ref failureCode);
			if (!targetBlock.CanPlaceBlock(world, byPlayer, blockSel, ref failureCode)) return false;
			return targetBlock.DoPlaceBlock(world, byPlayer, blockSel, itemstack);
		}

		// Computed once and cached - the box-raising logic below depends only on the static blocktype
		// JSON, never on pos, so it doesn't need recomputing on every GetSelectionBoxes call.
		Cuboidf[] cachedAdjustedBaseBoxes;

		public override Cuboidf[] GetSelectionBoxes(IBlockAccessor blockAccessor, BlockPos pos)
		{
			if (cachedAdjustedBaseBoxes != null)
			{
				BlockEntitySolderStation cachedBe = GetBlockEntity<BlockEntitySolderStation>(pos);
				return cachedBe != null ? cachedBe.GetGridSelectionBoxes(cachedAdjustedBaseBoxes) : cachedAdjustedBaseBoxes;
			}

			Cuboidf[] baseBoxes = base.GetSelectionBoxes(blockAccessor, pos);

			// Worktop/firebox boxes are a rough bounding box overlapping the shelf below, not real geometry.
			// Hit-testing picks the closest box surface, so Y1 must clear the shelf by a real gap (not
			// just touch it), or a downward click lands on the box instead of the shelf.
			const float raisedY1 = 0.6f;
			const float raisedY2 = 0.9f;
			bool needsAdjustedCopy = false;
			for (int i = 0; i < baseBoxes.Length && i < 2; i++) if (baseBoxes[i].Y1 < raisedY1) needsAdjustedCopy = true;
			if (needsAdjustedCopy)
			{
				// Clone the array itself, not just its Cuboidf entries - base.GetSelectionBoxes may return an
				// array shared with Block.GetCollisionBoxes, and mutating an element would corrupt that cache.
				baseBoxes = (Cuboidf[])baseBoxes.Clone();
				for (int i = 0; i < baseBoxes.Length && i < 2; i++)
				{
					if (baseBoxes[i].Y1 < raisedY1)
					{
						Cuboidf b = baseBoxes[i];
						baseBoxes[i] = new Cuboidf(b.X1, raisedY1, b.Z1, b.X2, raisedY2, b.Z2);
					}
				}
			}

			cachedAdjustedBaseBoxes = baseBoxes;
			BlockEntitySolderStation be = GetBlockEntity<BlockEntitySolderStation>(pos);
			return be != null ? be.GetGridSelectionBoxes(cachedAdjustedBaseBoxes) : cachedAdjustedBaseBoxes;
		}

		static void PlayInteractionSound(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, string soundPath, float gain, float range = 16f)
		{
			world.PlaySoundAt(new AssetLocation(soundPath), pos, 0.4375, byPlayer, true, range, gain);
		}

		static void TryGiveOrDrop(IWorldAccessor world, IPlayer byPlayer, BlockPos pos, ItemStack stack)
		{
			if (!byPlayer.InventoryManager.TryGiveItemstack(stack, false))
			{
				world.SpawnItemEntity(stack, pos, null);
			}
		}

		public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel)
		{
			// Indices 0/1 are the static worktop/firebox boxes; anything beyond that is one of
			// BlockEntitySolderStation's dynamic boxes (GetGridSelectionBoxes).
			Cuboidf[] staticBoxes = base.GetSelectionBoxes(world.BlockAccessor, blockSel.Position);
			if (blockSel.SelectionBoxIndex >= staticBoxes.Length)
			{
				return HandleDynamicBoxClick(world, byPlayer, blockSel, staticBoxes.Length);
			}
			if (blockSel.SelectionBoxIndex == 0 && byPlayer.Entity.Controls.ShiftKey)
			{
				return HandleWorktopShiftClick(world, byPlayer, blockSel);
			}
			if (blockSel.SelectionBoxIndex == 1)
			{
				return HandleFireboxShiftClick(world, byPlayer, blockSel);
			}
			return base.OnBlockInteractStart(world, byPlayer, blockSel);
		}

		// Exactly one of GridSelectionBoxSlotIndices (grid still filling) / GridSelectionBoxJunctionIndices
		// (grid complete) is non-null at a time.
		bool HandleDynamicBoxClick(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, int staticBoxCount)
		{
			int localIndex = blockSel.SelectionBoxIndex - staticBoxCount;
			BlockEntitySolderStation gridBe = GetBlockEntity<BlockEntitySolderStation>(blockSel.Position);
			SolderRecipe activeRecipe = gridBe?.ActiveGridRecipe;

			int[] slotMapping = gridBe?.GridSelectionBoxSlotIndices;
			int slotIndex = (slotMapping != null && localIndex >= 0 && localIndex < slotMapping.Length) ? slotMapping[localIndex] : -1;
			if (gridBe != null && activeRecipe?.Pattern != null && slotIndex >= 0 && slotIndex < gridBe.GridSlotContents.Length
				&& !byPlayer.Entity.Controls.ShiftKey)
			{
				HandleGridSlotClick(world, byPlayer, blockSel, gridBe, activeRecipe, slotIndex);
				return true;
			}

			int[] junctionMapping = gridBe?.GridSelectionBoxJunctionIndices;
			int junctionIndex = (junctionMapping != null && localIndex >= 0 && localIndex < junctionMapping.Length) ? junctionMapping[localIndex] : -1;
			if (gridBe != null && activeRecipe?.Pattern != null && junctionIndex >= 0)
			{
				HandleJunctionWeld(world, byPlayer, blockSel, gridBe, activeRecipe, junctionIndex);
				return true;
			}

			// Display cell boxes are always appended last by GetGridSelectionBoxes, after any grid
			// slot/junction boxes - subtract the grid section's length to get their local index.
			int gridDynamicCount = slotMapping?.Length ?? junctionMapping?.Length ?? 0;
			int displayLocalIndex = localIndex - gridDynamicCount;
			int[] displayMapping = gridBe?.GridSelectionBoxDisplayIndices;
			int displayIndex = (displayMapping != null && displayLocalIndex >= 0 && displayLocalIndex < displayMapping.Length) ? displayMapping[displayLocalIndex] : -1;
			if (gridBe != null && displayIndex >= 0)
			{
				HandleDisplayCellClick(world, byPlayer, blockSel, gridBe, displayIndex);
				return true;
			}

			return true;
		}

		// Plain right-click, not shift+click - shift+click is reserved for the worktop's recipe-selection
		// dialog (index 0).
		void HandleGridSlotClick(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, BlockEntitySolderStation gridBe, SolderRecipe activeRecipe, int slotIndex)
		{
			ItemStack existing = gridBe.GridSlotContents[slotIndex];
			if (existing == null)
			{
				ItemSlot heldSlot = byPlayer.InventoryManager.ActiveHotbarSlot;
				ItemStack heldStack = heldSlot?.Itemstack;
				if (heldStack != null && activeRecipe.MatchesIngredient(world, heldStack))
				{
					ItemStack placed = heldSlot.TakeOut(1);
					heldSlot.MarkDirty();
					gridBe.GridSlotContents[slotIndex] = placed;
					gridBe.MarkDirty(true);
					PlayInteractionSound(world, blockSel.Position, byPlayer, "game:sounds/block/ingot", 0.6f);
				}
				// Without this message, a wrong/empty hand looks like a placement bug - only the recipe's
				// exact metal matches (no wildcard), easy to trip.
				else if (api is ICoreClientAPI capi)
				{
					string expected = activeRecipe.Ingredient?.ResolvedItemstack?.GetName() ?? "?";
					string holding = heldStack?.GetName() ?? Lang.Get("enrichedpanning:solder-slot-nothing-held");
					capi.ShowChatMessage(Lang.Get("enrichedpanning:solder-slot-wrong-item", expected, holding));
				}
			}
			else
			{
				// Removal is unconditional - slots stop being clickable at all once the grid is complete
				// (GetGridSelectionBoxes switches to junction boxes), so nothing here can already be welded.
				TryGiveOrDrop(world, byPlayer, blockSel.Position, existing);
				gridBe.GridSlotContents[slotIndex] = null;
				gridBe.MarkDirty(true);
				PlayInteractionSound(world, blockSel.Position, byPlayer, "game:sounds/block/ingot", 0.6f);
			}
		}

		// Plain right-click, unlike other interactions here: iron in main hand, solder bar in offhand,
		// single click welds.
		void HandleJunctionWeld(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, BlockEntitySolderStation gridBe, SolderRecipe activeRecipe, int junctionIndex)
		{
			// Requires iron hot enough (MinSolderTemperature, capped at MaxSolderIronTemperature by the
			// block entity's tick) in the main hand, plus a solder bar in the offhand
			// (EntityAgent.LeftHandItemSlot).
			ItemStack mainStack = byPlayer.InventoryManager.ActiveHotbarSlot?.Itemstack;
			bool ironHotEnough = mainStack != null && mainStack.Collectible.Code.Equals(SolderingIronCode)
				&& mainStack.Collectible.GetTemperature(world, mainStack) >= BlockEntitySolderStation.MinSolderTemperature;

			ItemSlot offhandSlot = byPlayer.Entity.LeftHandItemSlot;
			ItemStack offhandStack = offhandSlot?.Itemstack;
			bool hasSolder = offhandStack != null && System.Array.Exists(SolderBarCodes, c => c.Equals(offhandStack.Collectible.Code));

			if (!ironHotEnough || !hasSolder) return;

			if (gridBe.WeldedJunctions == null) gridBe.WeldedJunctions = new bool[activeRecipe.Pattern.Junctions.Length];
			gridBe.WeldedJunctions[junctionIndex] = true;

			// Plain int attribute, not durability/DamageItem: solderbar stacks (64), and vanilla only
			// combines durability with stacking for maxstacksize-1 tools. One "charges left" counter
			// per slot; at 0, a bar unit is popped and the counter resets.
			int charges = offhandStack.Attributes.GetInt("solderCharges", SolderChargesPerBar) - 1;
			if (charges <= 0)
			{
				offhandStack.Attributes.RemoveAttribute("solderCharges");
				offhandSlot.TakeOut(1);
			}
			else
			{
				offhandStack.Attributes.SetInt("solderCharges", charges);
			}
			offhandSlot.MarkDirty();
			PlayInteractionSound(world, blockSel.Position, byPlayer, "game:sounds/block/ingot", 0.8f);

			// One-off SimpleParticleProperties per weld, not cached like BlockEntityAnvil's sparks - fine
			// since this fires on a discrete click, not per-frame.
			SolderJunction weldedJunction = activeRecipe.Pattern.Junctions[junctionIndex];
			// weldedJunction is a fixed "north" local coordinate - rotated to the block's real facing
			// before use, like the selection boxes (see BlockEntitySolderStation.RotateForSide).
			Vec3f rotatedJunction = gridBe.RotatePointForSide(weldedJunction.X, weldedJunction.Y, weldedJunction.Z);
			Vec3d sparkPos = new Vec3d(blockSel.Position.X + rotatedJunction.X, blockSel.Position.Y + rotatedJunction.Y, blockSel.Position.Z + rotatedJunction.Z);
			SimpleParticleProperties weldSparks = new SimpleParticleProperties(
				4, 10,
				ColorUtil.ToRgba(255, 255, 233, 83),
				sparkPos, sparkPos,
				new Vec3f(-2f, 1f, -2f), new Vec3f(2f, 3f, 2f),
				0.4f, 1f, 0.15f, 0.15f, EnumParticleModel.Quad);
			weldSparks.VertexFlags = 128;
			world.SpawnParticles(weldSparks, byPlayer);

			if (gridBe.IsFullyWelded)
			{
				ItemStack output = activeRecipe.Output.ResolvedItemstack.Clone();
				TryGiveOrDrop(world, byPlayer, blockSel.Position, output);
				world.Logger.Audit("{0} Took 1x{1} from Solder Station at {2}.", byPlayer.PlayerName, output.Collectible.Code, blockSel.Position);
				gridBe.ActiveGridRecipe = null;
				gridBe.GridSlotContents = null;
				gridBe.WeldedJunctions = null;
			}
			gridBe.MarkDirty(true);
		}

		// Plain click, matching BlockDisplayCase's gesture - not shift+click. Any item is accepted (no
		// "displaycaseable" check like the vanilla vitrine); this is a practical stash, not a curio display.
		void HandleDisplayCellClick(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, BlockEntitySolderStation gridBe, int displayIndex)
		{
			ItemStack existing = gridBe.DisplaySlotContents[displayIndex];
			if (existing == null)
			{
				ItemSlot heldSlot = byPlayer.InventoryManager.ActiveHotbarSlot;
				ItemStack heldStack = heldSlot?.Itemstack;
				if (heldStack != null)
				{
					ItemStack placed = heldSlot.TakeOut(1);
					heldSlot.MarkDirty();
					gridBe.DisplaySlotContents[displayIndex] = placed;
					// Snap to face the player, same base technique as BlockEntityDisplayCase (Atan2, rounded
					// to the nearest 90°) - without its extra per-slot jitter.
					BlockPos pos = blockSel.Position;
					double dy = byPlayer.Entity.Pos.X - (pos.X + blockSel.HitPosition.X);
					double dx = byPlayer.Entity.Pos.Z - (pos.Z + blockSel.HitPosition.Z);
					float angle = (float)System.Math.Atan2(dy, dx);
					float snap = (float)System.Math.PI / 2f;
					gridBe.DisplaySlotRotations[displayIndex] = (float)System.Math.Round(angle / snap) * snap;
					gridBe.MarkDirty(true);
					PlayInteractionSound(world, blockSel.Position, byPlayer, "game:sounds/block/planks", 0.6f);
				}
			}
			else
			{
				TryGiveOrDrop(world, byPlayer, blockSel.Position, existing);
				gridBe.DisplaySlotContents[displayIndex] = null;
				gridBe.MarkDirty(true);
				PlayInteractionSound(world, blockSel.Position, byPlayer, "game:sounds/block/planks", 0.6f);
			}
		}

		// Always swallow worktop shift-clicks - this zone is exclusively the recipe dialog. Falling
		// through would let vanilla's OnPlayerInteract accept ingots/workitems into the firebox's
		// WorkItemSlot regardless of which half was clicked.
		bool HandleWorktopShiftClick(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel)
		{
			ItemSlot heldSlot = byPlayer.InventoryManager.ActiveHotbarSlot;
			ItemStack heldStack = heldSlot?.Itemstack;
			if (heldStack != null && api is ICoreClientAPI capi)
			{
				SolderRecipeModSystem recipeSystem = capi.ModLoader.GetModSystem<SolderRecipeModSystem>();
				bool opened = SolderRecipeDialogHelper.TryOpen(capi, blockSel.Position, world, recipeSystem.Recipes, heldStack, "enrichedpanning:solder-recipe-selector-title", recipe =>
				{
					if (recipe.Pattern != null)
					{
						// Persist the grid selection server-side via BlockEntitySolderStation.OnReceivedClientPacket.
						capi.Network.SendBlockEntityPacket(blockSel.Position, 1, Encoding.UTF8.GetBytes(recipe.Code.ToShortString()));
					}
					capi.ShowChatMessage(Lang.Get("enrichedpanning:solder-recipe-chosen", recipe.Output.ResolvedItemstack.GetName()));
				});
				if (!opened)
				{
					// Without this, a non-matching item and a click that never reached this branch look
					// identical (both silent).
					capi.ShowChatMessage(Lang.Get("enrichedpanning:solder-no-recipe-matches", heldStack.GetName()));
				}
			}
			return true;
		}

		bool HandleFireboxShiftClick(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel)
		{
			BlockEntityForge forge = GetBlockEntity<BlockEntityForge>(blockSel.Position);
			if (forge != null && byPlayer.Entity.Controls.ShiftKey && forge.WorkItemSlot.Empty)
			{
				ItemSlot heldSlot = byPlayer.InventoryManager.ActiveHotbarSlot;
				ItemStack heldStack = heldSlot?.Itemstack;
				if (heldStack != null)
				{
					CombustibleProperties combustibleProps = heldStack.Collectible.GetCombustibleProperties(world, heldStack, null);
					bool isFuel = combustibleProps != null && combustibleProps.BurnTemperature > 1000;
					if (!isFuel)
					{
						if (!heldStack.Collectible.Code.Equals(SolderingIronCode))
						{
							// Not fuel or the soldering iron: swallow so it never reaches
							// BlockEntityForge.OnPlayerInteract's ingot/workitem branch.
							return true;
						}

						forge.WorkItemSlot.Itemstack = heldSlot.TakeOut(1);
						heldSlot.MarkDirty();
						forge.MarkDirty(false);
						RegenForgeRenderer(forge);
						world.Logger.Audit("{0} Put 1x{1} into Solder Station at {2}.", byPlayer.PlayerName, heldStack.Collectible.Code, blockSel.Position);
						PlayInteractionSound(world, blockSel.Position, byPlayer, "game:sounds/block/ingot", 1f, 32f);
						return true;
					}
				}
			}
			return base.OnBlockInteractStart(world, byPlayer, blockSel);
		}

		// Base help array is cached under a key shared with vanilla's own forge ("forgeBlockInteractions"),
		// so it must be cloned before swapping in the soldering iron's addworkitem/takeworkitem entries,
		// or vanilla's tooltip gets corrupted too. Cached again here since the swap is a pure function.
		WorldInteraction[] cachedPlacedBlockHelp;

		public override WorldInteraction[] GetPlacedBlockInteractionHelp(IWorldAccessor world, BlockSelection selection, IPlayer forPlayer)
		{
			if (cachedPlacedBlockHelp != null) return cachedPlacedBlockHelp;

			WorldInteraction[] baseHelp = base.GetPlacedBlockInteractionHelp(world, selection, forPlayer);
			ItemStack solderIronStack = new ItemStack(world.GetItem(SolderingIronCode));
			WorldInteraction[] result = new WorldInteraction[baseHelp.Length];
			for (int i = 0; i < baseHelp.Length; i++)
			{
				WorldInteraction wi = baseHelp[i];
				if (wi.ActionLangCode == "blockhelp-forge-addworkitem" || wi.ActionLangCode == "blockhelp-forge-takeworkitem")
				{
					result[i] = new WorldInteraction
					{
						ActionLangCode = wi.ActionLangCode,
						HotKeyCode = wi.HotKeyCode,
						MouseButton = wi.MouseButton,
						Itemstacks = new ItemStack[] { solderIronStack },
						GetMatchingStacks = wi.GetMatchingStacks
					};
				}
				else
				{
					result[i] = wi;
				}
			}
			cachedPlacedBlockHelp = result;
			return result;
		}

		public bool MBOnBlockInteractStart(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, Vec3i offset)
		{
			if (byPlayer.Entity.Controls.ShiftKey && blockSel.SelectionBoxIndex == 1)
			{
				// Firebox shift+click only works from the controller cell - swallow it here instead of
				// forwarding. Worktop/grid-slot clicks aren't restricted: the worktop's footprint already
				// extends into the secondary cell, so those still need to reach OnBlockInteractStart.
				return true;
			}
			return OnBlockInteractStart(world, byPlayer, blockSel.AddPosCopy(offset));
		}

		// Everything else below just reproduces BlockMultiblock's default forwarding; only
		// OnBlockInteractStart above behaves differently for the secondary cell.

		public bool MBDoPartialSelection(IWorldAccessor world, BlockPos pos, Vec3i offset)
		{
			return DoPartialSelection(world, pos.AddCopy(offset));
		}

		public bool MBOnBlockInteractStep(float secondsUsed, IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, Vec3i offset)
		{
			return OnBlockInteractStep(secondsUsed, world, byPlayer, blockSel.AddPosCopy(offset));
		}

		public void MBOnBlockInteractStop(float secondsUsed, IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, Vec3i offset)
		{
			OnBlockInteractStop(secondsUsed, world, byPlayer, blockSel.AddPosCopy(offset));
		}

		public bool MBOnBlockInteractCancel(float secondsUsed, IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, EnumItemUseCancelReason cancelReason, Vec3i offset)
		{
			return OnBlockInteractCancel(secondsUsed, world, byPlayer, blockSel.AddPosCopy(offset), cancelReason);
		}

		public ItemStack MBOnPickBlock(IWorldAccessor world, BlockPos pos, Vec3i offset)
		{
			return OnPickBlock(world, pos.AddCopy(offset));
		}

		public WorldInteraction[] MBGetPlacedBlockInteractionHelp(IWorldAccessor world, BlockSelection blockSel, IPlayer forPlayer, Vec3i offset)
		{
			return GetPlacedBlockInteractionHelp(world, blockSel.AddPosCopy(offset), forPlayer);
		}

		public BlockSounds MBGetSounds(IBlockAccessor blockAccessor, BlockSelection blockSel, ItemStack stack, Vec3i offset)
		{
			return GetSounds(blockAccessor, blockSel.AddPosCopy(offset), stack);
		}
	}
}
