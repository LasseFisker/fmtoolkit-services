# FM26 Live Data C# PoC

This is a small, dependency-free Windows PoC for confirming that an external C# program can read live data from a running Football Manager 26 process.

It uses the least version-sensitive approach: read-only process-memory scanning. It does **not** inject code, patch the game, write memory, bypass protection, or require knowledge of FM26's internal class layout. It looks for exact text in both UTF-8 and UTF-16, which is enough to prove that currently loaded game data can be observed externally.

The PoC also inspects the FM26 installation and reports whether the game appears to use Unity Mono or IL2CPP. A separate BepInEx plugin reads player names directly from FM26's live Unity UI objects without OCR or screenshot processing.

## Requirements

- Windows 10 or Windows 11, 64-bit
- Football Manager 26 installed locally
- [.NET 8 SDK (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)

No NuGet packages or other dependencies are required.

Check the SDK installation in PowerShell:

```powershell
dotnet --info
```

The output must list a version under `NET SDKs installed`. Having only a `.NET runtime` is not enough to build the project.

## Build

From this repository's root:

```powershell
dotnet restore .\FmLivePoc\FmLivePoc.csproj
dotnet build .\FmLivePoc\FmLivePoc.csproj -c Release
```

The executable will be at:

```text
FmLivePoc\bin\Release\net8.0-windows\FmLivePoc.exe
```

You can also run commands without building separately:

```powershell
dotnet run --project .\FmLivePoc\FmLivePoc.csproj -- --help
```

## 1. Inspect the Unity installation

Find the FM26 installation directory. In Steam, open the game's **Properties**, select **Installed Files**, then choose **Browse**.

Run:

```powershell
dotnet run --project .\FmLivePoc\FmLivePoc.csproj -- inspect "C:\Program Files (x86)\Steam\steamapps\common\Football Manager 26"
```

Expected outcomes:

- `Backend: IL2CPP` when `GameAssembly.dll` and `global-metadata.dat` are present.
- `Backend: Mono/managed Unity` when a managed `Assembly-CSharp.dll` is present.
- `Unity detected, scripting backend not identified` when only `UnityPlayer.dll` is found.

Paths differ between Steam, Epic, Xbox/Game Pass, and custom library locations. Always pass the actual folder opened by the launcher.

## 2. Prove live process access

1. Start FM26 and load a save.
2. Open a screen containing a distinctive player, club, or competition name.
3. Keep that screen open.
4. In PowerShell, scan for the exact text, including accents and spacing:

```powershell
dotnet run --project .\FmLivePoc\FmLivePoc.csproj -- scan --process fm --text "Viktor Gyokeres"
```

If the FM executable is not named `fm.exe`, omit `--process fm` to try automatic detection, or get its PID from Task Manager and use:

```powershell
dotnet run --project .\FmLivePoc\FmLivePoc.csproj -- scan --process 12345 --text "FC Copenhagen"
```

A successful result looks like:

```text
Process: fm (PID 12345)
Needle: FC Copenhagen
Readable data scanned: 742.3 MiB
Hits: 2
  UTF-16  0x1A2B3C4D
  UTF-8   0x2B3C4D5E
```

The addresses are expected to change between runs. One or more hits prove that the separate C# process can observe data currently loaded by FM26.

### Watch continuously

```powershell
dotnet run --project .\FmLivePoc\FmLivePoc.csproj -- watch --process fm --text "FC Copenhagen" --interval 5
```

Navigate away from and back to the relevant screen. The hit count may change as Unity loads and releases objects. Press `Ctrl+C` to stop.

## 3. Export player names from the current FM26 table

`FmScreenPlayers` is a BepInEx IL2CPP plugin. It finds FM26's live Unity UI Toolkit element named `playertable`, traverses the instantiated rows under `View`, and reads the text from each player-name cell. It does not inspect screenshots or use OCR. The console app communicates with it through a local request file so the export can be started from PowerShell.

This exports the rows currently instantiated by the active table. In a virtualized list, that normally means the rows visible on screen rather than every off-screen row in the underlying result set.

### Requirements

- BepInEx 6 IL2CPP installed in the FM26 directory
- Generated assemblies under `BepInEx\interop`
- .NET 8 SDK for building; restore downloads the .NET 6 reference pack used by BepInEx

Your FM26 installation already met the first two requirements when this PoC was created.

### Build

For the detected Steam installation:

```powershell
dotnet restore .\FmScreenPlayers\FmScreenPlayers.csproj
dotnet build .\FmScreenPlayers\FmScreenPlayers.csproj -c Release
```

For a different FM26 location:

```powershell
dotnet build .\FmScreenPlayers\FmScreenPlayers.csproj -c Release `
  /p:FM26Dir="E:\Games\Football Manager 26"
```

The plugin DLL is created at:

```text
FmScreenPlayers\bin\Release\net6.0\FmScreenPlayers.dll
```

Copy it into its own folder below `Football Manager 26\BepInEx\plugins`, then restart FM26. For example:

```powershell
$destination = "D:\Program Files (x86)\Steam\steamapps\common\Football Manager 26\BepInEx\plugins\FmScreenPlayers"
New-Item -ItemType Directory -Force $destination
Copy-Item .\FmScreenPlayers\bin\Release\net6.0\FmScreenPlayers.dll $destination
```

### Use from PowerShell

1. Start FM26 after installing the plugin.
2. Open a squad, shortlist, or player-search screen containing a player table.
3. From this repository's root, run:

```powershell
dotnet run --project .\FmLivePoc\FmLivePoc.csproj -- screen-export
```

FM can retain a squad table behind the shortlist screen. Target the shortlist explicitly with:

```powershell
dotnet run --project .\FmLivePoc\FmLivePoc.csproj -- screen-export `
  --table shortlist `
  --output .\shortlist.json
```

This waits for the in-game plugin and writes `players.json` in the current directory. From the repository root, that is `D:\Coding\fmlive_poc\players.json`.

Example output:

```json
{
  "requestId": "3ef8c9963153484c88cc15b85583e6cf",
  "generatedAtUtc": "2026-06-22T14:30:00.0000000Z",
  "count": 1,
  "columns": [
    { "index": 3, "key": "Player", "header": "Player" },
    { "index": 4, "key": "Position", "header": "Position" }
  ],
  "players": [
    {
      "Player": "Kyle Seymour",
      "Position": "GK"
    }
  ]
}
```

Choose another path or allow more response time with:

```powershell
dotnet run --project .\FmLivePoc\FmLivePoc.csproj -- screen-export `
  --output .\exports\squad.json `
  --timeout 60
```

`Ctrl+Shift+N` remains available as an in-game fallback. It writes a timestamped JSON file under `Documents\Sports Interactive\Football Manager 2026`.

Every header discovered in the live table is listed under `columns` and used as a property in each `players` object. Blank or duplicate headers receive stable generated keys such as `column_0` or `Form_2`. Values are strings so FM's displayed formatting is retained, including appearances such as `42 (6)` and unavailable ratings shown as `-`. Icon-only cells may be empty when FM exposes no text or tooltip for the icon.

If no names are produced, confirm the log contains `FM Screen Players 1.6.0 loaded`. The plugin recognizes the standard `playertable` and also discovers shortlist tables from their column-header and row-view structure. A non-standard skin may still restructure those elements, in which case the plugin must be adjusted for that UI tree.

## 4. Python HTTP API PoC

The `python-poc` server calls the bridge directly and exposes the returned JSON over HTTP. It uses only Python's standard library; no `pip install` step is required.

Start it from the repository root:

```powershell
python .\python-poc\server.py
```

With FM26 running and a supported player table open, request an export:

```powershell
Invoke-RestMethod http://127.0.0.1:8765/api/fm/current-screen
```

Endpoints:

- `GET /api/fm/current-screen` requests a fresh in-game export and returns its JSON.
- `GET /api/fm/current-screen?table=shortlist` targets the shortlist table explicitly.
- `GET /api/fm/current-screen?timeout=60` changes the bridge timeout, from 1 to 120 seconds.
- `GET /health` checks that the Python server is running without contacting FM26.

The server listens only on `127.0.0.1` by default and adds permissive CORS headers for local frontend development. Use `--host` and `--port` to override the listener, for example `python .\python-poc\server.py --port 9000`.

## 5. Create a custom shortlist view

Plugin 1.6.0 can resolve the friendly labels from FM's live Add Column menu and ask FM to create a custom shortlist view. Open the shortlist screen, then run:

```powershell
python .\python-poc\create_view.py `
  --name "Attacking Analysis" `
  --columns "Goals, Assists, Shots, Finishing, Off the Ball, Technique, Pace, Acceleration" `
  --output .\attacking-view-result.json
```

The view is added to FM's custom-view selector. The result JSON records the resolved internal column IDs and FM's export payload. Automatic wrapping of that payload into the binary `.fmf` archive is still experimental; until it is validated, use FM's **Export View** command to create the shareable `.fmf` file.

## Troubleshooting

### No running process found

Open Task Manager, select the **Details** tab, locate FM26, and pass either its executable name without `.exe` or its PID to `--process`.

### Access denied

First confirm FM26 and PowerShell run under the same Windows account. If FM26 was launched as administrator, start PowerShell as administrator too. The PoC itself requests only `PROCESS_QUERY_INFORMATION` and `PROCESS_VM_READ`.

### Zero matches

- Use text that is visible after loading a save, not a short generic word.
- Match capitalization, spaces, punctuation, and accented characters exactly.
- Try another distinctive player or club name.
- Increase the scan budget: `--max-mb 2048`.
- Keep the relevant game screen open during the scan.

Some Unity UI systems store transformed, localized, or fragmented text. A zero result for one phrase does not prove process reading failed; try several distinctive strings.

### Scan takes too long

Reduce the budget with `--max-mb 512`. The default is 1024 MiB of readable committed memory and at most 20 hits.

## What this proves, and what it does not

This PoC proves a stable baseline: external, read-only access to live FM26 process data without depending on a particular Unity scripting backend or game patch.

It does not yet identify fields such as player ID, attributes, contract, or current match statistics. Structured extraction requires a version-specific second stage:

- **IL2CPP:** map types and fields from `global-metadata.dat` plus `GameAssembly.dll`, then follow validated object layouts.
- **Mono:** inspect managed assemblies and use known managed types, ideally through a narrowly scoped read-only Unity plugin.

Game updates can change all structured layouts, so the `inspect` output and the exact FM26 build version should be recorded before implementing that stage.

Use this only with your own local game process and review the game's EULA and platform rules before distributing tooling built on top of it.
