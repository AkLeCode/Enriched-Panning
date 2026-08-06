using System.Collections.Generic;
using Vintagestory.API.Common;

namespace EnrichedPanning
{
	public enum PanningMethod
	{
		Hand,
		Sluice
	}

	// Categorizes the shared panningDrops table (assets/enrichedpanning/patches/pan-loot-by-rockgroup.json)
	// by how the panning method should modulate its odds. The table itself keeps its "base" values
	// unchanged - hand panning and the sluice each apply their own multiplier at roll time, never by
	// editing the table. See loot-tables-complete.md "Logique de lecture" for the source classification.
	public static class PanningLootCategories
	{
		static readonly HashSet<string> BigJunkPaths = new HashSet<string>
		{
			"gear-rusty", "metal-scraps", "metal-parts"
		};

		static readonly HashSet<string> MineralPaths = new HashSet<string>
		{
			"nugget-nativecopper", "nugget-cassiterite", "nugget-nativegold",
			"nugget-limonite", "nugget-hematite", "clay-blue", "ore-graphite"
		};

		public static float GetMultiplier(AssetLocation code, PanningMethod method)
		{
			string path = code.Path;
			if (BigJunkPaths.Contains(path)) return method == PanningMethod.Hand ? 1.5f : 0.7f;
			if (MineralPaths.Contains(path)) return method == PanningMethod.Hand ? 0.7f : 1.5f;
			return 1f;
		}
	}
}
