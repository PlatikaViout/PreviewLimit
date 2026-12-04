# PreviewLimit

PreviewLimit is a Dalamud plugin that lifts the housing furnishing preview from one item to several. Preview catalog items in your house or yard, keep them in place, and switch between them to keep arranging them with the vanilla move and rotate controls.

## Features

- Keeps every previewed item in the room instead of replacing it with the next one.
- Works indoors and in yards.
- Opens a list of previewed items together with the game's preview mode, and closes with it.
- Switching to an item in the list hands it back to the vanilla move and rotate controls, in its spot and with its dye. In Rotate mode it is selected right away, no click needed.
- Dye any item straight from its row: the brush button opens the game's dye palette, and is greyed out for items that can't be dyed.
- Pin items to keep them, or leave them unpinned to behave like the vanilla preview: they disappear when you preview something else or close the preview.
- **Auto-pin** pins new previews automatically; turning it on also pins every item that isn't pinned yet.
- **Reset previews** removes every preview, including stray copies left in the room, without touching your placed furniture.
- Marks the selected item in the world.
- Cleans up all previews when you leave the house or log out.
- Includes a research window for the preview internals.

## Commands

- `/previewlimit` opens or closes the preview list. Opened this way, it stays open after preview mode ends.
- `/previewlimit debug` opens the research window.

## Installation

Add this URL in Dalamud settings:

`/xlsettings → Experimental → Custom Repositories`

```text
https://raw.githubusercontent.com/PlatikaViout/xiv-tools/main/pluginmaster.json
```

Then open `/xlplugins`, search for **PreviewLimit**, and install.

## Development

Build the plugin with (needs the .NET 10 SDK; Dalamud.NET.Sdk finds Dalamud in `%APPDATA%\XIVLauncher\addon\Hooks\dev`):

```powershell
dotnet build PreviewLimit.sln --configuration Release
```

The packaged Release output is written to:

```text
PreviewLimit\bin\x64\Release\PreviewLimit\
```

## How it works

- The visible preview is a `SharedGroupLayoutInstance` referenced by `AgentHousingCatalogPreview` at `+0x288`. The agent also stores the item name (`+0x1B0`), its transform (`+0x230`) and its row id (`+0x328`). None of these offsets are in ClientStructs.
- On the next preview, or when the preview closes, the game releases the old instance with `Deinit()` then `Dtor(1)`. The plugin hooks those virtual functions and blocks them for the outgoing preview, which keeps it alive. The plugin then owns it and releases it the same way when you remove it.
- Putting a re-previewed item back in its spot uses `ILayoutInstance.SetTransform`.
- Selecting a pin re-previews it so the vanilla move controls work on it. Every preview starts with `HousingTemporaryObject.SetData(kind, modelKey, category, stain, pad)` on the indoor or outdoor slot. The plugin records those arguments per preview and replays them. The game then builds a fresh preview that the vanilla controls apply to; the plugin moves it to the pin's spot and gives it the old copy's dye (holding both for about a second), then hides the old copy and leaves it to the game. `SetData` only carries the catalog's default dye; the picked dye is `SharedGroupLayoutInstance.StainInfo->ChosenStainIndex`, applied with `TryApplyStain`.
- A replayed `SetData` updates only the placement controller and layout slots, not `+0x288`. The plugin finds the new instance there and syncs the agent. The slots holding the current preview are: agent `+0x288`, the placement controller (indoors `[IndoorTerritory+0x12818]+0x5B0`; in yards `[OutdoorTerritory+0x6818]` at `+0x2A0`, `+0x308`, `+0x340`, `+0x370`, and `+0x338`, which points 0x30 bytes into the instance), `[LayoutWorld+0x40]+0x38` / `+0x88`, and `[[LayoutWorld+0x40]+0x1D0]+0x0`.
- Never free an instance one of those slots still points to: the game reads it every frame, so freeing it crashes the game. Such an instance is hidden and handed back to the game. After a re-preview the game never releases the previous one, and re-activating hidden instances made them reappear as untracked ghosts. So handed-back instances are kept hidden (`SetActive(1)` is blocked for them) until the game releases them itself. The plugin never frees them: the game keeps a pointer to the copy it previewed before (in a place not listed above) and releases it again on a later preview, so freeing it early leaves the game with a dangling pointer.
- Re-preview detection searches all of those slots, because the agent's `+0x288` can be 0 right after the game releases the current preview. A missed re-preview left an untracked copy in the room.
- The game sometimes builds the re-previewed copy only about 3 seconds after `SetData`. Detection waits up to 10 seconds, and the list ignores further clicks meanwhile; giving up earlier left that copy untracked, and a second click made yet another one.
- In practice the game never releases handed-back copies: they stay hidden in memory until you leave the area. **Reset previews** hides any copy left visible (see "Finding stray copies" below).
- Every one of those pointers is read and written through `SafeMemory` (`ReadProcessMemory` / `VirtualQuery`). In a yard, `[OutdoorTerritory+0x6818]` sometimes held an invalid pointer, and reading through it directly crashed the game.
- On a zone change or logout the plugin cleans up once, at the first frame, and then doesn't touch game memory until the next area has loaded.
- Pointer-swapping a pin into those slots instead of re-previewing it switched the vanilla controls off rather than retargeting them. It's still available as a debug option.

