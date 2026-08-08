using System;
using Vintagestory.API.Common;

namespace EnrichedPanning
{
	// User-editable sluice processing speed, stored via the engine's own ModConfig folder next to
	// PanningDropRateConfig.Current. Ships pre-populated with the default multipliers (relative to
	// manual panning's BlockEntitySluice.ManualPanningSeconds cycle) so the file doubles as
	// documentation of what's tunable.
	public class PanningSluiceSpeedConfig
	{
		public const string Filename = "EnrichedPanningSluiceSpeeds.json";

		// Multiplier on top of manual panning speed - 1.25 = 25% faster than hand-panning, 1.5 = 50%
		// faster. Applied in BlockEntitySluice.GetFlowSpeedMultiplier based on the current's strength.
		public float ClassicWaterSpeedMultiplier = 1.25f;
		public float RapidWaterSpeedMultiplier = 1.5f;

		public static PanningSluiceSpeedConfig Current;

		public static PanningSluiceSpeedConfig LoadOrCreate(ICoreAPI api)
		{
			PanningSluiceSpeedConfig config;
			try
			{
				config = api.LoadModConfig<PanningSluiceSpeedConfig>(Filename);
			}
			catch (Exception e)
			{
				api.Logger.Error("EnrichedPanning: failed to parse {0}, using default sluice speeds for this session: {1}", Filename, e.Message);
				config = null;
			}

			config ??= new PanningSluiceSpeedConfig();
			api.StoreModConfig(config, Filename);
			return config;
		}
	}
}
