using Vintagestory.API.Common;

namespace EnrichedPanning
{
	public class PanningSluiceSpeedConfig
	{
		public const string Filename = "EnrichedPanningSluiceSpeeds.json";

		// Multipliers on manual panning speed (1.25 = 25% faster), by current strength.
		public float ClassicWaterSpeedMultiplier = 1.25f;
		public float RapidWaterSpeedMultiplier = 1.5f;

		public static PanningSluiceSpeedConfig Current;

		public static PanningSluiceSpeedConfig LoadOrCreate(ICoreAPI api) =>
			ModConfigLoader.LoadOrCreate<PanningSluiceSpeedConfig>(api, Filename, "using default sluice speeds");
	}
}
