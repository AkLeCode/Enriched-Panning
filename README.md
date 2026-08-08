# Enriched Panning

A Vintage Story mod that diversifies panning loot by geological rock category (igneous / sedimentary / metamorphic), for both manual panning and a craftable river sluice block.

The sluice is placed at the tip of a flowing water source, fed one block of sand or gravel at a time (worth 8 processing charges), and automatically washes it charge by charge over time, dropping loot on the ground at the outlet. Its metal and wood textures follow whatever plate and planks were used to craft it.

## Config files

Generated on first run under the game's `ModConfig/` folder:

- **`EnrichedPanningDropRates.json`** - per-geological-profile drop chance overrides for the panning loot table (igneous/sedimentary/metamorphic). Ships pre-filled with the mod's current values, so editing a number and restarting is all that's needed. Can only adjust existing entries, not add new ones.
- **`EnrichedPanningSluiceSpeeds.json`** - processing speed multipliers for the sluice, relative to manual panning: `ClassicWaterSpeedMultiplier` and `RapidWaterSpeedMultiplier`, depending on how strong the current is.

## Requirements

- Vintage Story 1.22.0+
