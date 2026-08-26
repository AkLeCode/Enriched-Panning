using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnrichedPanning
{
	// Vanilla draws every selection box at once, not just the hovered one - messy with this station's dynamic boxes.
	// ICustomSelectionBoxRender only works on a block behavior, not the block class, hence this standalone behavior.
	public class BlockBehaviorSingleBoxOutline : BlockBehavior, ICustomSelectionBoxRender
	{
		ICoreClientAPI capi;

		public BlockBehaviorSingleBoxOutline(Block block) : base(block)
		{
		}

		// CollectibleObject's "api" field is protected, unreachable from a separate BlockBehavior instance - BlockBehaviorDisplay caches capi the same way.
		public override void OnLoaded(ICoreAPI api)
		{
			base.OnLoaded(api);
			capi = api as ICoreClientAPI;
		}

		public void RenderSelectionBoxes(BlockSelection blockSel, RenderBoxDelegate renderBoxHandler)
		{
			if (capi == null) return;
			Cuboidf[] boxes = block.GetSelectionBoxes(capi.World.BlockAccessor, blockSel.Position);
			int index = blockSel.SelectionBoxIndex;
			if (index < 0 || index >= boxes.Length) return;
			float lineWidth = 1.6f * capi.Settings.Float["wireframethickness"];
			renderBoxHandler.Invoke(boxes[index], lineWidth, block.GetSelectionColor(capi, blockSel.Position));
		}
	}
}
