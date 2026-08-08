using System.Linq;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace EnrichedPanning
{
	public class EnrichedPanningModSystem : ModSystem
	{
		public override void Start(ICoreAPI api)
		{
			base.Start(api);

			// Diagnostic for "Assembly with same name is already loaded"-type reports: if a stale copy
			// of this mod lingers somewhere the user didn't check (a second Mods folder, a per-server
			// downloaded-mod cache, etc.), .NET's loader conflict happens BEFORE this method ever runs -
			// this line can't catch that failure itself, but on every run that DOES succeed, it records
			// exactly which file/version won, which is the first thing to compare against a report of the
			// error still happening after "all other versions were removed".
			Assembly assembly = Assembly.GetExecutingAssembly();
			api.Logger.Notification("[enrichedpanning] Loaded assembly version {0} from {1}", assembly.GetName().Version, assembly.Location);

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

			// Same timing/ordering guarantee as PanningDropRateConfig.Current above - ready before
			// BlockEntitySluice.OnTick ever calls GetFlowSpeedMultiplier.
			PanningSluiceSpeedConfig.Current = PanningSluiceSpeedConfig.LoadOrCreate(api);
		}
	}
}
