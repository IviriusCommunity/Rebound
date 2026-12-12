// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Rebound.Core.IPC;
using System;
using System.ComponentModel;
using System.Security;
using System.Threading.Tasks;
using Rebound.Core;

namespace Rebound.ServiceHost.Modules;

internal partial class LauncherModule : IDisposable
{
    private PipeHost? LauncherPipeServer;

    public LauncherModule()
    {
        LauncherPipeServer = new PipeHost(
            "REBOUND_LAUNCHER",
            AccessLevel.Everyone);
        LauncherPipeServer.MessageReceived += LauncherPipeServer_MessageReceived;
    }

    public void Start() => _ = StartPipeServerAsync();

    private async Task StartPipeServerAsync()
    {
        try
        {
            if (LauncherPipeServer is not null)
                await LauncherPipeServer.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Legacy launch",
                "Launcher pipe server failed.",
                LogMessageSeverity.Error,
                ex);
        }
    }

    private void LauncherPipeServer_MessageReceived(object? sender, HostMessageReceivedEventArgs args)
    {
        if (sender is not PipeConnection connection) return;
        if (!LegacyLaunchProtocol.TryParseRequest(args.Message, out var id, out var request))
        {
            if (id is not null) connection.WriteMessage(LegacyLaunchProtocol.EncodeResponse(new(id.Value, 5)));
            return;
        }

        int errorCode = 0;
        try
        {
            ClientProcessLauncher.Start(connection, request!);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException or SecurityException)
        {
            errorCode = ex is Win32Exception native ? native.NativeErrorCode : 5;
            // In particular, ERROR_ELEVATION_REQUIRED must not be retried with
            // the service token. Elevation belongs to the client's consent flow.
            ReboundLogger.WriteToLog("Legacy launch", "Client-token launch failed.",
                LogMessageSeverity.Error, ex);
        }
        if (id is not null)
            connection.WriteMessage(LegacyLaunchProtocol.EncodeResponse(new(id.Value, errorCode)));
    }

    public void Dispose() => Dispose(true);

    public virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            LauncherPipeServer?.Dispose();
        }
        LauncherPipeServer = null;
    }
}
