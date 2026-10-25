using System;
using System.Collections.Generic;
using Vintagestory.API.Client;

namespace EnrichedPanning
{
	// Unbounded on purpose: craftable metal/wood combos number in the hundreds at most.
	class TexturedMeshGuiCache
	{
		Dictionary<string, MultiTextureMeshRef> meshRefsByTextures;

		public MultiTextureMeshRef GetOrCreate(ICoreClientAPI capi, string metalTexturePath, string woodTexturePath, Func<MeshData> genMesh)
		{
			meshRefsByTextures ??= new Dictionary<string, MultiTextureMeshRef>();
			string cacheKey = metalTexturePath + "|" + woodTexturePath;
			if (!meshRefsByTextures.TryGetValue(cacheKey, out MultiTextureMeshRef meshRef))
			{
				MeshData mesh = genMesh();
				if (mesh == null) return null;
				meshRef = capi.Render.UploadMultiTextureMesh(mesh);
				meshRefsByTextures[cacheKey] = meshRef;
			}
			return meshRef;
		}

		// Each reconnect recreates the owning Block and this cache; the GPU meshes leak unless disposed.
		public void Dispose()
		{
			if (meshRefsByTextures == null) return;
			foreach (MultiTextureMeshRef meshRef in meshRefsByTextures.Values) meshRef?.Dispose();
			meshRefsByTextures.Clear();
		}
	}
}
