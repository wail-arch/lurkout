# Third-party notices

Lurkout is built on the work below. Each part keeps its own licence; none of it was modified.

## Shipped with Lurkout

| Part | Version | Licence | Source |
|---|---|---|---|
| PresentMon (`tools\PresentMon.exe`), the frame counter, by Intel | 2.2.0 | MIT, full text in `tools\PresentMon-LICENSE.txt` | https://github.com/GameTechDev/PresentMon |
| LibreHardwareMonitorLib, reads temperatures, loads, fans and power | 0.9.6 | MPL-2.0 | https://github.com/LibreHardwareMonitor/LibreHardwareMonitor |
| DiskInfoToolkit (used by LibreHardwareMonitorLib) | 1.1.2 | MPL-2.0 | https://github.com/Blacktempel/DiskInfoToolkit |
| RAMSPDToolkit-NDD (used by LibreHardwareMonitorLib) | 1.4.2 | MPL-2.0 | https://github.com/Blacktempel/RAMSPDToolkit |
| BlackSharp.Core (used by the two above) | 1.0.7 | MPL-2.0 | https://github.com/Blacktempel/BlackSharp |
| HidSharp (used by LibreHardwareMonitorLib), by James F. Bellinger | 2.6.4 | Apache-2.0 | https://software.seekye.com/hidsharp |
| Mono.Posix.NETStandard (used by LibreHardwareMonitorLib) | 1.0.0 | MIT | https://github.com/mono/mono |
| .NET runtime, WPF, System.Management, System.IO.Ports, System.IO.FileSystem.AccessControl, by Microsoft | 10 | MIT | https://github.com/dotnet/runtime, https://github.com/dotnet/wpf |

The MPL-2.0 parts are used unchanged, as published on NuGet. Their source code is at the links
above, and the licence text is at https://www.mozilla.org/MPL/2.0/.

The Apache-2.0 licence text is at https://www.apache.org/licenses/LICENSE-2.0.

## Used when present, not shipped

- **PawnIO**, the signed driver that lets Windows programs read CPU temperature, by namazso
  (https://pawnio.eu/). Not shipped with Lurkout: when you press Install in Setup, Lurkout
  downloads the official installer from PawnIO's own download link and runs it, after checking
  it is signed by namazso.
- **SteelSeries GG / Sonar.** Lurkout talks to Sonar's local interface on your PC. SteelSeries
  does not publish or support that interface, and Lurkout is not affiliated with SteelSeries.
- **Claude Code** (Anthropic) and **Codex** (OpenAI). Lurkout reads what they report on your PC.
  It is not affiliated with either company.
