using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.GameContent;
using Vintagestory.GameContent.Mechanics;

namespace EnrichedPanning
{
	// Initialize falls back to the block's full shape when mechPartShape is null, and MechNetworkRenderer
	// then draws it as a static duplicate over our animated mesh. Nulling Shape opts out (AddDevice skips null).
	class MPConsumerNoRender : BEBehaviorMPConsumer
	{
		public MPConsumerNoRender(BlockEntity blockentity) : base(blockentity) { }

		public override void Initialize(ICoreAPI api, JsonObject properties)
		{
			base.Initialize(api, properties);
			Shape = null;
		}
	}

	class ItemSlotMechanicalSluiceInput : ItemSlot
	{
		public ItemSlotMechanicalSluiceInput(InventoryBase inventory) : base(inventory)
		{
			MaxSlotStackSize = BlockEntityMechanicalSluice.MaxBlocksLoaded;
		}

		public override bool CanHold(ItemSlot sourceSlot)
		{
			return sourceSlot?.Itemstack?.Block != null && BlockSluice.IsPannableMaterial(sourceSlot.Itemstack.Block);
		}

		// TryPutInto (shift-click) checks CanTakeFrom, not CanHold, so both must be restricted.
		public override bool CanTakeFrom(ItemSlot sourceSlot, EnumMergePriority priority = EnumMergePriority.AutoMerge)
		{
			return base.CanTakeFrom(sourceSlot, priority) && CanHold(sourceSlot);
		}
	}

	class ItemSlotMechanicalSluiceWater : ItemSlotLiquidOnly
	{
		public ItemSlotMechanicalSluiceWater(InventoryBase inventory, float capacityLitres) : base(inventory, capacityLitres) { }

		public override bool CanHold(ItemSlot sourceSlot)
		{
			return BlockEntityMechanicalSluice.IsWaterStack(sourceSlot?.Itemstack) && base.CanHold(sourceSlot);
		}

		// Shift-click goes through CanTakeFrom, not CanHold.
		public override bool CanTakeFrom(ItemSlot sourceSlot, EnumMergePriority priority = EnumMergePriority.AutoMerge)
		{
			return base.CanTakeFrom(sourceSlot, priority) && CanHold(sourceSlot);
		}
	}

	public enum MechanicalSluiceAssemblyStage
	{
		AwaitingGrease,
		AwaitingTop,
		Complete
	}

	public class BlockEntityMechanicalSluice : BlockEntityOpenableContainer
	{
		public const int MaxBlocksLoaded = 16;
		public const float ReservoirCapacityLitres = 50f;

		static readonly AssetLocation WaterPortionCode = new AssetLocation("game", "waterportion");

		// Also used by BlockMechanicalSluice.TryPutLiquid: bucket fill writes the slot directly and never consults CanHold.
		public static bool IsWaterStack(ItemStack stack) => stack?.Collectible?.Code?.Equals(WaterPortionCode) == true;

		const int WaterSlotIndex = 0;
		const int InputSlotIndex = 1;
		const int FirstOutputSlotIndex = 2;
		const int OutputSlotCount = 10;
		const int TotalSlotCount = FirstOutputSlotIndex + OutputSlotCount;

		InventoryGeneric inventory;
		public override InventoryBase Inventory => inventory;
		public override string InventoryClassName => "mechanicalsluice";

		public virtual string DialogTitle => Lang.Get("enrichedpanning:mechanicalsluice-dialog-title");

		protected GuiDialogMechanicalSluice clientDialog;

		BEBehaviorMPConsumer mpc;

		AnimationUtil animUtil;

		ILoadedSound operatingSound;

		SimpleParticleProperties processingParticles;

		SimpleParticleProperties waterDripParticles;

		Dictionary<string, PanningDrop[]> dropsBySourceMat;

		public const int ChargesPerBlock = BlockEntitySluice.ChargesPerBlock;
		const float UnitsPerLitre = 100f;
		const double UnitsPerPass = (ReservoirCapacityLitres * UnitsPerLitre) / (MaxBlocksLoaded * ChargesPerBlock);

		double accumSeconds;
		double waterUnitCarry;

		int lastSyncedInputStock = -1;
		double clientProgressSeconds;

		public const string DefaultMetalTexturePath = BlockEntitySluice.DefaultMetalTexturePath;
		public const string DefaultWoodTexturePath = BlockEntitySluice.DefaultWoodTexturePath;
		readonly CraftedTextureState textureState = new CraftedTextureState(DefaultMetalTexturePath, DefaultWoodTexturePath);
		public string MetalTexturePath => textureState.MetalTexturePath;
		public string WoodTexturePath => textureState.WoodTexturePath;

