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

			// Logs which assembly copy/version actually loaded, for diagnosing stale-duplicate-mod conflicts.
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

			// The "textures" itemstack attribute (metal/wood paths from crafting, see BlockSluice.OnCreatedByCrafting)
			// would break ItemStack.Satisfies/Equals against a generic sluice, so ignore it like vanilla ignores renderVariant.
			if (!GlobalConstants.IgnoredStackAttributes.Contains("textures"))
			{
				GlobalConstants.IgnoredStackAttributes = GlobalConstants.IgnoredStackAttributes.Append("textures").ToArray();
			}

			// Ready before BlockHandPan.OnLoaded/BlockEntitySluice.Initialize use it; both sides load a copy but only the server rolls drops.
			PanningDropRateConfig.Current = PanningDropRateConfig.LoadOrCreate(api);

			// Ready before BlockEntitySluice.OnTick calls GetFlowSpeedMultiplier, same as above.
			PanningSluiceSpeedConfig.Current = PanningSluiceSpeedConfig.LoadOrCreate(api);

			// Ready before BlockEntityMechanicalSluice.OnProcessingTick calls GetSpeedMultiplier, same as above.
			PanningMechanicalSluiceSpeedConfig.Current = PanningMechanicalSluiceSpeedConfig.LoadOrCreate(api);
		}
	}
}
