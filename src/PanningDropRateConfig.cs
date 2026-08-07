using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnrichedPanning
{
	// User-editable drop-chance overrides for the panning loot table (assets/enrichedpanning/patches/
	// pan-loot-by-rockgroup.json), stored via the engine's own ModConfig folder. Ships pre-populated
	// with today's actual values so the file doubles as documentation of what's tunable - editing a
	// number and restarting is all a user needs to do; nothing here changes default behavior on its own.
	//
	// Only adjusts the CHANCE of drops that already exist in the table - it can't add a brand new item
	// to a profile's drop list (that still requires a proper JSON patch), only dial existing ones up/down
	// or to 0. `stone-{rocktype}` and the rare "manMade" ruins-debris items (gear-temporal, tuning
	// cylinders, jewelry) are intentionally left out of the shipped defaults - they're either templated
	// (needs the literal "{rocktype}" placeholder as the key, not a resolved rock name) or vanilla-rate
	// flavor items unrelated to this mod's own geological/category design, not worth cluttering the file.
	// A user can still add ANY drop code as a key (including those) if they know it - unmatched keys are
	// just logged and ignored, never a hard error.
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

		// Mirrors the exact wildcard keys used by pan-loot-by-rockgroup.json - hardcoded here rather
		// than derived, same tradeoff as BlockSluice.KnownMetalPlateTypes/KnownPlankWoodTypes: if that
		// patch file's rock groupings ever change, this must be updated too.
		static readonly Dictionary<string, string> ProfileToTableKey = new Dictionary<string, string>
		{
			["igneous"] = "@(sand|gravel|sandwavy)-(andesite|basalt|granite|peridotite)(-.*)?",
			["sedimentary"] = "@(sand|gravel|sandwavy)-(bauxite|chalk|chert|claystone|conglomerate|limestone|sandstone|shale)(-.*)?",
			["metamorphic"] = "@(sand|gravel|sandwavy)-(phyllite|slate)(-.*)?"
		};

		public static PanningDropRateConfig Current;

		public static PanningDropRateConfig LoadOrCreate(ICoreAPI api)
		{
			PanningDropRateConfig config;
			try
			{
				config = api.LoadModConfig<PanningDropRateConfig>(Filename);
			}
			catch (Exception e)
			{
				api.Logger.Error("EnrichedPanning: failed to parse {0}, ignoring drop rate overrides for this session: {1}", Filename, e.Message);
				config = null;
			}

			config ??= new PanningDropRateConfig();
			api.StoreModConfig(config, Filename);
			return config;
		}

		// Applies overrides onto an already-loaded panningDrops table. BlockEntitySluice and BlockHandPan
		// each load and cache their own independent table instance (see CONTEXT.md Brique 1 for why -
		// separate Resolve() domains), so this must be called once per instance, not shared.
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
