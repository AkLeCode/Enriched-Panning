using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Util;

namespace EnrichedPanning
{
	// "Rocks" matches the block's "rock" variant, "Blocks" exact block codes (muddygravel has no rock); neither = fallback.
	public class PanProfile
	{
		public string[] Rocks = Array.Empty<string>();
		public string[] Blocks = Array.Empty<string>();
		public List<JObject> Drops = new List<JObject>();
	}

	public class PanProfilesFile
	{
		// Drops defined by vanilla's sand/gravel table, replaced by the profiles; any other entry came from another mod and is kept.
		public string[] VanillaCodes = Array.Empty<string>();
		public List<JObject> Common = new List<JObject>();
		public Dictionary<string, PanProfile> Profiles = new Dictionary<string, PanProfile>();
	}

	public class ComposedGroup
	{
		public string ProfileName;
		public List<string> BlockCodes = new List<string>();
		public List<JObject> Entries = new List<JObject>();

		public string KeyPattern => "@(" + string.Join("|", BlockCodes.Select(Regex.Escape)) + ")";
	}

	// Swaps vanilla's sand/gravel entries for our profiles at load time instead of patching pan.json, so drops added by
	// other mods survive. Hand panning gets it through game:pan-wooden's attribute, the sluices through their own table.
	public static class PanningTableComposer
	{
		const string FallbackProfileName = "fallback";
		const string ProfilesAsset = "config/pan-profiles.json";

		static JObject vanillaSnapshot;
		static List<ComposedGroup> composedGroups;
		static List<string> unmanagedPannableCodes;
		static readonly object composeLock = new object();

		public static void Reset()
		{
			lock (composeLock)
			{
				vanillaSnapshot = null;
				composedGroups = null;
				unmanagedPannableCodes = null;
			}
		}

		public static void CaptureVanilla(Block panBlock)
		{
			lock (composeLock)
			{
				if (vanillaSnapshot != null) return;
				if (panBlock?.Attributes?.Token is JObject attrs && attrs["panningDrops"] is JObject table)
				{
					vanillaSnapshot = (JObject)table.DeepClone();
				}
			}
		}

		static JObject GetVanillaSnapshot(IWorldAccessor world)
		{
			if (vanillaSnapshot == null)
			{
				CaptureVanilla(world.GetBlock(new AssetLocation("game", "pan-wooden")));
			}
			return vanillaSnapshot;
		}

		static string StripGameDomain(string code) => code != null && code.StartsWith("game:") ? code.Substring(5) : code;

		static bool IsManagedBlock(PanProfilesFile file, Block block, string shortCode)
		{
			foreach (PanProfile profile in file.Profiles.Values)
			{
				if (profile.Blocks.Contains(shortCode)) return true;
			}

			string path = block.Code.Path;
			if (!(path.StartsWith("sand-") || path.StartsWith("gravel-") || path.StartsWith("sandwavy-"))) return false;
			return block.Attributes != null && block.Attributes.IsTrue("pannable");
		}

		static string ResolveProfileName(PanProfilesFile file, Block block, string shortCode)
		{
			foreach (KeyValuePair<string, PanProfile> profile in file.Profiles)
			{
				if (profile.Value.Blocks.Contains(shortCode)) return profile.Key;
			}

			string rock = block.Variant?["rock"];
			if (rock != null)
			{
				foreach (KeyValuePair<string, PanProfile> profile in file.Profiles)
				{
					if (profile.Value.Rocks.Contains(rock)) return profile.Key;
				}
			}

			return FallbackProfileName;
		}

		static PanProfilesFile LoadProfiles(ICoreAPI api)
		{
			IAsset asset = api.Assets.TryGet(new AssetLocation("enrichedpanning", ProfilesAsset));
			if (asset == null)
			{
				api.Logger.Error("EnrichedPanning: {0} is missing, panning drops fall back to the vanilla table.", ProfilesAsset);
				return null;
			}
			return asset.ToObject<PanProfilesFile>();
		}

		// Composed once; the inputs are identical on client and server.
		public static List<ComposedGroup> GetGroups(IWorldAccessor world)
		{
			lock (composeLock)
			{
				if (composedGroups == null) Compose(world);
				return composedGroups;
			}
		}

