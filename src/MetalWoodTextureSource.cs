using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace EnrichedPanning
{
	// Resolves "metal"/"wood" codes to the crafted instance's actual texture paths (from
	// BlockEntitySluice/BlockEntitySolderStation's textureState or baked craft attributes); everything else falls back to the default source.
	class MetalWoodTextureSource : ITexPositionSource
	{
		readonly ITexPositionSource defaultSource;
		readonly ITextureAtlasAPI atlas;
		readonly AssetLocation metalTextureLoc;
		readonly AssetLocation woodTextureLoc;

		public MetalWoodTextureSource(ITexPositionSource defaultSource, ITextureAtlasAPI atlas, string metalTexturePath, string woodTexturePath, string domain)
		{
			this.defaultSource = defaultSource;
			this.atlas = atlas;
			metalTextureLoc = AssetLocation.Create(metalTexturePath, domain);
			woodTextureLoc = AssetLocation.Create(woodTexturePath, domain);
		}

		public TextureAtlasPosition this[string textureCode]
		{
			get
			{
				AssetLocation loc = textureCode switch
				{
					"metal" => metalTextureLoc,
					"wood" => woodTextureLoc,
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
