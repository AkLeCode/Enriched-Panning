using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace EnrichedPanning
{
	public class EnrichedPanningModSystem : ModSystem
	{
		public override void Start(ICoreAPI api)
		{
			base.Start(api);
			api.RegisterBlockClass("BlockSluice", typeof(BlockSluice));
			api.RegisterBlockEntityClass("Sluice", typeof(BlockEntitySluice));
			api.RegisterBlockClass("BlockHandPan", typeof(BlockHandPan));

			// Crafted/dropped sluice itemstacks carry a per-instance "textures" attribute (metal/wood
			// paths, see BlockSluice.OnCreatedByCrafting/GetDrops) that a plain block reference never
			// has. The recipe's own static resolved output stays attribute-free (see OnCreatedByCrafting
			// for why), so the handbook's "Created by" match doesn't need this - but any other place in
			// the game that compares a crafted sluice to a generic one via ItemStack.Satisfies/Equals
			// still would. Registering "textures" here is the same mechanism vanilla itself uses for its
			// own cosmetic/per-instance attributes (renderVariant, etc).
			if (!GlobalConstants.IgnoredStackAttributes.Contains("textures"))
			{
				GlobalConstants.IgnoredStackAttributes = GlobalConstants.IgnoredStackAttributes.Append("textures").ToArray();
			}

			// Loaded before BlockHandPan.OnLoaded/BlockEntitySluice.Initialize run (both happen later in
			// the mod-loading pipeline), so PanningDropRateConfig.Current is always ready by the time
			// either applies it to its own panningDrops table. Each side (client/server) loads its own
			// local copy, per ICoreAPI.LoadModConfig's own docs - fine here since only the server side
			// ever actually rolls a drop.
			PanningDropRateConfig.Current = PanningDropRateConfig.LoadOrCreate(api);
		}
	}
}
