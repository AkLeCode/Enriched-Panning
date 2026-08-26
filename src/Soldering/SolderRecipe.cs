using System.IO;
using Vintagestory.API.Common;

namespace EnrichedPanning.Soldering
{
	// Generic solder-recipe description: "N of this ingredient produces this output", plus an optional
	// Phase 3 placement grid (Pattern, below). Has no knowledge of any specific block - kept reusable if
	// this mechanic is ever pulled into its own library, per the project's own stated intent.
	public class SolderRecipe : IByteSerializable
	{
		public AssetLocation Code;
		public JsonItemStack Ingredient;
		public int IngredientQuantity = 1;
		public JsonItemStack Output;
		// Null = Phase 2's original direct-output behavior (dialog auto-selects, chat message only). Non-
		// null = this recipe has a placement grid (Phase 3) - one bande consumed per SolderSlot instead of
		// IngredientQuantity consumed all at once.
		public SolderPattern Pattern;

		public bool Resolve(IWorldAccessor world, string sourceForErrorLogging)
		{
			bool ok = Ingredient.Resolve(world, sourceForErrorLogging);
			ok &= Output.Resolve(world, sourceForErrorLogging);
			return ok;
		}

		public bool MatchesIngredient(IWorldAccessor world, ItemStack stack)
		{
			return Ingredient != null && stack != null && Ingredient.Matches(world, stack);
		}

		public void ToBytes(BinaryWriter writer)
		{
			writer.Write(Code?.ToShortString() ?? "");
			Ingredient.ToBytes(writer);
			writer.Write(IngredientQuantity);
			Output.ToBytes(writer);
			writer.Write(Pattern != null);
			Pattern?.ToBytes(writer);
		}

		public void FromBytes(BinaryReader reader, IWorldAccessor resolver)
		{
			Code = new AssetLocation(reader.ReadString());
			Ingredient = new JsonItemStack();
			Ingredient.FromBytes(reader, resolver);
			IngredientQuantity = reader.ReadInt32();
			Output = new JsonItemStack();
			Output.FromBytes(reader, resolver);

			// JsonItemStack.FromBytes (VintagestoryAPI.dll, decompiled) rebuilds ResolvedItemStack from raw
			// bytes (Class/Code/StackSize) via ItemStack's own binary constructor, which does NOT populate
			// its Collectible reference - that needs a separate resolve step. Without this, the recipe
			// syncs to the client fine (this is exactly the path used when the recipe registry sends its
			// list to a connecting client), but the FIRST thing that calls .GetName() or similar on
			// Output.ResolvedItemStack (e.g. the recipe-chosen chat message) throws a NullReferenceException
			// deep inside ItemStack.GetName() - crashed the client mid-frame in practice, confirmed via a
			// real crash log. Re-resolving here (same call used server-side in Resolve()) guarantees a
			// properly hooked-up Collectible regardless of which path constructed this recipe.
			Ingredient.Resolve(resolver, "solder recipe ingredient (sync)");
			Output.Resolve(resolver, "solder recipe output (sync)");

			if (reader.ReadBoolean()) Pattern = SolderPattern.FromBytesStatic(reader);
		}
	}
}
