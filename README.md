# NAM File Previewer

Windows desktop app for auditioning Neural Amp Modeler (`.nam`) profiles with live guitar monitoring.

**Target machine:** Marshall’s DESKTOP-E7D8QFS (VOX 30) with PreSonus **AudioBox 96** ASIO.

## Stack

| Layer | Package / tech |
| --- | --- |
| UI | WPF (`net9.0-windows`) — dark teal / brass look inspired by [ultrarig.app](https://ultrarig.app) (Big Shoulders Display + Public Sans) |
| NAM | [NAudio.Nam](https://www.nuget.org/packages/NAudio.Nam/) 3.4.0-preview.2 (A2-Lite/Full, A1 WaveNet, LSTM) |
| ASIO | [NAudio.Asio](https://www.nuget.org/packages/NAudio.Asio/) `AsioDevice.InitDuplex` |
| Fallback | NAudio.Wasapi shared capture → process → playback |

No Visual Studio C++ Build Tools or Python required for this MVP.

## Requirements

- Windows 10/11
- [.NET 9 SDK](https://dotnet.microsoft.com/download) (or newer SDK that can target `net9.0-windows`)
- PreSonus AudioBox ASIO drivers installed (this machine already has `AudioBox ASIO Driver`)
- Guitar into AudioBox instrument input; speakers/headphones on the same interface

## Build & run

```powershell
cd "E:\Development\NamFile-Previewer\Nam-File-Previewer"
dotnet build src\NamFilePreviewer\NamFilePreviewer.csproj -c Release
dotnet run --project src\NamFilePreviewer\NamFilePreviewer.csproj -c Release
```

Or open `NamFilePreviewer.sln` in Visual Studio / Cursor C# Dev Kit and F5.

## Sharing (no SDK on the other PC)

Self-contained **win-x64** folder publish — recipients do **not** need the .NET SDK or runtime installed. Prefer a **folder** publish over single-file for this WPF + audio app (more reliable with native WPF bits).

```powershell
cd "E:\Development\NamFile-Previewer\Nam-File-Previewer"

dotnet publish src\NamFilePreviewer\NamFilePreviewer.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=false `
  -p:PublishReadyToRun=true `
  -o publish\win-x64

# Optional zip of that folder:
Compress-Archive -Path publish\win-x64\* -DestinationPath publish\NamFilePreviewer-win-x64.zip -Force
```

**Output lands at:**

| Artifact | Path |
| --- | --- |
| Run folder | `E:\Development\NamFile-Previewer\Nam-File-Previewer\publish\win-x64\` |
| Exe | `…\publish\win-x64\NamFilePreviewer.exe` |
| Zip (if created) | `…\publish\NamFilePreviewer-win-x64.zip` |
| MSI installer | `…\publish\msi\NamFilePreviewer-<version>-win-x64.msi` |

Recipients: unzip → run `NamFilePreviewer.exe` on **64-bit Windows 10/11**, or install via the MSI (Start Menu shortcut + Add/Remove Programs).

### MSI installer (WiX)

Requires [.NET SDK](https://dotnet.microsoft.com/download) and the **WiX** .NET tool once:

```powershell
dotnet tool install --global wix --version 5.0.2
```

Build publish + MSI in one step:

```powershell
cd "E:\Development\NamFile-Previewer\Nam-File-Previewer"
.\build-msi.ps1 -Version 1.0.0
```

Reuse an existing `publish\win-x64` folder (skip publish):

```powershell
.\build-msi.ps1 -Version 1.0.0 -SkipPublish
```

| What | Detail |
| --- | --- |
| Output | `publish\msi\NamFilePreviewer-<version>-win-x64.msi` only (~48 MB) |
| UI | WiX **WixUI_Minimal** — welcome/license → progress → finish |
| Install location | `Program Files\NAM File Previewer\` |
| Start Menu | **NAM File Previewer** |
| Uninstall | Settings → Apps → **NAM File Previewer**, or `msiexec /x <msi>` |
| Upgrade | Keep the same `UpgradeCode` in `installer\Package.wxs`; bump `-Version` (e.g. `1.0.1`) and rebuild — the new MSI removes the prior install |

Installer sources live under `installer\` (`NamFilePreviewer.Installer.wixproj`, `Package.wxs`, `License.rtf`).

### What they still need on the machine

| Need | Notes |
| --- | --- |
| **.NET SDK / runtime** | **Not required** (bundled in the folder, ~140 MB). |
| **ASIO interface drivers** | Required only for ASIO mode (e.g. PreSonus AudioBox ASIO). Install the vendor’s Windows driver. Without ASIO, **WASAPI** still works with built-in Windows audio. |
| **VC++ redistributable** | Usually **not** an extra step for this app: self-contained .NET includes its native bits; ASIO comes from the **soundcard driver’s** installer (which typically brings any VC++ bits that driver needs). If a machine is stripped bare and ASIO fails to load oddly, install [VC++ 2015–2022 x64](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist) — uncommon for normal Windows PCs. |

Optional single-file (larger first-run extract; folder preferred):

```powershell
dotnet publish src\NamFilePreviewer\NamFilePreviewer.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
  -o publish\win-x64-single
```

## Using it

1. **Browse…** to a **root** folder. The app recursively finds every `.nam` under it and lists each as a **relative path** from that root (so same names in different subfolders stay distinct).
2. Leave **ASIO** selected. The driver combo prefers **AudioBox ASIO Driver**.
3. Confirm input channel (usually 0 for instrument) and output L/R.
4. Click **Start monitoring**.
5. Click a `.nam` in the list to hot-swap (load happens off the audio thread).
6. Optional: switch **Model quality** between A2-Full (1.0) and A2-Lite (0.0).
7. **Match loudness metadata** (default **on**): when a `.nam` includes trainer `loudness`, apply makeup gain ≈ `−18 − loudness` dB so swaps/cycling stay more even. Missing metadata → unity. Turn **off** for raw capture levels.
8. **Guitar sample / loop**
   - **Stop** live monitoring (and cycling) first — recording is blocked while audio is running.
   - **Record sample** / **Stop record** (auto-stops at **30 s** max) from the current ASIO/WASAPI input. **Trim quiet head/tail** (default **on**) drops near-silence at both ends (tiny pads + short fades); turn off to keep the full take.
   - On finalize, the clip is written as mono float WAV `last-guitar-sample.wav` under a `samples` folder next to the exe when writable, otherwise `%LocalAppData%\NamFilePreviewer\samples`. That file is auto-loaded on next startup.
   - **Start loop playback** (beside Start monitoring) feeds that DI loop into NAM instead of live input (short crossfade at the loop point).
   - Shared **Stop** ends both live monitoring and loop playback.
   - Click, auto-cycle, hot-swap, and loudness match work in both live and loop modes.
9. **Auto-cycle:** **Start cycling** from the current selection (or the first item if none). Advances forward and **wraps to the top**.
   - **Live monitoring:** uses **Seconds per profile** (2–15 s, default 10).
   - **Sample loop playback:** ignores the seconds timer — advances to the next `.nam` after the guitar sample plays **once**, then repeats.
   - Uses the same load/hot-swap path as a click. Starts audio automatically if needed (keeps current live/loop mode). **Stop** ends audio and cycling.

### AudioBox / ASIO notes

- Prefer the vendor **AudioBox ASIO Driver**, not WASAPI or ASIO4ALL, for lowest latency.
- Close other apps that may exclusive-lock the AudioBox (DAWs, other ASIO hosts).
- Set the interface sample rate to **48 kHz** in the PreSonus control panel when possible — most NAM captures are 48 kHz. `NamProcessor` does not resample; the app requests 48 kHz (or the loaded model’s rate) from ASIO.
- If ASIO start fails (device busy / disconnected), switch to **WASAPI** as a higher-latency fallback, or free the AudioBox and retry ASIO.
- Amp-only captures without a cabinet IR will sound harsh; cab IR is out of MVP scope.

## Project layout

```
nam-file-previewer/
  NamFilePreviewer.sln
  README.md
  src/NamFilePreviewer/
    MainWindow.xaml(.cs)     # folder list + device UI
    Audio/
      AsioMonitorEngine.cs   # duplex NAM monitoring
      WasapiMonitorEngine.cs # shared WASAPI fallback
      DeviceEnumeration.cs   # AudioBox preference
```

## Git

Path: `E:\Development\NamFile-Previewer\Nam-File-Previewer`

**Use this branch for the real app:**

```powershell
git checkout cursor/nam-file-previewer-mvp-4364
# or: git checkout main   # local alias of the same tip
```

### If GitHub looks empty / “broken”

Attaching an empty GitHub repo created **two unrelated histories**:

| Branch | What it is |
| --- | --- |
| `cursor/nam-file-previewer-mvp-4364` / local `main` | Full NAM File Previewer (WPF + src) — **this is the real work** |
| `master` / `origin/master` | GitHub’s template “Initial commit” (LICENSE + stub README only) — **not** the app |

There is no shared merge-base between them. Checking out `master` makes the project look gone; switch back to the feature/`main` branch above.

`origin` → `https://github.com/binraider/NameFilePreviewer.git`. The real commits are on `origin/cursor/nam-file-previewer-mvp-4364`. On GitHub, set the **default branch** to that (or push local `main` and make it default) so the repo homepage shows the app — no force-push required.

## What’s working vs missing

**Working (MVP)**

- Root folder picker + recursive `.nam` scan (relative paths in the list)
- Click to load / hot-swap `NamProcessor`
- Auto-cycle audition (live: 2–15 s timer; loop: one sample pass per `.nam`; wraps; auto-starts if needed)
- Optional loudness matching from `.nam` metadata (`gain_dB ≈ −18 − loudness`; default on)
- Guitar sample record (max 30 s) + seamless loop playback through NAM
- ASIO duplex monitoring with AudioBox preference
- WASAPI shared fallback
- A2 quality size (Lite vs Full)

**Not in MVP**

- Cabinet IR chain, EQ, gate
- Installer / signing
- Exclusive-mode WASAPI polish / WasapiRecorder migration

## License notes

App code: use freely for Marshall’s project. NAudio.* packages are MIT. NAM Core ports inside NAudio.Nam are MIT (Steven Atkinson). ASIO is a trademark of Steinberg — this app only consumes installed drivers.
