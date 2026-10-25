using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace EnrichedPanning
{
	// Only rewrites panningDrops before BlockPan.OnLoaded reads it; panning stays vanilla's so mods hooking BlockPan keep working.
	public class BlockHandPan : BlockPan
	{
		public override void OnLoaded(ICoreAPI api)
		{
			PanningTableComposer.ApplyToHandPan(api.World, this);
			base.OnLoaded(api);
		}
	}
}
