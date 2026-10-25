using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace EnrichedPanning
{
	class MetalWoodTextureSource : ITexPositionSource
	{
		readonly ITexPositionSource defaultSource;
		readonly ITextureAtlasAPI atlas;
		readonly AssetLocation metalTextureLoc;
		readonly AssetLocation woodTextureLoc;
		readonly AssetLocation screenTextureLoc;

		// screenTexturePath feeds the separate "screen" texture code (mechanical sluice top bars); null reuses metal.
		public MetalWoodTextureSource(ITexPositionSource defaultSource, ITextureAtlasAPI atlas, string metalTexturePath, string woodTexturePath, string domain, string screenTexturePath = null)
		{
			this.defaultSource = defaultSource;
			this.atlas = atlas;
			metalTextureLoc = AssetLocation.Create(metalTexturePath, domain);
			woodTextureLoc = AssetLocation.Create(woodTexturePath, domain);
			screenTextureLoc = AssetLocation.Create(screenTexturePath ?? metalTexturePath, domain);
		}

		public TextureAtlasPosition this[string textureCode]
		{
			get
			{
				AssetLocation loc = textureCode switch
				{
					"metal" => metalTextureLoc,
					"wood" => woodTextureLoc,
					"screen" => screenTextureLoc,
					_ => null
				};
				if (loc != null)
				{
					atlas.GetOrInsertTexture(loc, out _, out TextureAtlasPosition texPos, null, 0f);
					return texPos;
				}
				return defaultSource[textureCode];
			}
		}

		public Size2i AtlasSize => atlas.Size;
	}
}
