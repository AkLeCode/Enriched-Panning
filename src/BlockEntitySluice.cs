using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace EnrichedPanning
{
	public class BlockEntitySluice : BlockEntityOpenableContainer
	{
		// Manual panning reference cycle is 3.4s (BlockPan.OnHeldInteractStop). River mode is 25% faster.
		public const float ManualPanningSeconds = 3.4f;
		public const float RiverModeProcessingSeconds = ManualPanningSeconds * 0.75f;

		public const int MaxStoredUnits = 64;
		public const int CollectorSlots = 8;

		// Collector chest occupies local (x:16-19.5, y:0-12.2, z:3.25-14.25)/16 in the shape, authored
		// for the unrotated "side=north" variant (intake facing north, chest on the east side).
		// Used only as a fallback spawn point if the collector inventory is full.
		static readonly Vec3d CollectorOverflowOffsetNative = new Vec3d(1.1, 0.4, 0.55);

		// Screen sits at local (x:1-15, y:9-9.5, z:1-6)/16 - center, used for processing particles.
		static readonly Vec3d ScreenParticleOffsetNative = new Vec3d(0.5, 0.58, 0.22);

		static readonly Dictionary<string, int> SideAngleDeg = new Dictionary<string, int>
		{
			{ "north", 0 }, { "east", 90 }, { "south", 180 }, { "west", 270 }
		};

		InventoryGeneric inventory;
		public override InventoryBase Inventory => inventory;
		public override string InventoryClassName => "sluicecollector";

		ItemStack storedMaterial;
		double accumSeconds;

		Dictionary<string, PanningDrop[]> dropsBySourceMat;

		SimpleParticleProperties dustParticles;

		public override void Initialize(ICoreAPI api)
		{
			if (inventory == null)
			{
				inventory = new InventoryGeneric(CollectorSlots, null, null);
			}
			base.Initialize(api);
			LoadPanningDropsTable();
			RegisterGameTickListener(OnTick, 500);

			Inventory.OnInventoryClosed += OnMyInventoryClosed;

			if (Api.Side == EnumAppSide.Client)
			{
				InitDustParticles();

				// TEMPORARY diagnostic - remove once the HUD interaction-help text is confirmed
				// showing translated text instead of raw lang keys.
				Api.Logger.Notification("[enrichedpanning] DIAGNOSTIC lang check: 'blockhelp-sluice-feed' resolves to '{0}'", Lang.Get("blockhelp-sluice-feed"));
			}
		}

		void InitDustParticles()
		{
			// Same style as the falling sand/gravel dust (FallingBlockParticlesModSystem.dustParticles),
			// but wind-affected and floaty instead of falling, since this is a lingering mote, not debris.
			dustParticles = new SimpleParticleProperties(
				5f, 8f, 0, new Vec3d(), new Vec3d(),
				new Vec3f(-0.05f, 0f, -0.05f), new Vec3f(0.05f, 0.1f, 0.05f),
				1.4f, 0f, 0.22f, 0.5f, EnumParticleModel.Quad)
			{
				// Low wind affectedness on purpose: at 1f the wind fully took over within a fraction
				// of a second (this pit is open to the sky, so real ambient wind applies there),
				// completely swamping the water-direction velocity below and making the dust look
				// like it scatters sideways at random instead of following the current. A shorter
				// life span also means less time for wind to accumulate displacement.
				WindAffectednes = 0.2f,
				OpacityEvolve = EvolvingNatFloat.create(EnumTransformFunction.LINEAR, -8f),
				SelfPropelled = false
			};
		}

		void OnMyInventoryClosed(IPlayer player)
		{
			if (Api.Side != EnumAppSide.Client) return;

			// BlockEntityOpenableContainer itself never clears invDialog on close (only its richer
			// subclasses like BlockEntityGenericContainer do that in their own OnInvClosed) - without
			// this, invDialog stays non-null after Escape, and the NEXT open request hits the
			// "already open, so close it" branch in OnReceivedServerPacket instead of opening,
			// which is why it took two clicks.
			if (invDialog != null)
			{
				invDialog.Dispose();
				invDialog = null;
			}
		}

		public override bool OnPlayerRightClick(IPlayer byPlayer, BlockSelection blockSel)
		{
			if (Api.World is IServerWorldAccessor)
			{
				// Defensive resync: if the player closed the dialog via Escape, the client doesn't
				// always tell the server it's closed, leaving stale state that made the next click
				// silently fail (had to click twice - once to resync, once to actually open).
				// Force-closing first before reopening avoids that.
				byPlayer.InventoryManager.CloseInventoryAndSync(Inventory);

				byte[] data = BlockEntityContainerOpen.ToBytes("BlockEntityInventory", Lang.Get("Sluice collector", Array.Empty<object>()), 4, Inventory);
				((ICoreServerAPI)Api).Network.SendBlockEntityPacket((IServerPlayer)byPlayer, Pos, 5000, data);
				byPlayer.InventoryManager.OpenInventory(Inventory);
			}
			return true;
		}

		void LoadPanningDropsTable()
		{
			Block panBlock = Api.World.GetBlock(new AssetLocation("game", "pan-wooden"));
			JsonObject attr = panBlock?.Attributes?["panningDrops"];
			if (attr == null || !attr.Exists) return;

			dropsBySourceMat = attr.AsObject<Dictionary<string, PanningDrop[]>>();
			if (dropsBySourceMat == null) return;

			foreach (PanningDrop[] drops in dropsBySourceMat.Values)
			{
				foreach (PanningDrop drop in drops)
				{
					if (!drop.Code.Path.Contains("{rocktype}"))
					{
						drop.Resolve(Api.World, "enrichedpanning-sluice");
					}
				}
			}
		}

		public bool TryRemoveMaterial(IPlayer player)
		{
			if (storedMaterial == null || storedMaterial.StackSize <= 0) return false;

			ItemStack giveStack = storedMaterial.Clone();
			if (!player.InventoryManager.TryGiveItemstack(giveStack, true))
			{
				Api.World.SpawnItemEntity(giveStack, Pos.ToVec3d().Add(0.5, 0.3, 0.5));
			}

			storedMaterial = null;
			accumSeconds = 0;
			MarkDirty(true);
			return true;
		}

		public bool TryAddMaterial(ItemSlot fromSlot)
		{
			ItemStack incoming = fromSlot.Itemstack;
			if (incoming?.Block == null) return false;

			if (storedMaterial != null && storedMaterial.Block.Code != incoming.Block.Code)
			{
				return false;
			}

			int room = MaxStoredUnits - (storedMaterial?.StackSize ?? 0);
			int moved = Math.Min(room, incoming.StackSize);
			if (moved <= 0) return false;

			if (storedMaterial == null)
			{
				storedMaterial = incoming.Clone();
				storedMaterial.StackSize = 0;
			}
			storedMaterial.StackSize += moved;

			fromSlot.TakeOut(moved);
			fromSlot.MarkDirty();
			MarkDirty(true);
			return true;
		}

		void OnTick(float dt)
		{
			bool hasMaterial = storedMaterial != null && storedMaterial.StackSize > 0;
			bool actuallyProcessing = hasMaterial && IsInFlowingWater();

			// Particles are a client-only visual (the server has no renderer) - storedMaterial is
			// kept in sync to the client via the normal BlockEntity tree sync, so this check works
			// there too. State mutation (below) stays server-authoritative only.
			if (Api.Side == EnumAppSide.Client)
			{
				if (actuallyProcessing) SpawnProcessingParticles();
				return;
			}

			if (!actuallyProcessing)
			{
				accumSeconds = 0;
				return;
			}

			accumSeconds += dt;
			if (accumSeconds >= RiverModeProcessingSeconds)
			{
				accumSeconds = 0;
				ProcessOneUnit();
			}
		}

		// Wind-affected dust motes drifting off the screen while material is being washed, colored to
		// match the actual material being processed.
		void SpawnProcessingParticles()
		{
			if (storedMaterial == null || dustParticles == null) return;

			Vec3d pos = Pos.ToVec3d().Add(RotateOffsetForSide(ScreenParticleOffsetNative));
			dustParticles.MinPos.Set(pos.X - 0.15, pos.Y, pos.Z - 0.15);
			dustParticles.AddPos.Set(0.3, 0.15, 0.3);
			dustParticles.Color = storedMaterial.Collectible.GetRandomColor((ICoreClientAPI)Api, storedMaterial);

			// Velocity must be dominated by the flow direction (forward, through the sluice), with only
			// a small jitter on top - NOT a fixed diagonal offset independent of orientation, which is
			// what made particles drift sideways regardless of which way the sluice actually faces.
			BlockFacing flowFacing = GetIntakeFacing().Opposite;
			const float speed = 0.18f;
			const float jitter = 0.04f;
			dustParticles.MinVelocity.Set(
				flowFacing.Normalf.X * speed - jitter / 2f,
				0.02f,
				flowFacing.Normalf.Z * speed - jitter / 2f);
			dustParticles.AddVelocity.Set(jitter, 0.1f, jitter);

			Api.World.SpawnParticles(dustParticles);
		}

		// "side" variant = the direction the intake screen faces. Water must flow the opposite way
		// (in through the screen, out past the collector chest) for the sluice to accept it.
		BlockFacing GetIntakeFacing()
		{
			string side = Block?.Variant["side"];
			return BlockFacing.FromCode(side) ?? BlockFacing.NORTH;
		}

		bool IsInFlowingWater()
		{
			Block fluidBlock = Api.World.BlockAccessor.GetBlock(Pos, BlockLayersAccess.Fluid);
			if (!(fluidBlock is IBlockFlowing flowing) || flowing.IsStill || flowing.IsLava || fluidBlock.LiquidCode != "water")
			{
				return false;
			}

			// Water must run straight through the sluice (intake -> outlet), not diagonally / leak out
			// the sides: the sideways (lateral) component of the flow must stay small relative to the
			// straight-through (forward) component.
			// NOTE: vanilla pushVector magnitudes are tiny - water.json uses 0.0015 per axis for
			// straight flow (n/s/e/w) and rapidwater.json 0.004. A previous 0.05f minimum silently
			// rejected ALL real flowing water (30x too high) - verified against the actual blocktype
			// JSON rather than guessing a "reasonable-looking" number again.
			BlockFacing requiredFlowFacing = GetIntakeFacing().Opposite;
			FastVec3f push = flowing.GetPushVector(Pos);
			float forward = push.X * requiredFlowFacing.Normalf.X + push.Z * requiredFlowFacing.Normalf.Z;
			float lateral = push.X * requiredFlowFacing.Normalf.Z - push.Z * requiredFlowFacing.Normalf.X;
			return forward > 0.0005f && Math.Abs(lateral) < forward * 0.35f;
		}

		// Rotates a local offset (authored for the unrotated "side=north" variant) around the
		// block's center by the current variant's angle. Sign/direction matches shape rotateY -
		// flip if it looks mirrored in-game.
		Vec3d RotateOffsetForSide(Vec3d nativeOffset)
		{
			string side = Block?.Variant["side"] ?? "north";
			int angleDeg = SideAngleDeg.TryGetValue(side, out int a) ? a : 0;
			double rad = angleDeg * GameMath.DEG2RAD;
			double cx = nativeOffset.X - 0.5;
			double cz = nativeOffset.Z - 0.5;
			double cos = Math.Cos(rad), sin = Math.Sin(rad);
			double rx = cx * cos - cz * sin;
			double rz = cx * sin + cz * cos;
			return new Vec3d(rx + 0.5, nativeOffset.Y, rz + 0.5);
		}

		void ProcessOneUnit()
		{
			if (dropsBySourceMat == null || storedMaterial == null) return;

			string fromBlockCode = storedMaterial.Block.Code.ToShortString();

			PanningDrop[] candidates = null;
			foreach (string key in dropsBySourceMat.Keys)
			{
				if (WildcardUtil.Match(key, fromBlockCode))
				{
					candidates = dropsBySourceMat[key];
				}
			}

			if (candidates == null)
			{
				Api.World.Logger.Warning("BlockEntitySluice: no panningDrops entry matches source material {0}, skipping.", fromBlockCode);
				return;
			}

			storedMaterial.StackSize -= 1;
			if (storedMaterial.StackSize <= 0) storedMaterial = null;
			MarkDirty(true);

			Block sourceBlock = Api.World.GetBlock(new AssetLocation(fromBlockCode));
			string rockVariant = sourceBlock?.Variant["rock"];

			candidates.Shuffle(Api.World.Rand);
			foreach (PanningDrop drop in candidates)
			{
				double roll = Api.World.Rand.NextDouble();
				float chance = drop.Chance.nextFloat();

				ItemStack resultStack = drop.ResolvedItemstack;
				if (drop.Code.Path.Contains("{rocktype}") && rockVariant != null)
				{
					resultStack = ResolveRockType(drop, rockVariant);
				}

				if (roll < chance && resultStack != null)
				{
					CollectLoot(resultStack.Clone());
					break;
				}
			}
		}

		ItemStack ResolveRockType(PanningDrop drop, string rockVariant)
		{
			string code = drop.Code.Path.Replace("{rocktype}", rockVariant);
			if (drop.Type == EnumItemClass.Block)
			{
				Block block = Api.World.GetBlock(new AssetLocation(code));
				return (block == null) ? null : new ItemStack(block, 1);
			}
			Item item = Api.World.GetItem(new AssetLocation(code));
			return (item == null) ? null : new ItemStack(item, 1);
		}

		// Loot goes straight into the collector chest inventory - no more spawned/dropped items.
		// Only falls back to spawning nearby if the chest is completely full, so a full chest
		// doesn't silently destroy loot.
		void CollectLoot(ItemStack stack)
		{
			foreach (ItemSlot slot in inventory)
			{
				if (slot.Empty)
				{
					slot.Itemstack = stack;
					slot.MarkDirty();
					MarkDirty(true);
					return;
				}
				if (slot.Itemstack.Collectible == stack.Collectible && slot.Itemstack.StackSize < slot.Itemstack.Collectible.MaxStackSize)
				{
					slot.Itemstack.StackSize += stack.StackSize;
					slot.MarkDirty();
					MarkDirty(true);
					return;
				}
			}

			// Collector chest is full - drop it near the chest instead of losing it.
			Vec3d spawnPos = Pos.ToVec3d().Add(RotateOffsetForSide(CollectorOverflowOffsetNative));
			Api.World.SpawnItemEntity(stack, spawnPos);
		}

		public override void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor worldForResolving)
		{
			// On world/chunk load, FromTreeAttributes runs BEFORE Initialize() - base.FromTreeAttributes
			// (via BlockEntityContainer) reads the "Inventory" property, which was null until Initialize
			// ran, causing a NullReferenceException that made the game discard the whole block entity
			// (losing the chest contents) on every reload. BlockEntityGenericContainer guards against
			// exactly this by lazily creating its inventory here too - mirroring that.
			if (inventory == null)
			{
				inventory = new InventoryGeneric(CollectorSlots, null, null);
			}
			base.FromTreeAttributes(tree, worldForResolving);
			storedMaterial = tree.GetItemstack("storedMaterial");
			storedMaterial?.ResolveBlockOrItem(worldForResolving);
			accumSeconds = tree.GetDouble("accumSeconds", 0);
		}

		public override void ToTreeAttributes(ITreeAttribute tree)
		{
			base.ToTreeAttributes(tree);
			tree.SetItemstack("storedMaterial", storedMaterial);
			tree.SetDouble("accumSeconds", accumSeconds);
		}

		public override void GetBlockInfo(IPlayer forPlayer, System.Text.StringBuilder dsc)
		{
			base.GetBlockInfo(forPlayer, dsc);
			if (storedMaterial != null && storedMaterial.StackSize > 0)
			{
				dsc.AppendLine(storedMaterial.StackSize + "x " + storedMaterial.GetName());
			}
			dsc.AppendLine(IsInFlowingWater() ? "Flowing water detected" : "No flowing water");
		}
	}
}
