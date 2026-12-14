# Rookie Sideloader (AndroidSideloader)

![GitHub last commit](https://img.shields.io/github/last-commit/nerdunit/androidsideloader)
![GitHub release (latest by date)](https://img.shields.io/github/v/release/nerdunit/androidsideloader)
[![Downloads](https://img.shields.io/github/downloads/nerdunit/androidsideloader/total.svg)](https://github.com/nerdunit/androidsideloader/releases)
![Issues](https://img.shields.io/github/issues/nerdunit/androidsideloader)

**Rookie Sideloader** (also known as **Rookie** or **RSL**) is a free, open-source, general-purpose Android sideloading tool for Windows. It provides a user-friendly interface for installing, managing, and updating Android applications on your devices — with a particular focus on standalone VR headsets such as Meta Quest.

Rookie is a legitimate, legal tool built around standard Android Debug Bridge (ADB) functionality. It does not modify, crack, or bypass any software protections. Intended use cases include developer testing, installing applications not available through official storefronts, personal backups, and managing your own app libraries. Users are solely responsible for ensuring that their use of this tool complies with all applicable laws and the terms of service of their devices.

## Features

- **Online & Offline Modes** — On first launch, a startup dialog lets you choose how to operate:
  - **Online Mode** — Connect to a remote library using a public config or your own rclone config file. Configs can be loaded from a local file, a URL, or pasted directly.
  - **Offline / Local Library Mode** — Point Rookie at a local directory of APKs and OBBs. It scans the folder, calculates sizes, fetches version codes, and caches results — no server required.
- **Gallery & List Views** — Browse apps in a visual gallery with adjustable tile sizes or a detailed sortable list. Both views support search, filters (Installed, Update Available, Downloaded, Ahead of List), favorites, one-click install and one-click uninstall.
- **Drag & Drop Installation** — Drag APK files or folders directly onto Rookie to install them to your device.
- **Download Queue** — Queue multiple downloads with real-time progress, bandwidth limiting, and the option to resume interrupted transfers.
- **Device Management** — Detect and switch between multiple connected Android devices, monitor connection status, and run custom ADB commands.
- **Backup & Restore** — Create and restore save states of installed applications.
- **YouTube Trailers** — Preview app trailers directly inside Rookie.
- **Automatic Updates** — Rookie checks for new versions on startup and can update itself from GitHub Releases.

## Download

Grab the latest release from the [Releases](https://github.com/nerdunit/androidsideloader/releases) page.

## Important Notes

> **Antivirus False Positives** — Some antivirus software may flag Rookie due to its use of ADB, archive extraction, and runtime downloads. Both the Sideloader and the Sideloader Launcher are fully open source — you can inspect and build the code yourself.

> **Folder Placement** — Rookie must be extracted to an unprotected folder on your drive. We recommend `C:\RSL\Rookie`. **Do not** use protected or cloud-synced paths such as `C:\Users\Desktop`, `C:\Program Files`, OneDrive, or Google Drive. Rookie manages its own working directory and may clean up files within it — do not place it in a folder that contains other important files.

## Build Instructions

This project is built with C# / WinForms targeting **.NET Framework 4.8**.

1. Clone this repository.
2. Install the [.NET Framework 4.8 Developer Pack](https://dotnet.microsoft.com/download/dotnet-framework) if you don't already have it.
3. Open `AndroidSideloader.sln` in Visual Studio 2022 or later.

   > **Note:** If the build fails due to `packages.config`, migrate to PackageReference by right-clicking **References** in Solution Explorer and selecting **Migrate packages.config to PackageReference**.

4. Build the solution (`Ctrl + Shift + B`).
5. Run the application.

### Building with the API key (public mirror support)

Building directly from Visual Studio works for general development, but the public mirror feature requires an API key that must be embedded at compile time. Without it the app builds and runs normally — the mirror just won't be available.

To produce a build with the key embedded, use `build.cmd` instead:

1. Create a `.env` file in the project root:
   ```
   API_KEY=your-key-here
   ```
2. Run `build.cmd` (optionally pass `debug` as the first argument for a Debug build).

The script writes the key into `Properties\ApiKey.cs` before building, then scrubs it back to the empty placeholder immediately after — so the key is never left on disk or committed to source control.

## Contributing

We welcome contributions from the community. Please fork the repository, branch from the newest beta branch, make your changes, and submit a pull request.

## License

Rookie Sideloader is distributed under the **GNU General Public License v3.0** — any derivative work must also be made available as open source. See the [LICENSE](LICENSE) file for full details.

## Credits

The Quest APK Renamer integration adapts package ID validation, package-reference classification, Android manifest component handling, and expansion-file naming algorithms from [Quest APK Renamer](https://github.com/NotYetFound/Quest-APK-Renamer) by NotYetFound, licensed under the MIT License. The optional older-firmware patch uses a pinned, SHA-256-verified Oculus platform loader from [Event Horizon](https://github.com/veygax/eventhorizon) by Evan Lambert, also MIT licensed. Attribution and license texts are included in [QuestApkRenamer.NOTICES.txt](QuestApkRenamer.NOTICES.txt).

The build automatically bundles pinned Apktool 3.0.3 and Uber APK Signer 1.3.0 (Apache License 2.0), plus an Eclipse Temurin 21.0.12+8 Windows x64 runtime (GNU General Public License v2 with the Classpath Exception). The optional firmware loader patch is bundled as well. Distribution builds place these verified tools beside the application in `QuestApkRenamer/tools`, keeping them offline-ready without enlarging the main executable. Notices, sources, and SHA-256 hashes are listed in [QuestApkRenamer.NOTICES.txt](QuestApkRenamer.NOTICES.txt).
