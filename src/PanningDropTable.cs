using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace EnrichedPanning
{
	// Shared drop-table pipeline for BlockHandPan and BlockEntitySluice; caller-specific bits (source attribute, log tag, multipliers, win handling) are passed in as params/callbacks.
	static class PanningDropTable
	{
		public static Dictionary<string, PanningDrop[]> LoadAndResolve(JsonObject attr, IWorldAccessor world, string resolveTag)
		{
			if (attr == null || !attr.Exists) return null;

			Dictionary<string, PanningDrop[]> table = attr.AsObject<Dictionary<string, PanningDrop[]>>();
			if (table == null) return null;

			PanningDropRateConfig.Current?.ApplyTo(table, world.Logger);

			if (!world.Config.GetAsBool("loreContent", true))
			{
				foreach (string key in new List<string>(table.Keys))
				{
					table[key] = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Where(table[key], d => !d.ManMade));
				}
			}

			foreach (PanningDrop[] drops in table.Values)
			{
				foreach (PanningDrop drop in drops)
				{
					if (!drop.Code.Path.Contains("{rocktype}"))
					{
						drop.Resolve(world, resolveTag);
					}
				}
			}

			return table;
		}

		// Last wildcard match wins if multiple keys match (patterns are expected not to overlap).
		public static PanningDrop[] FindCandidates(Dictionary<string, PanningDrop[]> table, string blockCode)
		{
			PanningDrop[] candidates = null;
			foreach (string key in table.Keys)
			{
				if (WildcardUtil.Match(key, blockCode)) candidates = table[key];
			}
			return candidates;
		}

		// Shuffles candidates, rolls each in turn, returns the first winning stack (cloned) or null; extraMultiplierFn applies an optional per-drop bonus on top of the category multiplier.
		public static ItemStack RollDrop(PanningDrop[] candidates, IWorldAccessor world, PanningMethod method, string rockVariant, ILogger errorLogger, System.Func<PanningDrop, float> extraMultiplierFn = null)
		{
			candidates.Shuffle(world.Rand);
			foreach (PanningDrop drop in candidates)
			{
				double roll = world.Rand.NextDouble();
				float categoryMultiplier = PanningLootCategories.GetMultiplier(drop.Code, method);
				float extraMultiplier = extraMultiplierFn?.Invoke(drop) ?? 1f;
				float chance = drop.Chance.nextFloat() * categoryMultiplier * extraMultiplier;

				ItemStack resultStack = drop.ResolvedItemstack;
				if (drop.Code.Path.Contains("{rocktype}") && rockVariant != null)
				{
					resultStack = ResolveItemOrBlock(world, drop.Type, drop.Code.Path.Replace("{rocktype}", rockVariant), errorLogger);
				}

				if (roll < chance && resultStack != null)
				{
					return resultStack.Clone();
				}
			}
			return null;
		}

		public static ItemStack ResolveItemOrBlock(IWorldAccessor world, EnumItemClass type, string code, ILogger errorLogger)
		{
			if (type == EnumItemClass.Block)
			{
				Block block = world.GetBlock(new AssetLocation(code));
				if (block == null) errorLogger?.Error("EnrichedPanning: failed resolving panning block drop with code {0}. Will skip.", code);
				return block == null ? null : new ItemStack(block, 1);
			}
			Item item = world.GetItem(new AssetLocation(code));
			if (item == null) errorLogger?.Error("EnrichedPanning: failed resolving panning item drop with code {0}. Will skip.", code);
			return item == null ? null : new ItemStack(item, 1);
		}
	}
}
