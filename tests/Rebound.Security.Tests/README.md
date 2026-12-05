# IPC security checks

Run on Windows from the repository root with the .NET 10 SDK:

```powershell
dotnet run --project tests/Rebound.Security.Tests -c Release -p:Platform=x64
dotnet run --project tests/Rebound.Security.Tests -c Debug -p:Platform=x64
```

A standard-user run has 50 checks. Running from an elevated terminal adds real
medium/high-integrity peer and child-token checks, for 61 checks in total. These
require a medium-integrity Explorer for the same user and Windows session.

To run the standard-user suite from an elevated terminal:

```powershell
dotnet run --project tests/Rebound.Security.Tests -c Release -p:Platform=x64 -- --standard-suite "artifacts/security-tests/standard-run"
```

Use a fresh output directory for each run. Set `REBOUND_SECURITY_RESULTS` to
choose the elevated peer/token report directory; by default it is under the
test executable's `results` directory. The suite uses randomly named real pipes
and temporary diagnostic children. It does not install Rebound or change UAC,
accounts, services or Explorer.

The suite covers access policies, peer identity, restricted impersonation,
client-token launches, malformed/oversized messages, pre-owned pipes, correlated
responses and single-use/expired retries. Signed Native AOT packages, ARM64
execution and cross-user/session rejection require separate runtime validation.
A path whitelist does not protect against code that can modify or inject into
an allowed executable.
