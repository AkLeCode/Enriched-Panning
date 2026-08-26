using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace EnrichedPanning.Soldering
{
	// Mirrors RecipeRegistrySystem's own loading pattern for cooking/smithing/etc recipes
	// (VSSurvivalMod.dll, decompiled) - RegisterRecipeRegistry<RecipeRegistryGeneric<T>> gives client/server
	// sync of the recipe list for free (same infra every vanilla recipe type uses), Assets.GetMany<JToken>
	// finds every JSON file under the given path regardless of which mod/domain contributed it. A separate
	// ModSystem (not folded into EnrichedPanningModSystem) so this whole file can move wholesale into a
	// standalone library later without touching anything else.
	public class SolderRecipeModSystem : ModSystem
	{
		public List<SolderRecipe> Recipes = new List<SolderRecipe>();

		// ModSystem's own default ExecuteOrder is 0.1 (VintagestoryAPI.dll, decompiled) - far too early for
		// AssetsLoaded to resolve item codes like "enrichedpanning:bande-iron", since variant-group items
		// aren't fully registered yet at that point (confirmed by a headless-test regression: "Failed
		// resolving... enrichedpanning:bande-iron", 0 recipes loaded, even with a fully concrete item code -
		// this wasn't a wildcard/placeholder problem, see test-recipe.json's own history). Matches vanilla's
		// own RecipeRegistrySystem, which overrides this to exactly 0.6 for the same reason.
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