		public const int GreaseRequired = 4;
		public static readonly AssetLocation FatCode = new AssetLocation("game", "fat-rendered");

		MechanicalSluiceAssemblyStage assemblyStage = MechanicalSluiceAssemblyStage.AwaitingGrease;
		int greaseApplied;

		public bool IsComplete => assemblyStage == MechanicalSluiceAssemblyStage.Complete;
		public MechanicalSluiceAssemblyStage AssemblyStage => assemblyStage;

		public readonly SluiceScreenHolder Screen = new SluiceScreenHolder();
		public int GreaseApplied => greaseApplied;

		public BlockEntityMechanicalSluice()
		{
			// invId must stay null: InventoryBase splits the id on '-' and reads array[1], which throws for an id without a hyphen.
			// Initialize replaces it with the real id via LateInitialize.
			inventory = new InventoryGeneric(TotalSlotCount, null, null, NewSlot);
			inventory.SlotModified += OnInputOrWaterSlotModifiedForMesh;
		}

		bool suppressSlotMeshDirty;

		void OnInputOrWaterSlotModifiedForMesh(int slotId)
		{
			if (suppressSlotMeshDirty) return;
			if (slotId == InputSlotIndex || slotId == WaterSlotIndex) MarkDirty(true);
		}

		ItemSlot NewSlot(int slotId, InventoryGeneric self)
		{
			if (slotId == WaterSlotIndex) return new ItemSlotMechanicalSluiceWater(self, ReservoirCapacityLitres);
			if (slotId == InputSlotIndex) return new ItemSlotMechanicalSluiceInput(self);
			return new ItemSlotOutput(self);
		}

		public override void Initialize(ICoreAPI api)
		{
			base.Initialize(api);
			mpc = GetBehavior<BEBehaviorMPConsumer>();
			LoadPanningDropsTable();
			// Not named OnTick: BlockEntityContainer already declares OnTick, and reusing the name would hide it (CS0114).
			RegisterGameTickListener(OnProcessingTick, 500);

			if (api.Side == EnumAppSide.Client)
			{
				// Reload only; fresh placement sets the stage in OnBlockPlaced, which runs after Initialize.
				if (assemblyStage == MechanicalSluiceAssemblyStage.Complete) InitCompleteClientVisuals();
			}
		}

		void InitCompleteClientVisuals()
		{
			InitAnimation((ICoreClientAPI)Api);
			InitProcessingParticles();
			RegisterGameTickListener(OnWaterDripTick, 100);
		}

		bool clientIsProcessing;

		void OnWaterDripTick(float dt)
		{
			if (clientIsProcessing) SpawnWaterDripParticles();
		}

		void InitProcessingParticles()
		{
			// WithTerrainCollision ignores animUtil geometry, so short life + fade keeps particles from falling through the model.
			processingParticles = new SimpleParticleProperties(
				6f, 12f, 0, new Vec3d(), new Vec3d(),
				new Vec3f(-0.02f, -0.03f, -0.02f), new Vec3f(0.02f, -0.015f, 0.02f),
				0.275f, 0.5f, 0.3f, 0.55f, EnumParticleModel.Cube)
			{
				WithTerrainCollision = true,
				SelfPropelled = false,
				OpacityEvolve = EvolvingNatFloat.create(EnumTransformFunction.LINEAR, -12f)
			};

			waterDripParticles = new SimpleParticleProperties(
				4f, 8f, ColorUtil.ToRgba(180, 130, 160, 210), new Vec3d(), new Vec3d(),
				new Vec3f(-0.01f, -0.05f, -0.01f), new Vec3f(0.01f, -0.02f, 0.01f),
				0.8f, 1f, 0.1f, 0.2f, EnumParticleModel.Quad)
			{
				WithTerrainCollision = true,
				SelfPropelled = false
			};
		}

		const string ScreenElementPrefix = "Top grid";

		string renderedScreenTexture;

