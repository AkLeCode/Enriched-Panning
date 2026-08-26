using System.IO;
using Vintagestory.API.MathTools;

namespace EnrichedPanning.Soldering
{
	// One placeable "bande" position in a solder recipe's grid. Box is in block-normalized coordinates
	// (0-1 per axis) on whichever surface the station provides - this class has no knowledge of the
	// solder station itself, per this mod's own stated intent to keep this namespace reusable.
	public class SolderSlot
	{
		public float X1;
		public float Y1;
		public float Z1;
		public float X2;
		public float Y2;
		public float Z2;
		public float RotateYDeg;

		public Cuboidf Box => new Cuboidf(X1, Y1, Z1, X2, Y2, Z2);

		public void ToBytes(BinaryWriter writer)
		{
			writer.Write(X1); writer.Write(Y1); writer.Write(Z1);
			writer.Write(X2); writer.Write(Y2); writer.Write(Z2);
			writer.Write(RotateYDeg);
		}

		public void FromBytes(BinaryReader reader)
		{
			X1 = reader.ReadSingle(); Y1 = reader.ReadSingle(); Z1 = reader.ReadSingle();
			X2 = reader.ReadSingle(); Y2 = reader.ReadSingle(); Z2 = reader.ReadSingle();
			RotateYDeg = reader.ReadSingle();
		}
	}

	// A junction is purely descriptive - Phase 5 (BlockEntitySolderStation.WeldedJunctions/
	// BlockSolderStation's weld interaction) uses it for the solder-highlight/weld target, kept here
	// because it is intrinsic to the recipe's own pattern rather than something Phase 5 re-derives.
	public class SolderJunction
	{
		public float X;
		public float Y;
		public float Z;

		public void ToBytes(BinaryWriter writer)
		{
			writer.Write(X); writer.Write(Y); writer.Write(Z);
		}

		public void FromBytes(BinaryReader reader)
		{
			X = reader.ReadSingle(); Y = reader.ReadSingle(); Z = reader.ReadSingle();
		}
	}

	public class SolderPattern
	{
		public SolderSlot[] Slots;
		public SolderJunction[] Junctions;

		public void ToBytes(BinaryWriter writer)
		{
			writer.Write(Slots.Length);
			foreach (SolderSlot slot in Slots) slot.ToBytes(writer);
			writer.Write(Junctions.Length);
			foreach (SolderJunction j in Junctions) j.ToBytes(writer);
		}

		public static SolderPattern FromBytesStatic(BinaryReader reader)
		{
			SolderPattern pattern = new SolderPattern();
			pattern.Slots = new SolderSlot[reader.ReadInt32()];
			for (int i = 0; i < pattern.Slots.Length; i++) { pattern.Slots[i] = new SolderSlot(); pattern.Slots[i].FromBytes(reader); }
			pattern.Junctions = new SolderJunction[reader.ReadInt32()];
			for (int i = 0; i < pattern.Junctions.Length; i++) { pattern.Junctions[i] = new SolderJunction(); pattern.Junctions[i].FromBytes(reader); }
			return pattern;
		}
	}
}
