using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

// ── Config model ─────────────────────────────────────────────────────────────

internal sealed class Config
{
    [JsonPropertyName("presets")]
    public List<Preset> Presets { get; set; } = new();
}

internal sealed class Preset
{
    /// <summary>Name used as the CLI argument (e.g. "desk", "tv").</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>
    /// Friendly-name substrings for displays to enable.
    /// Every entry must be matched to a distinct display; if any cannot be
    /// found the preset is rejected and the configuration is left unchanged.
    /// </summary>
    [JsonPropertyName("enable")]
    public List<string> Enable { get; set; } = new();

    /// <summary>
    /// Friendly-name substrings for displays to disable.
    /// Matched on a best-effort basis; unmatched entries are silently skipped.
    /// </summary>
    [JsonPropertyName("disable")]
    public List<string> Disable { get; set; } = new();

    /// <summary>
    /// Optional friendly-name substring of the display that should be set as
    /// primary (position 0,0). Only needed when multiple displays are enabled.
    /// </summary>
    [JsonPropertyName("primary")]
    public string? Primary { get; set; }

    /// <summary>
    /// Saved display positions. Captured by the "save" command and restored
    /// when applying the preset. Takes precedence over <see cref="Primary"/>.
    /// </summary>
    [JsonPropertyName("layout")]
    public List<DisplayPosition>? Layout { get; set; }

    /// <summary>
    /// If set, the user must confirm within this many seconds or the
    /// previous display configuration is automatically restored.
    /// </summary>
    [JsonPropertyName("timeout")]
    public int? Timeout { get; set; }
}

internal sealed class DisplayPosition
{
    [JsonPropertyName("match")]
    public string Match { get; set; } = "";

    // Source mode
    [JsonPropertyName("x")]
    public int X { get; set; }
    [JsonPropertyName("y")]
    public int Y { get; set; }
    [JsonPropertyName("width")]
    public uint? Width { get; set; }
    [JsonPropertyName("height")]
    public uint? Height { get; set; }

    // Target mode (video signal — captures refresh rate and VRR flags)
    [JsonPropertyName("pixelRate")]
    public ulong? PixelRate { get; set; }
    [JsonPropertyName("hSyncNum")]
    public uint? HSyncNum { get; set; }
    [JsonPropertyName("hSyncDen")]
    public uint? HSyncDen { get; set; }
    [JsonPropertyName("vSyncNum")]
    public uint? VSyncNum { get; set; }
    [JsonPropertyName("vSyncDen")]
    public uint? VSyncDen { get; set; }
    [JsonPropertyName("activeWidth")]
    public uint? ActiveWidth { get; set; }
    [JsonPropertyName("activeHeight")]
    public uint? ActiveHeight { get; set; }
    [JsonPropertyName("totalWidth")]
    public uint? TotalWidth { get; set; }
    [JsonPropertyName("totalHeight")]
    public uint? TotalHeight { get; set; }
    [JsonPropertyName("videoStandard")]
    public uint? VideoStandard { get; set; }
    [JsonPropertyName("scanLineOrdering")]
    public uint? ScanLineOrdering { get; set; }

    // VRR: BoostRefreshRateMultiplier from registry (2 = VRR on, 1 = off)
    [JsonPropertyName("boostMultiplier")]
    public uint? BoostMultiplier { get; set; }
}