		void InitAnimation(ICoreClientAPI capi)
		{
			AssetLocation shapeLoc = new AssetLocation(Block.Code.Domain, "shapes/block/mechanical-sluice.json");
			Shape shape = TexturedBlockMeshBuilder.LoadShape(capi, "enrichedpanning-mechanicalsluice-shape", shapeLoc, Screen.Has ? null : ScreenElementPrefix);
			if (shape == null) return;
			renderedScreenTexture = Screen.TexturePath;

			ITexPositionSource defaultSource = capi.Tesselator.GetTextureSource(Block, 0, false);
			MetalWoodTextureSource texSource = new MetalWoodTextureSource(defaultSource, capi.BlockTextureAtlas, MetalTexturePath, WoodTexturePath, Block.Code.Domain, Screen.TexturePath);

			animUtil = new AnimationUtil(Api, Pos.ToVec3d());
			animUtil.InitializeShapeAndAnimator("enrichedpanning-mechanicalsluice", shape, texSource, null, out MeshData _);
			animUtil.renderer.rotationDeg = new Vec3f(0, GetYRotationDeg(), 0);
			// AnimatableRenderer sets ShouldRender once at construction from the active-animation count, so force it true or the shape never draws.
			animUtil.renderer.ShouldRender = true;
		}

		float GetYRotationDeg()
		{
			return Block.Shape?.rotateY ?? 0f;
		}

		Vec3d RotateOffsetForYRotation(Vec3d nativeOffset)
		{
			double rad = GetYRotationDeg() * GameMath.DEG2RAD;
			double cx = nativeOffset.X - 0.5;
			double cz = nativeOffset.Z - 0.5;
			double cos = System.Math.Cos(rad), sin = System.Math.Sin(rad);
			double rx = cx * cos - cz * sin;
			double rz = cx * sin + cz * cos;
			return new Vec3d(rx + 0.5, nativeOffset.Y, rz + 0.5);
		}

		public override void OnBlockPlaced(ItemStack byItemStack = null)
		{
			base.OnBlockPlaced(byItemStack);
			textureState.ReadFromCraftingStack(byItemStack);

			ITreeAttribute progress = byItemStack?.Attributes?.GetTreeAttribute("assemblyProgress");
			assemblyStage = (MechanicalSluiceAssemblyStage)(progress?.GetInt("assemblyStage") ?? (int)MechanicalSluiceAssemblyStage.AwaitingGrease);
			greaseApplied = progress?.GetInt("greaseApplied") ?? 0;

			MarkDirty(true);

			// Initialize saw the pre-placement default stage; an already-Complete picked-up machine needs this catch-up.
			if (Api?.Side == EnumAppSide.Client && assemblyStage == MechanicalSluiceAssemblyStage.Complete)
			{
				InitCompleteClientVisuals();
			}

			// BEBehaviorMPBase.WasPlaced only runs for power-source blocks; this block can't extend BlockMPBase,
			// so connect to an existing adjacent network ourselves.
			if (assemblyStage == MechanicalSluiceAssemblyStage.Complete && Api?.Side == EnumAppSide.Server)
			{
				mpc?.tryConnect(BlockMechanicalSluice.GetGearFacing(Block));
			}
		}

		void LoadPanningDropsTable()
		{
			dropsBySourceMat = PanningDropTable.BuildResolvedTable(Api.World, "enrichedpanning-mechanicalsluice");
		}

		float? GetSpeedMultiplier()
		{
			float trueSpeed = mpc?.TrueSpeed ?? 0f;
			PanningMechanicalSluiceSpeedConfig cfg = PanningMechanicalSluiceSpeedConfig.Current ?? new PanningMechanicalSluiceSpeedConfig();

			if (cfg.FullSpeedReference <= cfg.ActivationThreshold)
			{
				Api.World.Logger.Warning("EnrichedPanning: PanningMechanicalSluiceSpeedConfig has FullSpeedReference <= ActivationThreshold, using default curve instead.");
				cfg = new PanningMechanicalSluiceSpeedConfig();
			}

			if (trueSpeed <= cfg.ActivationThreshold) return null;

			float t = GameMath.Clamp((trueSpeed - cfg.ActivationThreshold) / (cfg.FullSpeedReference - cfg.ActivationThreshold), 0f, 1f);
			return cfg.MinMultiplier + t * (cfg.MaxMultiplier - cfg.MinMultiplier);
		}

