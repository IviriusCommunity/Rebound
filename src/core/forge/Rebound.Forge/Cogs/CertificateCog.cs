// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using System.Security.Cryptography.X509Certificates;

using Rebound.Core;
using Rebound.Forge.Mods;

using Windows.Management.Deployment;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Forge.Cogs;

/// <summary>
/// Installs and manages a package signing certificate in LocalMachine\TrustedPeople
/// so sideloaded MSIX packages signed by it are trusted by Windows deployment APIs.
/// </summary>
public class CertificateCog : ICog
{
    /// <inheritdoc/>
    public required string CogName { get; set; }

    /// <inheritdoc/>
    public required Guid CogId { get; set; }

    /// <inheritdoc/>
    public bool RequiresElevation => true;

    /// <summary>
    /// Full path to the public <c>.cer</c> certificate file to trust.
    /// </summary>
    public required string CertificatePath { get; set; }

    /// <summary>
    /// Package Family Name of the package signed by this certificate.
    /// Used on removal to avoid deleting a certificate still shared by other installed packages.
    /// </summary>
    public string? AssociatedPackageFamilyName { get; set; }

    /// <inheritdoc/>
    public string CogDescription => $"Trust signing certificate {Path.GetFileName(CertificatePath)}.";

    /// <inheritdoc/>
    public Task<CogOperationResult> ApplyAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(new CogOperationResult(false, "OPERATION_CANCELLED", false));

        try
        {
            if (string.IsNullOrWhiteSpace(CertificatePath) || !File.Exists(CertificatePath))
            {
                ReboundLogger.WriteToLog(
                    "CertificateCog Apply",
                    $"Certificate file not found: {CertificatePath}.",
                    LogMessageSeverity.Error);
                return Task.FromResult(new CogOperationResult(false, "MISSING_CERTIFICATE", false));
            }

            using var certificate = X509CertificateLoader.LoadCertificateFromFile(CertificatePath);
            using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);

            if (!ContainsThumbprint(store, certificate.Thumbprint))
            {
                store.Add(certificate);
                ReboundLogger.WriteToLog(
                    "CertificateCog Apply",
                    $"Trusted certificate {Path.GetFileName(CertificatePath)} ({certificate.Thumbprint}) in LocalMachine\\TrustedPeople.");
            }
            else
            {
                ReboundLogger.WriteToLog(
                    "CertificateCog Apply",
                    $"Certificate {Path.GetFileName(CertificatePath)} ({certificate.Thumbprint}) is already trusted.");
            }

            return Task.FromResult(new CogOperationResult(true, null, true));
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "CertificateCog Apply",
                $"Failed to trust certificate {CertificatePath}.",
                LogMessageSeverity.Error,
                ex);
            return Task.FromResult(new CogOperationResult(false, "EXCEPTION", false));
        }
    }

    /// <inheritdoc/>
    public Task<CogOperationResult> RemoveAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(new CogOperationResult(false, "OPERATION_CANCELLED", false));

        try
        {
            if (string.IsNullOrWhiteSpace(CertificatePath) || !File.Exists(CertificatePath))
                return Task.FromResult(new CogOperationResult(true, null, true));

            using var certificate = X509CertificateLoader.LoadCertificateFromFile(CertificatePath);

            if (IsCertificateStillNeededByOtherPackages(certificate.Thumbprint))
            {
                ReboundLogger.WriteToLog(
                    "CertificateCog Remove",
                    $"Keeping certificate {certificate.Thumbprint} because another installed Rebound package still depends on it.");
                return Task.FromResult(new CogOperationResult(true, null, true));
            }

            using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);

            var allCertificates = store.Certificates;
            var matches = allCertificates.Find(X509FindType.FindByThumbprint, certificate.Thumbprint, validOnly: false);
            try
            {
                foreach (var match in matches)
                    store.Remove(match);
            }
            finally
            {
                DisposeCollection(matches);
                DisposeCollection(allCertificates);
            }

            ReboundLogger.WriteToLog(
                "CertificateCog Remove",
                $"Removed certificate {Path.GetFileName(CertificatePath)} ({certificate.Thumbprint}) from LocalMachine\\TrustedPeople.");

            return Task.FromResult(new CogOperationResult(true, null, true));
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "CertificateCog Remove",
                $"Failed to remove certificate {CertificatePath}.",
                LogMessageSeverity.Error,
                ex);
            return Task.FromResult(new CogOperationResult(false, "EXCEPTION", true));
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Certificate trust is a shared deployment prerequisite rather than per-mod installed state.
    /// Reporting Installed/NotInstalled here would mark uninstalled sibling mods corrupt whenever
    /// a shared signing certificate is trusted, or mark installed mods corrupt after a Hub rebuild.
    /// </remarks>
    public Task<CogStatus> GetStatusAsync()
        => Task.FromResult(new CogStatus(CogState.Ignorable, "Certificate trust is a shared deployment prerequisite."));

    private static bool ContainsThumbprint(X509Store store, string thumbprint)
    {
        var allCertificates = store.Certificates;
        var matches = allCertificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
        try
        {
            return matches.Count > 0;
        }
        finally
        {
            DisposeCollection(matches);
            DisposeCollection(allCertificates);
        }
    }

    private static void DisposeCollection(X509Certificate2Collection collection)
    {
        foreach (var cert in collection)
            cert.Dispose();
    }

    private bool IsCertificateStillNeededByOtherPackages(string thumbprint)
    {
        var pm = new PackageManager();

        foreach (var mod in Catalog.Mods.Concat(Catalog.MandatoryMods))
        {
            foreach (var variant in mod.Variants)
            {
                bool sharesThumbprint = false;
                string? siblingPfn = null;

                foreach (var cog in variant.Cogs)
                {
                    if (cog is CertificateCog otherCert && otherCert.CogId != CogId)
                    {
                        if (!string.IsNullOrWhiteSpace(otherCert.CertificatePath) && File.Exists(otherCert.CertificatePath))
                        {
                            try
                            {
                                using var other = X509CertificateLoader.LoadCertificateFromFile(otherCert.CertificatePath);
                                if (string.Equals(other.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase))
                                {
                                    sharesThumbprint = true;
                                    siblingPfn ??= otherCert.AssociatedPackageFamilyName;
                                }
                            }
                            catch
                            {
                            }
                        }
                    }
                    else if (cog is PackageCog pkg && pkg.Target.TargetType == PackageTargetType.Local)
                    {
                        siblingPfn ??= pkg.Target.PackageFamilyName;
                    }
                }

                if (!sharesThumbprint || string.IsNullOrWhiteSpace(siblingPfn))
                    continue;

                if (string.Equals(siblingPfn, AssociatedPackageFamilyName, StringComparison.OrdinalIgnoreCase))
                    continue;

                // LocalMachine\TrustedPeople is machine-wide; check across all users (requires elevation).
                if (pm.FindPackagesForUser(string.Empty, siblingPfn).Any())
                    return true;
            }
        }

        return false;
    }
}
