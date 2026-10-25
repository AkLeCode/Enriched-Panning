using Vintagestory.API.Common;

namespace EnrichedPanning
{
	// Placement is checked on client and server: on a dedicated server, set the same values in both config files.
	public class EnrichedPanningOptions
	{
		public const string Filename = "EnrichedPanningOptions.json";

		// For modded water (e.g. Realistic Water): any water block touching the sluice is enough, at classic-water speed.
		public bool SluiceAcceptAnyAdjacentWater = false;

		// Hoppers/chutes feed the river sluice one block at a time, only while the ledge is free and a screen is fitted.
		public bool SluiceAcceptHopperFeeding = false;

		// Share of the drop chance a fiber screen keeps (metal screens keep all of it).
		public float FiberScreenDropMultiplier = 0.6f;

		public static EnrichedPanningOptions Current = new EnrichedPanningOptions();

		public static EnrichedPanningOptions LoadOrCreate(ICoreAPI api) =>
			ModConfigLoader.LoadOrCreate<EnrichedPanningOptions>(api, Filename, "using default options");
	}
}