		void OnProcessingTick(float dt)
		{
			if (!IsComplete) return;

			int inputStock = inventory[InputSlotIndex].Itemstack?.StackSize ?? 0;
			bool hasMaterial = inputStock > 0;
			bool hasWater = inventory[WaterSlotIndex].Itemstack != null && inventory[WaterSlotIndex].Itemstack.StackSize > 0;
			float? speedMultiplier = (hasMaterial && hasWater && Screen.Has) ? GetSpeedMultiplier() : null;
			bool actuallyProcessing = speedMultiplier.HasValue;

			if (Api.Side == EnumAppSide.Client)
			{
				// Only a decrease means a batch completed; topping up mid-batch must not reset progress.
				if (inputStock < lastSyncedInputStock)
				{
					clientProgressSeconds = 0;
				}
				lastSyncedInputStock = inputStock;

				float progressFraction = 0f;
				if (actuallyProcessing)
				{
					clientProgressSeconds += dt;
					float clientCycleSeconds = BlockEntitySluice.ManualPanningSeconds * ChargesPerBlock / speedMultiplier.Value;
					progressFraction = GameMath.Clamp((float)(clientProgressSeconds / clientCycleSeconds), 0f, 1f);
				}
				else
				{
					clientProgressSeconds = 0;
				}

				UpdateAnimationState(actuallyProcessing, speedMultiplier);
				UpdateSoundState(actuallyProcessing);
				if (actuallyProcessing) SpawnProcessingParticles();
				clientIsProcessing = actuallyProcessing;
				clientDialog?.UpdateProgress(progressFraction, mpc?.TrueSpeed ?? 0f);
				return;
			}

			if (!actuallyProcessing)
			{
				accumSeconds = 0;
				return;
			}

			accumSeconds += dt;
			float cycleSeconds = BlockEntitySluice.ManualPanningSeconds * ChargesPerBlock / speedMultiplier.Value;
			if (accumSeconds >= cycleSeconds)
			{
				accumSeconds = 0;
				ProcessBlock();
			}
		}

		const string AnimationCode = "anim1";

		void UpdateAnimationState(bool shouldPlay, float? speedMultiplier)
		{
			if (animUtil == null) return;

			animUtil.activeAnimationsByAnimCode.TryGetValue(AnimationCode, out AnimationMetaData active);

			if (shouldPlay)
			{
				float speed = speedMultiplier ?? 1f;
				if (active != null)
				{
					active.AnimationSpeed = speed;
				}
				else
				{
					animUtil.StartAnimation(new AnimationMetaData
					{
						Code = AnimationCode,
						Animation = AnimationCode,
						AnimationSpeed = speed
					}.Init());
				}
			}
			else if (active != null)
			{
				animUtil.StopAnimation(AnimationCode);
			}
		}

		void UpdateSoundState(bool shouldPlay)
		{
			if (shouldPlay)
			{
				if (operatingSound != null) return;
				operatingSound = ((ICoreClientAPI)Api).World.LoadSound(new SoundParams
				{
					Location = new AssetLocation(Block.Code.Domain, "sounds/mechanicalsluice/operating.ogg"),
					ShouldLoop = true,
					Position = Pos.ToVec3f().Add(0.5f, 0.5f, 0.5f),
					DisposeOnFinish = false,
					// Matches BlockEntityBloomery's ambient machine sound; OpenAL's max distance is effectively unbounded, so Range only steepens falloff.
					Range = 8f,
					Volume = 0.5f
				});
				operatingSound.Start();
			}
			else if (operatingSound != null)
			{
				operatingSound.Stop();
				operatingSound.Dispose();
				operatingSound = null;
			}
		}

		// Consumes 1 unit at completion (like BlockEntityQuern.grindInput) so the material stays visible for the whole process.
		void ProcessBlock()
		{
			if (dropsBySourceMat == null) return;

			ItemSlot inputSlot = inventory[InputSlotIndex];
			ItemStack stack = inputSlot.Itemstack;
			if (stack?.Block == null || stack.StackSize <= 0) return;

			string fromBlockCode = stack.Block.Code.ToShortString();
			PanningDrop[] candidates = PanningDropTable.FindCandidates(dropsBySourceMat, fromBlockCode);
			if (candidates == null)
			{
				Api.World.Logger.Warning("BlockEntityMechanicalSluice: no panningDrops entry matches source material {0}, skipping.", fromBlockCode);
				inputSlot.TakeOut(1);
				inputSlot.MarkDirty();
				return;
			}

			string rockVariant = stack.Block.Variant["rock"];

			// Suppressed so per-charge water MarkDirty calls don't each trigger a full BlockEntity resync; one MarkDirty follows the batch.
			float screenMultiplier = Screen.DropMultiplier;
			suppressSlotMeshDirty = true;
			try
			{
				for (int i = 0; i < ChargesPerBlock; i++)
				{
					ConsumeWaterForOnePass();
					ItemStack resultStack = PanningDropTable.RollDrop(candidates, Api.World, PanningMethod.MechanicalSluice, rockVariant, Api.World.Logger, drop => screenMultiplier);
					if (resultStack != null) TryPutInOutput(resultStack);
				}

				inputSlot.TakeOut(1);
				inputSlot.MarkDirty();

				Screen.Wear(Api, Pos, ChargesPerBlock);
			}
			finally
			{
				suppressSlotMeshDirty = false;
			}
			MarkDirty(true);
		}

