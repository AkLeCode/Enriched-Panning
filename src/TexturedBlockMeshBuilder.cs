using System.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;

namespace EnrichedPanning
{
	static class TexturedBlockMeshBuilder
	{
		// The hidden-element copy gets its own cache key so it never replaces the full shape.
		public static Shape LoadShape(ICoreClientAPI capi, string shapeCacheKey, AssetLocation shapeLoc, string hiddenElementPrefix)
		{
			string cacheKey = hiddenElementPrefix == null ? shapeCacheKey : shapeCacheKey + "-without-" + hiddenElementPrefix;
			return ObjectCacheUtil.GetOrCreate(capi, cacheKey, () =>
			{
				Shape loaded = Shape.TryGet(capi, shapeLoc);
				if (loaded == null || hiddenElementPrefix == null) return loaded;

				Shape filtered = loaded.Clone();
				filtered.Elements = WithoutElements(filtered.Elements, hiddenElementPrefix);
				return filtered;
			});
		}

		static ShapeElement[] WithoutElements(ShapeElement[] elements, string prefix)
		{
			if (elements == null) return null;

			ShapeElement[] kept = elements.Where(e => e.Name == null || !e.Name.StartsWith(prefix)).ToArray();
			foreach (ShapeElement element in kept)
			{
				element.Children = WithoutElements(element.Children, prefix);
			}
			return kept;
		}

		public static MeshData GenTexturedBlockMesh(ICoreClientAPI capi, ITesselatorAPI tesselator, Block block,
			string metalTexturePath, string woodTexturePath, string shapeCacheKey, string shapePath, string typeForLogging,
			Vec3f rotationPivot, float angleDeg, string hiddenElementPrefix = null)
		{
			AssetLocation shapeLoc = new AssetLocation(block.Code.Domain, shapePath);
			Shape shape = LoadShape(capi, shapeCacheKey, shapeLoc, hiddenElementPrefix);
			if (shape == null) return null;

			ITexPositionSource defaultSource = tesselator.GetTextureSource(block, 0, false);
			MetalWoodTextureSource texSource = new MetalWoodTextureSource(
				defaultSource, capi.BlockTextureAtlas, metalTexturePath, woodTexturePath, block.Code.Domain);

			TesselationMetaData meta = new TesselationMetaData
			{
				TexSource = texSource,
				TypeForLogging = typeForLogging
			};
			tesselator.TesselateShape(meta, shape, out MeshData mesh);

			if (angleDeg != 0f) mesh.Rotate(rotationPivot, 0f, angleDeg * GameMath.DEG2RAD, 0f);
			return mesh;
		}
	}
}
