using System;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;

namespace EnrichedPanning
{
	// The screen fitted on a sluice, kept as a whole itemstack so its wear (vanilla "durability" attribute, in panning
	// charges) travels with it when taken out.
	public class SluiceScreenHolder
	{
		public const string FiberScreenPath = "fiber-screen";
		const string MeshScreenPrefix = "mesh-screen-";
		const string FiberTexturePath = "game:block/cloth/linen/normal1";
		const string SaveKey = "screenStack";
		// A tree without it was saved before screens were swappable.
		const string VersionKey = "screenVersion";

		public ItemStack Stack { get; private set; }
		public bool Has => Stack != null;
		public bool IsFiber => IsFiberScreen(Stack);

		public static bool IsScreen(ItemStack stack)
		{
			AssetLocation code = stack?.Collectible?.Code;
			return code != null && code.Domain == "enrichedpanning" && (code.Path.StartsWith(MeshScreenPrefix) || code.Path == FiberScreenPath);
		}

		static bool IsFiberScreen(ItemStack stack) => stack?.Collectible?.Code?.Path == FiberScreenPath;

		public float DropMultiplier => IsFiber ? Math.Max(0f, EnrichedPanningOptions.Current.FiberScreenDropMultiplier) : 1f;

		public string TexturePath
		{
			get
			{
				if (Stack == null) return null;
				if (IsFiber) return FiberTexturePath;
				return "block/metal/ingot/" + Stack.Collectible.Code.Path.Substring(MeshScreenPrefix.Length);
			}
		}

		public int RemainingCharges => Stack == null ? 0 : Stack.Attributes.GetInt("durability", Stack.Collectible.GetMaxDurability(Stack));
		public int MaxCharges => Stack == null ? 0 : Stack.Collectible.GetMaxDurability(Stack);

		// Mutates only on the server; the client just reports the click as handled.
		public bool TryInstall(ICoreAPI api, ItemSlot fromSlot, bool allowFiber = true)
		{
			if (Stack != null || !IsScreen(fromSlot?.Itemstack)) return false;
			if (!allowFiber && IsFiberScreen(fromSlot.Itemstack)) return false;
			if (api.Side != EnumAppSide.Server) return true;

			Stack = fromSlot.TakeOut(1);
			fromSlot.MarkDirty();
			return true;
		}

		public void TakeOut(ICoreAPI api, IPlayer byPlayer, BlockPos pos)
		{
			if (Stack == null || api.Side != EnumAppSide.Server) return;

			ItemStack removed = Stack;
			Stack = null;
			if (byPlayer == null || !byPlayer.InventoryManager.TryGiveItemstack(removed, true))
			{
				api.World.SpawnItemEntity(removed, pos.ToVec3d().Add(0.5, 0.5, 0.5));
			}
		}

		public void DropAt(ICoreAPI api, BlockPos pos)
		{
			if (Stack == null || api.Side != EnumAppSide.Server) return;

			api.World.SpawnItemEntity(Stack, pos.ToVec3d().Add(0.5, 0.5, 0.5));
			Stack = null;
		}

		// Returns true when the screen just broke and was removed.
		public bool Wear(ICoreAPI api, BlockPos pos, int charges)
		{
			if (Stack == null || api.Side != EnumAppSide.Server) return false;

			int remaining = RemainingCharges - charges;
			if (remaining > 0)
			{
				Stack.Attributes.SetInt("durability", remaining);
				return false;
			}

			Stack = null;
			api.World.PlaySoundAt(new AssetLocation("game", "sounds/effect/toolbreak"), pos, 0, null, true, 16f, 1f);
			return true;
		}

		// Rebuilds the screen an older sluice had built in (full durability) from its metal texture path; iron if unknown.
		public void SetLegacy(IWorldAccessor world, string metalTexturePath)
		{
			const string prefix = "block/metal/ingot/";
			string metal = metalTexturePath != null && metalTexturePath.StartsWith(prefix) ? metalTexturePath.Substring(prefix.Length) : "iron";

			Item item = world.GetItem(new AssetLocation("enrichedpanning", MeshScreenPrefix + metal)) ?? world.GetItem(new AssetLocation("enrichedpanning", MeshScreenPrefix + "iron"));
			Stack = item == null ? null : new ItemStack(item);
		}

		public void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor world, string legacyMetalTexturePath, bool legacyHadScreen)
		{
			if (!tree.HasAttribute(VersionKey))
			{
				if (legacyHadScreen) SetLegacy(world, legacyMetalTexturePath);
				else Stack = null;
				return;
			}

			Stack = tree.GetItemstack(SaveKey);
			Stack?.ResolveBlockOrItem(world);
			if (Stack?.Collectible == null) Stack = null;
		}

		public void ToTreeAttributes(ITreeAttribute tree)
		{
			tree.SetInt(VersionKey, 1);
			if (Stack != null) tree.SetItemstack(SaveKey, Stack);
			else tree.RemoveAttribute(SaveKey);
		}

		public string Describe()
		{
			if (Stack == null) return "No screen fitted";

			int max = Math.Max(1, MaxCharges);
			return Stack.GetName() + " (" + (100 * RemainingCharges / max) + "% left)";
		}
	}
}