		void ConsumeWaterForOnePass()
		{
			ItemSlot waterSlot = inventory[WaterSlotIndex];
			if (waterSlot.Itemstack == null) return;

			waterUnitCarry += UnitsPerPass;
			int unitsToRemove = (int)System.Math.Floor(waterUnitCarry);
			if (unitsToRemove <= 0) return;

			waterUnitCarry -= unitsToRemove;
			unitsToRemove = System.Math.Min(unitsToRemove, waterSlot.Itemstack.StackSize);
			waterSlot.Itemstack.StackSize -= unitsToRemove;
			if (waterSlot.Itemstack.StackSize <= 0) waterSlot.Itemstack = null;
			waterSlot.MarkDirty();
		}

		void TryPutInOutput(ItemStack stack)
		{
			for (int i = FirstOutputSlotIndex; i < TotalSlotCount && stack != null; i++)
			{
				ItemStack existing = inventory[i].Itemstack;
				if (existing == null)
				{
					inventory[i].Itemstack = stack;
					inventory[i].MarkDirty();
					return;
				}
				if (existing.Collectible.GetMergableQuantity(existing, stack, EnumMergePriority.AutoMerge) > 0)
				{
					int moved = System.Math.Min(stack.StackSize, existing.Collectible.MaxStackSize - existing.StackSize);
					if (moved > 0)
					{
						existing.StackSize += moved;
						stack.StackSize -= moved;
						inventory[i].MarkDirty();
						if (stack.StackSize <= 0) return;
					}
				}
			}

			if (stack != null && stack.StackSize > 0)
			{
				Api.World.SpawnItemEntity(stack, Pos.ToVec3d().Add(0.5, 0.5, 0.5));
			}
		}

		public override bool OnPlayerRightClick(IPlayer byPlayer, BlockSelection blockSel)
		{
			if (Api.Side == EnumAppSide.Client)
			{
				toggleInventoryDialogClient(byPlayer, () =>
				{
					clientDialog = new GuiDialogMechanicalSluice(DialogTitle, Inventory, Pos, (ICoreClientAPI)Api);
					clientDialog.Update(GetWaterLitres(), ReservoirCapacityLitres, mpc?.TrueSpeed ?? 0f);
					clientDialog.UpdateProgress(0f, mpc?.TrueSpeed ?? 0f);
					return clientDialog;
				});
			}
			return true;
		}

		// Always returns true so an incomplete machine never falls through to the liquid/GUI logic.
		public bool TryAdvanceAssembly(IPlayer byPlayer)
		{
			ItemSlot heldSlot = byPlayer.InventoryManager.ActiveHotbarSlot;
			ItemStack heldStack = heldSlot?.Itemstack;
			if (heldStack == null) return true;

			if (assemblyStage == MechanicalSluiceAssemblyStage.AwaitingGrease)
			{
				if (heldStack.Collectible?.Code?.Equals(FatCode) != true) return true;

				heldSlot.TakeOut(1);
				heldSlot.MarkDirty();
				greaseApplied++;
				if (greaseApplied >= GreaseRequired) assemblyStage = MechanicalSluiceAssemblyStage.AwaitingTop;
				MarkDirty(true);
				return true;
			}

			if (assemblyStage == MechanicalSluiceAssemblyStage.AwaitingTop)
			{
				if (!(heldStack.Collectible is ItemMechanicalSluiceTop)) return true;

				ITreeAttribute topTextures = heldStack.Attributes?.GetTreeAttribute("textures");
				string topMetal = topTextures?.GetString("metal") ?? DefaultMetalTexturePath;
				string topWood = topTextures?.GetString("wood") ?? DefaultWoodTexturePath;
				if (topMetal != MetalTexturePath || topWood != WoodTexturePath) return true;

				heldSlot.TakeOut(1);
				heldSlot.MarkDirty();
				CompleteAssembly();
				return true;
			}

			return true;
		}

