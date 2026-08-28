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
	// BEBehaviorMPConsumer.Initialize sets Shape = properties["mechPartShape"].AsObject(Block.Shape) -
	// an explicit JSON `null` still falls back to the block's OWN full shape, never actually null.
	// MechNetworkRenderer.AddDevice (confirmed by decompiling VSSurvivalMod.dll) registers a SECOND,
	// non-animated render pass of whatever Shape ends up being, every frame - for a big machine block
	// like this one (as opposed to a small spinning shaft/gear nub, which is what this fallback is
	// actually meant for) that draws a static duplicate on top of our own AnimationUtil-driven animated
	// mesh, masking the bounce animation entirely. AddDevice's own `if (device.Shape == null) return;`
	// guard is the intended way to opt out - Shape's setter (on BEBehaviorMPBase) already correctly
	// handles unregistering from the old shape and (harmlessly no-op, since AddDevice bails on null)
	// "re-registering" with the new one, so setting it to null right after base.Initialize cleanly
	// removes this device from that redundant pass.
	class MPConsumerNoRender : BEBehaviorMPConsumer
	{
		public MPConsumerNoRender(BlockEntity blockentity) : base(blockentity) { }

		public override void Initialize(ICoreAPI api, JsonObject properties)
		{
			base.Initialize(api, properties);
			Shape = null;
		}
	}

	// A slot that only accepts pannable sand/gravel/sandwavy materials (mirrors BlockSluice's own
	// pannable check) and caps how many "blocks" can be loaded at once, instead of vanilla's usual
	// 999999 default.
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

		// ItemSlot.TryPutInto (the path shift-click/quick-move transfers use) checks CanTakeFrom, NOT
		// CanHold - CanHold only gets consulted by manual drag/click placement (ActivateSlotLeftClick/
		// RightClick, TryFlipWith). Without this override, shift-clicking ANY item from the player's
		// inventory bypassed the pannable-material restriction entirely, since the base CanTakeFrom only
		// checks generic storage-type flags, nothing pannable-specific.
		public override bool CanTakeFrom(ItemSlot sourceSlot, EnumMergePriority priority = EnumMergePriority.AutoMerge)
		{
			return base.CanTakeFrom(sourceSlot, priority) && CanHold(sourceSlot);
		}
	}

	// Vanilla's own ItemSlotLiquidOnly.CanHold only checks BlockLiquidContainerBase.GetContainableProps
	// != null - true for EVERY liquid-container-compatible item registered in the game (saltwater,
	// boiling water, lime water, milk, every fruit juice, etc.), not specifically water. Restricted here
	// to plain water only, since that's the only liquid this reservoir is meant to accept.
	class ItemSlotMechanicalSluiceWater : ItemSlotLiquidOnly
	{
		public ItemSlotMechanicalSluiceWater(InventoryBase inventory, float capacityLitres) : base(inventory, capacityLitres) { }

		public override bool CanHold(ItemSlot sourceSlot)
		{
			return BlockEntityMechanicalSluice.IsWaterStack(sourceSlot?.Itemstack) && base.CanHold(sourceSlot);
		}

		// Same shift-click bypass as ItemSlotMechanicalSluiceInput above (TryPutInto checks CanTakeFrom,
		// not CanHold) - without this override, shift-clicking any liquid straight from the hotbar/
		// inventory would skip the water-only restriction entirely.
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

		// The only liquid this reservoir is meant to hold - not saltwater/boiling water/lime water/any
		// other WaterTightContainableProps-compatible liquid the base game or another mod registers.
		// Shared by ItemSlotMechanicalSluiceWater (blocks GUI drag/shift-click of non-water) and
		// BlockMechanicalSluice.TryPutLiquid (blocks the right-click-with-a-bucket fill path, which
		// writes into the slot directly and never consults ItemSlot.CanHold at all).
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

		// Client-side only - looping ambient sound while actively processing, started/stopped in lockstep
		// with the roller animation (see UpdateAnimationState/UpdateSoundState, both driven by the same
		// actuallyProcessing flag in OnProcessingTick).
		ILoadedSound operatingSound;

		// Client-side only - sand/gravel debris falling from the top tray (where AddInputMaterialPile's
		// pile sits) down toward the lower tub, spawned while actively processing. Same style as
		// BlockEntitySluice.InitDustParticles but gravity-affected/falling instead of floaty, since this
		// represents material actually dropping through the mechanism rather than a lingering dust mote.
		SimpleParticleProperties processingParticles;

		// Client-side only - water droplets dripping out of "Recup water2" (the water-recovery spout on
		// the shape, near local X:5, Y:1.2, Z:0 of 16 units - just past the block's own front face),
		// spawned while actively processing alongside the falling sand/gravel debris.
		SimpleParticleProperties waterDripParticles;

		Dictionary<string, PanningDrop[]> dropsBySourceMat;

		public const int ChargesPerBlock = BlockEntitySluice.ChargesPerBlock;
		const float UnitsPerLitre = 100f;
		const double UnitsPerPass = (ReservoirCapacityLitres * UnitsPerLitre) / (MaxBlocksLoaded * ChargesPerBlock);

		double accumSeconds;
		double waterUnitCarry;

		// Client-side only - mirrors "how far into the current process" for a smoothly-ticking progress
		// readout without any extra network traffic. Resets whenever the synced input slot's stock
		// changes (meaning a fresh process just started, or the previous one just completed).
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
		public int GreaseApplied => greaseApplied;

		public BlockEntityMechanicalSluice()
		{
			// invId MUST be null here, not InventoryClassName - InventoryBase(string inventoryID, ...)
			// does inventoryID.Split('-', 2) and unconditionally reads array[1], assuming the id is
			// always "className-instanceId" (with a hyphen). "mechanicalsluice" has none, so array has
			// only 1 element and array[1] throws IndexOutOfRangeException - crashed on every placement.
			// Passing null skips that parsing entirely (guarded by `if (inventoryID != null)`), matching
			// vanilla's own BlockEntityQuern(){ inventory = new InventoryQuern(null, null); } pattern -
			// BlockEntityOpenableContainer.Initialize (base class, called from our own Initialize override
			// below) replaces it with the real "InventoryClassName-Pos"-based id (which DOES have a
			// hyphen) via Inventory.LateInitialize once Api/Pos are available.
			inventory = new InventoryGeneric(TotalSlotCount, null, null, NewSlot);
			// Only ever used to refresh the client-side pile/water meshes (see AddInputMaterialPile/
			// AddWaterMesh) whenever the input or water slot's stock changes - both when the player loads
			// more material/water and when ProcessBlock/ConsumeWaterForOnePass consume from them. No
			// server-side consumption logic hangs off this anymore (that all lives in the tick-driven
			// ProcessBlock/ConsumeWaterForOnePass pair instead).
			inventory.SlotModified += OnInputOrWaterSlotModifiedForMesh;
		}

		// Set for the duration of ProcessBlock's own batch loop (see there) so its own repeated
		// water/input slot mutations don't each trigger a redundant full BlockEntity resync.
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
			// Named OnProcessingTick, not OnTick - BlockEntityContainer (two levels up) already declares
			// its own `protected virtual void OnTick(float dt)` (registered by ITS OWN Initialize at a
			// 10-second interval, for perishable/transition simulation on stored items) - reusing that
			// exact name here without `override` would silently hide it (CS0114) rather than replace it,
			// leaving two independent tick listeners registered. A distinct name sidesteps the whole
			// question and keeps the inherited perishable-tick behavior intact alongside ours.
			RegisterGameTickListener(OnProcessingTick, 500);

			if (api.Side == EnumAppSide.Client)
			{
				// Only true here on a reload from an existing save (FromTreeAttributes already ran, ahead
				// of Initialize, for that case) - a fresh placement's real stage is set by OnBlockPlaced,
				// which runs AFTER Initialize and has its own equivalent call for this.
				if (assemblyStage == MechanicalSluiceAssemblyStage.Complete) InitCompleteClientVisuals();
			}
		}

		// Faster than the main 500ms OnProcessingTick, purely so the water drip looks like a steady
		// trickle instead of a visibly pulsing burst every half second - reads clientIsProcessing (kept
		// up to date by OnProcessingTick) rather than recomputing it. Shared by every call site that can
		// first observe a Complete machine (Initialize, OnBlockPlaced, CompleteAssembly,
		// FromTreeAttributes) so none of them can forget a piece of this setup.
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
			// WithTerrainCollision only stops particles against REAL world collision (the block's own
			// solid "down" face at world Y=0, or actual ground/blocks below/outside it) - "base washer"
			// is purely visual geometry from animUtil, not collision geometry, so particles fell straight
			// through it and kept going until they hit real terrain outside the model entirely. Shortening
			// LifeLength (with a fade via OpacityEvolve so they don't just vanish mid-air) keeps their fall
			// roughly contained to the pile-to-tub distance instead, in lieu of real mid-air collision.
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

		void InitAnimation(ICoreClientAPI capi)
		{
			AssetLocation shapeLoc = new AssetLocation(Block.Code.Domain, "shapes/block/mechanical-sluice.json");
			Shape shape = ObjectCacheUtil.GetOrCreate(capi, "enrichedpanning-mechanicalsluice-shape", () => Shape.TryGet(capi, shapeLoc));
			if (shape == null) return;

			ITexPositionSource defaultSource = capi.Tesselator.GetTextureSource(Block, 0, false);
			MetalWoodTextureSource texSource = new MetalWoodTextureSource(defaultSource, capi.BlockTextureAtlas, MetalTexturePath, WoodTexturePath, Block.Code.Domain);

			animUtil = new AnimationUtil(Api, Pos.ToVec3d());
			animUtil.InitializeShapeAndAnimator("enrichedpanning-mechanicalsluice", shape, texSource, null, out MeshData _);
			animUtil.renderer.rotationDeg = new Vec3f(0, GetYRotationDeg(), 0);
			// AnimatableRenderer.mainThreadInit sets ShouldRender = (activeAnimationsByAnimCode.Count > 0)
			// exactly once, at construction time - before OnProcessingTick ever gets a chance to call
			// StartAnimation. StartAnimation/StopAnimation only ever touch that dictionary; nothing in
			// AnimationUtil ever revisits ShouldRender afterward (OnAnimationsStateChange, the one hook
			// that could, is an empty no-op in the base class). Without this, the mesh's ShouldRender
			// stays false forever - the animator ticks joints correctly, but AnimatableRenderer.OnRenderFrame
			// bails out on its very first line and the whole shape (rollers included) never draws, whether
			// idle or "animating". Forcing it true here makes the shape always render; only the animation
			// channel started/stopped in UpdateAnimationState below decides whether the rollers move.
			animUtil.renderer.ShouldRender = true;
		}

		float GetYRotationDeg()
		{
			return Block.Shape?.rotateY ?? 0f;
		}

		// Rotates a local offset (authored for the unrotated rotateY=0 orientation) around the block's
		// center by GetYRotationDeg() - same convention as BlockEntitySluice.RotateOffsetForSide, just
		// sourced from the block's own baked shape rotation instead of a per-variant side lookup.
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

			// Initialize already ran (and saw the pre-placement AwaitingGrease default, since this method
			// is what sets the real stage) - re-placing an already-Complete picked-up machine needs its
			// own catch-up here, same reason FromTreeAttributes/CompleteAssembly each need theirs.
			if (Api?.Side == EnumAppSide.Client && assemblyStage == MechanicalSluiceAssemblyStage.Complete)
			{
				InitCompleteClientVisuals();
			}

			// BEBehaviorMPBase.WasPlaced (which proactively scans for an existing neighbor network) is
			// only ever triggered by the mechanical-power SOURCE block's own placement (angled gear,
			// water wheel, toggle, etc - all extend BlockMPBase and call this from their own
			// Initialize/OnBlockPlaced). BlockMechanicalSluice can't extend BlockMPBase (single
			// inheritance conflict with BlockLiquidContainerBase, see BlockMechanicalSluice's own header
			// comment), so nothing ever proactively looks for an already-existing adjacent network when
			// OUR block is placed - only a gear placed AFTER the sluice would ever self-discover it.
			// Confirmed via decompiling BEBehaviorMPBase.tryConnect that it's a public, safely callable
			// method regardless of which side initiates it - call it ourselves toward our own connector
			// face to cover the (very common) "power source already exists" case too.
			if (assemblyStage == MechanicalSluiceAssemblyStage.Complete && Api?.Side == EnumAppSide.Server)
			{
				mpc?.tryConnect(BlockMechanicalSluice.GetGearFacing(Block));
			}
		}

		void LoadPanningDropsTable()
		{
			Block panBlock = Api.World.GetBlock(new AssetLocation("game", "pan-wooden"));
			dropsBySourceMat = PanningDropTable.LoadAndResolve(panBlock?.Attributes?["panningDrops"], Api.World, "enrichedpanning-mechanicalsluice");
		}

		// Returns null if the network isn't turning fast enough to activate (or there's no network at
		// all), otherwise the 1.0-1.75 processing speed multiplier for the network's current TrueSpeed.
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
			float? speedMultiplier = (hasMaterial && hasWater) ? GetSpeedMultiplier() : null;
			bool actuallyProcessing = speedMultiplier.HasValue;

			if (Api.Side == EnumAppSide.Client)
			{
				// Only a DECREASE means a batch actually completed and a new one started (ProcessBlock's
				// TakeOut(1) at the end of a batch) - a player topping the slot up mid-batch also changes
				// inputStock but must NOT reset progress, since the server's own accumSeconds (the real
				// completion timer) is untouched by that.
				if (inputStock < lastSyncedInputStock)
				{
					clientProgressSeconds = 0;
				}
				lastSyncedInputStock = inputStock;

				float progressFraction = 0f;
				if (actuallyProcessing)
				{
					clientProgressSeconds += dt;
					// One process now covers a whole block (ChargesPerBlock drops at once) instead of a
					// single drop - the per-drop time is unchanged, so the process itself just takes
					// ChargesPerBlock times as long, keeping the same overall per-block throughput as
					// before while dropping the whole per-charge counter/sync machinery.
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
					// Range only steepens OpenAL's falloff curve (AL_MAX_DISTANCE is hardcoded to ~9999 by
					// the engine, confirmed by decompiling LoadedSoundNative - there's no real hard cutoff),
					// so the earlier Range 16/Volume 0.6 was still clearly audible dozens of blocks out.
					// Matched to BlockEntityBloomery's own "machine actively working" ambient sound instead
					// (Range 8/Volume 0.3, decompiled) rather than guessing further.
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

		// Produces all ChargesPerBlock drops for whatever's CURRENTLY in the input slot, then consumes
		// exactly 1 unit of it - same moment BlockEntityQuern.grindInput() takes its own input, at
		// completion, not upfront. The material stays visible/available in the slot for the WHOLE
		// process, right up until the loot actually appears, instead of vanishing the instant a process
		// starts (that "committed but invisible" model looked like a bug: an empty slot with a process
		// still visibly running, since a single unit represents a whole ChargesPerBlock-long batch). No
		// material-matching/mixing rules - whatever's in the slot when the batch completes is what gets
		// used and consumed, judged purely on its own Block.Code.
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

			// Suppressed for the duration of the batch - ConsumeWaterForOnePass's own waterSlot.MarkDirty()
			// call (once per charge) would otherwise cascade through OnInputOrWaterSlotModifiedForMesh into
			// a full BlockEntity.MarkDirty(true) up to ChargesPerBlock times for what is really one logical
			// state change. The single explicit MarkDirty(true) below covers the whole batch instead.
			suppressSlotMeshDirty = true;
			try
			{
				for (int i = 0; i < ChargesPerBlock; i++)
				{
					ConsumeWaterForOnePass();
					ItemStack resultStack = PanningDropTable.RollDrop(candidates, Api.World, PanningMethod.MechanicalSluice, rockVariant, Api.World.Logger);
					if (resultStack != null) TryPutInOutput(resultStack);
				}

				inputSlot.TakeOut(1);
				inputSlot.MarkDirty();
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

			// All output slots full and none could absorb the stack - drop it on the ground rather
			// than silently discarding the loot.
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
					// Push current state immediately - otherwise the just-opened dialog shows stale
					// zeros until the next FromTreeAttributes sync happens to arrive (matches vanilla's
					// own GuiDialogBlockEntityQuern.Update-right-after-construction pattern).
					clientDialog.Update(GetWaterLitres(), ReservoirCapacityLitres, mpc?.TrueSpeed ?? 0f);
					clientDialog.UpdateProgress(0f, mpc?.TrueSpeed ?? 0f);
					return clientDialog;
				});
			}
			return true;
		}

		// Handles right-clicking an in-progress assembly with grease (game:fat-rendered) or the matching top
		// piece. Always returns true (interaction consumed) even when the held item doesn't advance
		// anything, so an incomplete machine never falls through to the liquid/GUI logic below it.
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

		// Preserves a finished machine's Complete state across pickup/replace. An incomplete assembly's
		// grease is refunded as loose items instead (see BlockMechanicalSluice.OnBlockBroken) rather than
		// preserved here too - stamping a nonzero greaseApplied AND spawning loose fat would let a player
		// double-dip the same fat. Read back in OnBlockPlaced.
		public void StampAssemblyProgress(ItemStack stack)
		{
			ITreeAttribute progress = stack.Attributes.GetOrAddTreeAttribute("assemblyProgress");
			progress.SetInt("assemblyStage", (int)(IsComplete ? MechanicalSluiceAssemblyStage.Complete : MechanicalSluiceAssemblyStage.AwaitingGrease));
			progress.SetInt("greaseApplied", 0);
		}

		public override void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor worldForResolving)
		{
			base.FromTreeAttributes(tree, worldForResolving);
			textureState.FromTreeAttributes(tree);

			waterUnitCarry = tree.GetDouble("waterUnitCarry", 0);

			MechanicalSluiceAssemblyStage previousStage = assemblyStage;
			// A missing key means this block predates the assembly-stage concept (placed under
			// 1.1.0-rc1..rc10, which shipped fully functional) - default to Complete, not AwaitingGrease,
			// or every already-working sluice reverts to an unfinished base on next load.
			assemblyStage = (MechanicalSluiceAssemblyStage)tree.GetInt("assemblyStage", (int)MechanicalSluiceAssemblyStage.Complete);
			greaseApplied = tree.GetInt("greaseApplied", 0);

			// Initialize's client-side setup runs only once, at load - if the block wasn't Complete then,
			// this catches finishing via a network sync instead.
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

		// Returning true skips the default chunk-baked mesh for this block (matches BEBehaviorMPConsumer's
		// own OnTesselation override, same reason) - we render everything ourselves via animUtil instead,
		// a separate per-frame IRenderer wholly independent of terrain tesselation. This override REPLACES
		// BlockEntity.OnTesselation entirely rather than calling base/aggregating behaviors, so it was
		// returning false unconditionally - the default full-block shape (same shapes/block/mechanical-
		// sluice.json file animUtil already draws) kept getting baked into the static chunk mesh the whole
		// time, invisible only because animUtil's own mesh wasn't rendering yet (see the ShouldRender fix
		// above) - once that started rendering too, both copies showed at once, causing the clipping.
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

		// Static (non-animated) mesh for the base while assembly isn't finished - the animated combined
		// shape (via animUtil) only exists once CompleteAssembly runs.
		void AddBaseOnlyMesh(ITerrainMeshPool mesher, ITesselatorAPI tesselator)
		{
			ICoreClientAPI capi = (ICoreClientAPI)Api;
			MeshData mesh = TexturedBlockMeshBuilder.GenTexturedBlockMesh(capi, tesselator, Block, MetalTexturePath, WoodTexturePath,
				"enrichedpanning-mechanicalsluice-base-shape", "shapes/block/mechanical-sluice-base.json", "mechanicalsluice-base",
				new Vec3f(0.5f, 0.5f, 0.5f), GetYRotationDeg());
			if (mesh == null) return;

			mesher.AddMeshData(mesh);
		}

		// Shows the reservoir's water level as a mesh sitting in the lower tub ("base washer" in the
		// shape), height scaling with GetWaterLitres()/ReservoirCapacityLitres. Placement is a first
		// guess (block-space fractions, not yet verified against a screenshot) - expect a round of visual
		// correction the same way AddInputMaterialPile needed several before landing right.
		//
		// Water is a "liquid" drawtype block, not a normal solid one - TesselateBlock on the actual
		// water-still-7 block (tried first) produced nothing visible, since liquid rendering goes through
		// its own chunk render pass/mesh format, not standard block tesselation. Vanilla's own
		// BlockBarrel.getContentMesh (confirmed by decompiling VSSurvivalMod.dll) renders contained
		// liquids differently: tesselate a plain generic cube SHAPE (game:shapes/block/basic/cube.json)
		// using a ContainerTextureSource wrapping the liquid itemstack's own WaterTightContainableProps
		// texture - same technique used here instead.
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
			// Own copy of the vanilla generic cube shape (game:shapes/block/basic/cube.json) with
			// "renderPass": 4 (EnumChunkRenderPass.Liquid) added to its element - confirmed via decompiling
			// how BlockBarrel's own liquidcontents.json shape marks its liquid-adjacent geometry. Without
			// this, the tesselated mesh defaults to the opaque pass regardless of the water texture's own
			// alpha, rendering as a solid opaque color instead of translucent liquid.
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
			// Fixed thin layer that RISES/DROPS with fill level, instead of a block that GROWS/SHRINKS in
			// height - the whole point of this approach (over scaling a tilted box) is a genuinely level
			// water surface: no tilt applied here at all (unlike the pile, which does inherit the tray's
			// tilt) - only the block's own placed N/E/S/W facing rotates it.
			const float layerHeight = 0.1f;

			float waterY = tubFloorY + maxRiseY * fraction;
			// The tub's walls aren't a straight-sided box (they angle in toward the bottom), so a
			// constant-footprint slab pokes out past them once it's low enough - shrink length (Z, not
			// width) alongside the drop, so it stays visually contained even near empty.
			float lengthFactor = 0.6f + 0.4f * fraction;
			float effectiveScaleZ = tubScaleZ * lengthFactor;
			// Shrink from the BACK edge only, keeping the front edge glued in place - the front (lower Z)
			// is the visible/interacted-with face, so that's the one that should never appear to recede.
			// frontZ matches "base washer wall front"'s own interior face (raw Z:0..1 of 16 units, so the
			// inward-facing side sits at Z=1) rather than a guessed constant.
			const float frontZ = 1f / 16f;
			float effectiveCenterZ = frontZ + effectiveScaleZ / 2f;

			BlockEntitySluice.CropUvToScale(waterMesh, tubScaleX, layerHeight, effectiveScaleZ);
			waterMesh.Scale(new Vec3f(0.5f, 0f, 0.5f), tubScaleX, layerHeight, effectiveScaleZ);
			waterMesh.Translate(tubCenterX - 0.5f, waterY, effectiveCenterZ - 0.5f);
			waterMesh.Rotate(new Vec3f(0.5f, 0.5f, 0.5f), 0f, GetYRotationDeg() * GameMath.DEG2RAD, 0f);
			mesher.AddMeshData(waterMesh);
		}

		// Shows the currently-loaded sand/gravel as a pile sitting in the open top tray (visible with its
		// diagonal riffle bars in a screenshot of the actual in-game model). Placement here is calibrated
		// directly against that screenshot (block-space fractions, eyeballed proportions), NOT derived
		// from the shape file's own nested/rotated element coordinates - three attempts at resolving
		// "Top grid"/"Top Sluice4"'s exact tilted position via the shape's rotationOrigin/rotationX chain
		// all landed near the bottom of the block instead of in the visibly-top tray, so that approach is
		// abandoned in favor of tuning against what's actually rendered. Expect another round of visual
		// correction against a fresh screenshot.
		// Shared with SpawnProcessingParticles below, so the falling debris originates from the same spot
		// the visible pile actually sits, instead of an independently-tuned position drifting out of sync.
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

		// Falling sand/gravel debris spawned from the same spot AddInputMaterialPile's pile sits (see the
		// shared Pile* constants above), drifting down toward the lower tub while actively processing -
		// gravity-affected and terrain-colliding, unlike BlockEntitySluice's own floaty ambient dust.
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

		// Calibrated against a screenshot with the crosshair placed directly on the visible spout - more
		// centered and higher up than the shape's own raw "Recup water2" coordinates suggested.
		const float DripSpoutX = 0.45f + 1f / 16f;
		const float DripSpoutY = 0.19f;
		const float DripSpoutZ = 0.5f / 16f;

		void SpawnWaterDripParticles()
		{
			if (waterDripParticles == null || inventory[WaterSlotIndex].Itemstack == null) return;

			float yRot = GetYRotationDeg();
			Vec3d rotatedSpout = RotateOffsetForYRotation(new Vec3d(DripSpoutX, DripSpoutY, DripSpoutZ));

			// Spawn along a LINE matching the spout's real width (3.5 of 16 units), not a single point -
			// the spout is a bar, not a nozzle. GetYRotationDeg() is always a multiple of 90 degrees, so
			// at 90/270 the "long" axis simply swaps from world X to world Z instead of needing a full
			// rotated-rectangle computation.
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