## Research notes: the HousingTemporaryObject slot

- `IndoorTerritory` holds exactly **one** `HousingTemporaryObject` inline (`TemporaryObject`, offset `0x125E0`). `OutdoorTerritory` holds one too (`0x129B0`).
- Starting a preview calls `HousingTemporaryObject.SetData(kind, modelKey, housingItemCategory, stainId, isPadModeEnabled)` on that single slot, which overwrites the previous preview.
- `kind` is 76 for indoor furniture and 77 for yard objects.

In practice `SetData` returns true, but the slot's model stays `0xFFFF`, so this slot is not where the visible preview lives (see above).

## Research notes: selecting the preview for the vanilla controls

- Clicking the preview (so the rotate/move controls take it) changes agent `+0x320` from 0 to agent + `0x180`, and swaps a pointer at the placement controller's `+0x4C0`.
- Writing `+0x320` ourselves does **not** select it: the game spawned an extra copy of the item that was never released (a ghost until restart). Don't write it.
- What works is the game's own select function, the one a click calls: `SelectItem(housingStructure, item)`, signature `48 85 D2 0F 84 ?? ?? ?? ?? 53 41 ?? 48 83 ?? ?? 48 89`, with the housing structure at `[LayoutWorld+0x40]` (`+0x0` layout mode, 2 = Rotate; `+0x18` active item). Both come from [Burning Down the House](https://github.com/LeonBlade/BDTHPlugin) (`PluginMemory.cs`, `Structs.cs`). PreviewLimit calls it once a re-previewed item has settled in its spot, only in Rotate mode.

## Research notes: finding stray copies

- The active layout's `InstancesByType` holds only the zone's own layout (the house shell). Placed furniture and preview copies are not in it.
- Placed furniture is in `IndoorTerritory.FurnitureManager.ObjectManager` (`OutdoorTerritory` in yards): each `HousingObject` points to its `SharedGroupLayoutInstance` at `+0x108`. Their `IndexInPool` is always 0, so it can't be used to find their neighbours.
- Placed furniture and preview copies share one vtable and one `Layout` pointer. Searching the game's private read-write memory for that vtable finds every live copy; a copy the plugin released (`Deinit`, `Dtor(1)`) no longer matches.
- Hits whose `Flags1` is `0x0C` are top-level copies, like the previews. Hits with `0x0A`, `0x1A` or `0x1B` sit inside placed furniture and are never touched. Hits outside the furniture layout are stale memory.
- `SetActive(0)` hides a stray copy, and `SetActive(1)` brings it back.
- The research window's room scan lists the unknown copies nearest first, numbers them in the world, and offers Hide and Show for each.

## License

PreviewLimit is licensed under the GNU General Public License v3.0 or later.

Copyright (C) 2026 Plati

When redistributing or modifying this project, preserve the original copyright notice and attribution.

See [LICENSE](LICENSE) for the full license text.
