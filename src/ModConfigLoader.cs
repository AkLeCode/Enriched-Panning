using System;
using Vintagestory.API.Common;

namespace EnrichedPanning
{
	// Falls back to a fresh default instance if JSON parsing fails, so the mod keeps running with defaults.
	static class ModConfigLoader
	{
		public static T LoadOrCreate<T>(ICoreAPI api, string filename, string fallbackDescription) where T : class, new()
		{
			T config;
			try
			{
				config = api.LoadModConfig<T>(filename);
			}
			catch (Exception e)
			{
				api.Logger.Error("EnrichedPanning: failed to parse {0}, {1} for this session: {2}", filename, fallbackDescription, e.Message);
				config = null;
			}

			config ??= new T();
			api.StoreModConfig(config, filename);
			return config;
		}
	}
}
