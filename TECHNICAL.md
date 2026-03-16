# Technical Findings: Windows Display Switching & VRR

This document captures hard-won knowledge from building CustomDisplaySwitcher. Most of this is underdocumented or not documented at all by Microsoft. Hopefully it saves others (human or AI) some time.

## Windows Display Configuration APIs

There are two main API layers for controlling displays on Windows:

### 1. CCD API (modern, topology-aware)

- `QueryDisplayConfig` / `SetDisplayConfig` — the primary API for enabling/disabling displays and changing topology
- Works with `DISPLAYCONFIG_PATH_INFO` (which display connects to which source) and `DISPLAYCONFIG_MODE_INFO` (resolution, position, refresh rate)
- Can atomically switch between display topologies (e.g. from 2 monitors to 1 TV)

Key flags for `SetDisplayConfig`:
- `SDC_APPLY` — apply immediately
- `SDC_USE_SUPPLIED_DISPLAY_CONFIG` — use the paths/modes you provide
- `SDC_SAVE_TO_DATABASE` — persist to Windows display database
- `SDC_ALLOW_CHANGES` — let Windows adjust your config if needed
- `SDC_USE_DATABASE_CURRENT` (0x0F) — reapply the current config from the database (useful after registry edits)

### 2. GDI API (legacy, per-display)

- `EnumDisplaySettingsW` / `ChangeDisplaySettingsExW` — works with `DEVMODE` structs per GDI device name (e.g. `\\.\DISPLAY1`)
- Better for setting refresh rates after topology is established
- `CDS_UPDATEREGISTRY | CDS_NORESET` — stage a change without applying it yet
- A final call with null device/devmode propagates all staged changes at once

## The Two-Phase Approach

A single API call cannot reliably handle everything. The tool uses a two-phase approach:

1. **`SetDisplayConfig`** — handles topology (which displays are on/off) and positions (source modes only, no target modes)
2. **`ChangeDisplaySettingsExW`** — handles refresh rates per display after topology is stable

This split exists because of a critical discovery about VRR (see below).

## VRR (Variable Refresh Rate) — Key Findings

### SetDisplayConfig + explicit target modes kills VRR

**If you supply target modes (DISPLAYCONFIG_VIDEO_SIGNAL_INFO) to SetDisplayConfig, Windows treats the refresh rate as fixed.** The VRR toggle in Display Settings becomes disabled with the message "VRR is not available for this refresh rate."

The fix: only supply source modes (position + resolution) to SetDisplayConfig. Omit target mode indices entirely (`modeInfoIdx = 0xFFFFFFFF`). Let Windows figure out the target mode from its database.

### VRR is controlled via registry

VRR state is stored per-topology in the Windows display configuration registry:

```
HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Configuration\<config-key>\00\00
```

Relevant values:
- `BoostRefreshRateMultiplier` (DWORD): `2` = VRR on, `1` = VRR off
- `VirtualRefreshRate.Numerator` (DWORD): base refresh rate numerator (e.g. `120`)
- `VirtualRefreshRate.Denominator` (DWORD): base refresh rate denominator (e.g. `2`)

**Writing these values requires elevation (admin).**

### Config key naming

The `<config-key>` in the registry path encodes which displays are in the topology. It contains EDID-based monitor IDs joined by `+`, with a hash after `^`. For example:

```
DON007A16843009_00_07E7_08^AABBCCDD
```

The monitor ID (e.g. `DON007A`) can be extracted from `DISPLAYCONFIG_TARGET_DEVICE_NAME.monitorDevicePath`:
```
\\?\DISPLAY#DON007A#5&b9c7860&0&UID184576#{guid}
```
The second `#`-delimited segment is the EDID manufacturer+product ID.

### Scoping VRR writes safely

A display can appear in many config keys (one per topology it participates in). Writing VRR values to the wrong topology can cause issues. The tool filters config keys by:

1. **Must contain** the VRR display's monitor ID
2. **Must not contain** any monitor ID from the `disable` list

This ensures VRR is only written to config keys matching the intended topology (e.g. TV-only, not TV+desk-monitors).

### VRR activation sequence

The working sequence is:

1. `SetDisplayConfig` with source modes only (topology + positions)
2. `ChangeDisplaySettingsExW` to set the target refresh rate (e.g. 120Hz)
3. Write VRR registry values (`BoostRefreshRateMultiplier = 2`, etc.)
4. `SetDisplayConfig` with `SDC_APPLY | SDC_USE_DATABASE_CURRENT` to force Windows to re-read the config from the database (which now includes VRR)

The order matters — SetDisplayConfig in step 1 creates/updates the config key, so registry writes must come after.

### The videoStandard divider

The `videoStandard` field in `DISPLAYCONFIG_VIDEO_SIGNAL_INFO` encodes VRR info in bits 16-21:

```
uint divider = (videoStandard >> 16) & 0x3F;
```

For VRR displays, `divider > 0`. The actual refresh rate is:
```
actualHz = (vSyncFreq.Numerator / vSyncFreq.Denominator) * (divider + 1)
```

For example, a 120Hz VRR display might report `vSync = 120/2` with `divider = 1`, giving `60 * 2 = 120Hz`. The `divider + 1` equals the `BoostRefreshRateMultiplier` value.

### What doesn't work for VRR

- **Explicit target modes in SetDisplayConfig** — disables VRR entirely
- **ChangeDisplaySettingsExW alone** — sets the Hz correctly but doesn't activate VRR
- **Setting the "base rate" (e.g. 60Hz) hoping VRR multiplies it** — just gives you 60Hz
- **Registry writes without the SDC_USE_DATABASE_CURRENT reapply** — registry is correct but VRR doesn't activate until something triggers a re-read

## P/Invoke Notes

### DEVMODE struct

The `DEVMODE` struct used by `ChangeDisplaySettingsExW` must include all fields with correct offsets. Missing or misaligned fields cause silent failures. The struct is ~220 bytes with the full `dmDeviceName` (32 chars) and `dmFormName` (32 chars) inline character arrays.

### Null propagation call

After staging changes with `CDS_UPDATEREGISTRY | CDS_NORESET`, a call to `ChangeDisplaySettingsExW(null, IntPtr.Zero, ...)` propagates all pending changes. This requires a separate P/Invoke declaration since the normal one takes a `ref DEVMODE`.

### QueryDisplayConfig with QDC_ALL_PATHS

`QDC_ALL_PATHS` returns every possible source-target combination, not just active ones. This is needed to discover monitor IDs for displays that are currently off. Results must be deduplicated by target ID.
