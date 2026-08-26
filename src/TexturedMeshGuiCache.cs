using System;
using System.Collections.Generic;
using Vintagestory.API.Client;

namespace EnrichedPanning
{
	// GUI/hotbar/held/dropped icon mesh cache, keyed by metal/wood texture combo; shared by BlockSluice and BlockSolderStation.
	// Unbounded by design - real craftable combos number in the hundreds at most, so eviction isn't worth the complexity.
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

		// Holds live GPU mesh refs - each reconnect recreates the owning Block instance and this dictionary,
		// leaking the old meshes unless disposed here since nothing else references them.
		public void Dispose()
		{
			if (meshRefsByTextures == null) return;
			foreach (MultiTextureMeshRef meshRef in meshRefsByTextures.Values) meshRef?.Dispose();
			meshRefsByTextures.Clear();
		}
	}
}