		void CompleteAssembly()
		{
			assemblyStage = MechanicalSluiceAssemblyStage.Complete;
			MarkDirty(true);
			if (Api.Side == EnumAppSide.Client)
			{
				InitCompleteClientVisuals();
			}
			else
			{
				mpc?.tryConnect(BlockMechanicalSluice.GetGearFacing(Block));
			}
		}

		// Grease on an unfinished assembly is refunded as loose items (BlockMechanicalSluice.OnBlockBroken); stamping it too would allow double-dipping.
		public void StampAssemblyProgress(ItemStack stack)
		{
			ITreeAttribute progress = stack.Attributes.GetOrAddTreeAttribute("assemblyProgress");
			progress.SetInt("assemblyStage", (int)MechanicalSluiceAssemblyStage.AwaitingGrease);
			progress.SetInt("greaseApplied", 0);
		}

		public override void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor worldForResolving)
		{
			base.FromTreeAttributes(tree, worldForResolving);
			textureState.FromTreeAttributes(tree);

			waterUnitCarry = tree.GetDouble("waterUnitCarry", 0);

			MechanicalSluiceAssemblyStage previousStage = assemblyStage;
			// Saves without this key predate assembly stages; default to Complete so existing sluices keep working.
			assemblyStage = (MechanicalSluiceAssemblyStage)tree.GetInt("assemblyStage", (int)MechanicalSluiceAssemblyStage.Complete);
			greaseApplied = tree.GetInt("greaseApplied", 0);
			Screen.FromTreeAttributes(tree, worldForResolving, textureState.MetalTexturePath, assemblyStage == MechanicalSluiceAssemblyStage.Complete);

			if (Api?.Side == EnumAppSide.Client && animUtil != null && assemblyStage == MechanicalSluiceAssemblyStage.Complete
				&& Screen.TexturePath != renderedScreenTexture)
			{
				animUtil.Dispose();
				animUtil = null;
				InitAnimation((ICoreClientAPI)Api);
			}

			if (Api?.Side == EnumAppSide.Client && previousStage != MechanicalSluiceAssemblyStage.Complete
				&& assemblyStage == MechanicalSluiceAssemblyStage.Complete)
			{
				InitCompleteClientVisuals();
			}

			if (Api?.Side == EnumAppSide.Client && clientDialog != null)
			{
				clientDialog.Update(GetWaterLitres(), ReservoirCapacityLitres, mpc?.TrueSpeed ?? 0f);
			}
		}

		public override void ToTreeAttributes(ITreeAttribute tree)
		{
			base.ToTreeAttributes(tree);
			textureState.ToTreeAttributes(tree);

			tree.SetDouble("waterUnitCarry", waterUnitCarry);
			tree.SetInt("assemblyStage", (int)assemblyStage);
			tree.SetInt("greaseApplied", greaseApplied);
			Screen.ToTreeAttributes(tree);
		}

		public float GetWaterLitres()
		{
			ItemStack waterStack = inventory[WaterSlotIndex].Itemstack;
			if (waterStack == null) return 0f;
			WaterTightContainableProps props = BlockLiquidContainerBase.GetContainableProps(waterStack);
			float itemsPerLitre = props?.ItemsPerLitre ?? 100f;
			return waterStack.StackSize / itemsPerLitre;
		}

		public override void OnBlockRemoved()
		{
			base.OnBlockRemoved();
			animUtil?.Dispose();
			operatingSound?.Dispose();
		}

		public override void OnBlockUnloaded()
		{
			base.OnBlockUnloaded();
			animUtil?.Dispose();
			operatingSound?.Dispose();
		}

		public override void OnExchanged(Block block)
		{
			base.OnExchanged(block);
			if (Api?.Side == EnumAppSide.Client && assemblyStage == MechanicalSluiceAssemblyStage.Complete)
			{
				animUtil?.Dispose();
				animUtil = null;
				InitAnimation((ICoreClientAPI)Api);
			}
		}

		// Returning true skips the default chunk-baked mesh; animUtil renders the shape, and baking it too would show a clipping duplicate.
		public override bool OnTesselation(ITerrainMeshPool mesher, ITesselatorAPI tesselator)
		{
			if (!IsComplete)
			{
				AddBaseOnlyMesh(mesher, tesselator);
				return true;
			}

			AddInputMaterialPile(mesher, tesselator);
			AddWaterMesh(mesher, tesselator);
			return true;
		}

