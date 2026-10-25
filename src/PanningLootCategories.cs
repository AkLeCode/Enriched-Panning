using System.Collections.Generic;
using Vintagestory.API.Common;

namespace EnrichedPanning
{
	public enum PanningMethod
	{
		Hand,
		Sluice,
		MechanicalSluice
	}

	// Per-method odds multipliers; the table's base values are never edited.
	public static class PanningLootCategories
	{
		static readonly HashSet<string> BigJunkPaths = new HashSet<string>
		{
			"gear-rusty", "metal-scraps", "metal-parts"
		};

		static readonly HashSet<string> MineralPaths = new HashSet<string>
		{
			"nugget-nativecopper", "nugget-cassiterite", "nugget-nativegold", "nugget-nativesilver",
			"nugget-limonite", "nugget-hematite", "clay-blue", "ore-graphite"
		};

		// Matched literally: {rocktype} is only substituted later, in RollDrop.
		static readonly HashSet<string> StoneAndFlintPaths = new HashSet<string>
		{
			"stone-{rocktype}", "flint"
		};

		public static float GetMultiplier(AssetLocation code, PanningMethod method)
		{
			string path = code.Path;

			if (StoneAndFlintPaths.Contains(path))
			{
				return method == PanningMethod.MechanicalSluice ? 0.5f : 1f;
			}

			if (BigJunkPaths.Contains(path))
			{
				return method == PanningMethod.Hand ? 1.5f : 0.7f;
			}

			if (MineralPaths.Contains(path))
			{
				if (method == PanningMethod.Hand) return 0.7f;
				return method == PanningMethod.MechanicalSluice ? 2.5f : 1.5f;
			}

			return 1f;
		}
	}
}