// ── Entry point ───────────────────────────────────────────────────────────────

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage(null);
            return 1;
        }

        var command = args[0].Trim().ToLowerInvariant();

        try
        {
            if (command == "list")
            {
                var displays = DisplayConfigManager.GetDisplays();

                // QDC_ALL_PATHS returns every source×target combination.
                // Collapse to one entry per physical target; prefer the active path.
                var unique = displays
                    .GroupBy(d => d.TargetKey)
                    .Select(g => g.FirstOrDefault(d => d.Active) ?? g.First())
                    .Where(d => !string.IsNullOrWhiteSpace(d.FriendlyName))
                    .OrderBy(d => d.Active ? 0 : 1)
                    .ThenBy(d => d.FriendlyName)
                    .ToList();

                Console.WriteLine($"Displays ({unique.Count}):");
                foreach (var d in unique)
                    Console.WriteLine($"  [{(d.Active ? "ON " : "off")}] '{d.FriendlyName}' (available={d.Available})");

                return 0;
            }

            var (config, configPath) = LoadConfig();

            if (command == "modes")
            {
                DisplayConfigManager.DumpModes();
                return 0;
            }

            if (command == "probe")
            {
                DisplayConfigManager.ProbeDeviceInfo();
                return 0;
            }

            if (command == "save")
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: display-switcher save <preset-name>");
                    return 1;
                }
                return SaveLayout(config, configPath, args[1]);
            }

            var preset = config.Presets.FirstOrDefault(p =>
                p.Name.Equals(command, StringComparison.OrdinalIgnoreCase));

            if (preset == null)
            {
                Console.Error.WriteLine($"Unknown command or preset: '{command}'");
                PrintUsage(config);
                return 1;
            }

            return ApplyPreset(preset);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 2;
        }
    }

    // ── Config loading ────────────────────────────────────────────────────────

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private static (Config config, string path) LoadConfig()
    {
        // Try next to the executable first, then the working directory.
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "config.json"),
            "config.json"
        };

        var path = candidates.FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException(
                "config.json not found. Place it next to the executable or in the current directory.");

        var json = File.ReadAllText(path);
        var config = JsonSerializer.Deserialize<Config>(json, JsonOpts);

        if (config == null || config.Presets.Count == 0)
            throw new InvalidDataException("config.json is empty or invalid.");

        return (config, path);
    }

    // ── Preset application ────────────────────────────────────────────────────

    private static int ApplyPreset(Preset preset)
    {
        var displays = DisplayConfigManager.GetDisplays();

        // Enable list: every pattern must match a distinct display.
        var enableMatched = MatchRequired(displays, preset.Enable, out var error);
        if (error != null)
        {
            Console.Error.WriteLine($"Cannot apply preset '{preset.Name}': {error}");
            Console.Error.WriteLine("Run: display-switcher list");
            return 10;
        }

        // Disable list: best-effort, unmatched entries are skipped.
        var disableKeys = MatchBestEffort(displays, preset.Disable);

        // Never disable something that is also being enabled.
        var enableKeys = enableMatched.Select(d => d.TargetKey).ToHashSet();
        disableKeys.ExceptWith(enableKeys);

        // Snapshot the current config so we can revert if needed.
        SavedDisplayConfig? snapshot = null;
        if (preset.Timeout is > 0)
            snapshot = DisplayConfigManager.CaptureCurrentConfig();

        // Build a target→layout map so ApplyTargetSelection can provide
        // full mode data (positions + refresh rates) in a single atomic call.
        Dictionary<DisplayTargetKey, DisplayPosition>? layoutMap = null;
        if (preset.Layout is { Count: > 0 })
        {
            layoutMap = new Dictionary<DisplayTargetKey, DisplayPosition>();
            foreach (var pos in preset.Layout)
            {
                var match = enableMatched.FirstOrDefault(d =>
                    d.FriendlyName.Contains(pos.Match, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                    layoutMap[match.TargetKey] = pos;
            }
        }

        DisplayConfigManager.ApplyTargetSelection(enableKeys, disableKeys, layoutMap);

        // Apply refresh rates via ChangeDisplaySettingsExW (handles VRR correctly).
        if (layoutMap is { Count: > 0 })
            DisplayConfigManager.SetRefreshRates(layoutMap);

        // Set VRR in registry after the switch, then reapply from database
        // to force Windows to pick up the VRR settings.
        if (preset.Layout is { Count: > 0 })
            DisplayConfigManager.EnableVRR(preset.Layout, preset.Disable);

        // If no layout was saved, fall back to primary-only adjustment.
        if (layoutMap == null && !string.IsNullOrWhiteSpace(preset.Primary))
            DisplayConfigManager.SetPrimaryDisplay(preset.Primary);

        Console.WriteLine($"Applied preset '{preset.Name}'.");

        // If a timeout is configured, wait for confirmation or revert.
        if (snapshot != null)
        {
            try
            {
                if (!WaitForConfirmation(preset.Timeout!.Value))
                {
                    DisplayConfigManager.RestoreConfig(snapshot);
                    Console.WriteLine("Reverted to previous configuration.");
                }
            }
            catch
            {
                DisplayConfigManager.RestoreConfig(snapshot);
                Console.WriteLine("Reverted to previous configuration.");
            }
        }

        return 0;
    }

    private const uint MB_YESNO         = 0x00000004;
    private const uint MB_ICONWARNING   = 0x00000030;
    private const uint MB_DEFBUTTON2    = 0x00000100;
    private const uint MB_SYSTEMMODAL   = 0x00001000;
    private const uint MB_SETFOREGROUND = 0x00010000;
    private const int  IDYES            = 6;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxTimeoutW(
        IntPtr hWnd, string text, string caption,
        uint type, ushort languageId, int milliseconds);

    private static bool WaitForConfirmation(int seconds)
    {
        var result = MessageBoxTimeoutW(
            IntPtr.Zero,
            $"Keep this display configuration?\n\nReverting in {seconds} seconds...",
            "Display Switcher",
            MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2 | MB_SYSTEMMODAL | MB_SETFOREGROUND,
            0,
            seconds * 1000);

        return result == IDYES;
    }

    // ── Save layout ───────────────────────────────────────────────────────────

    private static int SaveLayout(Config config, string configPath, string presetName)
    {
        var preset = config.Presets.FirstOrDefault(p =>
            p.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase));

        if (preset == null)
        {
            Console.Error.WriteLine($"No preset named '{presetName}' in config.");
            return 1;
        }

        var positions = DisplayConfigManager.GetActivePositions();
        if (positions.Count == 0)
        {
            Console.Error.WriteLine("No active displays found.");
            return 10;
        }

        preset.Layout = positions;

        var json = JsonSerializer.Serialize(config, JsonOpts);
        File.WriteAllText(configPath, json);

        Console.WriteLine($"Saved layout for preset '{preset.Name}':");
        foreach (var p in positions)
        {
            var hz = "";
            if (p.VSyncNum.HasValue && p.VSyncDen is > 0)
            {
                double rate = (double)p.VSyncNum.Value / p.VSyncDen.Value;
                // vSyncFreqDivider is in bits 16–21 of videoStandard
                uint divider = (p.VideoStandard ?? 0) >> 16 & 0x3F;
                rate *= (1 + divider);
                hz = $"  {rate:F2}Hz";
            }
            Console.WriteLine($"  '{p.Match}' at ({p.X}, {p.Y}){hz}");
        }

        return 0;
    }

    // ── Display matching ──────────────────────────────────────────────────────

    /// <summary>
    /// Matches each pattern in <paramref name="patterns"/> to a distinct
    /// display. Returns null in <paramref name="error"/> on success, or a
    /// descriptive message when a pattern cannot be satisfied.
    /// </summary>
    private static List<DisplayInfo> MatchRequired(
        List<DisplayInfo> displays,
        List<string> patterns,
        out string? error)
    {
        var remaining = displays.ToList();
        var matched = new List<DisplayInfo>();

        foreach (var pattern in patterns)
        {
            var hit = remaining.FirstOrDefault(d =>
                d.FriendlyName.Contains(pattern, StringComparison.OrdinalIgnoreCase));

            if (hit == null)
            {
                error = $"No display found matching '{pattern}'.";
                return matched;
            }

            matched.Add(hit);
            remaining.Remove(hit);
        }

        error = null;
        return matched;
    }

    /// <summary>
    /// Matches each pattern to a distinct display, silently skipping patterns
    /// that have no match.
    /// </summary>
    private static HashSet<DisplayTargetKey> MatchBestEffort(
        List<DisplayInfo> displays,
        List<string> patterns)
    {
        var remaining = displays.ToList();
        var keys = new HashSet<DisplayTargetKey>();

        foreach (var pattern in patterns)
        {
            var hit = remaining.FirstOrDefault(d =>
                d.FriendlyName.Contains(pattern, StringComparison.OrdinalIgnoreCase));

            if (hit != null)
            {
                keys.Add(hit.TargetKey);
                remaining.Remove(hit);
            }
        }

        return keys;
    }

    // ── Usage ─────────────────────────────────────────────────────────────────

    private static void PrintUsage(Config? config)
    {
        Console.WriteLine("Usage:");
        Console.WriteLine("  display-switcher list");
        Console.WriteLine("  display-switcher save <preset>");

        if (config?.Presets.Count > 0)
        {
            foreach (var p in config.Presets)
                Console.WriteLine($"  display-switcher {p.Name}");
        }
        else
        {
            Console.WriteLine("  display-switcher <preset>");
        }
    }
}

// ── DisplayConfigManager ──────────────────────────────────────────────────────

internal sealed class SavedDisplayConfig
{
    public DISPLAYCONFIG_PATH_INFO[] Paths { get; init; } = Array.Empty<DISPLAYCONFIG_PATH_INFO>();
    public DISPLAYCONFIG_MODE_INFO[] Modes { get; init; } = Array.Empty<DISPLAYCONFIG_MODE_INFO>();
    public uint PathCount { get; init; }
    public uint ModeCount { get; init; }
}

internal static class DisplayConfigManager
{
    public static SavedDisplayConfig CaptureCurrentConfig()
    {
        GetDisplayConfigBufferSizes(QDC.QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount);
        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];

        var status = QueryDisplayConfig(
            QDC.QDC_ONLY_ACTIVE_PATHS,
            ref pathCount, paths,
            ref modeCount, modes,
            IntPtr.Zero);

        if (status != 0)
            throw new InvalidOperationException($"QueryDisplayConfig failed: {status}");

