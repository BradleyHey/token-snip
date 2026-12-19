namespace TokenSnip.Core.Models;

public sealed record CompactionOptions
{
    public int Compactness { get; init; } = 55;
    public AppLayoutKind LayoutOverride { get; init; } = AppLayoutKind.Auto;
    public OutputMode Mode { get; init; } = OutputMode.CompactImage;
    public bool CollapseEmptyBands { get; init; } = true;
    public bool TrimLayoutChrome { get; init; } = true;
    public bool ProtectAlertsAndVisuals { get; init; } = true;
    public bool SnapToAiTileBoundaries { get; init; } = true;
    public bool EnhanceTextContrast { get; init; } = true;
    public bool AutoRedactSecrets { get; init; } = false;
    public IReadOnlyDictionary<string, RegionOverride>? RegionOverrides { get; init; }

    public static CompactionOptions FromPreset(CompactionPreset preset, OutputMode mode = OutputMode.CompactImage)
        => preset switch
        {
            CompactionPreset.Light => new CompactionOptions
            {
                Compactness = 25,
                Mode = mode,
                CollapseEmptyBands = true,
                TrimLayoutChrome = false,
                ProtectAlertsAndVisuals = true,
                SnapToAiTileBoundaries = true,
                EnhanceTextContrast = false
            },
            CompactionPreset.Balanced => new CompactionOptions
            {
                Compactness = 55,
                Mode = mode,
                CollapseEmptyBands = true,
                TrimLayoutChrome = true,
                ProtectAlertsAndVisuals = true,
                SnapToAiTileBoundaries = true,
                EnhanceTextContrast = true
            },
            CompactionPreset.Aggressive => new CompactionOptions
            {
                Compactness = 80,
                Mode = mode,
                CollapseEmptyBands = true,
                TrimLayoutChrome = true,
                ProtectAlertsAndVisuals = true,
                SnapToAiTileBoundaries = true,
                EnhanceTextContrast = true
            },
            CompactionPreset.Focus => new CompactionOptions
            {
                Compactness = 95,
                Mode = mode,
                CollapseEmptyBands = true,
                TrimLayoutChrome = true,
                ProtectAlertsAndVisuals = true,
                SnapToAiTileBoundaries = true,
                EnhanceTextContrast = true
            },
            _ => new CompactionOptions { Mode = mode }
        };
}
