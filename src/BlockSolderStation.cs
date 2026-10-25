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
	// BlockEntityForge.OnPlayerInteract rejects the soldering iron and isn't virtual, so interception happens in BlockForge.OnBlockInteractStart.
	// Firebox shift-click is limited to the controller cell: IMultiBlockInteract forwarding doesn't cover torch ignition.
	public class BlockSolderStation : BlockForge, IMultiBlockInteract
	{
		public static readonly AssetLocation SolderingIronCode = new AssetLocation("game", "solderingiron");
		public const int SolderChargesPerBar = 4;
		public static readonly AssetLocation[] SolderBarCodes = new AssetLocation[]
		{
			new AssetLocation("game", "solderbar-tin"),
			new AssetLocation("game", "solderbar-silver")
		};

		readonly TexturedMeshGuiCache guiMeshCache = new TexturedMeshGuiCache();

		// Stamped on the itemstack, not output.attributes, which would break the handbook's "Created by" lookup.
		public override void OnCreatedByCrafting(ItemSlot[] allInputSlots, ItemSlot outputSlot, IRecipeBase byRecipe)
		{
			base.OnCreatedByCrafting(allInputSlots, outputSlot, byRecipe);

			ITreeAttribute textures = null;
			CraftedTextureStamper.TryStampMetal(allInputSlots, outputSlot, "game", "metalplate-", ref textures);
			CraftedTextureStamper.TryStampWood(allInputSlots, outputSlot, ref textures);
		}

		public override ItemStack[] GetDrops(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, float dropQuantityMultiplier = 1f)
		{
			ItemStack[] drops = base.GetDrops(world, pos, byPlayer, dropQuantityMultiplier);
			if (drops == null) return null;

			BlockEntitySolderStation be = world.BlockAccessor.GetBlockEntity(pos) as BlockEntitySolderStation;
			if (be == null) return drops;

			CraftedTextureStamper.PreserveOnDrops<BlockSolderStation>(drops, be.MetalTexturePath, be.WoodTexturePath);
			return drops;
		}

		// Without this, GUI/hotbar/held/dropped icons show the default mesh; only placed blocks read the texture attributes.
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

		public override void OnUnloaded(ICoreAPI api)
		{
			base.OnUnloaded(api);
			guiMeshCache.Dispose();
		}

		// BlockEntityForge.renderer is protected and only the bypassed vanilla OnPlayerInteract regens it; reflection is the only way to force one.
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

		Cuboidf[] cachedAdjustedBaseBoxes;

		public override Cuboidf[] GetSelectionBoxes(IBlockAccessor blockAccessor, BlockPos pos)
		{
			if (cachedAdjustedBaseBoxes != null)
			{
				BlockEntitySolderStation cachedBe = GetBlockEntity<BlockEntitySolderStation>(pos);
				return cachedBe != null ? cachedBe.GetGridSelectionBoxes(cachedAdjustedBaseBoxes) : cachedAdjustedBaseBoxes;
			}

			Cuboidf[] baseBoxes = base.GetSelectionBoxes(blockAccessor, pos);

			// Worktop/firebox boxes overlap the shelf below; Y1 must clear it by a real gap or downward clicks hit the box instead of the shelf.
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

			// Display cell boxes come after the grid boxes; subtract the grid section length for the local index.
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
				else if (api is ICoreClientAPI capi)
				{
					string expected = activeRecipe.Ingredient?.ResolvedItemstack?.GetName() ?? "?";
					string holding = heldStack?.GetName() ?? Lang.Get("enrichedpanning:solder-slot-nothing-held");
					capi.ShowChatMessage(Lang.Get("enrichedpanning:solder-slot-wrong-item", expected, holding));
				}
			}
			else
			{
				TryGiveOrDrop(world, byPlayer, blockSel.Position, existing);
				gridBe.GridSlotContents[slotIndex] = null;
				gridBe.MarkDirty(true);
				PlayInteractionSound(world, blockSel.Position, byPlayer, "game:sounds/block/ingot", 0.6f);
			}
		}

		void HandleJunctionWeld(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, BlockEntitySolderStation gridBe, SolderRecipe activeRecipe, int junctionIndex)
		{
			ItemStack mainStack = byPlayer.InventoryManager.ActiveHotbarSlot?.Itemstack;
			bool ironHotEnough = mainStack != null && mainStack.Collectible.Code.Equals(SolderingIronCode)
				&& mainStack.Collectible.GetTemperature(world, mainStack) >= BlockEntitySolderStation.MinSolderTemperature;

			ItemSlot offhandSlot = byPlayer.Entity.LeftHandItemSlot;
			ItemStack offhandStack = offhandSlot?.Itemstack;
			bool hasSolder = offhandStack != null && System.Array.Exists(SolderBarCodes, c => c.Equals(offhandStack.Collectible.Code));

			if (!ironHotEnough || !hasSolder) return;

			if (gridBe.WeldedJunctions == null) gridBe.WeldedJunctions = new bool[activeRecipe.Pattern.Junctions.Length];
			gridBe.WeldedJunctions[junctionIndex] = true;

			// Int attribute, not durability: solderbar stacks to 64 and vanilla combines durability only with maxstacksize-1 tools.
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

			SolderJunction weldedJunction = activeRecipe.Pattern.Junctions[junctionIndex];
			// weldedJunction is in fixed "north" coordinates; rotate to the block's facing before use.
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

		// Always swallow: falling through lets vanilla accept ingots into the firebox's WorkItemSlot.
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
						capi.Network.SendBlockEntityPacket(blockSel.Position, 1, Encoding.UTF8.GetBytes(recipe.Code.ToShortString()));
					}
					capi.ShowChatMessage(Lang.Get("enrichedpanning:solder-recipe-chosen", recipe.Output.ResolvedItemstack.GetName()));
				});
				if (!opened)
				{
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
							// Swallow so it never reaches BlockEntityForge's ingot/workitem branch.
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

		// Base array is cached under vanilla's shared forge key; clone before swapping entries or vanilla's tooltip is corrupted.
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
				// Firebox shift-click works only from the controller cell; worktop/slot clicks must still be forwarded since the worktop extends into the secondary cell.
				return true;
			}
			return OnBlockInteractStart(world, byPlayer, blockSel.AddPosCopy(offset));
		}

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