		void AddBaseOnlyMesh(ITerrainMeshPool mesher, ITesselatorAPI tesselator)
		{
			ICoreClientAPI capi = (ICoreClientAPI)Api;
			MeshData mesh = TexturedBlockMeshBuilder.GenTexturedBlockMesh(capi, tesselator, Block, MetalTexturePath, WoodTexturePath,
				"enrichedpanning-mechanicalsluice-base-shape", "shapes/block/mechanical-sluice-base.json", "mechanicalsluice-base",
				new Vec3f(0.5f, 0.5f, 0.5f), GetYRotationDeg());
			if (mesh == null) return;

			mesher.AddMeshData(mesh);
		}

		// Liquid blocks don't tesselate normally; like BlockBarrel, tesselate a generic cube shape with the liquid's container texture.
		void AddWaterMesh(ITerrainMeshPool mesher, ITesselatorAPI tesselator)
		{
			ItemStack waterStack = inventory[WaterSlotIndex].Itemstack;
			if (waterStack == null) return;

			float fraction = GameMath.Clamp(GetWaterLitres() / ReservoirCapacityLitres, 0f, 1f);
			if (fraction <= 0) return;

			WaterTightContainableProps props = BlockLiquidContainerBase.GetContainableProps(waterStack);
			CompositeTexture tex = props?.Texture;
			if (tex == null) return;

			ICoreClientAPI capi = (ICoreClientAPI)Api;
			// Own cube shape copy with renderPass 4 (Liquid); otherwise the mesh renders opaque.
			AssetLocation cubeShapeLoc = new AssetLocation(Block.Code.Domain, "shapes/block/liquidcube.json");
			Shape cubeShape = ObjectCacheUtil.GetOrCreate(capi, "enrichedpanning-mechanicalsluice-liquidcube", () => Shape.TryGet(capi, cubeShapeLoc));
			if (cubeShape == null) return;

			ContainerTextureSource texSource = new ContainerTextureSource(capi, waterStack, tex);
			tesselator.TesselateShape("mechanicalsluice-water", cubeShape, out MeshData waterMesh, texSource);
			if (waterMesh == null) return;

			const float tubScaleX = 12f / 16f;
			const float tubScaleZ = 15.5f / 16f - 0.2f;
			const float tubFloorY = 0.32f;
			const float maxRiseY = 0.2f;
			const float tubCenterX = 0.5f;
			const float layerHeight = 0.1f;

			float waterY = tubFloorY + maxRiseY * fraction;
			// Tub walls angle inward, so shrink length (Z) with the drop to stay inside them.
			float lengthFactor = 0.6f + 0.4f * fraction;
			float effectiveScaleZ = tubScaleZ * lengthFactor;
			// Shrink from the back edge only; the front face (Z=1 interior) is the visible one and must not recede.
			const float frontZ = 1f / 16f;
			float effectiveCenterZ = frontZ + effectiveScaleZ / 2f;

			BlockEntitySluice.CropUvToScale(waterMesh, tubScaleX, layerHeight, effectiveScaleZ);
			waterMesh.Scale(new Vec3f(0.5f, 0f, 0.5f), tubScaleX, layerHeight, effectiveScaleZ);
			waterMesh.Translate(tubCenterX - 0.5f, waterY, effectiveCenterZ - 0.5f);
			waterMesh.Rotate(new Vec3f(0.5f, 0.5f, 0.5f), 0f, GetYRotationDeg() * GameMath.DEG2RAD, 0f);
			mesher.AddMeshData(waterMesh);
		}

		// Placement is eyeballed against a screenshot, not derived from the shape's rotated elements.
		// Shared with SpawnProcessingParticles so debris starts where the pile sits.
		const float PileFloorY = 0.93f;
		const float PileCenterX = 0.5f;
		const float PileCenterZ = 0.45f;

		void AddInputMaterialPile(ITerrainMeshPool mesher, ITesselatorAPI tesselator)
		{
			ItemStack stack = inventory[InputSlotIndex].Itemstack;
			if (stack?.Block == null || stack.StackSize <= 0) return;

			tesselator.TesselateBlock(stack.Block, out MeshData pileMesh);

			const float pileScaleX = 0.7f;
			const float pileScaleZ = 0.6f;
			const float maxPileHeight = 0.24f;

			float pileHeight = maxPileHeight * GameMath.Clamp(stack.StackSize / (float)MaxBlocksLoaded, 0f, 1f);

			BlockEntitySluice.CropUvToScale(pileMesh, pileScaleX, pileHeight, pileScaleZ);
			pileMesh.Scale(new Vec3f(0.5f, 0f, 0.5f), pileScaleX, pileHeight, pileScaleZ);
			pileMesh.Translate(PileCenterX - 0.5f, PileFloorY, PileCenterZ - 0.5f);
			pileMesh.Rotate(new Vec3f(0.5f, 0.5f, 0.5f), 0f, GetYRotationDeg() * GameMath.DEG2RAD, 0f);
			mesher.AddMeshData(pileMesh);
		}

