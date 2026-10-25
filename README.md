# Enriched Panning

A Vintage Story mod that diversifies panning loot by geological rock category (igneous / sedimentary / metamorphic), for both manual panning and a craftable river sluice block.

Both sluices work with a swappable **screen**: the river sluice is crafted as a bare chassis (resin + planks) and the mechanical sluice's top piece no longer contains one. Right-click with a soldered mesh screen (any of the 8 metals) or the new **fiber screen** (5 flax fibers + 4 sticks, river sluice only - the mechanical sluice takes metal mesh screens only) to fit it, sneak + empty hand to take it back out; nothing is processed without one. Screens wear out by 1 charge per panning cycle (8 per sand/gravel block); durability comes from the item (`durabilityByType` in `mesh-screen.json`, 512 for the fiber screen), better metals last longer. Every metal screen gives the same drops and speed, the fiber screen keeps only `FiberScreenDropMultiplier` (0.6) of the drops. Sluices built before this update keep working with a full-durability screen of their own metal.

The sluice is placed at the tip of a flowing water source, fed one block of sand or gravel at a time (worth 8 processing charges), and automatically washes it charge by charge over time, dropping loot on the ground at the outlet. Its metal and wood textures follow whatever plate and planks were used to craft it.

## Config files

Generated on first run under the game's `ModConfig/` folder:

- **`EnrichedPanningDropRates.json`** - per-geological-profile drop chance overrides for the panning loot table (igneous/sedimentary/metamorphic, plus `muddygravel`). Ships pre-filled with the mod's current values, so editing a number and restarting is all that's needed. Can only adjust existing entries, not add new ones (the profiles live in `assets/enrichedpanning/config/pan-profiles.json`).
- **`EnrichedPanningOptions.json`** - two switches, both off by default, plus `FiberScreenDropMultiplier` (share of the drop chance a fiber screen keeps, 0.6 by default): `SluiceAcceptAnyAdjacentWater` (the river sluice is accepted wherever a water block touches it, whatever the current - for Realistic Water and similar mods; runs at the classic-water speed) and `SluiceAcceptHopperFeeding` (hoppers/chutes can push sand/gravel into the river sluice one block at a time, like a right-click - only while the ledge is free and a screen is fitted, no queue). On a dedicated server set the same values on the clients too, placement is checked on both sides.
- **`EnrichedPanningSluiceSpeeds.json`** - processing speed multipliers for the sluice, relative to manual panning: `ClassicWaterSpeedMultiplier` and `RapidWaterSpeedMultiplier`, depending on how strong the current is.
- **`EnrichedPanningMechanicalSluiceSpeeds.json`** - processing speed curve for the mechanical (power-driven) sluice, distinct from the plain river sluice's own speed config above: `ActivationThreshold`, `FullSpeedReference`, `MinMultiplier`, `MaxMultiplier`. Below `ActivationThreshold` the sluice doesn't process at all; the multiplier ramps linearly from `MinMultiplier` to `MaxMultiplier` as power rises from `ActivationThreshold` to `FullSpeedReference`, then holds at `MaxMultiplier` beyond that. If the values don't make sense (e.g. `FullSpeedReference` at or below `ActivationThreshold`), the mod automatically falls back to its default curve instead of breaking.

## Requirements

- Vintage Story 1.22.0+

## Compatibility notes

The vanilla `pan.json` panning table is no longer removed/replaced by a patch. At load time the mod reads the table as it is (including drops other mods added, e.g. seashells, wool, Mineral Soup), swaps only the vanilla sand/gravel entries for its geological profiles, and keeps every other entry. Hand panning stays vanilla's own `BlockPan` logic, so mods hooking it (XSkills) keep working. Rock types from other mods use the `fallback` profile. Muddy gravel is accepted by both sluices (not by hand panning) with its own low-yield profile.