		static void Compose(IWorldAccessor world)
		{
			composedGroups = new List<ComposedGroup>();
			unmanagedPannableCodes = new List<string>();

			JObject vanilla = GetVanillaSnapshot(world);
			PanProfilesFile file = LoadProfiles(world.Api);
			if (vanilla == null || file == null) return;

			HashSet<string> vanillaCodes = new HashSet<string>(file.VanillaCodes);
			Dictionary<string, ComposedGroup> byGroupKey = new Dictionary<string, ComposedGroup>();

			foreach (Block block in world.Blocks)
			{
				if (block == null || block.IsMissing || block.Code == null) continue;

				string shortCode = block.Code.ToShortString();
				if (!IsManagedBlock(file, block, shortCode))
				{
					if (block.Attributes != null && block.Attributes.IsTrue("pannable")) unmanagedPannableCodes.Add(shortCode);
					continue;
				}

				string profileName = ResolveProfileName(file, block, shortCode);
				if (!file.Profiles.TryGetValue(profileName, out PanProfile profile)) continue;

				// Entries other mods added to the vanilla keys matching this block.
				List<JObject> extras = new List<JObject>();
				foreach (KeyValuePair<string, JToken> key in vanilla)
				{
					if (!WildcardUtil.Match(key.Key, shortCode) || !(key.Value is JArray array)) continue;
					foreach (JToken token in array)
					{
						if (token is JObject entry && !vanillaCodes.Contains(StripGameDomain((string)entry["code"])))
						{
							extras.Add(entry);
						}
					}
				}

				string signature = string.Join(";", extras.Select(e => e.ToString(Formatting.None)));
				string groupKey = profileName + "|" + signature;
				if (!byGroupKey.TryGetValue(groupKey, out ComposedGroup group))
				{
					group = new ComposedGroup { ProfileName = profileName };
					group.Entries.AddRange(file.Common.Select(e => (JObject)e.DeepClone()));
					group.Entries.AddRange(profile.Drops.Select(e => (JObject)e.DeepClone()));
					group.Entries.AddRange(extras.Select(e => (JObject)e.DeepClone()));
					PanningDropRateConfig.Current?.ApplyToEntries(profileName, group.Entries, world.Logger);
					byGroupKey[groupKey] = group;
					composedGroups.Add(group);
				}
				group.BlockCodes.Add(shortCode);
			}

			foreach (ComposedGroup group in composedGroups) group.BlockCodes.Sort(StringComparer.Ordinal);
		}

		// bakeMethod == null leaves chances untouched (sluices multiply at roll time); hand panning bakes its multiplier
		// in, since vanilla BlockPan does the rolling.
		public static JObject BuildTable(IWorldAccessor world, PanningMethod? bakeMethod)
		{
			JObject vanilla = GetVanillaSnapshot(world);
			List<ComposedGroup> groups = GetGroups(world);
			if (vanilla == null || groups.Count == 0) return vanilla == null ? null : (JObject)vanilla.DeepClone();

			JObject table = new JObject();
			foreach (KeyValuePair<string, JToken> key in vanilla)
			{
				// Kept when it also matches blocks we don't manage; our keys are appended after it.
				bool matchesManaged = groups.Any(g => g.BlockCodes.Any(c => WildcardUtil.Match(key.Key, c)));
				bool matchesUnmanaged = unmanagedPannableCodes.Any(c => WildcardUtil.Match(key.Key, c));
				if (matchesManaged && !matchesUnmanaged) continue;
				table[key.Key] = key.Value.DeepClone();
			}

			foreach (ComposedGroup group in groups)
			{
				JArray entries = new JArray();
				foreach (JObject entry in group.Entries)
				{
					JObject clone = (JObject)entry.DeepClone();
					if (bakeMethod.HasValue) BakeMultiplier(clone, bakeMethod.Value);
					entries.Add(clone);
				}
				table[group.KeyPattern] = entries;
			}
			return table;
		}

		static void BakeMultiplier(JObject entry, PanningMethod method)
		{
			string code = (string)entry["code"];
			if (code == null || !(entry["chance"] is JObject chance) || chance["avg"] == null) return;

			float multiplier = PanningLootCategories.GetMultiplier(AssetLocation.Create(code, "game"), method);
			if (multiplier == 1f) return;

			chance["avg"] = (float)chance["avg"] * multiplier;
			if (chance["var"] != null) chance["var"] = (float)chance["var"] * multiplier;
		}

		// Must run before BlockPan.OnLoaded reads the table.
		public static void ApplyToHandPan(IWorldAccessor world, Block panBlock)
		{
			if (!(panBlock.Attributes?.Token is JObject attrs)) return;

			// Singleplayer loads the block once per side.
			if (attrs["enrichedPanningApplied"] != null) return;

			CaptureVanilla(panBlock);
			JObject table = BuildTable(world, PanningMethod.Hand);
			if (table == null) return;

			attrs["panningDrops"] = table;
			attrs["enrichedPanningApplied"] = true;
		}
	}
}
