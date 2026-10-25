using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace EnrichedPanning
{
	static class PanningDropTable
	{
		// Chances stay unmultiplied: RollDrop applies the per-method multiplier.
		public static Dictionary<string, PanningDrop[]> BuildResolvedTable(IWorldAccessor world, string resolveTag)
		{
			Newtonsoft.Json.Linq.JObject json = PanningTableComposer.BuildTable(world, null);
			if (json == null) return null;

			Dictionary<string, PanningDrop[]> table = json.ToObject<Dictionary<string, PanningDrop[]>>();
			if (table == null) return null;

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

		// Last wildcard match wins, like vanilla.
		public static PanningDrop[] FindCandidates(Dictionary<string, PanningDrop[]> table, string blockCode)
		{
			PanningDrop[] candidates = null;
			foreach (string key in table.Keys)
			{
				if (WildcardUtil.Match(key, blockCode)) candidates = table[key];
			}
			return candidates;
		}

		// Returns the first winning drop (cloned) or null; extraMultiplierFn scales chances on top of the method multiplier.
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