        return new SavedDisplayConfig
        {
            Paths = paths, Modes = modes,
            PathCount = pathCount, ModeCount = modeCount
        };
    }

    public static void RestoreConfig(SavedDisplayConfig saved)
    {
        var status = SetDisplayConfig(
            saved.PathCount,
            saved.Paths,
            saved.ModeCount,
            saved.Modes,
            SDC.SDC_APPLY |
            SDC.SDC_USE_SUPPLIED_DISPLAY_CONFIG |
            SDC.SDC_SAVE_TO_DATABASE |
            SDC.SDC_ALLOW_CHANGES);

        if (status != 0)
            throw new InvalidOperationException($"SetDisplayConfig (restore) failed: {status}");
    }

    public static List<DisplayInfo> GetDisplays()
    {
        GetDisplayConfigBufferSizes(QDC.QDC_ALL_PATHS, out uint pathCount, out uint modeCount);

        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];

        var status = QueryDisplayConfig(
            QDC.QDC_ALL_PATHS,
            ref pathCount,
            paths,
            ref modeCount,
            modes,
            IntPtr.Zero);

        if (status != 0)
            throw new InvalidOperationException($"QueryDisplayConfig failed: {status}");

        var result = new List<DisplayInfo>();

        for (int i = 0; i < pathCount; i++)
        {
            var path = paths[i];
            var targetName = GetTargetName(path.targetInfo.adapterId, path.targetInfo.id);
            var sourceName = GetSourceName(path.sourceInfo.adapterId, path.sourceInfo.id);

            result.Add(new DisplayInfo
            {
                FriendlyName = targetName.monitorFriendlyDeviceName ?? "(unknown)",
                DevicePath = sourceName.viewGdiDeviceName ?? "(unknown)",
                AdapterId = path.targetInfo.adapterId,
                TargetId = path.targetInfo.id,
                SourceId = path.sourceInfo.id,
                Active = (path.flags & DISPLAYCONFIG_PATH_FLAGS.DISPLAYCONFIG_PATH_ACTIVE) != 0,
                Available = path.targetInfo.targetAvailable
            });
        }

        return result;
    }

    public static void ApplyTargetSelection(
        HashSet<DisplayTargetKey> enableTargets,
        HashSet<DisplayTargetKey> disableTargets,
        Dictionary<DisplayTargetKey, DisplayPosition>? layoutMap = null)
    {
        GetDisplayConfigBufferSizes(QDC.QDC_ALL_PATHS, out uint pathCount, out uint modeCount);

        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];

        var status = QueryDisplayConfig(
            QDC.QDC_ALL_PATHS,
            ref pathCount,
            paths,
            ref modeCount,
            modes,
            IntPtr.Zero);

        if (status != 0)
            throw new InvalidOperationException($"QueryDisplayConfig failed: {status}");

        // QDC_ALL_PATHS returns every source×target combination.  We need
        // exactly one path per target, and each *enabled* target must use a
        // unique source — otherwise Windows clones them.

        var relevantTargets = new HashSet<DisplayTargetKey>(enableTargets);
        relevantTargets.UnionWith(disableTargets);

        // Group candidate paths by target.
        var pathsByTarget = new Dictionary<DisplayTargetKey, List<int>>();
        for (int i = 0; i < pathCount; i++)
        {
            var key = new DisplayTargetKey(paths[i].targetInfo.adapterId, paths[i].targetInfo.id);
            if (!relevantTargets.Contains(key))
                continue;

            if (!pathsByTarget.ContainsKey(key))
                pathsByTarget[key] = new List<int>();
            pathsByTarget[key].Add(i);
        }

        const uint InvalidIdx = 0xFFFF_FFFF;

        // Track which (adapter, source) pairs are already claimed by enabled
        // targets so that no two share the same source.
        var usedSources = new HashSet<(uint Low, int High, uint SourceId)>();
        var selected = new Dictionary<DisplayTargetKey, DISPLAYCONFIG_PATH_INFO>();

        // ── Pass 1: enabled targets — assign unique sources ──────────────
        foreach (var key in enableTargets)
        {
            if (!pathsByTarget.TryGetValue(key, out var candidates))
                continue;

            int? pick = null;

            // Active path first.
            foreach (var idx in candidates)
            {
                bool active = (paths[idx].flags & DISPLAYCONFIG_PATH_FLAGS.DISPLAYCONFIG_PATH_ACTIVE) != 0;
                var sk = (paths[idx].sourceInfo.adapterId.LowPart,
                          paths[idx].sourceInfo.adapterId.HighPart,
                          paths[idx].sourceInfo.id);
                if (active && !usedSources.Contains(sk))
                {
                    pick = idx;
                    usedSources.Add(sk);
                    break;
                }
            }

            // Fallback: any path with an unused source.
            if (pick == null)
            {
                foreach (var idx in candidates)
                {
                    var sk = (paths[idx].sourceInfo.adapterId.LowPart,
                              paths[idx].sourceInfo.adapterId.HighPart,
                              paths[idx].sourceInfo.id);
                    if (!usedSources.Contains(sk))
                    {
                        pick = idx;
                        usedSources.Add(sk);
                        break;
                    }
                }
            }

            if (pick != null)
            {
                var path = paths[pick.Value];
                path.flags |= DISPLAYCONFIG_PATH_FLAGS.DISPLAYCONFIG_PATH_ACTIVE;
                path.sourceInfo.modeInfoIdx = InvalidIdx;
                path.targetInfo.modeInfoIdx = InvalidIdx;
                selected[key] = path;
            }
        }

        // ── Pass 2: disabled targets — any path will do ──────────────────
        foreach (var key in disableTargets)
        {
            if (selected.ContainsKey(key))
                continue;
            if (!pathsByTarget.TryGetValue(key, out var candidates))
                continue;

            var path = paths[candidates[0]];
            path.flags &= ~DISPLAYCONFIG_PATH_FLAGS.DISPLAYCONFIG_PATH_ACTIVE;
            path.sourceInfo.modeInfoIdx = InvalidIdx;
            path.targetInfo.modeInfoIdx = InvalidIdx;
            selected[key] = path;
        }

        // ── Pass 3: build mode entries from saved layout ─────────────────
        var modeList = new List<DISPLAYCONFIG_MODE_INFO>();
        var finalPaths = new List<DISPLAYCONFIG_PATH_INFO>();

        foreach (var (key, origPath) in selected)
        {
            var p = origPath;
            bool isActive = (p.flags & DISPLAYCONFIG_PATH_FLAGS.DISPLAYCONFIG_PATH_ACTIVE) != 0;

            if (isActive && layoutMap != null && layoutMap.TryGetValue(key, out var pos))
            {
                // Source mode only — positions and resolution.
                // Target mode is intentionally omitted; refresh rates
                // (including VRR) are applied via ChangeDisplaySettingsExW
                // after SetDisplayConfig, because SetDisplayConfig treats
                // explicitly-supplied target modes as fixed-rate.
                p.sourceInfo.modeInfoIdx = (uint)modeList.Count;
                var srcMode = new DISPLAYCONFIG_MODE_INFO
                {
                    infoType = DISPLAYCONFIG_MODE_INFO_TYPE.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE,
                    id = p.sourceInfo.id,
                    adapterId = p.sourceInfo.adapterId
                };
                srcMode.modeInfo.sourceMode = new DISPLAYCONFIG_SOURCE_MODE
                {
                    width = pos.Width ?? 1920,
                    height = pos.Height ?? 1080,
                    pixelFormat = 4, // 32bpp
                    position = new POINTL { x = pos.X, y = pos.Y }
                };
                modeList.Add(srcMode);
            }

            finalPaths.Add(p);
        }

        var pathArray = finalPaths.ToArray();

        if (modeList.Count > 0)
        {
            var modeArray = modeList.ToArray();
            status = SetDisplayConfig(
                (uint)pathArray.Length,
                pathArray,
                (uint)modeArray.Length,
                modeArray,
                SDC.SDC_APPLY |
                SDC.SDC_USE_SUPPLIED_DISPLAY_CONFIG |
                SDC.SDC_SAVE_TO_DATABASE |
                SDC.SDC_ALLOW_CHANGES);
        }
        else
        {
            status = SetDisplayConfig(
                (uint)pathArray.Length,
                pathArray,
                0,
                null,
                SDC.SDC_APPLY |
                SDC.SDC_USE_SUPPLIED_DISPLAY_CONFIG |
                SDC.SDC_SAVE_TO_DATABASE |
                SDC.SDC_ALLOW_CHANGES);
        }

        if (status != 0)
            throw new InvalidOperationException($"SetDisplayConfig failed: {status}");
    }

    /// <summary>
    /// Probes DisplayConfigGetDeviceInfo with various type values to find VRR state.
    /// </summary>
    public static void ProbeDeviceInfo()
    {
        GetDisplayConfigBufferSizes(QDC.QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount);
        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
        var st = QueryDisplayConfig(QDC.QDC_ONLY_ACTIVE_PATHS,
            ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
        if (st != 0) { Console.Error.WriteLine($"QueryDisplayConfig failed: {st}"); return; }

        for (int i = 0; i < pathCount; i++)
        {
            var targetName = GetTargetName(paths[i].targetInfo.adapterId, paths[i].targetInfo.id);
            string friendly = targetName.monitorFriendlyDeviceName ?? "(unknown)";
            Console.WriteLine($"\n=== {friendly} ===");

            // Dump path target info
            var ti = paths[i].targetInfo;
            Console.WriteLine($"  refreshRate: {ti.refreshRate.Numerator}/{ti.refreshRate.Denominator}");
            Console.WriteLine($"  outputTech: {(uint)ti.outputTechnology}");
            Console.WriteLine($"  statusFlags: 0x{ti.statusFlags:X8}");

            // Dump target mode from modes array
            if (ti.modeInfoIdx != 0xFFFFFFFF && ti.modeInfoIdx < modeCount)
            {
                var tm = modes[ti.modeInfoIdx];
                if (tm.infoType == DISPLAYCONFIG_MODE_INFO_TYPE.DISPLAYCONFIG_MODE_INFO_TYPE_TARGET)
                {
                    var sig = tm.modeInfo.targetMode.targetVideoSignalInfo;
                    Console.WriteLine($"  targetMode vSync: {sig.vSyncFreq.Numerator}/{sig.vSyncFreq.Denominator}");
                    Console.WriteLine($"  targetMode videoStandard: 0x{sig.videoStandard:X8}");
                    uint div = (sig.videoStandard >> 16) & 0x3F;
                    Console.WriteLine($"  targetMode vSyncDivider: {div}");
                    double actualHz = (double)sig.vSyncFreq.Numerator / sig.vSyncFreq.Denominator * (div + 1);
                    Console.WriteLine($"  targetMode actualHz: {actualHz:F2}");
                }
            }

            // Probe undocumented DisplayConfigGetDeviceInfo types (3-20)
            var adapterId = paths[i].targetInfo.adapterId;
            var targetId = paths[i].targetInfo.id;
            Console.WriteLine("  --- Probing DeviceInfo types 3..20 ---");
            for (uint infoType = 3; infoType <= 20; infoType++)
            {
                // Allocate a large buffer for the response
                byte[] buffer = new byte[1024];
                // Write header: type(4) + size(4) + adapterId(8) + id(4) = 20 bytes
                BitConverter.GetBytes(infoType).CopyTo(buffer, 0);
                BitConverter.GetBytes((uint)buffer.Length).CopyTo(buffer, 4);
                BitConverter.GetBytes(adapterId.LowPart).CopyTo(buffer, 8);
                BitConverter.GetBytes(adapterId.HighPart).CopyTo(buffer, 12);
                BitConverter.GetBytes(targetId).CopyTo(buffer, 16);

                int result = DisplayConfigGetDeviceInfoRaw(buffer);
                if (result == 0)
                {
                    // Success — dump first 64 bytes after header (20 bytes)
                    Console.Write($"  type={infoType}: OK  data=");
                    for (int b = 20; b < Math.Min(84, buffer.Length); b++)
                        Console.Write($"{buffer[b]:X2} ");
                    Console.WriteLine();
                }
                else
                {
                    Console.WriteLine($"  type={infoType}: err={result}");
                }
            }
        }
    }

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int DisplayConfigGetDeviceInfoRaw(
        [In, Out] byte[] requestPacket);

    /// <summary>
    /// Dumps all DEVMODE entries for active displays (diagnostic).
    /// </summary>
    public static void DumpModes()
    {
        GetDisplayConfigBufferSizes(QDC.QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount);
        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
        var st = QueryDisplayConfig(QDC.QDC_ONLY_ACTIVE_PATHS,
            ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
        if (st != 0) { Console.Error.WriteLine($"QueryDisplayConfig failed: {st}"); return; }

        for (int i = 0; i < pathCount; i++)
        {
            var targetName = GetTargetName(paths[i].targetInfo.adapterId, paths[i].targetInfo.id);
            var sourceName = GetSourceName(paths[i].sourceInfo.adapterId, paths[i].sourceInfo.id);
            string gdiName = sourceName.viewGdiDeviceName;
            string friendly = targetName.monitorFriendlyDeviceName ?? "(unknown)";
            Console.WriteLine($"\n=== {friendly} ({gdiName}) ===");

            // Get current mode
            var cur = new DEVMODE();
            cur.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
            if (EnumDisplaySettingsW(gdiName, 0xFFFFFFFF, ref cur)) // ENUM_CURRENT_SETTINGS
                Console.WriteLine($"  CURRENT: {cur.dmPelsWidth}x{cur.dmPelsHeight} @ {cur.dmDisplayFrequency}Hz  flags=0x{cur.dmDisplayFlags:X}");

            // Enumerate all modes at current resolution
            var dm = new DEVMODE();
            dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
            var seen = new HashSet<string>();
            for (uint m = 0; EnumDisplaySettingsW(gdiName, m, ref dm); m++)
            {
                if (dm.dmPelsWidth == cur.dmPelsWidth && dm.dmPelsHeight == cur.dmPelsHeight)
                {
                    string key = $"{dm.dmPelsWidth}x{dm.dmPelsHeight}@{dm.dmDisplayFrequency} flags=0x{dm.dmDisplayFlags:X}";
                    if (seen.Add(key))
                        Console.WriteLine($"  {key}");
                }
            }

            // Also try EDS_RAWMODE
            Console.WriteLine("  --- EDS_RAWMODE ---");
            seen.Clear();
            dm = new DEVMODE();
            dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
            for (uint m = 0; EnumDisplaySettingsExW(gdiName, m, ref dm, 2); m++) // EDS_RAWMODE = 2
            {
                if (dm.dmPelsWidth == cur.dmPelsWidth && dm.dmPelsHeight == cur.dmPelsHeight)
                {
                    string key = $"{dm.dmPelsWidth}x{dm.dmPelsHeight}@{dm.dmDisplayFrequency} flags=0x{dm.dmDisplayFlags:X}";
                    if (seen.Add(key))
                        Console.WriteLine($"  {key}");
                }
            }
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsExW(
        string deviceName, uint modeNum, ref DEVMODE devMode, uint flags);

    /// <summary>
    /// Sets refresh rates on active displays using ChangeDisplaySettingsExW.
    /// This API correctly handles VRR modes (unlike SetDisplayConfig with
    /// explicit target modes, which treats them as fixed-rate).
    /// </summary>
    public static void SetRefreshRates(Dictionary<DisplayTargetKey, DisplayPosition> layoutMap)
    {
        // Re-query active paths to find the GDI device name for each target.
        GetDisplayConfigBufferSizes(QDC.QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount);
        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
        var st = QueryDisplayConfig(QDC.QDC_ONLY_ACTIVE_PATHS,
            ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
        if (st != 0) return;

        for (int i = 0; i < pathCount; i++)
        {
            var key = new DisplayTargetKey(paths[i].targetInfo.adapterId, paths[i].targetInfo.id);
            if (!layoutMap.TryGetValue(key, out var pos)) continue;
            if (!pos.Width.HasValue || !pos.Height.HasValue) continue;

            // Compute desired refresh rate from saved vSync data.
            uint vSyncNum = pos.VSyncNum ?? 0;
            uint vSyncDen = pos.VSyncDen ?? 1;
            uint vidStd   = pos.VideoStandard ?? 0;
            uint divider  = (vidStd >> 16) & 0x3F;
            // Actual rate = (vSyncNum / vSyncDen) * (divider + 1)
            uint desiredHz = (uint)Math.Round((double)vSyncNum / vSyncDen * (divider + 1));
            if (desiredHz == 0) continue;

            var sourceName = GetSourceName(paths[i].sourceInfo.adapterId, paths[i].sourceInfo.id);
            string gdiName = sourceName.viewGdiDeviceName;
            if (string.IsNullOrEmpty(gdiName)) continue;

            // Enumerate display modes to find a matching one.
            var dm = new DEVMODE();
            dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
            bool found = false;
            for (uint m = 0; EnumDisplaySettingsW(gdiName, m, ref dm); m++)
            {
                if (dm.dmPelsWidth == pos.Width.Value &&
                    dm.dmPelsHeight == pos.Height.Value &&
                    dm.dmDisplayFrequency == desiredHz)
                {
                    found = true;
                    break;
                }
            }
            if (!found) continue;

            // Apply with CDS_UPDATEREGISTRY | CDS_NORESET, then a
            // bare call to propagate. This is how Windows Settings does it.
            dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
            ChangeDisplaySettingsExW(gdiName, ref dm, IntPtr.Zero,
                CDS_UPDATEREGISTRY | CDS_NORESET, IntPtr.Zero);
        }
        // Final propagate call — null device + null devmode applies pending changes
        ChangeDisplaySettingsExW_Propagate(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
    }

    /// <summary>
    /// Sets VRR (BoostRefreshRateMultiplier) in the registry for display
    /// configurations matching the given topology. Only writes to config
    /// keys that contain the VRR display AND do not contain any of the
    /// excluded displays (to avoid touching unrelated topologies).
    /// Requires elevation.
    /// </summary>
    public static void EnableVRR(List<DisplayPosition> layout, List<string> excludeMonitorNames)
    {
        // Query ALL paths to build friendly name → EDID monitor ID map.
        GetDisplayConfigBufferSizes(QDC.QDC_ALL_PATHS, out uint pathCount, out uint modeCount);
        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
        var st = QueryDisplayConfig(QDC.QDC_ALL_PATHS,
            ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
        if (st != 0) return;

        var monitorIds = new Dictionary<string, string>();
        var seen = new HashSet<uint>();
        for (int i = 0; i < pathCount; i++)
        {
            uint tid = paths[i].targetInfo.id;
            if (!seen.Add(tid)) continue;
            try
            {
                var tn = GetTargetName(paths[i].targetInfo.adapterId, paths[i].targetInfo.id);
                string friendly = tn.monitorFriendlyDeviceName ?? "";
                string devPath = tn.monitorDevicePath ?? "";
                var segments = devPath.Split('#');
                if (segments.Length >= 3 && !string.IsNullOrEmpty(friendly) && !monitorIds.ContainsKey(friendly))
                    monitorIds[friendly] = segments[1];
            }
            catch { }
        }

        // Collect VRR entries from layout
        var vrrEntries = new List<(string monitorId, uint boost, uint vSyncNum, uint vSyncDen)>();
        foreach (var pos in layout)
        {
            if (!pos.BoostMultiplier.HasValue || pos.BoostMultiplier.Value <= 1) continue;
            if (monitorIds.TryGetValue(pos.Match, out var monId))
                vrrEntries.Add((monId, pos.BoostMultiplier.Value, pos.VSyncNum ?? 0, pos.VSyncDen ?? 1));
        }
        if (vrrEntries.Count == 0) return;

        // Collect monitor IDs for excluded (disabled) displays
        var excludeIds = new List<string>();
        foreach (var name in excludeMonitorNames)
        {
            // Match by substring, same as the rest of the app
            var match = monitorIds.FirstOrDefault(kv =>
                kv.Key.Contains(name, StringComparison.OrdinalIgnoreCase));
            if (match.Value != null)
                excludeIds.Add(match.Value);
        }

        int written = 0;
        try
        {
            using var configKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Configuration", writable: false);
            if (configKey == null) return;

            foreach (var configName in configKey.GetSubKeyNames())
            {
                // Skip configs that contain any excluded display
                if (excludeIds.Any(id => configName.Contains(id, StringComparison.OrdinalIgnoreCase)))
                    continue;

                foreach (var (monId, boost, vSyncNum, vSyncDen) in vrrEntries)
                {
                    if (!configName.Contains(monId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    using var sub = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                        @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Configuration\" +
                        configName + @"\00\00", writable: true);
                    if (sub == null) continue;

                    sub.SetValue("BoostRefreshRateMultiplier", (int)boost, Microsoft.Win32.RegistryValueKind.DWord);
                    sub.SetValue("VirtualRefreshRate.Numerator", (int)vSyncNum, Microsoft.Win32.RegistryValueKind.DWord);
                    sub.SetValue("VirtualRefreshRate.Denominator", (int)vSyncDen, Microsoft.Win32.RegistryValueKind.DWord);
                    written++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"VRR registry: {ex.Message} (run as admin for VRR support)");
        }

        if (written > 0)
        {
            Console.WriteLine($"Set VRR on {written} config(s).");
            // Force Windows to reapply from the database so VRR takes effect.
            SetDisplayConfig(0, null!, 0, null!,
                SDC.SDC_APPLY | SDC.SDC_USE_DATABASE_CURRENT);
        }
    }

    private const uint DM_PELSWIDTH        = 0x00080000;
    private const uint DM_PELSHEIGHT       = 0x00100000;
    private const uint DM_DISPLAYFREQUENCY = 0x00400000;
    private const uint CDS_UPDATEREGISTRY  = 0x00000001;
    private const uint CDS_NORESET         = 0x10000000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(
        string deviceName, uint modeNum, ref DEVMODE devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(
        string deviceName, ref DEVMODE devMode, IntPtr hwnd,
        uint flags, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "ChangeDisplaySettingsExW")]
    private static extern int ChangeDisplaySettingsExW_Propagate(
        string? deviceName, IntPtr devMode, IntPtr hwnd,
        uint flags, IntPtr lParam);

    /// <summary>
    /// Captures the friendly name and source-mode position of every active display.
    /// </summary>
    public static List<DisplayPosition> GetActivePositions()
    {
        GetDisplayConfigBufferSizes(QDC.QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount);
        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];

        var status = QueryDisplayConfig(
            QDC.QDC_ONLY_ACTIVE_PATHS,
            ref pathCount, paths,
            ref modeCount, modes,
            IntPtr.Zero);

        if (status != 0)
            throw new InvalidOperationException($"QueryDisplayConfig failed: {status}");

        var result = new List<DisplayPosition>();
        for (int i = 0; i < pathCount; i++)
        {
            var name = GetTargetName(paths[i].targetInfo.adapterId, paths[i].targetInfo.id);
            var friendly = name.monitorFriendlyDeviceName ?? "";
            if (string.IsNullOrWhiteSpace(friendly))
                continue;

            var pos = new DisplayPosition { Match = friendly };

            var srcIdx = FindSourceModeIdx(
                paths[i].sourceInfo.adapterId, paths[i].sourceInfo.id,
                modes, modeCount);

            if (srcIdx >= 0)
            {
                ref var sm = ref modes[srcIdx].modeInfo.sourceMode;
                pos.X = sm.position.x;
                pos.Y = sm.position.y;
                pos.Width = sm.width;
                pos.Height = sm.height;
            }

            var tgtIdx = FindTargetModeIdx(
                paths[i].targetInfo.adapterId, paths[i].targetInfo.id,
                modes, modeCount);

            if (tgtIdx >= 0)
            {
                ref var sig = ref modes[tgtIdx].modeInfo.targetMode.targetVideoSignalInfo;
                pos.PixelRate = sig.pixelRate;
                pos.HSyncNum = sig.hSyncFreq.Numerator;
                pos.HSyncDen = sig.hSyncFreq.Denominator;
                pos.VSyncNum = sig.vSyncFreq.Numerator;
                pos.VSyncDen = sig.vSyncFreq.Denominator;
                pos.ActiveWidth = sig.activeSize.cx;
                pos.ActiveHeight = sig.activeSize.cy;
                pos.TotalWidth = sig.totalSize.cx;
                pos.TotalHeight = sig.totalSize.cy;
                pos.VideoStandard = sig.videoStandard;
                pos.ScanLineOrdering = (uint)sig.scanLineOrdering;
            }

            result.Add(pos);
        }

        // Derive VRR boost multiplier from the videoStandard divider.
        // If bits 16-21 contain a divider > 0, VRR is active and
        // boost = divider + 1 (typically 2 for 120Hz VRR at 60Hz base).
        foreach (var pos in result)
        {
            if (pos.VideoStandard.HasValue)
            {
                uint divider = (pos.VideoStandard.Value >> 16) & 0x3F;
                if (divider > 0)
                    pos.BoostMultiplier = divider + 1;
            }
        }

        return result;
    }

    /// <summary>
    /// Restores exact display positions from a saved layout.
    /// </summary>
    public static void ArrangeDisplays(List<DisplayPosition> layout)
    {
        GetDisplayConfigBufferSizes(QDC.QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount);
        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];

        var status = QueryDisplayConfig(
            QDC.QDC_ONLY_ACTIVE_PATHS,
            ref pathCount, paths,
            ref modeCount, modes,
            IntPtr.Zero);

        if (status != 0)
            throw new InvalidOperationException($"QueryDisplayConfig failed: {status}");

        bool changed = false;

        for (int i = 0; i < pathCount; i++)
        {
            var name = GetTargetName(paths[i].targetInfo.adapterId, paths[i].targetInfo.id);
            var friendly = name.monitorFriendlyDeviceName ?? "";

            // Find matching layout entry.
            var pos = layout.FirstOrDefault(l =>
                friendly.Contains(l.Match, StringComparison.OrdinalIgnoreCase));

            if (pos == null)
                continue;

            // ── Source mode: position + resolution ───────────────────────
            var srcIdx = FindSourceModeIdx(
                paths[i].sourceInfo.adapterId, paths[i].sourceInfo.id,
                modes, modeCount);

            if (srcIdx >= 0)
            {
                ref var sm = ref modes[srcIdx].modeInfo.sourceMode;
                if (sm.position.x != pos.X || sm.position.y != pos.Y)
                {
                    sm.position.x = pos.X;
                    sm.position.y = pos.Y;
                    changed = true;
                }
                if (pos.Width.HasValue && sm.width != pos.Width.Value)
                {
                    sm.width = pos.Width.Value;
                    changed = true;
                }
                if (pos.Height.HasValue && sm.height != pos.Height.Value)
                {
                    sm.height = pos.Height.Value;
                    changed = true;
                }
            }

            // ── Target mode: refresh rate + signal info ──────────────────
            if (pos.PixelRate.HasValue)
            {
                var tgtIdx = FindTargetModeIdx(
                    paths[i].targetInfo.adapterId, paths[i].targetInfo.id,
                    modes, modeCount);

                if (tgtIdx >= 0)
                {
                    ref var sig = ref modes[tgtIdx].modeInfo.targetMode.targetVideoSignalInfo;
                    sig.pixelRate = pos.PixelRate.Value;
                    sig.hSyncFreq.Numerator = pos.HSyncNum!.Value;
                    sig.hSyncFreq.Denominator = pos.HSyncDen!.Value;
                    sig.vSyncFreq.Numerator = pos.VSyncNum!.Value;
                    sig.vSyncFreq.Denominator = pos.VSyncDen!.Value;
                    sig.activeSize.cx = pos.ActiveWidth!.Value;
                    sig.activeSize.cy = pos.ActiveHeight!.Value;
                    sig.totalSize.cx = pos.TotalWidth!.Value;
                    sig.totalSize.cy = pos.TotalHeight!.Value;
                    sig.videoStandard = pos.VideoStandard!.Value;
                    sig.scanLineOrdering = (DISPLAYCONFIG_SCANLINE_ORDERING)pos.ScanLineOrdering!.Value;
                    changed = true;
                }
            }
        }

        if (!changed)
            return;

        status = SetDisplayConfig(
            pathCount, paths,
            modeCount, modes,
            SDC.SDC_APPLY |
            SDC.SDC_USE_SUPPLIED_DISPLAY_CONFIG |
            SDC.SDC_SAVE_TO_DATABASE |
            SDC.SDC_ALLOW_CHANGES);

        if (status != 0)
            throw new InvalidOperationException($"SetDisplayConfig (arrange) failed: {status}");
    }

    public static void SetPrimaryDisplay(string nameMatch)
    {
        // Query only active paths so mode entries are populated.
        GetDisplayConfigBufferSizes(QDC.QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount);

        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];

        var status = QueryDisplayConfig(
            QDC.QDC_ONLY_ACTIVE_PATHS,
            ref pathCount, paths,
            ref modeCount, modes,
            IntPtr.Zero);

        if (status != 0)
            throw new InvalidOperationException($"QueryDisplayConfig failed: {status}");

        // Find the source id/adapter for the display that should become primary.
        uint primarySourceId = uint.MaxValue;
        LUID primaryAdapter = default;

        for (int i = 0; i < pathCount; i++)
        {
            var name = GetTargetName(paths[i].targetInfo.adapterId, paths[i].targetInfo.id);
            if (name.monitorFriendlyDeviceName?.Contains(nameMatch, StringComparison.OrdinalIgnoreCase) == true)
            {
                primarySourceId = paths[i].sourceInfo.id;
                primaryAdapter  = paths[i].sourceInfo.adapterId;
                break;
            }
        }

        if (primarySourceId == uint.MaxValue)
            throw new InvalidOperationException($"Primary display '{nameMatch}' is not active.");

        // Find its source mode entry.
        int idx = FindSourceModeIdx(primaryAdapter, primarySourceId, modes, modeCount);

        if (idx == -1)
            return; // No source mode found — nothing to shift.

        int dx = -modes[idx].modeInfo.sourceMode.position.x;
        int dy = -modes[idx].modeInfo.sourceMode.position.y;

        if (dx == 0 && dy == 0)
            return; // Already primary.

        // Shift every source mode so the chosen display lands at (0,0).
        for (int i = 0; i < modeCount; i++)
        {
            if (modes[i].infoType == DISPLAYCONFIG_MODE_INFO_TYPE.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE)
            {
                modes[i].modeInfo.sourceMode.position.x += dx;
                modes[i].modeInfo.sourceMode.position.y += dy;
            }
        }

        status = SetDisplayConfig(
            pathCount, paths,
            modeCount, modes,
            SDC.SDC_APPLY |
            SDC.SDC_USE_SUPPLIED_DISPLAY_CONFIG |
            SDC.SDC_SAVE_TO_DATABASE |
            SDC.SDC_ALLOW_CHANGES);

        if (status != 0)
            throw new InvalidOperationException($"SetDisplayConfig (set primary) failed: {status}");
    }

    private static int FindSourceModeIdx(
        LUID adapterId, uint sourceId,
        DISPLAYCONFIG_MODE_INFO[] modes, uint modeCount)
    {
        for (int i = 0; i < modeCount; i++)
        {
            if (modes[i].infoType == DISPLAYCONFIG_MODE_INFO_TYPE.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE &&
                modes[i].id == sourceId &&
                modes[i].adapterId.LowPart  == adapterId.LowPart &&
                modes[i].adapterId.HighPart == adapterId.HighPart)
                return i;
        }
        return -1;
    }

    private static int FindTargetModeIdx(
        LUID adapterId, uint targetId,
        DISPLAYCONFIG_MODE_INFO[] modes, uint modeCount)
    {
        for (int i = 0; i < modeCount; i++)
        {
            if (modes[i].infoType == DISPLAYCONFIG_MODE_INFO_TYPE.DISPLAYCONFIG_MODE_INFO_TYPE_TARGET &&
                modes[i].id == targetId &&
                modes[i].adapterId.LowPart  == adapterId.LowPart &&
                modes[i].adapterId.HighPart == adapterId.HighPart)
                return i;
        }
        return -1;
    }

    private static DISPLAYCONFIG_TARGET_DEVICE_NAME GetTargetName(LUID adapterId, uint targetId)
    {
        var packet = new DISPLAYCONFIG_TARGET_DEVICE_NAME
        {
            header =
            {
                type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                adapterId = adapterId,
                id = targetId
            }
        };

        int s = DisplayConfigGetDeviceInfo(ref packet);
        if (s != 0)
            throw new InvalidOperationException($"DisplayConfigGetDeviceInfo(GET_TARGET_NAME) failed: {s}");

        return packet;
    }

    private static DISPLAYCONFIG_SOURCE_DEVICE_NAME GetSourceName(LUID adapterId, uint sourceId)
    {
        var packet = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
        {
            header =
            {
                type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                adapterId = adapterId,
                id = sourceId
            }
        };

        int s = DisplayConfigGetDeviceInfo(ref packet);
        if (s != 0)
            throw new InvalidOperationException($"DisplayConfigGetDeviceInfo(GET_SOURCE_NAME) failed: {s}");

        return packet;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(
        QDC flags,
        out uint numPathArrayElements,
        out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        QDC flags,
        ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(
        uint numPathArrayElements,
        [In] DISPLAYCONFIG_PATH_INFO[] pathArray,
        uint numModeInfoArrayElements,
        [In] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
        SDC flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_DEVICE_NAME requestPacket);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);
}

// ── Data types ────────────────────────────────────────────────────────────────

internal sealed class DisplayInfo
{
    public string FriendlyName { get; set; } = "";
    public string DevicePath { get; set; } = "";
    public LUID AdapterId { get; set; }
    public uint TargetId { get; set; }
    public uint SourceId { get; set; }
    public bool Active { get; set; }
    public bool Available { get; set; }
    public DisplayTargetKey TargetKey => new(AdapterId, TargetId);
}

internal readonly record struct DisplayTargetKey(LUID AdapterId, uint TargetId);

[StructLayout(LayoutKind.Sequential)]
internal struct LUID
{
    public uint LowPart;
    public int HighPart;
}

[Flags]
internal enum DISPLAYCONFIG_PATH_FLAGS : uint
{
    DISPLAYCONFIG_PATH_ACTIVE = 0x00000001
}

[Flags]
internal enum QDC : uint
{
    QDC_ALL_PATHS          = 0x00000001,
    QDC_ONLY_ACTIVE_PATHS  = 0x00000002
}

[Flags]
internal enum SDC : uint
{
    SDC_TOPOLOGY_INTERNAL        = 0x00000001,
    SDC_TOPOLOGY_CLONE           = 0x00000002,
    SDC_TOPOLOGY_EXTEND          = 0x00000004,
    SDC_TOPOLOGY_EXTERNAL        = 0x00000008,
    SDC_USE_SUPPLIED_DISPLAY_CONFIG = 0x00000020,
    SDC_APPLY                    = 0x00000080,
    SDC_SAVE_TO_DATABASE         = 0x00000200,
    SDC_USE_DATABASE_CURRENT     = 0x0000000F,
    SDC_ALLOW_CHANGES            = 0x00000400
}

internal enum DISPLAYCONFIG_DEVICE_INFO_TYPE : uint
{
    DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1,
    DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME = 2
}

[StructLayout(LayoutKind.Sequential)]
internal struct DISPLAYCONFIG_RATIONAL
{
    public uint Numerator;
    public uint Denominator;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DISPLAYCONFIG_2DREGION
{
    public uint cx;
    public uint cy;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DISPLAYCONFIG_VIDEO_SIGNAL_INFO
{
    public ulong pixelRate;
    public DISPLAYCONFIG_RATIONAL hSyncFreq;
    public DISPLAYCONFIG_RATIONAL vSyncFreq;
    public DISPLAYCONFIG_2DREGION activeSize;
    public DISPLAYCONFIG_2DREGION totalSize;
    public uint videoStandard;
    public DISPLAYCONFIG_SCANLINE_ORDERING scanLineOrdering;
}

internal enum DISPLAYCONFIG_SCANLINE_ORDERING : uint
{
    DISPLAYCONFIG_SCANLINE_ORDERING_UNSPECIFIED = 0
}

[StructLayout(LayoutKind.Sequential)]
internal struct DISPLAYCONFIG_PATH_SOURCE_INFO
{
    public LUID adapterId;
    public uint id;
    public uint modeInfoIdx;
    public uint statusFlags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DISPLAYCONFIG_PATH_TARGET_INFO
{
    public LUID adapterId;
    public uint id;
    public uint modeInfoIdx;
    public DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY outputTechnology;
    public DISPLAYCONFIG_ROTATION rotation;
    public DISPLAYCONFIG_SCALING scaling;
    public DISPLAYCONFIG_RATIONAL refreshRate;
    public DISPLAYCONFIG_SCANLINE_ORDERING scanLineOrdering;
    [MarshalAs(UnmanagedType.Bool)]
    public bool targetAvailable;
    public uint statusFlags;
}

internal enum DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY : uint
{
    DISPLAYCONFIG_OUTPUT_TECHNOLOGY_OTHER = 0xFFFFFFFF
}

internal enum DISPLAYCONFIG_ROTATION : uint
{
    DISPLAYCONFIG_ROTATION_IDENTITY = 1
}

internal enum DISPLAYCONFIG_SCALING : uint
{
    DISPLAYCONFIG_SCALING_IDENTITY = 1
}

[StructLayout(LayoutKind.Sequential)]
internal struct DISPLAYCONFIG_PATH_INFO
{
    public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
    public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
    public DISPLAYCONFIG_PATH_FLAGS flags;
}

internal enum DISPLAYCONFIG_MODE_INFO_TYPE : uint
{
    DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE = 1,
    DISPLAYCONFIG_MODE_INFO_TYPE_TARGET = 2
}

[StructLayout(LayoutKind.Explicit)]
internal struct DISPLAYCONFIG_MODE_INFO_UNION
{
    [FieldOffset(0)] public DISPLAYCONFIG_TARGET_MODE targetMode;
    [FieldOffset(0)] public DISPLAYCONFIG_SOURCE_MODE sourceMode;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DISPLAYCONFIG_MODE_INFO
{
    public DISPLAYCONFIG_MODE_INFO_TYPE infoType;
    public uint id;
    public LUID adapterId;
    public DISPLAYCONFIG_MODE_INFO_UNION modeInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DISPLAYCONFIG_TARGET_MODE
{
    public DISPLAYCONFIG_VIDEO_SIGNAL_INFO targetVideoSignalInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DISPLAYCONFIG_SOURCE_MODE
{
    public uint width;
    public uint height;
    public uint pixelFormat;
    public POINTL position;
}

[StructLayout(LayoutKind.Sequential)]
internal struct POINTL
{
    public int x;
    public int y;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DISPLAYCONFIG_DEVICE_INFO_HEADER
{
    public DISPLAYCONFIG_DEVICE_INFO_TYPE type;
    public uint size;
    public LUID adapterId;
    public uint id;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
{
    public DISPLAYCONFIG_DEVICE_INFO_HEADER header;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
    public string viewGdiDeviceName;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct DISPLAYCONFIG_TARGET_DEVICE_NAME_FLAGS
{
    public uint value;
}

internal enum DISPLAYCONFIG_TARGET_DEVICE_NAME_FLAGS_VALUE : uint
{
    FriendlyNameFromEdid = 0x1
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct DISPLAYCONFIG_TARGET_DEVICE_NAME
{
    public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
    public DISPLAYCONFIG_TARGET_DEVICE_NAME_FLAGS flags;
    public DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY outputTechnology;
    public ushort edidManufactureId;
    public ushort edidProductCodeId;
    public uint connectorInstance;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
    public string monitorFriendlyDeviceName;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
    public string monitorDevicePath;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct DEVMODE
{
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
    public string dmDeviceName;
    public ushort dmSpecVersion;
    public ushort dmDriverVersion;
    public ushort dmSize;
    public ushort dmDriverExtra;
    public uint dmFields;
    // Position union — we use individual fields
    public int dmPositionX;
    public int dmPositionY;
    public uint dmDisplayOrientation;
    public uint dmDisplayFixedOutput;
    public short dmColor;
    public short dmDuplex;
    public short dmYResolution;
    public short dmTTOption;
    public short dmCollate;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
    public string dmFormName;
    public ushort dmLogPixels;
    public uint dmBitsPerPel;
    public uint dmPelsWidth;
    public uint dmPelsHeight;
    public uint dmDisplayFlags;
    public uint dmDisplayFrequency;
    public uint dmICMMethod;
    public uint dmICMIntent;
    public uint dmMediaType;
    public uint dmDitherType;
    public uint dmReserved1;
    public uint dmReserved2;
    public uint dmPanningWidth;
    public uint dmPanningHeight;
}
