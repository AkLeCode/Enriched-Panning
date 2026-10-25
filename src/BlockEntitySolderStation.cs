using System.Collections.Generic;
using System.Reflection;
using System.Text;
using EnrichedPanning.Soldering;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnrichedPanning
{
	// ForgeContentsRenderer bobs meshes from its private fuelLevel field with no override hook; a renderer at RenderOrder 0.49
	// overwrites that field via reflection before it's read, freezing the bob.
	public class BlockEntitySolderStation : BlockEntityForge
	{
		public const float FrozenFuelLevel = 4.5f;
		public const float MaxSolderIronTemperature = 400f;
		public const float MinSolderTemperature = 230f;

		internal static readonly FieldInfo ForgeRendererField = typeof(BlockEntityForge).GetField("renderer", BindingFlags.NonPublic | BindingFlags.Instance);
		static readonly FieldInfo RendererFuelLevelField = typeof(ForgeContentsRenderer).GetField("fuelLevel", BindingFlags.NonPublic | BindingFlags.Instance);

		IRenderer fuelLevelPin;
		List<IRegenerableRenderer> meshRenderers;

		// Vanilla ties MeshAngleRad to player stand-angle, separate from "side"; zeroed to avoid double rotation. Not redirected to blockRotRad:
		// RegenCoalMesh's pivot is hardcoded at (0.5,0,0.5), wrong for the off-center firebox (CoalPileRenderer handles it).
		public override float MeshAngleRad
		{
			get => 0f;
			set { }
		}

		public const string DefaultMetalTexturePath = "block/metal/ingot/iron";
		public const string DefaultWoodTexturePath = "block/wood/debarked/oak";
		readonly CraftedTextureState textureState = new CraftedTextureState(DefaultMetalTexturePath, DefaultWoodTexturePath);
		public string MetalTexturePath => textureState.MetalTexturePath;
		public string WoodTexturePath => textureState.WoodTexturePath;

		public override void OnBlockPlaced(ItemStack byItemStack = null)
		{
			base.OnBlockPlaced(byItemStack);
			textureState.ReadFromCraftingStack(byItemStack);
			MarkDirty(true);
		}

		public SolderRecipe ActiveGridRecipe;
		public ItemStack[] GridSlotContents;
		public bool[] WeldedJunctions;

		public override void Initialize(ICoreAPI api)
		{
			base.Initialize(api);
			ResolveGridState(api.World);
			if (api is ICoreClientAPI capi)
			{
				fuelLevelPin = new FuelLevelPinRenderer(this);
				capi.Event.RegisterRenderer(fuelLevelPin, EnumRenderStage.Opaque, "solderstation-fuellevelpin");

				(IRegenerableRenderer renderer, string name)[] meshRendererEntries =
				{
					(new WorkItemGlowRenderer(this, capi), "solderstation-workitemglow"),
					(new SolderGridGhostRenderer(this, capi), "solderstation-gridghost"),
					(new CoalPileRenderer(this, capi), "solderstation-coalpile")
				};
				meshRenderers = new List<IRegenerableRenderer>();
				foreach (var entry in meshRendererEntries)
				{
					capi.Event.RegisterRenderer(entry.renderer, EnumRenderStage.Opaque, entry.name);
					// Mesh regen uploads a GPU mesh; doing it inside OnRenderFrame can corrupt interleaved draws, so it runs from a tick.
					RegisterGameTickListener(dt => entry.renderer.CheckRegenMesh(), 100);
					meshRenderers.Add(entry.renderer);
				}
			}
			// Temperature is server-authoritative; clamp on both sides.
			RegisterGameTickListener(CapWorkItemTemperature, 200);
		}

		// Filled slots are skipped, so appended box positions don't match slot index.
		public int[] GridSelectionBoxSlotIndices;

		public bool IsGridComplete
		{
			get
			{
				if (GridSlotContents == null || GridSlotContents.Length == 0) return false;
				for (int i = 0; i < GridSlotContents.Length; i++) if (GridSlotContents[i] == null) return false;
				return true;
			}
		}

		public bool IsFullyWelded
		{
			get
			{
				if (WeldedJunctions == null || WeldedJunctions.Length == 0) return false;
				for (int i = 0; i < WeldedJunctions.Length; i++) if (!WeldedJunctions[i]) return false;
				return true;
			}
		}

		public int[] GridSelectionBoxJunctionIndices;

		// Bigger than the visual marker for easier clicking.
		public const float JunctionClickHalfSize = 0.08f;

		// Fixed cells like BlockDisplayCase; BEBehaviorDisplay isn't used because it takes over the whole block mesh.
		public static readonly Cuboidf[] DisplayQuadrantBoxes = BuildDisplayQuadrantBoxes();

		static Cuboidf[] BuildDisplayQuadrantBoxes()
		{
			const int cols = 4;
			const int rows = 2;
			const float x1 = -0.953125f, x2 = 0.703125f;
			const float z1 = 0.046875f, z2 = 0.953125f;
			const float y1 = 0.234375f, y2 = 0.264375f;
			const float insetFrac = 0.08f;
			float colWidth = (x2 - x1) / cols;
			float rowDepth = (z2 - z1) / rows;
			float insetX = colWidth * insetFrac;
			float insetZ = rowDepth * insetFrac;
			Cuboidf[] boxes = new Cuboidf[cols * rows];
			int i = 0;
			for (int row = 0; row < rows; row++)
			{
				for (int col = 0; col < cols; col++)
				{
					float bx1 = x1 + col * colWidth + insetX, bx2 = bx1 + colWidth - 2 * insetX;
					float bz1 = z1 + row * rowDepth + insetZ, bz2 = bz1 + rowDepth - 2 * insetZ;
					boxes[i++] = new Cuboidf(bx1, y1, bz1, bx2, y2, bz2);
				}
			}
			return boxes;
		}

		public const int DisplaySlotCount = 8;
		public ItemStack[] DisplaySlotContents = new ItemStack[DisplaySlotCount];
		public float[] DisplaySlotRotations = new float[DisplaySlotCount];

		public int[] GridSelectionBoxDisplayIndices;

		Cuboidf[] rotatedDisplayQuadrantBoxes;
		int[] cachedDisplayQuadrantIndices;

		// Selection boxes don't follow shape.rotateYByType (docs/CONTEXT.md gotcha 14); rotate manually to match solder-station.json (north:0/east:270/south:180/west:90).
		static readonly System.Collections.Generic.Dictionary<string, float> SideRotationDeg = new System.Collections.Generic.Dictionary<string, float>
		{
			{ "north", 0f }, { "east", 270f }, { "south", 180f }, { "west", 90f }
		};

		public float SideRotationDegrees => SideRotationDegreesFor(Block);

		public static float SideRotationDegreesFor(Block block)
		{
			string side = null;
			block?.Variant?.TryGetValue("side", out side);
			if (string.IsNullOrEmpty(side)) side = "north";
			return SideRotationDeg.TryGetValue(side, out float deg) ? deg : 0f;
		}

		Cuboidf RotateForSide(Cuboidf box)
		{
			return RotateForSide(box, SideRotationDegrees);
		}

		static Cuboidf RotateForSide(Cuboidf box, float deg)
		{
			return deg == 0f ? box : box.RotatedCopy(0f, deg, 0f, new Vec3d(0.5, 0.0, 0.5));
		}

		public Vec3f RotatePointForSide(float x, float y, float z)
		{
			Cuboidf rotated = RotateForSide(new Cuboidf(x, y, z, x, y, z));
			return new Vec3f(rotated.X1, rotated.Y1, rotated.Z1);
		}

		// Worktop box (Y 0.6-0.9) swallows the grid slot boxes (~Y 0.80-0.83); clip it just below them.
		static Cuboidf ClipWorktopBoxAboveGrid(Cuboidf worktopBox, float minGridBoxY)
		{
			const float margin = 0.02f;
			float clippedY2 = System.Math.Min(worktopBox.Y2, minGridBoxY - margin);
			if (clippedY2 <= worktopBox.Y1) return worktopBox;
			return new Cuboidf(worktopBox.X1, worktopBox.Y1, worktopBox.Z1, worktopBox.X2, clippedY2, worktopBox.Z2);
		}

		public Cuboidf[] GetGridSelectionBoxes(Cuboidf[] baseBoxes)
		{
			GridSelectionBoxSlotIndices = null;
			GridSelectionBoxJunctionIndices = null;
			float sideDeg = SideRotationDegrees;

			Cuboidf[] gridBoxes = baseBoxes;
			if (ActiveGridRecipe?.Pattern != null)
			{
				if (!IsGridComplete)
				{
					SolderSlot[] slots = ActiveGridRecipe.Pattern.Slots;
					Cuboidf[] result = new Cuboidf[baseBoxes.Length + slots.Length];
					baseBoxes.CopyTo(result, 0);
					float minSlotY = float.MaxValue;
					for (int i = 0; i < slots.Length; i++) minSlotY = System.Math.Min(minSlotY, slots[i].Y1);
					if (result.Length > 0) result[0] = ClipWorktopBoxAboveGrid(result[0], minSlotY);
					int[] indices = new int[slots.Length];
					for (int i = 0; i < slots.Length; i++)
					{
						result[baseBoxes.Length + i] = RotateForSide(slots[i].Box, sideDeg);
						indices[i] = i;
					}
					GridSelectionBoxSlotIndices = indices;
					gridBoxes = result;
				}
				else
				{
					SolderJunction[] junctions = ActiveGridRecipe.Pattern.Junctions;
					if (junctions != null && !IsFullyWelded)
					{
						List<Cuboidf> boxes = new List<Cuboidf>(baseBoxes);
						float minJunctionY = float.MaxValue;
						for (int i = 0; i < junctions.Length; i++) minJunctionY = System.Math.Min(minJunctionY, junctions[i].Y - JunctionClickHalfSize);
						if (boxes.Count > 0) boxes[0] = ClipWorktopBoxAboveGrid(boxes[0], minJunctionY);
						List<int> jIndices = new List<int>();
						for (int i = 0; i < junctions.Length; i++)
						{
							if (WeldedJunctions != null && i < WeldedJunctions.Length && WeldedJunctions[i]) continue;
							SolderJunction j = junctions[i];
							Cuboidf jBox = new Cuboidf(j.X - JunctionClickHalfSize, j.Y - JunctionClickHalfSize, j.Z - JunctionClickHalfSize,
								j.X + JunctionClickHalfSize, j.Y + JunctionClickHalfSize, j.Z + JunctionClickHalfSize);
							boxes.Add(RotateForSide(jBox, sideDeg));
							jIndices.Add(i);
						}
						GridSelectionBoxJunctionIndices = jIndices.ToArray();
						gridBoxes = boxes.ToArray();
					}
				}
			}

			if (rotatedDisplayQuadrantBoxes == null)
			{
				rotatedDisplayQuadrantBoxes = new Cuboidf[DisplayQuadrantBoxes.Length];
				cachedDisplayQuadrantIndices = new int[DisplayQuadrantBoxes.Length];
				for (int i = 0; i < DisplayQuadrantBoxes.Length; i++)
				{
					rotatedDisplayQuadrantBoxes[i] = RotateForSide(DisplayQuadrantBoxes[i], sideDeg);
					cachedDisplayQuadrantIndices[i] = i;
				}
			}

			Cuboidf[] finalResult = new Cuboidf[gridBoxes.Length + rotatedDisplayQuadrantBoxes.Length];
			gridBoxes.CopyTo(finalResult, 0);
			rotatedDisplayQuadrantBoxes.CopyTo(finalResult, gridBoxes.Length);
			GridSelectionBoxDisplayIndices = cachedDisplayQuadrantIndices;
			return finalResult;
		}

		// Packet id 1: UTF8 bytes of the recipe's AssetLocation short string (no integer RecipeId).
		public override void OnReceivedClientPacket(IPlayer player, int packetid, byte[] data)
		{
			if (packetid == 1)
			{
				string code = Encoding.UTF8.GetString(data);
				SolderRecipe recipe = Api.ModLoader.GetModSystem<SolderRecipeModSystem>().Recipes.Find(r => r.Code?.ToShortString() == code);
				// Shift-click on a locked grid falls through to the worktop box and re-sends the same recipe; ignore it so the finished grid isn't wiped.
				if (recipe?.Pattern != null && recipe != ActiveGridRecipe)
				{
					ActiveGridRecipe = recipe;
					GridSlotContents = new ItemStack[recipe.Pattern.Slots.Length];
					WeldedJunctions = null;
					MarkDirty(true);
				}
				return;
			}
			base.OnReceivedClientPacket(player, packetid, data);
		}

		// FromTreeAttributes runs before Initialize() on chunk load while Api is null; defer recipe lookup (docs/CONTEXT.md gotcha 4).
		ITreeAttribute pendingGridTree;

		public override void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor worldForResolving)
		{
			base.FromTreeAttributes(tree, worldForResolving);

			textureState.FromTreeAttributes(tree);

			ActiveGridRecipe = null;
			GridSlotContents = null;
			WeldedJunctions = null;
			pendingGridTree = tree;
			if (Api != null) ResolveGridState(worldForResolving);

			DisplaySlotContents = new ItemStack[DisplaySlotCount];
			DisplaySlotRotations = new float[DisplaySlotCount];
			for (int i = 0; i < DisplaySlotCount; i++)
			{
				ItemStack stack = tree.GetItemstack("displayslot" + i);
				stack?.ResolveBlockOrItem(worldForResolving);
				DisplaySlotContents[i] = stack;
				DisplaySlotRotations[i] = tree.GetFloat("displayrot" + i, 0f);
			}
		}

		void ResolveGridState(IWorldAccessor worldForResolving)
		{
			if (pendingGridTree == null) return;
			string code = pendingGridTree.GetString("activeGridRecipeCode");
			if (!string.IsNullOrEmpty(code))
			{
				ActiveGridRecipe = Api.ModLoader.GetModSystem<SolderRecipeModSystem>().Recipes.Find(r => r.Code?.ToShortString() == code);
				if (ActiveGridRecipe?.Pattern != null)
				{
					GridSlotContents = new ItemStack[ActiveGridRecipe.Pattern.Slots.Length];
					for (int i = 0; i < GridSlotContents.Length; i++)
					{
						ItemStack stack = pendingGridTree.GetItemstack("gridslot" + i);
						stack?.ResolveBlockOrItem(worldForResolving);
						GridSlotContents[i] = stack;
					}

					byte[] weldedBytes = pendingGridTree.GetBytes("weldedJunctions");
					int junctionCount = ActiveGridRecipe.Pattern.Junctions?.Length ?? 0;
					if (junctionCount > 0)
					{
						WeldedJunctions = new bool[junctionCount];
						for (int i = 0; i < junctionCount && weldedBytes != null && i < weldedBytes.Length; i++) WeldedJunctions[i] = weldedBytes[i] != 0;
					}
				}
			}
			pendingGridTree = null;
		}

		public override void ToTreeAttributes(ITreeAttribute tree)
		{
			base.ToTreeAttributes(tree);

			textureState.ToTreeAttributes(tree);

			tree.SetString("activeGridRecipeCode", ActiveGridRecipe?.Code?.ToShortString() ?? "");
			if (GridSlotContents != null)
			{
				for (int i = 0; i < GridSlotContents.Length; i++) tree.SetItemstack("gridslot" + i, GridSlotContents[i]);
			}
			if (WeldedJunctions != null)
			{
				byte[] weldedBytes = new byte[WeldedJunctions.Length];
				for (int i = 0; i < WeldedJunctions.Length; i++) weldedBytes[i] = WeldedJunctions[i] ? (byte)1 : (byte)0;
				tree.SetBytes("weldedJunctions", weldedBytes);
			}
			if (DisplaySlotContents != null)
			{
				for (int i = 0; i < DisplaySlotContents.Length; i++)
				{
					tree.SetItemstack("displayslot" + i, DisplaySlotContents[i]);
					tree.SetFloat("displayrot" + i, DisplaySlotRotations[i]);
				}
			}
		}

		// Boxed once so PinFuelLevel doesn't allocate every frame.
		static readonly object FrozenFuelLevelBoxed = FrozenFuelLevel;
		ForgeContentsRenderer cachedForgeRenderer;

		public void PinFuelLevel()
		{
			if (cachedForgeRenderer == null) cachedForgeRenderer = ForgeRendererField?.GetValue(this) as ForgeContentsRenderer;
			RendererFuelLevelField?.SetValue(cachedForgeRenderer, FrozenFuelLevelBoxed);
		}

		void CapWorkItemTemperature(float dt)
		{
			ItemStack stack = WorkItemStack;
			if (stack == null) return;
			float temp = stack.Collectible.GetTemperature(Api.World, stack);
			if (temp > MaxSolderIronTemperature)
			{
				stack.Collectible.SetTemperature(Api.World, stack, MaxSolderIronTemperature, true);
			}
		}

		public override void OnBlockRemoved()
		{
			base.OnBlockRemoved();
			DisposeRenderers();
		}

		public override void OnBlockUnloaded()
		{
			base.OnBlockUnloaded();
			DisposeRenderers();
		}

		void DisposeRenderers()
		{
			ICoreClientAPI capi = Api as ICoreClientAPI;
			if (fuelLevelPin != null)
			{
				capi?.Event.UnregisterRenderer(fuelLevelPin, EnumRenderStage.Opaque);
				fuelLevelPin = null;
			}
			if (meshRenderers != null)
			{
				foreach (IRegenerableRenderer renderer in meshRenderers)
				{
					capi?.Event.UnregisterRenderer(renderer, EnumRenderStage.Opaque);
					renderer.Dispose();
				}
				meshRenderers = null;
			}
		}

		// Returning true stops the engine drawing its default mesh.
		public override bool OnTesselation(ITerrainMeshPool mesher, ITesselatorAPI tesselator)
		{
			ICoreClientAPI capi = (ICoreClientAPI)Api;
			MeshData mesh = GenSolderStationMesh(capi, tesselator, Block, MetalTexturePath, WoodTexturePath);
			if (mesh == null) return false;

			mesher.AddMeshData(mesh);
			return true;
		}

		public static MeshData GenSolderStationMesh(ICoreClientAPI capi, ITesselatorAPI tesselator, Block block, string metalTexturePath, string woodTexturePath)
		{
			return TexturedBlockMeshBuilder.GenTexturedBlockMesh(capi, tesselator, block, metalTexturePath, woodTexturePath,
				"enrichedpanning-solderstation-shape", "shapes/block/solder-station.json", "solderstation",
				new Vec3f(0.5f, 0f, 0.5f), SideRotationDegreesFor(block));
		}
	}

	class FuelLevelPinRenderer : IRenderer
	{
		readonly BlockEntitySolderStation be;

		public FuelLevelPinRenderer(BlockEntitySolderStation be)
		{
			this.be = be;
		}

		public double RenderOrder => 0.49;
		public int RenderRange => 24;

		public void OnRenderFrame(float dt, EnumRenderStage stage)
		{
			be.PinFuelLevel();
		}

		public void Dispose()
		{
		}
	}

	interface IRegenerableRenderer : IRenderer
	{
		void CheckRegenMesh();
	}

	// Copper head glows independently of the handle via the per-vertex GLOWSUB channel.
	class WorkItemGlowRenderer : IRegenerableRenderer
	{
		static readonly AssetLocation MetalTexLoc = new AssetLocation("game", "block/metal/ingot/copper");

		readonly BlockEntitySolderStation be;
		readonly ICoreClientAPI capi;
		readonly IShaderProgram shader;
		ItemStack cachedStack;
		MultiTextureMeshRef meshRef;
		Matrixf modelMat = new Matrixf();
		int cachedVisualTemp = int.MinValue;
		int cachedExtraGlow;
		Vec4f cachedGlowRgb;

		public WorkItemGlowRenderer(BlockEntitySolderStation be, ICoreClientAPI capi)
		{
			this.be = be;
			this.capi = capi;
			this.shader = capi.ModLoader.GetModSystem<SurvivalCoreSystem>().smithingWorkItemShader;
		}

		public double RenderOrder => 0.5;
		public int RenderRange => 24;

		public void CheckRegenMesh()
		{
			ItemStack stack = be.WorkItemStack;
			if (stack == null)
			{
				if (cachedStack != null || meshRef != null)
				{
					DisposeMesh();
					cachedStack = null;
				}
				return;
			}
			if (!stack.Equals(capi.World, cachedStack, GlobalConstants.IgnoredStackAttributes) || meshRef == null)
			{
				RegenMesh(stack);
				cachedStack = stack;
			}
		}

		public void OnRenderFrame(float dt, EnumRenderStage stage)
		{
			if (meshRef == null || cachedStack == null) return;
			ItemStack stack = cachedStack;

			int tempInt = (int)stack.Collectible.GetTemperature(capi.World, stack);
			// Vanilla glow never lights below 550°C but the iron caps at 400°C; scaled by 2.5 (glow calc only).
			int visualTemp = (int)(tempInt * 2.5f);
			if (visualTemp != cachedVisualTemp)
			{
				float[] incandescence = ColorUtil.GetIncandescenceColorAsColor4f(visualTemp);
				cachedExtraGlow = GameMath.Clamp((visualTemp - 550) / 2, 0, 255);
				cachedGlowRgb = new Vec4f(incandescence[0], incandescence[1], incandescence[2], (float)cachedExtraGlow / 255f);
				cachedVisualTemp = visualTemp;
			}

			BlockPos pos = be.Pos;
			Vec3d cameraPos = capi.World.Player.Entity.CameraPos;
			Vec4f lightRgbs = capi.World.BlockAccessor.GetLightRGBs(pos.X, pos.Y, pos.Z);

			IRenderAPI render = capi.Render;
			shader.Use();
			shader.Uniform("rgbaAmbientIn", render.AmbientColor);
			shader.Uniform("rgbaFogIn", render.FogColor);
			shader.Uniform("fogMinIn", render.FogMin);
			shader.Uniform("dontWarpVertices", 0);
			shader.Uniform("addRenderFlags", 0);
			shader.Uniform("fogDensityIn", render.FogDensity);
			shader.Uniform("rgbaTint", ColorUtil.WhiteArgbVec);
			shader.Uniform("rgbaLightIn", lightRgbs);
			shader.Uniform("rgbaGlowIn", cachedGlowRgb);
			shader.Uniform("extraGlow", cachedExtraGlow);
			shader.Uniform("tempGlowMode", 0);
			// +0.6875 is vanilla's hardcoded workitem offset; (FrozenFuelLevel-1)/16/4 restores vanilla's fuel-level bonus (fuelLevel is pinned).
			shader.UniformMatrix("modelMatrix", modelMat.Identity()
				.Translate(pos.X - cameraPos.X, pos.Y - cameraPos.Y + 0.6875 + (BlockEntitySolderStation.FrozenFuelLevel - 1f) / 16f / 4f, pos.Z - cameraPos.Z)
				.Values);
			shader.UniformMatrix("viewMatrix", render.CameraMatrixOriginf);
			shader.UniformMatrix("projectionMatrix", render.CurrentProjectionMatrix);
			render.RenderMultiTextureMesh(meshRef, "tex", 0);
			shader.Stop();
		}

		void RegenMesh(ItemStack stack)
		{
			DisposeMesh();

			MeshData meshData;
			capi.Tesselator.TesselateItem(stack.Item, out meshData);

			TextureAtlasPosition metalPos = capi.ItemTextureAtlas[MetalTexLoc];
			CustomMeshDataPartByte glowSub = new CustomMeshDataPartByte
			{
				Conversion = DataConversion.NormalizedFloat,
				InterleaveSizes = new int[1] { 1 },
				InterleaveOffsets = new int[1],
				InterleaveStride = 1,
				Values = new byte[meshData.VerticesCount],
				Count = meshData.VerticesCount
			};
			for (int i = 0; i < meshData.VerticesCount; i++)
			{
				float u = meshData.Uv[i * 2];
				float v = meshData.Uv[i * 2 + 1];
				// ContainsUV ignores atlas page; cross-check the face's texture id so a wood vertex on another page isn't misread as metal.
				bool sameAtlasPage = metalPos != null && GetFaceTextureId(meshData, i) == metalPos.atlasTextureId;
				bool isMetal = sameAtlasPage && metalPos.ContainsUV(u, v);
				glowSub.Values[i] = isMetal ? (byte)0 : (byte)250;
			}
			meshData.CustomBytes = glowSub;

			ModelTransform transform = stack.Collectible.Attributes?["inForgeTransform"].AsObject<ModelTransform>(null);
			if (transform != null)
			{
				transform.EnsureDefaultValues();
				meshData.ModelTransform(transform);
			}

			// Rotate by SideRotationDegrees; MeshAngleRad is neutralized on this block.
			meshData.Rotate(new Vec3f(0.5f, 0f, 0.5f), 0f, be.SideRotationDegrees * GameMath.DEG2RAD, 0f);

			meshRef = capi.Render.UploadMultiTextureMesh(meshData);
		}

		// TextureIndices is per-face and indexes TextureIds; fall back to the mesh's only texture when per-face data is missing.
		static int GetFaceTextureId(MeshData meshData, int vertexIndex)
		{
			if (meshData.TextureIndices != null && meshData.TextureIndices.Length > 0)
			{
				int faceIndex = vertexIndex / meshData.VerticesPerFace;
				if (faceIndex < meshData.TextureIndicesCount)
				{
					return meshData.TextureIds[meshData.TextureIndices[faceIndex]];
				}
			}
			return meshData.TextureIds.Length > 0 ? meshData.TextureIds[0] : -1;
		}

		void DisposeMesh()
		{
			meshRef?.Dispose();
			meshRef = null;
		}

		public void Dispose()
		{
			DisposeMesh();
		}
	}

	class SolderGridGhostRenderer : IRegenerableRenderer
	{
		readonly BlockEntitySolderStation be;
		readonly ICoreClientAPI capi;
		readonly IShaderProgram itemShader;
		MeshRef outlineMeshRef;
		// Filled slots use a standalone MultiTextureMeshRef via the item atlas; the block terrain mesh uses the BLOCK atlas and item UVs would be invisible.
		MultiTextureMeshRef filledMeshRef;
		SolderRecipe cachedRecipe;
		int cachedFilledMask;
		int cachedWeldedMask;
		Matrixf modelMat = new Matrixf();

		public SolderGridGhostRenderer(BlockEntitySolderStation be, ICoreClientAPI capi)
		{
			this.be = be;
			this.capi = capi;
			this.itemShader = capi.ModLoader.GetModSystem<SurvivalCoreSystem>().smithingWorkItemShader;
		}

		public double RenderOrder => 0.5;
		public int RenderRange => 24;

		int cachedDisplayMask;

		public void CheckRegenMesh()
		{
			SolderRecipe recipe = be.ActiveGridRecipe;
			ItemStack[] contents = recipe?.Pattern != null ? be.GridSlotContents : null;
			bool[] welded = recipe?.Pattern != null ? be.WeldedJunctions : null;

			int filledMask = 0;
			if (contents != null)
			{
				for (int i = 0; i < contents.Length && i < 32; i++) if (contents[i] != null) filledMask |= 1 << i;
			}

			int weldedMask = 0;
			if (welded != null)
			{
				for (int i = 0; i < welded.Length && i < 32; i++) if (welded[i]) weldedMask |= 1 << i;
			}

			int displayMask = 0;
			ItemStack[] displayContents = be.DisplaySlotContents;
			if (displayContents != null)
			{
				for (int i = 0; i < displayContents.Length; i++) if (displayContents[i] != null) displayMask |= 1 << i;
			}

			if (recipe != cachedRecipe || filledMask != cachedFilledMask || weldedMask != cachedWeldedMask || displayMask != cachedDisplayMask)
			{
				RegenMesh(recipe, contents, welded, displayContents);
				cachedRecipe = recipe;
				cachedFilledMask = filledMask;
				cachedWeldedMask = weldedMask;
				cachedDisplayMask = displayMask;
			}
		}

		void RegenMesh(SolderRecipe recipe, ItemStack[] contents, bool[] welded, ItemStack[] displayContents)
		{
			DisposeMesh();

			MeshData lineMesh = new MeshData(24, 36, false, false, true, false);
			lineMesh.SetMode(EnumDrawMode.Lines);
			int color = ColorUtil.ToRgba(180, 255, 200, 60);
			MeshData cube = LineMeshUtil.GetCube(color);

			MeshData filledMesh = null;

			if (recipe?.Pattern != null)
			{
			SolderSlot[] slots = recipe.Pattern.Slots;
			for (int i = 0; i < slots.Length; i++)
			{
				Cuboidf box = slots[i].Box;
				float centerX = (box.X1 + box.X2) / 2f;
				float centerY = (box.Y1 + box.Y2) / 2f;
				float centerZ = (box.Z1 + box.Z2) / 2f;
				float halfX = (box.X2 - box.X1) / 2f;
				float halfY = (box.Y2 - box.Y1) / 2f;
				float halfZ = (box.Z2 - box.Z1) / 2f;

				ItemStack stack = (contents != null && i < contents.Length) ? contents[i] : null;
				if (stack?.Item == null)
				{
					// LineMeshUtil.GetCube spans -1..1 per axis: scale by half-extent then recenter.
					MeshData cubeCopy = cube.Clone();
					for (int v = 0; v < cubeCopy.xyz.Length; v += 3)
					{
						cubeCopy.xyz[v] = centerX + cubeCopy.xyz[v] * halfX;
						cubeCopy.xyz[v + 1] = centerY + cubeCopy.xyz[v + 1] * halfY;
						cubeCopy.xyz[v + 2] = centerZ + cubeCopy.xyz[v + 2] * halfZ;
					}
					lineMesh.AddMeshData(cubeCopy);
				}
				else
				{
					capi.Tesselator.TesselateItem(stack.Item, out MeshData itemMesh);

					// bande's shape sits near Y~0.09, not 0.5; derive the pivot from the mesh's bounding box or it sinks through the tabletop.
					float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
					float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
					for (int vi = 0; vi < itemMesh.VerticesCount; vi++)
					{
						float x = itemMesh.xyz[vi * 3], y = itemMesh.xyz[vi * 3 + 1], z = itemMesh.xyz[vi * 3 + 2];
						if (x < minX) minX = x; if (x > maxX) maxX = x;
						if (y < minY) minY = y; if (y > maxY) maxY = y;
						if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
					}
					float meshCenterX = (minX + maxX) / 2f;
					float meshCenterY = (minY + maxY) / 2f;
					float meshCenterZ = (minZ + maxZ) / 2f;

					// bande's shape bakes a 4-degree rotationX; countered here so it lies flat.
					itemMesh.Rotate(new Vec3f(meshCenterX, meshCenterY, meshCenterZ), -4f * GameMath.DEG2RAD, 0f, 0f);
					itemMesh.Rotate(new Vec3f(meshCenterX, meshCenterY, meshCenterZ), 0f, slots[i].RotateYDeg * GameMath.DEG2RAD, 0f);
					itemMesh.Translate(centerX - meshCenterX, centerY - meshCenterY, centerZ - meshCenterZ);
					if (filledMesh == null) filledMesh = itemMesh; else filledMesh.AddMeshData(itemMesh);
				}
			}

			if (be.IsGridComplete && recipe.Pattern.Junctions != null)
			{
				int junctionColor = ColorUtil.ToRgba(220, 255, 140, 30);
				MeshData junctionCube = LineMeshUtil.GetCube(junctionColor);
				const float halfSize = 0.035f;
				SolderJunction[] junctions = recipe.Pattern.Junctions;
				for (int ji = 0; ji < junctions.Length; ji++)
				{
					if (welded != null && ji < welded.Length && welded[ji]) continue;
					SolderJunction j = junctions[ji];
					MeshData cubeCopy = junctionCube.Clone();
					for (int v = 0; v < cubeCopy.xyz.Length; v += 3)
					{
						cubeCopy.xyz[v] = j.X + cubeCopy.xyz[v] * halfSize;
						cubeCopy.xyz[v + 1] = j.Y + cubeCopy.xyz[v + 1] * halfSize;
						cubeCopy.xyz[v + 2] = j.Z + cubeCopy.xyz[v + 2] * halfSize;
					}
					lineMesh.AddMeshData(cubeCopy);
				}
			}
			}

			if (displayContents != null)
			{
				for (int i = 0; i < displayContents.Length; i++)
				{
					ItemStack stack = displayContents[i];
					if (stack?.Item == null) continue;

					Cuboidf box = BlockEntitySolderStation.DisplayQuadrantBoxes[i];
					float centerX = (box.X1 + box.X2) / 2f;
					float centerZ = (box.Z1 + box.Z2) / 2f;
					float centerY = box.Y1;

					capi.Tesselator.TesselateItem(stack.Item, out MeshData itemMesh);

					float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
					float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
					for (int vi = 0; vi < itemMesh.VerticesCount; vi++)
					{
						float x = itemMesh.xyz[vi * 3], y = itemMesh.xyz[vi * 3 + 1], z = itemMesh.xyz[vi * 3 + 2];
						if (x < minX) minX = x; if (x > maxX) maxX = x;
						if (y < minY) minY = y; if (y > maxY) maxY = y;
						if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
					}
					float meshCenterX = (minX + maxX) / 2f;
					float meshCenterY = minY;
					float meshCenterZ = (minZ + maxZ) / 2f;

					float rotation = be.DisplaySlotRotations != null && i < be.DisplaySlotRotations.Length ? be.DisplaySlotRotations[i] : 0f;
					itemMesh.Rotate(new Vec3f(meshCenterX, meshCenterY, meshCenterZ), 0f, rotation, 0f);
					itemMesh.Translate(centerX - meshCenterX, centerY - meshCenterY, centerZ - meshCenterZ);
					if (filledMesh == null) filledMesh = itemMesh; else filledMesh.AddMeshData(itemMesh);
				}
			}

			// Pieces are built in "north" coordinates; one rotation matching the real facing is applied at the end.
			float sideAngleRad = be.SideRotationDegrees * GameMath.DEG2RAD;
			if (sideAngleRad != 0f)
			{
				lineMesh.Rotate(new Vec3f(0.5f, 0f, 0.5f), 0f, sideAngleRad, 0f);
				filledMesh?.Rotate(new Vec3f(0.5f, 0f, 0.5f), 0f, sideAngleRad, 0f);
			}
			if (lineMesh.VerticesCount > 0) outlineMeshRef = capi.Render.UploadMesh(lineMesh);
			if (filledMesh != null) filledMeshRef = capi.Render.UploadMultiTextureMesh(filledMesh);
		}

		public void OnRenderFrame(float dt, EnumRenderStage stage)
		{
			if ((outlineMeshRef == null && filledMeshRef == null) || capi.HideGuis) return;

			BlockPos pos = be.Pos;
			Vec3d cameraPos = capi.World.Player.Entity.CameraPos;
			IRenderAPI render = capi.Render;

			if (filledMeshRef != null)
			{
				Vec4f lightRgbs = capi.World.BlockAccessor.GetLightRGBs(pos.X, pos.Y, pos.Z);
				itemShader.Use();
				itemShader.Uniform("rgbaAmbientIn", render.AmbientColor);
				itemShader.Uniform("rgbaFogIn", render.FogColor);
				itemShader.Uniform("fogMinIn", render.FogMin);
				itemShader.Uniform("dontWarpVertices", 0);
				itemShader.Uniform("addRenderFlags", 0);
				itemShader.Uniform("fogDensityIn", render.FogDensity);
				itemShader.Uniform("rgbaTint", ColorUtil.WhiteArgbVec);
				itemShader.Uniform("rgbaLightIn", lightRgbs);
				itemShader.Uniform("rgbaGlowIn", new Vec4f(0f, 0f, 0f, 0f));
				itemShader.Uniform("extraGlow", 0);
				itemShader.Uniform("tempGlowMode", 0);
				itemShader.UniformMatrix("modelMatrix", modelMat.Identity().Translate(pos.X - cameraPos.X, pos.Y - cameraPos.Y, pos.Z - cameraPos.Z).Values);
				itemShader.UniformMatrix("viewMatrix", render.CameraMatrixOriginf);
				itemShader.UniformMatrix("projectionMatrix", render.CurrentProjectionMatrix);
				render.RenderMultiTextureMesh(filledMeshRef, "tex", 0);
				itemShader.Stop();
			}

			if (outlineMeshRef != null)
			{
				modelMat.Set(render.CameraMatrixOriginf).Translate(pos.X - cameraPos.X, pos.Y - cameraPos.Y, pos.Z - cameraPos.Z);
				// LineWidth is write-only; capture the assigned value and reset to the engine's 1.6f default afterwards.
				float appliedLineWidth = (render.LineWidth = 2f * capi.Settings.Float["wireframethickness"]);
				render.GLEnableDepthTest();
				render.GlToggleBlend(true, EnumBlendMode.Standard);

				IShaderProgram lineShader = render.GetEngineShader(EnumShaderProgram.Wireframe);
				lineShader.Use();
				lineShader.Uniform("origin", new Vec3f(0f, 0f, 0f));
				lineShader.UniformMatrix("projectionMatrix", render.CurrentProjectionMatrix);
				lineShader.UniformMatrix("modelViewMatrix", modelMat.Values);
				lineShader.Uniform("colorIn", new Vec4f(1f, 1f, 1f, 1f));
				render.RenderMesh(outlineMeshRef);
				lineShader.Stop();

				if (appliedLineWidth != 1.6f) render.LineWidth = 1.6f;
			}
		}

		void DisposeMesh()
		{
			outlineMeshRef?.Dispose();
			outlineMeshRef = null;
			filledMeshRef?.Dispose();
			filledMeshRef = null;
		}

		public void Dispose()
		{
			DisposeMesh();
		}
	}

	// Vanilla pivots coal at a fixed (0.5,0,0.5), wrong for the off-center firebox; solder-station.json omits coalshapeloc so this renderer replaces it.
	class CoalPileRenderer : IRegenerableRenderer
	{
		static readonly AssetLocation CoalShapeLoc = new AssetLocation("enrichedpanning", "shapes/block/solder-station-coal.json");

		readonly BlockEntitySolderStation be;
		readonly ICoreClientAPI capi;
		MultiTextureMeshRef meshRef;
		bool cachedBurning;
		bool hadMesh;
		Matrixf modelMat = new Matrixf();

		public CoalPileRenderer(BlockEntitySolderStation be, ICoreClientAPI capi)
		{
			this.be = be;
			this.capi = capi;
		}

		public double RenderOrder => 0.5;
		public int RenderRange => 24;

		public void CheckRegenMesh()
		{
			float fuelLevel = be.FuelLevel;
			bool burning = be.IsBurning;
			if (fuelLevel <= 0f)
			{
				DisposeMesh();
				hadMesh = false;
				return;
			}
			if (!hadMesh || burning != cachedBurning)
			{
				RegenMesh(burning);
				cachedBurning = burning;
				hadMesh = true;
			}
		}

		void RegenMesh(bool burning)
		{
			DisposeMesh();

			Shape shape = Shape.TryGet(capi, CoalShapeLoc);
			if (shape == null) return;

			shape.Textures["coal"] = be.Block.Textures[burning ? "fuel-ember" : "fuel-coal"].Base;

			capi.Tesselator.TesselateShape("solderstation coalpile", shape, out MeshData meshData,
				new ShapeTextureSource(capi, shape, CoalShapeLoc.ToString()));

			meshData.Rotate(new Vec3f(0.5f, 0f, 0.5f), 0f, be.SideRotationDegrees * GameMath.DEG2RAD, 0f);

			meshRef = capi.Render.UploadMultiTextureMesh(meshData);
		}

		public void OnRenderFrame(float dt, EnumRenderStage stage)
		{
			if (meshRef == null || capi.HideGuis) return;

			BlockPos pos = be.Pos;
			Vec3d cameraPos = capi.World.Player.Entity.CameraPos;
			IRenderAPI render = capi.Render;

			// Glow follows burning state, not GetTemperature (coal has no itemstack).
			IStandardShaderProgram shader = render.StandardShader;
			shader.Use();
			shader.RgbaAmbientIn = render.AmbientColor;
			shader.RgbaFogIn = render.FogColor;
			shader.FogMinIn = render.FogMin;
			shader.FogDensityIn = render.FogDensity;
			shader.RgbaTint = ColorUtil.WhiteArgbVec;
			shader.DontWarpVertices = 0;
			shader.AddRenderFlags = 0;
			shader.ExtraGodray = 0f;
			shader.OverlayOpacity = 0f;
			shader.NormalShaded = 0;
			shader.RgbaLightIn = new Vec4f(1f, 1f, 1f, 1f);
			shader.TempGlowMode = 1;
			if (be.IsBurning)
			{
				float[] incandescence = ColorUtil.GetIncandescenceColorAsColor4f(1100);
				shader.RgbaGlowIn = new Vec4f(incandescence[0], incandescence[1], incandescence[2], 1f);
				shader.ExtraGlow = 128;
			}
			else
			{
				shader.RgbaGlowIn = new Vec4f(0f, 0f, 0f, 0f);
				shader.ExtraGlow = 0;
			}
			shader.ModelMatrix = modelMat.Identity()
				.Translate(pos.X - cameraPos.X, pos.Y - cameraPos.Y + (BlockEntitySolderStation.FrozenFuelLevel - 1f) / 16f / 4f, pos.Z - cameraPos.Z)
				.Values;
			shader.ViewMatrix = render.CameraMatrixOriginf;
			shader.ProjectionMatrix = render.CurrentProjectionMatrix;
			render.RenderMultiTextureMesh(meshRef, "tex", 0);
			shader.Stop();
		}

		void DisposeMesh()
		{
			meshRef?.Dispose();
			meshRef = null;
		}

		public void Dispose()
		{
			DisposeMesh();
		}
	}
}
