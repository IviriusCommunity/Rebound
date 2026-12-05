# Distribution CI

`Rebound distribution` runs on relevant pushes and pull requests and supports
manual dispatch. It builds the four native hook scripts for x64 and ARM64 and
reuses `rebound-about.yml` to sign and bundle About, Control Panel, Disk Cleanup,
ServiceHost and Shell. The Hub job downloads these artifacts into Forge assets
before packaging the Hub. Installer jobs embed the Hub and public certificates
and publish Native AOT executables for x64 and ARM64.

Artifacts (retained for 14 days):

- `forge-native-hooks`: `Modding/DLLs/*.dll`.
- `forge-Rebound.<app>`: `Modding/Packages/<app>.msixbundle` and `.cer`.
- `forge-Rebound.Hub`: `Rebound.Hub.msixbundle`, `Rebound.Hub.cer`, and the
  component certificates in `Certificates/`.
- `Rebound-Installer-x64` / `Rebound-Installer-ARM64`: one installer executable.

The package workflow can still be dispatched independently to build About.
CI uses temporary self-signed code-signing certificates, matching each manifest's
Publisher. It never uploads private keys. The installer retains its existing
CurrentUser/TrustedPeople trust mechanism and also trusts the embedded component
certificates, since separately signed components otherwise lack a trusted signer.
Production releases need a stable signing identity; these CI certificates change
between runs. CI packages preserve existing application identities and runtime
dependencies. Publishing does not install or launch the installer.

Local prerequisites: Visual Studio 2026 with MSVC x64/ARM64, the Windows 26100 SDK,
CMake, Ninja and .NET 10. Put MSBuild on PATH and configure the CommunityToolkit
Labs NuGet feed as in `.github/steps/setup_build/action.yml`. Native builds use
`build/Build-DLLs.ps1`; package staging uses `build/Build-CIPackage.ps1`; after
staging the Hub artifact under `eng/Rebound.Installer`, use
`build/Publish-Installer.ps1 -Platform x64` (or `ARM64`).
