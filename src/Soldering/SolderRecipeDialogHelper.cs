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
