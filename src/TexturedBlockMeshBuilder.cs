using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;

namespace EnrichedPanning
{
	// Shared shape/texture/tesselate/rotate skeleton for sluice & solder-station mesh gen.
	// Callers supply what differs per block: shape path, cache key, rotation angle, pivot.
	static class TexturedBlockMeshBuilder
	{
		public static MeshData GenTexturedBlockMesh(ICoreClientAPI capi, ITesselatorAPI tesselator, Block block,
			string metalTexturePath, string woodTexturePath, string shapeCacheKey, string shapePath, string typeForLogging,
			Vec3f rotationPivot, float angleDeg)
		{
			AssetLocation shapeLoc = new AssetLocation(block.Code.Domain, shapePath);
			Shape shape = ObjectCacheUtil.GetOrCreate(capi, shapeCacheKey, () => Shape.TryGet(capi, shapeLoc));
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
