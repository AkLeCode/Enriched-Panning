using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnrichedPanning.Soldering
{
	// Generic "open a recipe picker for whichever recipes this held item is a valid ingredient of" helper -
	// knows nothing about the solder station block, only about SolderRecipe. If exactly one recipe
	// matches, skips the dialog entirely and reports it directly (mirrors how a single matching smithing
	// recipe on the anvil auto-selects without opening GuiDialogBlockEntityRecipeSelector).
	public static class SolderRecipeDialogHelper
	{
		public static bool TryOpen(ICoreClientAPI capi, BlockPos pos, IWorldAccessor world, List<SolderRecipe> recipes, ItemStack heldStack, string dialogTitleLangCode, Action<SolderRecipe> onRecipeChosen)
		{
			List<SolderRecipe> matches = recipes.Where(r => r.MatchesIngredient(world, heldStack) && r.Output?.ResolvedItemstack != null).ToList();
			if (matches.Count == 0) return false;

			if (matches.Count == 1)
			{
				onRecipeChosen(matches[0]);
				return true;
			}

			ItemStack[] outputs = matches.Select(r => r.Output.ResolvedItemstack).ToArray();
			GuiDialogBlockEntityRecipeSelector dialog = new GuiDialogBlockEntityRecipeSelector(
				Lang.Get(dialogTitleLangCode),
				outputs,
				(selectedIndex) => onRecipeChosen(matches[selectedIndex]),
				() => { },
				pos,
				capi
			);
			dialog.TryOpen();
			return true;
		}
	}
}
