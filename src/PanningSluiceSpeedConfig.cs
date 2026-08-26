using Vintagestory.API.Common;

namespace EnrichedPanning
{
	// User-editable JSON (alongside PanningDropRateConfig.Current), relative to BlockEntitySluice.ManualPanningSeconds.
	public class PanningSluiceSpeedConfig
	{
		public const string Filename = "EnrichedPanningSluiceSpeeds.json";

		// Multiplier on manual panning speed (1.25 = 25% faster); applied in BlockEntitySluice.GetFlowSpeedMultiplier by current strength.
		public float ClassicWaterSpeedMultiplier = 1.25f;
		public float RapidWaterSpeedMultiplier = 1.5f;

		public static PanningSluiceSpeedConfig Current;

		public static PanningSluiceSpeedConfig LoadOrCreate(ICoreAPI api) =>
			ModConfigLoader.LoadOrCreate<PanningSluiceSpeedConfig>(api, Filename, "using default sluice speeds");
	}
}
