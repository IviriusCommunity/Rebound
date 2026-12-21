# Distribution builds

Rebound builds from one entry point (`build/Build.ps1`) supporting three targets:

1. **Easy local EXE installer build** (single command, host architecture only, no tracked file changes)
2. **EXE installer distribution** (signed `x64` and `ARM64` `Rebound.Installer.exe`)
3. **Microsoft Store upload bundle** (unsigned multi-arch `x64|ARM64` `Rebound.Hub.msixupload` for Partner Center)

## Quick local EXE installer build

From any PowerShell prompt on Windows (no Developer Prompt or pre-created `.pfx` needed):

```powershell
./build/Build.ps1 -Local
```

This auto-locates `msbuild.exe` via `vswhere`, builds only your host architecture (`x64` or `ARM64`), skips `Update-Versions.ps1` so tracked files stay clean, generates temporary signing certificates, and outputs:

- `artifacts/local/installer/<arch>/Rebound.Installer.exe`

Prerequisites: Visual Studio 2026 (or 2022) with MSVC C++ tools for your architecture and the Windows 26100 SDK, CMake, Ninja, PowerShell 7, and .NET 10.

## Full distribution build (EXE installers + Microsoft Store `.msixupload`)

```powershell
./build/Build.ps1 -Target All -Platform All
```

Or build only the Microsoft Store `.msixupload`:

```powershell
./build/Build.ps1 -Target Store -Platform All
```

Optional overrides (or GitHub repository variables `REBOUND_STORE_IDENTITY_NAME`, `REBOUND_STORE_PUBLISHER`, `REBOUND_STORE_PUBLISHER_DISPLAY_NAME`) apply only to the Store build. The project generates a Store manifest in its intermediate directory without modifying the local source manifest.

## Package identities and signing

- **Local Rebound Hub** uses `Rebound.Hub` / `CN=Ivirius Community` (`Rebound.Hub_rcz2tbwv5qzb8`). `Build.ps1` signs it with a temporary PFX matching that publisher and embeds its bundle and matching `.cer` in the installer. Component signing certificates remain separate, as before.
- **Store Rebound Hub** keeps the Partner Center identity `464IviriusCompany.45256B36D156E` / `CN=91E1A7C5-C41F-4993-AD44-EB2CF692BD6B` (`464IviriusCompany.45256B36D156E_cv97sgq4v3516`). Store builds are unsigned uploads for Partner Center signing, with separate intermediate and output directories.
- **Component packages** (`Rebound.About`, `Rebound.ControlPanel`, `Rebound.Cleanup`, `Rebound.ServiceHost`, `Rebound.Shell`) stay on `CN=Ivirius Community`. Each bundle exports its matching `.cer` into `Modding/Packages/<arch>/` for `CertificateCog`.

Control Panel checks the local and Store package families independently. Each Hub card launches `rebound-hub:` with its corresponding target package family. Other Hub launchers use `rebound-hub:` with the user's Windows protocol association (or its app chooser). The local installer does not remove or migrate a Hub with the Store identity, including earlier sideload builds that used that identity. Both editions still manage the same machine-wide Rebound mods and services.

Direct project builds write packages to `AppPackages/Local/` or `AppPackages/Store/`. CI continues to use an isolated package directory for each invocation.

## CI verification

Run **Rebound production** in Actions > Run workflow (no Secrets required). CI runs:
- DLL lifecycle tests (`tests/Rebound.Injection.Tests`)
- `./build/Build.ps1 -Target All -Platform All`
- `./build/Test-DistributionInstallation.ps1` (verifies CurrentUser trust fails, `Rebound.Installer.exe --trust-certificate` trusts only the Hub cert, sub-apps require their own `.cer` in `LocalMachine/TrustedPeople`, all 6 bundles deploy cleanly, and `Rebound.Hub.msixupload` contains both `x64` and `arm64` slices with all 5 arch-matched sub-app bundles and `.cer` files)

Artifacts uploaded (14-day retention):
- `Rebound-Installer-x64` (`Rebound.Installer.exe`)
- `Rebound-Installer-ARM64` (`Rebound.Installer.exe`)
- `Rebound-Hub-Store` (`Rebound.Hub.msixupload`)
- `Rebound-Hub` (per-arch sideload bundles + `.cer`)
- `Rebound-Forge-assets` (per-arch component bundles, `.cer` files, and native hooks)
