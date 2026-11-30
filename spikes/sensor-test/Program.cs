// Throwaway test: list what the sensor library can read on this PC, and what it costs.
// Writes its report to the file given as the first argument, because a run started with
// administrator rights opens in its own window and its output can't be captured otherwise.
using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using LibreHardwareMonitor.Hardware;

var outPath = args.Length > 0 ? args[0] : "sensor-report.txt";
var report = new StringBuilder();
bool admin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
report.AppendLine($"Run at {DateTime.Now:yyyy-MM-dd HH:mm:ss}, administrator: {admin}");

try
{
    var clock = Stopwatch.StartNew();
    var computer = new Computer
    {
        IsCpuEnabled = true,
        IsGpuEnabled = true,
        IsMemoryEnabled = true,
        IsMotherboardEnabled = true,
    };
    computer.Open();
    report.AppendLine($"Opening the library took {clock.ElapsedMilliseconds} ms");

    // Some readings only appear on the second refresh.
    var refresh = new RefreshVisitor();
    computer.Accept(refresh);
    Thread.Sleep(1500);
    clock.Restart();
    computer.Accept(refresh);
    report.AppendLine($"One refresh of everything took {clock.ElapsedMilliseconds} ms");
    report.AppendLine();

    foreach (var hardware in computer.Hardware) Describe(hardware, "");
    computer.Close();
}
catch (Exception e)
{
    report.AppendLine("FAILED: " + e);
}

using (var me = Process.GetCurrentProcess())
{
    report.AppendLine();
    report.AppendLine($"This test's own memory: working set {me.WorkingSet64 / 1048576.0:0.0} MB, private {me.PrivateMemorySize64 / 1048576.0:0.0} MB");
}

File.WriteAllText(outPath, report.ToString());
Console.Write(report.ToString());

void Describe(IHardware hardware, string indent)
{
    report.AppendLine($"{indent}[{hardware.HardwareType}] {hardware.Name}");
    var sensors = hardware.Sensors.OrderBy(s => s.SensorType).ThenBy(s => s.Index).ToList();

    // Per-thread loads are counted rather than listed, to keep the report readable.
    int threadLoads = sensors.Count(s => s.SensorType == SensorType.Load && s.Name.StartsWith("CPU Core #"));
    if (threadLoads > 0) report.AppendLine($"{indent}  Load         per-thread readings: {threadLoads}");

    foreach (var s in sensors)
    {
        bool listed = s.SensorType is SensorType.Temperature or SensorType.Fan or SensorType.Power or SensorType.Control or SensorType.SmallData or SensorType.Data
            || (s.SensorType == SensorType.Load && !s.Name.StartsWith("CPU Core #"));
        if (!listed) continue;
        string value = s.Value.HasValue ? s.Value.Value.ToString("0.0") : "no value";
        report.AppendLine($"{indent}  {s.SensorType,-12} {s.Name,-36} {value}");
    }
    foreach (var sub in hardware.SubHardware) Describe(sub, indent + "    ");
}

sealed class RefreshVisitor : IVisitor
{
    public void VisitComputer(IComputer computer) => computer.Traverse(this);
    public void VisitHardware(IHardware hardware)
    {
        hardware.Update();
        foreach (var sub in hardware.SubHardware) sub.Accept(this);
    }
    public void VisitSensor(ISensor sensor) { }
    public void VisitParameter(IParameter parameter) { }
}
