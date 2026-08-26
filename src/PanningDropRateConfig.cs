using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnrichedPanning
{
	// User-editable drop-chance overrides for the panning loot table, via ModConfig. Can only adjust
	// chances of drops already in the table, not add new ones (needs a JSON patch for that).
	public class PanningDropRateConfig
	{
		public const string Filename = "EnrichedPanningDropRates.json";

		public Dictionary<string, Dictionary<string, float>> ChanceOverridesByProfile = new Dictionary<string, Dictionary<string, float>>
		{
			["igneous"] = new Dictionary<string, float>
			{
				["gear-rusty"] = 0.005f,
				["metal-scraps"] = 0.003f,
				["metal-parts"] = 0.002f,
				["flint"] = 0.06f,
				["nugget-nativecopper"] = 0.04f,
				["nugget-cassiterite"] = 0.03f,
				["nugget-nativegold"] = 0.003f
			},
			["sedimentary"] = new Dictionary<string, float>
			{
				["gear-rusty"] = 0.005f,
				["metal-scraps"] = 0.003f,
				["metal-parts"] = 0.002f,
				["flint"] = 0.18f,
				["nugget-nativecopper"] = 0.08f,
				["nugget-limonite"] = 0.025f,
				["nugget-hematite"] = 0.025f,
				["clay-blue"] = 0.04f
			},
			["metamorphic"] = new Dictionary<string, float>
			{
				["gear-rusty"] = 0.005f,
				["metal-scraps"] = 0.003f,
				["metal-parts"] = 0.002f,
				["flint"] = 0.06f,
				["nugget-nativecopper"] = 0.06f,
				["ore-graphite"] = 0.04f,
				["nugget-nativegold"] = 0.006f
			}
		};

		// Mirrors the wildcard keys in pan-loot-by-rockgroup.json - hardcoded, so must be updated if that patch file's rock groupings change.
		static readonly Dictionary<string, string> ProfileToTableKey = new Dictionary<string, string>
		{
			["igneous"] = "@(sand|gravel|sandwavy)-(andesite|basalt|granite|peridotite)(-.*)?",
			["sedimentary"] = "@(sand|gravel|sandwavy)-(bauxite|chalk|chert|claystone|conglomerate|limestone|sandstone|shale)(-.*)?",
			["metamorphic"] = "@(sand|gravel|sandwavy)-(phyllite|slate)(-.*)?"
		};

		public static PanningDropRateConfig Current;

		public static PanningDropRateConfig LoadOrCreate(ICoreAPI api) =>
			ModConfigLoader.LoadOrCreate<PanningDropRateConfig>(api, Filename, "ignoring drop rate overrides");

		// Applies overrides onto an already-loaded panningDrops table. BlockEntitySluice and BlockHandPan
		// each cache their own independent table instance, so this must be called once per instance, not shared.
		public void ApplyTo(Dictionary<string, PanningDrop[]> dropsBySourceMat, ILogger logger)
		{
			foreach (KeyValuePair<string, Dictionary<string, float>> profileOverrides in ChanceOverridesByProfile)
			{
				if (profileOverrides.Value.Count == 0) continue;

				if (!ProfileToTableKey.TryGetValue(profileOverrides.Key, out string tableKey))
				{
					logger.Warning("EnrichedPanning: unknown geological profile '{0}' in {1}, ignoring - valid values are igneous/sedimentary/metamorphic.", profileOverrides.Key, Filename);
					continue;
				}

				if (!dropsBySourceMat.TryGetValue(tableKey, out PanningDrop[] drops)) continue;

				foreach (KeyValuePair<string, float> itemOverride in profileOverrides.Value)
				{
					AssetLocation code = AssetLocation.Create(itemOverride.Key, "game");
					bool found = false;
					foreach (PanningDrop drop in drops)
					{
						if (drop.Code.Equals(code))
						{
							drop.Chance = NatFloat.createUniform(itemOverride.Value, 0f);
							found = true;
						}
					}

					if (!found)
					{
						logger.Warning("EnrichedPanning: {0} override for '{1}' in {2} doesn't match any drop in that profile's table, ignoring.", profileOverrides.Key, itemOverride.Key, Filename);
					}
				}
			}
		}
	}
}
