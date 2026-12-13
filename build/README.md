# Distribution builds

Run **Rebound production** in Actions > Run workflow. No inputs or Secrets are
required. It invokes the same build as pull requests and pushes, on one Windows
runner: update versions, build the About/Launcher/Run hooks, sign the five app
bundles and the Hub, then publish the x64 and ARM64 installers.

The entire run signs from one password-protected, temporary PFX containing a
self-signed `CN=Ivirius Community` certificate. The password is passed to MSBuild
through its environment. The Hub's public `.cer` is embedded in the installer,
alongside the Hub bundle. The PFX and private key are removed when the build ends.
A new certificate is created for each run. The installer requests administrator
access to import the Hub certificate into LocalMachine/TrustedPeople before
opening App Installer in the requesting user's session.
The Menus hook remains disabled until it is production ready.

The workflow also tests real x64 deployment: CurrentUser-only trust must fail,
the native installer's certificate helper must establish LocalMachine trust, and
all six bundles must install successfully. Test packages and trust are removed
afterwards. This smoke test requires an administrator and a clean account.

Download `Rebound-Installer-x64` or `Rebound-Installer-ARM64` from the workflow run;
each contains one native executable with its architecture-matched Hub bundle.
`Rebound-Hub` contains the per-architecture Hub bundles and public certificate, and
`Rebound-Forge-assets` contains the per-architecture component bundles and hooks.
Artifacts are retained for 14 days. The smoke test invokes the certificate helper
without opening the interactive installer.

For the same build locally, run `./build/Build.ps1`. Prerequisites: Visual Studio
2026 with MSVC x64/ARM64 and the Windows 26100 SDK, CMake, Ninja, PowerShell 7 and .NET 10.
MSBuild must be on PATH and the CommunityToolkit Labs feed configured as in
`.github/steps/setup_build/action.yml`. Individual package builds accept a
`-CertificatePath` pointing to the shared PFX through `build/Build-CIPackage.ps1`,
with its password in the `PackageCertificatePassword` environment variable.
