namespace Lurkout.Engine;

/// <summary>
/// One moment's worth of numbers, handed from the engine to the screen. Immutable, so the
/// screen can never see a half-updated set. A null means "this PC, or this run, cannot tell us".
/// </summary>
sealed record Readings(
    string CpuName,
    double? CpuTemp,          // °C; null without administrator rights
    double CpuLoad,           // % of the whole processor
    double[] CoreLoads,       // % per core (the busier of each core's two threads)
    double? CpuPeak,          // highest temperature since the panel started
    string GpuName,
    double? GpuTemp,
    double GpuLoad,
    double? GpuPowerWatts,
    double GpuFanPercent,
    double? GpuPeak,
    double VramUsedGb,
    double VramTotalGb,
    double RamUsedGb,
    double RamTotalGb,
    double DiskFreeGb,
    double DiskTotalGb,
    double NetDownMbps,
    double NetUpMbps,
    bool IsAdmin,
    double RefreshMs,         // how long reading the sensors took
    string RefreshDetail,     // where that time went, for tuning
    double PanelMemoryMb,     // the panel's own footprint, so it stays honest
    double PanelCpuPercent);
