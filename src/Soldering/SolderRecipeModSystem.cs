using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace EnrichedPanning.Soldering
{
	public class SolderRecipeModSystem : ModSystem
	{
		public List<SolderRecipe> Recipes = new List<SolderRecipe>();

		// Default ExecuteOrder (0.1) is too early: variant-group items aren't registered yet when AssetsLoaded resolves item codes.
		// Vanilla's RecipeRegistrySystem uses 0.6.
		public override double ExecuteOrder()
		{
			return 0.6;
		}

		public override void Start(ICoreAPI api)
		{
			base.Start(api);
			Recipes = api.RegisterRecipeRegistry<RecipeRegistryGeneric<SolderRecipe>>("solderrecipes").Recipes;
		}

		public override void AssetsLoaded(ICoreAPI api)
		{
			if (!(api is ICoreServerAPI sapi)) return;

			Dictionary<AssetLocation, JToken> found = api.Assets.GetMany<JToken>(sapi.Server.Logger, "recipes/solder", null);
			foreach (var entry in found)
			{
				SolderRecipe recipe = JsonUtil.ToObject<SolderRecipe>(entry.Value, entry.Key.Domain, null);
				if (recipe.Resolve(sapi.World, "solder recipe " + entry.Key))
				{
					Recipes.Add(recipe);
				}
			}
			sapi.World.Logger.Notification("[enrichedpanning] {0} solder recipes loaded", Recipes.Count);
		}
	}
}
