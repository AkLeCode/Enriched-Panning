using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;

namespace EnrichedPanning
{
	// Can only adjust drops already in a profile (config/pan-profiles.json), not add new ones.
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
				["nugget-nativegold"] = 0.003f,
				["nugget-nativesilver"] = 0.003f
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
			},
			["muddygravel"] = new Dictionary<string, float>
			{
				["flint"] = 0.10f,
				["nugget-nativecopper"] = 0.02f,
				["nugget-nativegold"] = 0.0015f,
				["nugget-nativesilver"] = 0.0015f,
				["clay-blue"] = 0.03f
			}
		};

		public static PanningDropRateConfig Current;

		public static PanningDropRateConfig LoadOrCreate(ICoreAPI api) =>
			ModConfigLoader.LoadOrCreate<PanningDropRateConfig>(api, Filename, "ignoring drop rate overrides");

		public void ApplyToEntries(string profileName, List<JObject> entries, ILogger logger)
		{
			if (!ChanceOverridesByProfile.TryGetValue(profileName, out Dictionary<string, float> overrides) || overrides.Count == 0) return;

			foreach (KeyValuePair<string, float> itemOverride in overrides)
			{
				AssetLocation code = AssetLocation.Create(itemOverride.Key, "game");
				bool found = false;
				foreach (JObject entry in entries)
				{
					string entryCode = (string)entry["code"];
					if (entryCode == null || !AssetLocation.Create(entryCode, "game").Equals(code)) continue;

					entry["chance"] = new JObject { ["avg"] = itemOverride.Value, ["var"] = 0f };
					found = true;
				}

				if (!found)
				{
					logger.Warning("EnrichedPanning: {0} override for '{1}' in {2} doesn't match any drop in that profile's table, ignoring.", profileName, itemOverride.Key, Filename);
				}
			}
		}
	}
}