		void SpawnProcessingParticles()
		{
			Block sourceBlock = inventory[InputSlotIndex].Itemstack?.Block;
			if (processingParticles == null || sourceBlock == null) return;

			Vec3d rotatedPileCenter = RotateOffsetForYRotation(new Vec3d(PileCenterX, PileFloorY, PileCenterZ));

			const double halfWidth = 0.2, halfDepth = 0.15;
			Vec3d pos = Pos.ToVec3d();
			processingParticles.MinPos.Set(pos.X + rotatedPileCenter.X - halfWidth, pos.Y + rotatedPileCenter.Y, pos.Z + rotatedPileCenter.Z - halfDepth);
			processingParticles.AddPos.Set(halfWidth * 2, 0.05, halfDepth * 2);
			processingParticles.Color = sourceBlock.GetRandomColor((ICoreClientAPI)Api, new ItemStack(sourceBlock));

			Api.World.SpawnParticles(processingParticles);
		}

		const float DripSpoutX = 0.45f + 1f / 16f;
		const float DripSpoutY = 0.19f;
		const float DripSpoutZ = 0.5f / 16f;

		void SpawnWaterDripParticles()
		{
			if (waterDripParticles == null || inventory[WaterSlotIndex].Itemstack == null) return;

			float yRot = GetYRotationDeg();
			Vec3d rotatedSpout = RotateOffsetForYRotation(new Vec3d(DripSpoutX, DripSpoutY, DripSpoutZ));

			// At 90/270 degrees the spout's long axis swaps from world X to Z.
			const double lineHalf = 3.5 / 16.0 / 2.0;
			const double thinHalf = 0.02;
			bool swapped = System.Math.Abs(yRot % 180f) > 45f;
			double halfX = swapped ? thinHalf : lineHalf;
			double halfZ = swapped ? lineHalf : thinHalf;

			Vec3d pos = Pos.ToVec3d();
			waterDripParticles.MinPos.Set(pos.X + rotatedSpout.X - halfX, pos.Y + rotatedSpout.Y, pos.Z + rotatedSpout.Z - halfZ);
			waterDripParticles.AddPos.Set(halfX * 2, 0.02, halfZ * 2);

			Api.World.SpawnParticles(waterDripParticles);
		}

		public override void GetBlockInfo(IPlayer forPlayer, System.Text.StringBuilder dsc)
		{
			base.GetBlockInfo(forPlayer, dsc);

			if (!IsComplete)
			{
				dsc.AppendLine(assemblyStage == MechanicalSluiceAssemblyStage.AwaitingGrease
					? $"Assembly: needs grease ({greaseApplied}/{GreaseRequired} applied)"
					: "Assembly: needs the top piece");
				return;
			}

			ItemStack inputStack = inventory[InputSlotIndex].Itemstack;
			int inputStock = inputStack?.StackSize ?? 0;
			string materialInfo = inputStack?.Block != null ? " (" + inputStack.Block.Code.ToShortString() + ")" : "";
			dsc.AppendLine(inputStock > 0 ? inputStock + " blocks queued, " + ChargesPerBlock + " drops/block" + materialInfo : "No material loaded");
			dsc.AppendLine(GetWaterLitres().ToString("0.0") + " / " + ReservoirCapacityLitres + " L water");
			dsc.AppendLine(Screen.Describe());
			if (mpc == null)
			{
				dsc.AppendLine("No mechanical power behavior attached (this is a bug, report it)");
			}
			else if (mpc.Network == null)
			{
				dsc.AppendLine("Not connected to a mechanical power network");
			}
			else
			{
				dsc.AppendLine("Network speed (TrueSpeed): " + mpc.TrueSpeed.ToString("0.000"));
				float? mult = GetSpeedMultiplier();
				dsc.AppendLine(mult.HasValue ? "Processing speed: " + mult.Value.ToString("0.00") + "x" : "Below activation threshold - not processing");
			}
		}
	}
}
