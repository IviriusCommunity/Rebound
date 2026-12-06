# Distribution builds

Run **Rebound production** in Actions > Run workflow. No inputs or Secrets are
required. It invokes the same build as pull requests and pushes, on one Windows
runner: update versions, build the About/Launcher/Run hooks, sign the five app
bundles and the Hub, then publish the x64 and ARM64 installers.

The entire run uses one self-signed `CN=Ivirius Community` certificate. Only its
public `.cer` is embedded in the installer, alongside the Hub bundle. The private
key stays on the runner and is removed when the build ends. A new certificate is
created for each run. The installer keeps its CurrentUser/TrustedPeople mechanism.
The Menus hook remains disabled until it is production ready.

Download `Rebound-Installer-x64` or `Rebound-Installer-ARM64` from the workflow run;
each contains one native executable. `Rebound-Hub` contains its bundle and public
certificate, and `Rebound-Forge-assets` contains the component bundles and hooks.
Artifacts are retained for 14 days. Publishing never runs the installer.

For the same build locally, run `./build/Build.ps1`. Prerequisites: Visual Studio
2026 with MSVC x64/ARM64 and the Windows 26100 SDK, CMake, Ninja and .NET 10.
MSBuild must be on PATH and the CommunityToolkit Labs feed configured as in
`.github/steps/setup_build/action.yml`. Individual package builds accept a
`-CertificateThumbprint` from CurrentUser/My through `build/Build-CIPackage.ps1`.
