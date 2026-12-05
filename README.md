<p align="center">
  <img src="assets/lurkout-256.png" width="128" height="128" alt="Lurkout's icon: a little lurker with big cyan eyes peeking over a ledge">
</p>

<h1 align="center">Lurkout</h1>

<p align="center">A watchful panel for small secondary screens on Windows,<br>like a 13–16" portable monitor next to your main one.</p>

While you game or code on your main screen, Lurkout sits on the small one and keeps an eye on:

- **CPU and GPU**: temperature first, then load, power and fan; memory and video memory.
- **Frame rate** of the game in front: the live number, and the 1% and 0.1% lows that show stutter.
- **Claude and Codex**: what each session is doing, which ones are waiting for you, and how much
  of your 5-hour and weekly limits is used.
- **Audio** (SteelSeries Sonar): the mixer's sliders, and a mic mute that really mutes, everywhere.
  Ctrl+Alt+M mutes and unmutes from inside a game.

It is a native Windows app, built to stay out of the way: about 60–70 MB of memory, well under
1% of the CPU, nothing injected into games, and about 0.1 MB an hour written to disk. Its
16:10 layout scales to fit whatever screen it is on.

## Get it

1. Download `Lurkout-<version>-win-x64.zip` from the Releases page and unzip it anywhere
   (for example `Documents\Lurkout`).
2. Open `Lurkout.exe`. Nothing else needs installing: .NET is packed inside.

Windows may say it "protected your PC", because Lurkout is new and not signed by a company.
Choose **More info**, then **Run anyway**.

## First start: the Setup card

Lurkout opens a Setup card listing what it uses on your PC. Each line says whether it is ready,
and has a button when Lurkout can fix it. Nothing changes until you press a button.

| Line | What it is for | The button |
|---|---|---|
| Administrator rights | Windows only shares CPU temperature and power with them. | Restarts Lurkout with them (Windows asks). |
| Start with Windows | Opens Lurkout when you sign in, with administrator rights, without a prompt each time. | Turns it on or off (Windows asks once). |
| CPU temperature driver | PawnIO, the small signed driver tools like this use to read CPU temperature. | Downloads PawnIO's official installer, runs it only if it is signed by PawnIO's author, then restarts Lurkout. |
| Frame counter | PresentMon, Intel's frame counter. It comes with Lurkout. | – |
| Claude | A small add-on in Claude that reports sessions and limits to Lurkout. | Installs it for you. |
| Codex | Nothing to set up: Lurkout reads Codex's own files. | – |
| SteelSeries Sonar | The Audio tile works with Sonar for now. | – |

The card comes back any time from the **Setup** button at the top. It turns amber when something
needs a look.

## Using it

- Drag the window to the side screen and press **F11** for full screen.
- In full screen, clicking the panel does not take focus from your game.
- **Esc**, or a double-click on the top bar, leaves full screen.
- Lurkout remembers the screen you left it on, and whether it was full screen, and opens there
  next time. If that screen is not plugged in, it opens as an ordinary window on your main screen.
- Windows' HDR shortcut (**Win+Alt+B**) switches every screen that can do HDR. Lurkout switches the
  side screen it is on straight back, so only your main screen goes HDR. The side screen blinks once.
- **Ctrl+Alt+M** mutes and unmutes your mic from anywhere.
- Lurkout has an icon by the clock (Windows may first put it behind the **^** arrow; drag it
  out to keep it in view). It turns red while your mic is muted, shows temperatures when you
  point at it, and brings the panel back on a click. Right-click it for the menu.
- Closing the window keeps Lurkout running in that icon. To stop it, right-click the icon and
  choose **Quit Lurkout**.

## What stays on your PC

Everything. Lurkout reads your hardware, Windows' frame records, Codex's files and Sonar's mixer,
all on this PC. The Claude add-on only talks to Lurkout at `127.0.0.1` (this same PC) and sends
short labels, never your prompts or files.

The one time Lurkout goes on the internet is when you press **Install** on the CPU temperature
driver line: it downloads PawnIO from the link on PawnIO's own site
(`github.com/namazso/PawnIO.Setup`), sending nothing about you.

Lurkout keeps its log and settings in `%LOCALAPPDATA%\Lurkout`: a few small files, with the log
capped at 256 KB.

## Removing it

1. In Setup, turn **Start with Windows** off.
2. Quit Lurkout (right-click its icon by the clock), then delete its folder, and
   `%LOCALAPPDATA%\Lurkout`.
3. If you connected Claude: run `claude plugin uninstall lurkout-bridge@lurkout`, then
   `claude plugin marketplace remove lurkout`.

PawnIO, if you installed it, is removed from Windows' **Installed apps** like any other program.

## Build it yourself

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet run --project src\Lurkout -c Release
```

To make the portable folder and zip in `dist\`:

```powershell
powershell -ExecutionPolicy Bypass -File build\publish.ps1
```

`assets\make-icon.ps1` rebuilds the icon from `assets\lurkout-icon.svg`.

## Credits and licence

Built on LibreHardwareMonitor and Intel's PresentMon, among others; see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Lurkout is not affiliated with SteelSeries,
Anthropic, OpenAI, NVIDIA, AMD or Intel.

Lurkout itself is under the MIT licence ([LICENSE](LICENSE)). The parts it is built on keep
their own licences, listed in the notices.
