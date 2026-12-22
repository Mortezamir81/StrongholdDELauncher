# Stronghold Legends Definitive Launcher

A lightweight, pure **WPF (`.NET 8`)** Windows launcher and delta updater with an RTL Persian UI, zero WebView2 dependency, Zstd-compressed SHA-256 deduplicated downloads, Ed25519 manifest verification, self-updates, and an integrated release/packaging pipeline.

> **Disclaimer:** This repository contains **only** the launcher, shared core library, and publisher CLI source code. It does **not** include copyrighted game files, private signing keys, or the private server backend (`AppUpdaterApi`).

## Features

- **Pure WPF (`.NET 8`)** — Fast native rendering with embedded `Vazirmatn` fonts, custom titlebar, RTL Persian layout, and no WebView2 runtime required (targets Windows 7–11 where `.NET 8` runs).
- **Resumable Delta Download Engine** — SHA-256 content-addressed deduplication, Zstd compression/decompression, parallel downloads, pause/resume persistence, live speed & byte progress, and orphan staging cleanup.
- **Cryptographic Integrity** — Verifies signed game manifests with **Ed25519** (`BouncyCastle.Cryptography`) using an embedded public key.
- **Optional & Mandatory Updates** — Supports both optional and blocking mandatory updates for both the game and the launcher itself, with aggregated release notes modal.
- **Hardware-Aware Game Configuration** — Detects CPU instruction tier (`AVX-512` / `AVX2` / `SSE2`) and provides a dedicated Game Settings modal (language, HUD overlay, AI difficulty, multiplayer settings).
- **Before / After Comparison Slider** — Interactive comparison viewer with smooth image loading and fullscreen preview.
- **Support Tickets** — RTL chat-style support ticket interface with Shamsi (Persian) timestamps in the user's local timezone.
- **Automated Packaging** — One-click `Release_Manager.bat` builds a self-contained `win-x64` ZIP and (when Inno Setup 6 is installed) a per-user `Setup.exe`.

## Solution Structure

- `StrongholdLauncher/` — WPF desktop client (`net8.0-windows`, `StrongholdLegendsLauncher.exe`).
- `StrongholdLauncher.Core/` — Shared models, SHA-256 hashing, path safety guards, Ed25519 signer/verifier, and Zstd helper (`net8.0`).
- `StrongholdLauncher.Publisher/` — CLI tool (`keygen`, `publish`, `pack-launcher`) for building signed game manifests and launcher self-update packages (`net8.0`).
- `Release_Manager.bat` & `release.ps1` — Automated interactive/CLI release manager.
- `installer.iss` — Inno Setup 6 script for building the self-contained Windows installer.
- `release.config.example.json` — Template for local publishing paths (copy to `release.config.json`, which is gitignored).

## Prerequisites

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (Windows)
- Optional: [Inno Setup 6](https://jrsoftware.org/isinfo.php) (auto-detected by `release.ps1` to generate `Setup.exe`)

## Quick Start (Build & Run)

```powershell
dotnet build StrongholdLauncher.sln -c Release
dotnet run --project StrongholdLauncher/StrongholdLauncher.csproj
```

To build a self-contained `win-x64` release package (no `.NET 8 Runtime` needed for end-users):

```powershell
.\Release_Manager.bat
# Choose [1] Build Initial Launcher Package
```

Option `[1]` works without any extra config. Outputs are written to `dist/` (gitignored).

## Publishing Updates (Maintainers)

1. Copy `release.config.example.json` to `release.config.json` (gitignored).
2. Fill in your local `gameSourceDir`, `apiRootDir`, `gameRepoSubPath`, `privateKeyPath`, optional `cacheBuilderPath`, and `serverDisplayUrl`.
3. Never commit `release.config.json` or any `*.private.key` file.
4. Run `Release_Manager.bat` and choose `[2]` (launcher update) or `[3]` (signed game release/delta).

### Generating an Ed25519 Keypair

```powershell
dotnet run --project StrongholdLauncher.Publisher -c Release -- keygen --out C:\Keys\MyLauncher
```

Store `release.private.key` offline and never publish it. Update the embedded public key in `StrongholdLauncher/Services/ApiClient.cs` (and `StrongholdLauncher.Core/Models/ManifestModels.cs`) to match your own keypair if forking.

## Notes on Assets & Third-Party Libraries

- **Fonts:** `Vazirmatn` (`StrongholdLauncher/Resources/Fonts/`) is licensed under the SIL Open Font License 1.1.
- **Libraries:** `BouncyCastle.Cryptography` (MIT) and `ZstdSharp.Port` (MIT).
- **Banner Image:** `StrongholdLauncher/Resources/hero_bg.jpg` is a promotional screenshot used for the launcher banner; replace it with your own artwork if republishing a fork.
- **Code Signing:** Release builds are currently unsigned, so Windows SmartScreen may display an "unknown publisher" prompt until code-signed or reputation is established.

## License

This project's source code is licensed under the [MIT License](LICENSE).
