using Vintagestory.API.Common;

namespace EnrichedPanning
{
	// User-editable JSON (alongside PanningSluiceSpeedConfig.Current). Multiplier ramps linearly from
	// MinMultiplier at ActivationThreshold to MaxMultiplier at FullSpeedReference; null (unpowered) below ActivationThreshold.
	public class PanningMechanicalSluiceSpeedConfig
	{
		public const string Filename = "EnrichedPanningMechanicalSluiceSpeeds.json";

		// Matches vanilla BlockEntityQuern: no minimum-speed gate, GrindSpeed = TrueSpeed gated only on > 0f.
		public float ActivationThreshold = 0f;
		public float FullSpeedReference = 0.6f;
		public float MinMultiplier = 1.0f;
		public float MaxMultiplier = 1.75f;

		public static PanningMechanicalSluiceSpeedConfig Current;

		public static PanningMechanicalSluiceSpeedConfig LoadOrCreate(ICoreAPI api) =>
			ModConfigLoader.LoadOrCreate<PanningMechanicalSluiceSpeedConfig>(api, Filename, "using default mechanical sluice speeds");
	}
}
