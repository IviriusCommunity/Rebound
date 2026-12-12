# DLL registration and lifecycle checks

Run the filesystem suite on Windows with the .NET 10 SDK, from the repository root:

```powershell
dotnet run --project tests/Rebound.Injection.Tests -c Release -p:Platform=x64 -- . --filesystem-only
```

This mode needs no native build, elevation, installed Rebound packages or desktop.
It uses opaque test data instead of executable DLLs, and never starts an injector.
CI runs these checks before building the distribution.

The 16 checks cover duplicate filesystem notifications, unchanged content,
metadata replacement, invalid metadata, rename/removal, failed startup recovery
and shutdown when a lease file is locked. Results are written beneath
`artifacts/injection-tests/run-<guid>/results.json`. Expected fault cases also
write failure diagnostics through the normal Rebound logger.

## Native integration coverage

The optional native suite uses only the `Rebound.Injection.Target.exe` children
it creates. Build its fixtures with `Build-Native.ps1`; Visual Studio C++ tools
and the Windows SDK are required. The script accepts `-Platform x64` or
`-Platform ARM64`. Run the managed test executable on the matching architecture.

Without `--filesystem-only`, the suite covers controller identity, generation
revocation, monitor restart/cancellation, concurrent dependency ownership and
remote-load timeout cleanup. `--standard` additionally uses the current
interactive Explorer token for a medium-integrity child and requires elevation.
`--stress` checks 100 lifetime coordinators and their handle cleanup.

`--real-hooks` additionally requires the production hooks built by
`build/Build-DLLs.ps1`, installed About and Shell packages, and an interactive
desktop with Service Host already running. It exercises the actual About, Run
and Launcher calls, checks visible responding windows, and verifies that
unloading the first MinHook initializer leaves the other features operational.
This mode creates a uniquely named temporary program association, removes it
on completion, and closes only application processes started by the test.
It does not install packages or change UAC configuration.

CI deliberately runs the filesystem suite; desktop, ARM64 execution and package
integration require separate validation. A successful LoadLibrary call alone
does not establish that a hook reached its Running state.

`--service-host-only` separately tests a running packaged Service Host. It
requires elevation and its protected registration/runtime directories already
prepared. It temporarily registers one uniquely named lifetime probe whose
target is fixed to `Rebound.Injection.Target.exe`. It verifies activation in a
medium-integrity child, unchanged generations after duplicate writes, and
revocation/file cleanup when metadata is removed. It preserves other
registrations and never installs or launches Service Host itself.

## Measurement scope

Local measurements on 2026-12-11 compared source revision `7c6e8ed` with the
shared-monitor implementation, using .NET 10 Release/JIT and 272-276 running
processes. Each monitor count has two three-second samples. The target filter
could not match a process, so these measurements exercised scanning and
filtering without remote injection. The logger was stubbed in this benchmark.

| Registrations | Original CPU ms/s | Shared CPU ms/s | Original allocation KiB/s | Shared allocation KiB/s |
| --- | ---: | ---: | ---: | ---: |
| 1 | 51.87 | 54.51 | 416.54 | 484.13 |
| 3 | 275.12 | 44.18 | 1241.49 | 750.27 |
| 12 | 1649.58 | 49.34 | 4534.80 | 1958.45 |

The shared implementation reduces repeated process snapshots. Per-registration
filtering/tracking still has a cost; one registration did not improve in this
sample. CPU figures are accumulated CPU milliseconds per wall-clock second,
not a percentage of total machine capacity. These short JIT measurements do
not establish Native AOT performance, startup latency or overall desktop speed.

The separate four-second sample of 100 loaded lifetime probes registered no
CPU-time increment at the process timer's resolution. It confirms the idle
waiting path in that sample, rather than a universal zero-CPU guarantee.

Local validation on 2026-12-11 passed 78 checks with medium-integrity children,
real packaged application calls, garbage collection during a pending load and
the 100-probe stress case. The installed Native AOT Service Host separately
passed seven end-to-end registration checks. The filesystem-only CI command
passed all 16 checks. Production hooks and Service Host Native AOT were built
for x64 and ARM64; runtime validation was performed on x64 only. The original
installed Service Host and the initial non-running state were restored after
integration, and the temporary test certificate was removed from TrustedPeople.
