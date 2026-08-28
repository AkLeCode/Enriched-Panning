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
	// ForgeContentsRenderer bobs the coal/work-item mesh each frame from its own private fuelLevel
	// field, with no hook to override it. A renderer at RenderOrder 0.49 (just under its 0.5)
	// overwrites that field via reflection before it's read, freezing the bob for both meshes.
	public class BlockEntitySolderStation : BlockEntityForge
	{
		public const float FrozenFuelLevel = 4.5f;
		public const float MaxSolderIronTemperature = 400f;
		public const float MinSolderTemperature = 230f;

		// Internal so BlockSolderStation.RegenForgeRenderer can reuse this FieldInfo instead of re-resolving it.
		internal static readonly FieldInfo ForgeRendererField = typeof(BlockEntityForge).GetField("renderer", BindingFlags.NonPublic | BindingFlags.Instance);
		static readonly FieldInfo RendererFuelLevelField = typeof(ForgeContentsRenderer).GetField("fuelLevel", BindingFlags.NonPublic | BindingFlags.Instance);

		IRenderer fuelLevelPin;
		// WorkItemGlowRenderer/SolderGridGhostRenderer/CoalPileRenderer share this register/tick-regen/
		// dispose lifecycle (fuelLevelPin doesn't need it - no mesh to regen).
		List<IRegenerableRenderer> meshRenderers;

		// Vanilla ties MeshAngleRad to player stand-angle, separate from this block's "side" - zeroed to
		// avoid double-rotation. Not redirected to blockRotRad either: RegenCoalMesh's pivot is hardcoded
		// at (0.5,0,0.5), wrong for this station's off-center firebox - CoalPileRenderer (below) handles it instead.
		public override float MeshAngleRad
		{
			get => 0f;
			set { }
		}

		// Per-instance wood/metal textures, set from the crafting recipe's ingredients and reused for
		// the preview mesh - same pattern as BlockEntitySluice. Defaults match the old fixed oak/iron
		// look, so a creative-placed station (no "textures" attribute) looks unchanged.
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

		// Which recipe's grid is active, and what's been placed in each SolderPattern.Slots so far
		// (index-aligned, null = empty). Persisted via ToTreeAttributes/FromTreeAttributes.
		public SolderRecipe ActiveGridRecipe;
		public ItemStack[] GridSlotContents;
		// Per-junction welded state (index-aligned with ActiveGridRecipe.Pattern.Junctions). Null until the
		// grid is complete; sized then in ResolveGridState/OnBlockInteractStart's weld branch.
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
					// Mesh regen uploads a new GPU mesh - doing that inside OnRenderFrame risks driver-level
					// corruption by interleaving the allocation with the same frame's draw calls. Driven from
					// a tick instead.
					RegisterGameTickListener(dt => entry.renderer.CheckRegenMesh(), 100);
					meshRenderers.Add(entry.renderer);
				}
			}
			// Unconditional (unlike the renderers above) - temperature is server-authoritative, so this
			// must run on both sides to clamp the stored value, not just what the client renders.
			RegisterGameTickListener(CapWorkItemTemperature, 200);
		}

		// Slot index for each box GetGridSelectionBoxes appends after baseBoxes - parallel array, refreshed
		// each call. Needed because filled slots are skipped, so appended positions no longer match slot index.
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

		// True once every junction is welded. BlockSolderStation.OnBlockInteractStart's weld branch checks
		// this right after the last weld to detect completion, then clears all grid state back to idle.
		public bool IsFullyWelded
		{
			get
			{
				if (WeldedJunctions == null || WeldedJunctions.Length == 0) return false;
				for (int i = 0; i < WeldedJunctions.Length; i++) if (!WeldedJunctions[i]) return false;
				return true;
			}
		}

		// Same index-mapping idea as GridSelectionBoxSlotIndices, but for junctions once the grid is
		// complete - mutually exclusive with it (a station offers slot boxes while filling, junction boxes
		// once complete).
		public int[] GridSelectionBoxJunctionIndices;

		// Bigger than the visual marker (SolderGridGhostRenderer's 0.035 half-size) for easier clicking.
		public const float JunctionClickHalfSize = 0.08f;

		// 8 fixed display cells on metal_base, same fixed-slot approach as vanilla BlockDisplayCase (not
		// free placement). BEBehaviorDisplay isn't used since it takes over the whole block mesh,
		// conflicting with this station's custom rendering. Always present, independent of grid state.
		public static readonly Cuboidf[] DisplayQuadrantBoxes = BuildDisplayQuadrantBoxes();

		static Cuboidf[] BuildDisplayQuadrantBoxes()
		{
			const int cols = 4;
			const int rows = 2;
			const float x1 = -0.953125f, x2 = 0.703125f;
			const float z1 = 0.046875f, z2 = 0.953125f;
			const float y1 = 0.234375f, y2 = 0.264375f;
			// Cells shrink toward their own center, leaving a gap between neighbours instead of tiling edge-to-edge.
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

		// Same idea as GridSelectionBoxSlotIndices/GridSelectionBoxJunctionIndices, but always fully
		// populated (0..DisplaySlotCount-1) - filled display cells stay clickable forever, unlike grid
		// slots/junctions.
		public int[] GridSelectionBoxDisplayIndices;

		// DisplayQuadrantBoxes rotated for this block's fixed "side" - unlike the grid's slot/junction
		// boxes, facing never changes after placement, so GetGridSelectionBoxes computes these once
		// instead of on every call.
		Cuboidf[] rotatedDisplayQuadrantBoxes;
		int[] cachedDisplayQuadrantIndices;

		// Dynamic boxes are authored in fixed "north" coordinates - selection boxes never follow
		// shape.rotateYByType automatically (docs/CONTEXT.md gotcha 14), so they're rotated here to match
		// solder-station.json's own rotateYByType values (north:0/east:270/south:180/west:90).
		static readonly System.Collections.Generic.Dictionary<string, float> SideRotationDeg = new System.Collections.Generic.Dictionary<string, float>
		{
			{ "north", 0f }, { "east", 270f }, { "south", 180f }, { "west", 90f }
		};

		public float SideRotationDegrees => SideRotationDegreesFor(Block);

		// Static form of the above, usable without a live BlockEntity (e.g. the GUI/hotbar/held preview
		// mesh, which only has an ItemStack/Block). A missing "side" variant falls back to "north"
		// instead of throwing.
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

		// Same rotation, taking an already-resolved angle - lets a caller rotating many boxes in one pass
		// (GetGridSelectionBoxes) look up SideRotationDegrees once instead of once per box.
		static Cuboidf RotateForSide(Cuboidf box, float deg)
		{
			return deg == 0f ? box : box.RotatedCopy(0f, deg, 0f, new Vec3d(0.5, 0.0, 0.5));
		}

		// Same rotation as RotateForSide but for a point (e.g. a junction position, for spawning
		// particles) - reuses Cuboidf's rotation math via a degenerate zero-size box instead of
		// duplicating the trig.
		public Vec3f RotatePointForSide(float x, float y, float z)
		{
			Cuboidf rotated = RotateForSide(new Cuboidf(x, y, z, x, y, z));
			return new Vec3f(rotated.X1, rotated.Y1, rotated.Z1);
		}

		// The worktop box (Y 0.6-0.9) fully swallows the grid's slot boxes (~Y 0.80-0.83) - clicks always
		// hit the taller box first, so slots were unclickable. Clipped down to just below the grid boxes to fix that.
		static Cuboidf ClipWorktopBoxAboveGrid(Cuboidf worktopBox, float minGridBoxY)
		{
			const float margin = 0.02f;
			float clippedY2 = System.Math.Min(worktopBox.Y2, minGridBoxY - margin);
			if (clippedY2 <= worktopBox.Y1) return worktopBox;
			return new Cuboidf(worktopBox.X1, worktopBox.Y1, worktopBox.Z1, worktopBox.X2, clippedY2, worktopBox.Z2);
		}

		// Appends one box per empty grid slot after the base JSON boxes. Filled slots stay clickable too
		// (can take a bande back out); junction markers replace slot boxes once the grid completes.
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

		// Client -> server: recipe picked in the worktop dialog for a grid-based recipe, mirroring
		// BlockEntityAnvil's packet 1001. Packet id 1, payload = UTF8 bytes of the recipe's AssetLocation
		// short string (SolderRecipe has no integer RecipeId to send instead).
		public override void OnReceivedClientPacket(IPlayer player, int packetid, byte[] data)
		{
			if (packetid == 1)
			{
				string code = Encoding.UTF8.GetString(data);
				SolderRecipe recipe = Api.ModLoader.GetModSystem<SolderRecipeModSystem>().Recipes.Find(r => r.Code?.ToShortString() == code);
				// Once the grid locks, a shift-click falls through to the worktop box and re-sends this
				// same recipe - without this guard that would silently wipe a finished grid. A different
				// recipe can still replace it; only the identical-recipe case is a no-op.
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

		// Held for deferred resolution in Initialize(): FromTreeAttributes runs before Initialize() on
		// chunk load, so Api is still null and the recipe can't be looked up yet (docs/CONTEXT.md gotcha 4).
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

			// Display quadrants need no recipe-registry lookup, so they're resolved unconditionally here -
			// no Api race to worry about.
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

		// Boxed once (FrozenFuelLevel never changes) so PinFuelLevel doesn't box a fresh object for
		// FieldInfo.SetValue on every rendered frame.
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

		// Replaces BlockEntityForge's shared, non-per-instance mesh with per-instance wood/metal (like the
		// sluice). Returning true tells the engine not to also draw its own default mesh.
		public override bool OnTesselation(ITerrainMeshPool mesher, ITesselatorAPI tesselator)
		{
			ICoreClientAPI capi = (ICoreClientAPI)Api;
			MeshData mesh = GenSolderStationMesh(capi, tesselator, Block, MetalTexturePath, WoodTexturePath);
			if (mesh == null) return false;

			mesher.AddMeshData(mesh);
			return true;
		}

		// Shared between the in-world mesh (above) and BlockSolderStation's GUI/held/dropped icon mesh -
		// same split as BlockEntitySluice.GenSluiceMesh/BlockSluice.OnBeforeRender. Deliberately excludes
		// the coal pile, which is CoalPileRenderer's own job.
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

	// Shared by every renderer that regenerates its mesh off a tick instead of every frame (see
	// Initialize's remarks on why) - lets them be registered/ticked/disposed as a group.
	interface IRegenerableRenderer : IRenderer
	{
		void CheckRegenMesh();
	}

	// Replaces vanilla's item-in-forge rendering for the soldering iron, so the copper head can glow
	// independently of the wooden handle via the engine's per-vertex GLOWSUB channel.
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

		// Called from a tick, not OnRenderFrame - see Initialize's comment on why GPU uploads must not
		// interleave with a frame's draw calls.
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
			// Vanilla's glow formula never lights below 550°C, but this station caps the iron at 400°C -
			// scaled by 2.5 here (glow calc only) so 400->1000 and 230->575 both clear that floor.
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
			// +0.6875 matches vanilla's hardcoded workitem offset. The (FrozenFuelLevel-1)/16/4 term
			// restores the same fuel-level bonus vanilla applied (fuelLevel is pinned at FrozenFuelLevel) -
			// dropping it renders the iron ~0.055 blocks too low.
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
				// ContainsUV only compares raw floats, with no idea which atlas PAGE they're in - if the
				// shared item atlas ever grows past one page, a wood vertex on a different page can land on
				// the same u/v as the copper texture purely by coincidence and get misclassified as metal.
				// Cross-check the face's actual atlas texture id against metalPos's own to rule that out.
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

			// Vanilla rotates by MeshAngleRad (neutralized to 0 on this block, see the override above) -
			// rotating by SideRotationDegrees instead keeps the iron consistent with every other dynamic
			// piece on this station (RotateForSide/SolderGridGhostRenderer).
			meshData.Rotate(new Vec3f(0.5f, 0f, 0.5f), 0f, be.SideRotationDegrees * GameMath.DEG2RAD, 0f);

			meshRef = capi.Render.UploadMultiTextureMesh(meshData);
		}

		// TextureIndices is per-FACE (VerticesPerFace vertices share one entry), indexing into TextureIds
		// (the actual GL atlas texture ids) - falls back to the mesh's only texture if per-face data wasn't
		// populated (single-texture meshes often skip it entirely).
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

	// Wireframe outline over every empty grid slot, showing where to place the next bande - one combined
	// mesh, always visible while a grid is active (no tool-mode gating needed here).
	class SolderGridGhostRenderer : IRegenerableRenderer
	{
		readonly BlockEntitySolderStation be;
		readonly ICoreClientAPI capi;
		readonly IShaderProgram itemShader;
		MeshRef outlineMeshRef;
		// Filled slots render the same way as the soldering iron - a standalone MultiTextureMeshRef via
		// the item atlas, not baked into the block's terrain mesh (which uses the BLOCK atlas and would
		// render invisible for item UVs).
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

		// Called from a tick, not OnRenderFrame - same rule as WorkItemGlowRenderer.CheckRegenMesh.
		public void CheckRegenMesh()
		{
			// Display quadrants are independent of any active recipe - this method must keep running for
			// them even when recipe is null, so grid state only ever gates the grid PART of the mesh.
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
					// LineMeshUtil.GetCube's vertices span -1..1 per axis (not 0..1) - scale by the box's
					// half-extent then recenter, same technique AnvilWorkItemRenderer.RegenOutlineMesh uses.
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

					// bande's shape sits near Y~0.09, not centered at 0.5 like a generic block - assuming
					// (0.5,0.5,0.5) as the pivot sinks it through the tabletop. Deriving the center from the
					// mesh's own bounding box instead works generically for whatever item a slot holds.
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

					// No stretching - bande's natural length is correct as-is. Slot boxes are sized to match
					// it instead (mesh-screen.json), so slots meet exactly at the lattice's junction points.

					// bande's shape bakes a 4-degree rotationX for a nicer tongs/GUI angle, not for lying
					// flat on a table - countered here (same pivot as the rotation right after it) so it
					// lies flat before being turned to the slot's RotateYDeg.
					itemMesh.Rotate(new Vec3f(meshCenterX, meshCenterY, meshCenterZ), -4f * GameMath.DEG2RAD, 0f, 0f);
					itemMesh.Rotate(new Vec3f(meshCenterX, meshCenterY, meshCenterZ), 0f, slots[i].RotateYDeg * GameMath.DEG2RAD, 0f);
					itemMesh.Translate(centerX - meshCenterX, centerY - meshCenterY, centerZ - meshCenterZ);
					if (filledMesh == null) filledMesh = itemMesh; else filledMesh.AddMeshData(itemMesh);
				}
			}

			// Once every slot is filled, switch from "place a bande here" ghosts to marking still-unwelded
			// junctions (SolderPattern.Junctions) instead, in a distinct color so the two states read
			// differently. A welded junction's marker simply stops being drawn.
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

			// Free-standing display quadrants - independent of any grid recipe, always rendered when
			// occupied. Same bounding-box-centering technique as the grid's filled-slot bandes, positioned
			// at the quadrant's center plus a per-item facing rotation (DisplaySlotRotations).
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

			// Every piece above is built in fixed "north" coordinates, like the selection boxes - one
			// combined rotation here matching the block's real facing is simpler than rotating each piece
			// individually (same technique as BlockEntitySluice.GenSluiceMesh).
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
				// Same render recipe as WorkItemGlowRenderer, but no glow (extraGlow=0) since these are
				// cold placed bandes, not a heated work item.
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
				// LineWidth is write-only (no getter), so capture the value just assigned instead of
				// reading it back, then reset to the engine's 1.6f default when done.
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

	// Replaces vanilla's coal-pile rendering, which pivots at a fixed (0.5,0,0.5) - wrong for this
	// station's off-center firebox. solder-station.json omits "coalshapeloc" so vanilla's own renderer
	// never runs; this renders the same shape, rotated to match the station's real facing.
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

			// Same texture substitution as vanilla's RegenCoalMesh - block.Textures["fuel-coal"/
			// "fuel-ember"] override the shape's default "coal" alias to swap textures between
			// cold/burning states.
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

			// Same shader setup as ForgeContentsRenderer's coal branch - glow is driven by burning state,
			// not GetTemperature, since coal has no itemstack/temperature of its own.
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
			// Same FrozenFuelLevel-based Y offset as WorkItemGlowRenderer - the fixed bob vanilla's coal
			// pile always had, now pinned since fuelLevel itself is frozen.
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
