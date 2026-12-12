using Rebound.Core.DLLInjection.Structure;
using System.Diagnostics;
using System.Security.Principal;

internal static class ServiceHostIntegration
{
    internal static async Task RunAsync(string targetExe, string probeDll,
        Action<bool, string> check, Func<Func<Task<bool>>, string, int, Task> until)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("The protected Service Host registration fixture requires elevation.");

        string data = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData), "Rebound");
        string source = Path.Combine(data, Path.GetFileName(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile)), "InjectedDLLs");
        string clones = Path.Combine(data, "Temp");
        string[] controller = File.ReadAllText(Path.Combine(clones, "rebound-controller")).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        using var host = Process.GetProcessById(int.Parse(controller[0], System.Globalization.CultureInfo.InvariantCulture));
        check(host.ProcessName == "Rebound.ServiceHost" && host.StartTime.ToFileTimeUtc().ToString(System.Globalization.CultureInfo.InvariantCulture) == controller[1],
            "Packaged Service Host owns the active controller identity");

        string name = "Rebound.Injection.Integration." + Guid.NewGuid().ToString("N");
        string dll = Path.Combine(source, name + ".dll");
        string metadata = Path.ChangeExtension(dll, ".dllmeta");
        string? clone = null;
        await using var target = await TargetProcess.StartAsync(targetExe, standard: true);
        try
        {
            // The registration can only match the disposable native fixture.
            File.WriteAllText(metadata, new DllMeta(["Rebound.Injection.Target.exe"], []).Serialize());
            File.Copy(probeDll, dll);
            await until(() =>
            {
                var found = Directory.GetFiles(clones, name + "_*.dll");
                if (found.Length != 1) return Task.FromResult(false);
                clone = found[0];
                return Task.FromResult(true);
            }, "Service Host publishes exactly one protected clone", 10);
            await until(async () => await target.CommandAsync("state " + Path.GetFileName(clone)) == "1",
                "Native AOT Service Host activates the fixture in a medium-integrity child", 10);
            for (int i = 0; i < 5; i++) File.Copy(probeDll, dll, overwrite: true);
            await Task.Delay(1000);
            var afterWrites = Directory.GetFiles(clones, name + "_*.dll");
            check(afterWrites.Length == 1 && string.Equals(afterWrites[0], clone, StringComparison.OrdinalIgnoreCase),
                "Repeated writes preserve the same Service Host generation");
            File.Delete(metadata);
            await until(async () => await target.CommandAsync("has " + Path.GetFileName(clone)) == "missing",
                "Removing metadata revokes the real Service Host generation", 10);
            await until(() => Task.FromResult(Directory.GetFiles(clones, name + "_*.dll*").Length == 0),
                "Service Host removes the revoked clone and lease", 10);
            check(await target.CommandAsync("ping") == "ok", "Integration child remains responsive after revocation");
        }
        finally
        {
            File.Delete(metadata);
            File.Delete(dll);
        }
    }
}
