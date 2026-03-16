# CustomDisplaySwitcher

A Windows CLI tool for switching between display configurations (presets). Built for setups where you regularly switch between different monitor arrangements — e.g. a desk with multiple monitors vs. a TV.

Uses the Windows CCD (Connecting and Configuring Displays) API and `ChangeDisplaySettingsExW` for reliable control over topology, resolution, refresh rate, positioning, and VRR.

## Requirements

- Windows 10/11
- .NET 10 SDK (or later)
- **Run as Administrator** if your presets use VRR (Variable Refresh Rate)

## Build

```
dotnet build -c Release
```

The executable is output to `bin/Release/net10.0-windows/CustomDisplaySwitcher.exe`.

## Usage

```
CustomDisplaySwitcher list              # List connected displays
CustomDisplaySwitcher save <preset>     # Save current display state to a preset
CustomDisplaySwitcher <preset>          # Apply a preset
CustomDisplaySwitcher modes             # Dump available display modes (diagnostic)
CustomDisplaySwitcher probe             # Probe display device info (diagnostic)
```

## Configuration

Presets are stored in `config.json` next to the executable (or in the working directory). The `save` command captures the current display state automatically. You can also edit `config.json` by hand.

### Example config.json

```json
{
  "presets": [
    {
      "name": "desk",
      "enable": ["LG ULTRAGEAR", "2460G5"],
      "disable": ["DENON-AVR"],
      "primary": "LG ULTRAGEAR",
      "layout": [
        {
          "match": "LG ULTRAGEAR",
          "x": 0, "y": 0,
          "width": 2560, "height": 1440,
          "..."
        }
      ],
      "timeout": null
    },
    {
      "name": "tv",
      "enable": ["DENON-AVR"],
      "disable": ["LG ULTRAGEAR", "2460G5"],
      "layout": [
        {
          "match": "DENON-AVR",
          "x": 0, "y": 0,
          "width": 3840, "height": 2160,
          "boostMultiplier": 2,
          "..."
        }
      ],
      "timeout": 15
    }
  ]
}
```

### Preset fields

| Field | Description |
|-------|-------------|
| `name` | CLI argument to apply this preset |
| `enable` | Display name substrings to activate (all must match) |
| `disable` | Display name substrings to deactivate (best-effort) |
| `primary` | Display to set as primary (optional, used when no layout is saved) |
| `layout` | Array of per-display position/mode data (captured by `save`) |
| `timeout` | Seconds to wait for confirmation before reverting (optional) |

### Layout fields

| Field | Description |
|-------|-------------|
| `match` | Display name substring to match |
| `x`, `y` | Desktop position |
| `width`, `height` | Resolution |
| `pixelRate`, `hSyncNum/Den`, `vSyncNum/Den` | Video signal timing info |
| `activeWidth/Height`, `totalWidth/Height` | Signal dimensions |
| `videoStandard` | Video standard flags (includes VRR divider in bits 16-21) |
| `scanLineOrdering` | Scan line ordering mode |
| `boostMultiplier` | VRR boost factor: `2` = VRR on, `null`/`1` = off |

## Timeout / safety revert

If a preset has `"timeout": 15`, the tool will apply the configuration and then ask you to confirm within 15 seconds. If you don't confirm (e.g. because you can't see the screen), it automatically reverts to the previous configuration.

## VRR (Variable Refresh Rate)

For displays that support VRR (e.g. HDMI 2.1 with an NVIDIA GPU), set `"boostMultiplier": 2` in the layout entry. The tool writes `BoostRefreshRateMultiplier` to the Windows display configuration registry and reapplies the config. This requires running as administrator.

VRR registry writes are scoped to the correct display topology — displays listed in `disable` are used to filter out config keys that belong to other monitor combinations.
