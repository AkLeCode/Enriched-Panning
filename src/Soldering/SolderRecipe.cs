using System.IO;
using Vintagestory.API.Common;

namespace EnrichedPanning.Soldering
{
	public class SolderRecipe : IByteSerializable
	{
		public AssetLocation Code;
		public JsonItemStack Ingredient;
		public int IngredientQuantity = 1;
		public JsonItemStack Output;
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

			// JsonItemStack.FromBytes leaves Collectible unresolved; GetName() on it throws an NRE on the client, so re-resolve here.
			Ingredient.Resolve(resolver, "solder recipe ingredient (sync)");
			Output.Resolve(resolver, "solder recipe output (sync)");

			if (reader.ReadBoolean()) Pattern = SolderPattern.FromBytesStatic(reader);
		}
	}
}
