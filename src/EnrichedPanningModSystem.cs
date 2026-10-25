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

			// Helps diagnose stale duplicate copies of the mod.
			Assembly assembly = Assembly.GetExecutingAssembly();
			api.Logger.Notification("[enrichedpanning] Loaded assembly version {0} from {1}", assembly.GetName().Version, assembly.Location);

			api.RegisterBlockClass("BlockSluice", typeof(BlockSluice));
			api.RegisterBlockEntityClass("Sluice", typeof(BlockEntitySluice));
			api.RegisterBlockClass("BlockHandPan", typeof(BlockHandPan));
			api.RegisterBlockClass("BlockSolderStation", typeof(BlockSolderStation));
			api.RegisterBlockEntityClass("SolderStationForge", typeof(BlockEntitySolderStation));
			api.RegisterBlockBehaviorClass("SingleBoxOutline", typeof(BlockBehaviorSingleBoxOutline));

			api.RegisterBlockClass("BlockMechanicalSluice", typeof(BlockMechanicalSluice));
			api.RegisterBlockEntityClass("MechanicalSluice", typeof(BlockEntityMechanicalSluice));
			api.RegisterBlockEntityBehaviorClass("MPConsumerNoRender", typeof(MPConsumerNoRender));
			api.RegisterItemClass("ItemMechanicalSluiceTop", typeof(ItemMechanicalSluiceTop));

			// Crafted texture paths would otherwise stop stacks from matching a generic sluice.
			if (!GlobalConstants.IgnoredStackAttributes.Contains("textures"))
			{
				GlobalConstants.IgnoredStackAttributes = GlobalConstants.IgnoredStackAttributes.Append("textures").ToArray();
			}

			// Configs must be loaded before blocks load and block entities initialize.
			PanningDropRateConfig.Current = PanningDropRateConfig.LoadOrCreate(api);

			PanningSluiceSpeedConfig.Current = PanningSluiceSpeedConfig.LoadOrCreate(api);

			PanningMechanicalSluiceSpeedConfig.Current = PanningMechanicalSluiceSpeedConfig.LoadOrCreate(api);

			EnrichedPanningOptions.Current = EnrichedPanningOptions.LoadOrCreate(api);
		}

		public override void Dispose()
		{
			base.Dispose();
			PanningTableComposer.Reset();
		}
	}
}
