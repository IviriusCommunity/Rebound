// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Rebound.Core.Native.Wrappers;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.SE;
using static TerraFX.Interop.Windows.TOKEN;
using static TerraFX.Interop.Windows.Windows;

namespace Rebound.ControlPanel.Services;

internal static unsafe class DMAService
{
    private static readonly string PolicyFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        "IntegratedServicesRegionPolicySet.json"
    );

    internal sealed record FeatureFlag(
        string Key,
        string Guid,
        string Description
    );

    public const string EDGE_UNINSTALLABLE = "{1bca278a-5d11-4acf-ad2f-f9ab6d7f93a6}";
    public const string EDGE_DEFAULT_LOCK = "{50db02cb-3f22-465b-9205-0e722c2caf0c}";
    public const string DEFAULT_APPS_EXTRA_TYPES = "{8e779eeb-377c-4373-9e80-56e164fdca7e}";
    public const string XBOX_FULLSCREEN_EXPERIENCE = "{cde299a6-4bb6-4623-ae47-cbf055b70873}";
    public const string WIDGETS_DATA_RESTRICTION = "{0dcb52b1-6b3f-4e95-8049-bf2281ae2eda}";
    public const string THIRD_PARTY_WIDGETS_DATA_RESTRICTION = "{4323bb73-d394-4c3a-b9df-224ab359844f}";
    public const string SHARED_ODD_CONSENT = "{1f5403a8-5d44-40b9-a002-dda7ce7b0d01}";
    public const string WINDOWS_COPILOT = "{4ac54d32-0799-405f-9bf4-1fe094cd859c}";
    public const string AUTOMATIC_APP_SIGNIN = "{1d290cdb-499c-4d42-938a-9b8dceffe998}";
    public const string FULLSCREEN_SETUP_PROMOTIONS = "{b5113273-5a79-4488-a7b4-0a4fc5d5b194}";
    public const string SETUP_FLOW_PROMOTIONAL_PAGES = "{75b09d11-2e0d-4029-bd88-b91ec9a229bb}";
    public const string EDGE_PROMOTION_OVERRIDE_DEFAULT_BROWSER = "{2bf706de-6dbb-4692-b7ef-84d80c47e927}";
    public const string CAMPAIGN_SEGMENT_TARGETING = "{36996754-e327-483a-902f-523e2ba03239}";
    public const string PERSONALIZED_OFFERS = "{b59b2b22-db72-4e2b-867a-4bfc53290abb}";
    public const string COPILOT_PWA_PREPIN = "{fc5f578d-597b-47ee-8e0e-051cf79fb2c5}";
    public const string ACCOUNT_SYNC_CONSENT = "{c8e6c136-c6d1-419c-919a-4f8935662914}";
    public const string START_EXPERIENCES_UNINSTALLABLE = "{c74bb959-f763-4b9b-9b14-6b312df2c937}";
    public const string PRIVACY_UX_MODIFIED_LAYOUT = "{dbfadcb8-0302-4de0-87be-4dfbb71950f9}";
    public const string RECOMMENDED_ACTIONS = "{f3a8c2d4-5b7e-4c9a-8f3d-1e2b3c4d5e6f}";
    public const string STORE_REGION_SPECIFIC_OPTIONS = "{9a453b66-5ea7-4322-9aba-b054e914cc67}";

    public static readonly IReadOnlyList<FeatureFlag> FeatureFlags = new[]
    {
        new FeatureFlag(nameof(EDGE_UNINSTALLABLE),
            EDGE_UNINSTALLABLE,
            "Edge is uninstallable"),

        new FeatureFlag(nameof(EDGE_DEFAULT_LOCK),
            EDGE_DEFAULT_LOCK,
            "SetAppAsDefault Public API exception for setting Edge as default"),

        new FeatureFlag(nameof(DEFAULT_APPS_EXTRA_TYPES),
            DEFAULT_APPS_EXTRA_TYPES,
            "Default Apps settings extra types, one click PDF, pinning"),

        new FeatureFlag(nameof(XBOX_FULLSCREEN_EXPERIENCE),
            XBOX_FULLSCREEN_EXPERIENCE,
            "Xbox full screen experience"),

        new FeatureFlag(nameof(WIDGETS_DATA_RESTRICTION),
            WIDGETS_DATA_RESTRICTION,
            "Restrict Widgets data sharing"),

        new FeatureFlag(nameof(THIRD_PARTY_WIDGETS_DATA_RESTRICTION),
            THIRD_PARTY_WIDGETS_DATA_RESTRICTION,
            "Restrict third-party Widgets data sharing"),

        new FeatureFlag(nameof(SHARED_ODD_CONSENT),
            SHARED_ODD_CONSENT,
            "Shared ODD consent"),

        new FeatureFlag(nameof(WINDOWS_COPILOT),
            WINDOWS_COPILOT,
            "Windows Copilot"),

        new FeatureFlag(nameof(AUTOMATIC_APP_SIGNIN),
            AUTOMATIC_APP_SIGNIN,
            "Automatic app sign-in"),

        new FeatureFlag(nameof(FULLSCREEN_SETUP_PROMOTIONS),
            FULLSCREEN_SETUP_PROMOTIONS,
            "Full screen user setup promotional surfaces are allowed"),

        new FeatureFlag(nameof(SETUP_FLOW_PROMOTIONAL_PAGES),
            SETUP_FLOW_PROMOTIONAL_PAGES,
            "Individual promotional pages within larger user setup flows are allowed"),

        new FeatureFlag(nameof(EDGE_PROMOTION_OVERRIDE_DEFAULT_BROWSER),
            EDGE_PROMOTION_OVERRIDE_DEFAULT_BROWSER,
            "Promotion and direct launch of Edge instead of the default browser from campaigns is allowed"),

        new FeatureFlag(nameof(CAMPAIGN_SEGMENT_TARGETING),
            CAMPAIGN_SEGMENT_TARGETING,
            "Campaign segment targeting is allowed"),

        new FeatureFlag(nameof(PERSONALIZED_OFFERS),
            PERSONALIZED_OFFERS,
            "Replace tailored experience with personalized offers"),

        new FeatureFlag(nameof(COPILOT_PWA_PREPIN),
            COPILOT_PWA_PREPIN,
            "Windows Copilot PWA is pre-pinned during LCU upgrades (EEA excluded)"),

        new FeatureFlag(nameof(ACCOUNT_SYNC_CONSENT),
            ACCOUNT_SYNC_CONSENT,
            "Windows Account Sync Consent is applicable"),

        new FeatureFlag(nameof(START_EXPERIENCES_UNINSTALLABLE),
            START_EXPERIENCES_UNINSTALLABLE,
            "Make StartExperiencesApp uninstallable"),

        new FeatureFlag(nameof(PRIVACY_UX_MODIFIED_LAYOUT),
            PRIVACY_UX_MODIFIED_LAYOUT,
            "Show modified UX layout for Privacy-related settings"),

        new FeatureFlag(nameof(RECOMMENDED_ACTIONS),
            RECOMMENDED_ACTIONS,
            "Recommended actions show in File Explorer and Desktop"),

        new FeatureFlag(nameof(STORE_REGION_SPECIFIC_OPTIONS),
            STORE_REGION_SPECIFIC_OPTIONS,
            "Microsoft Store has specific options available in some regions")
    };

    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    private static string GetCurrentCountryCode()
    {
        try
        {
            var code = new global::Windows.Globalization.GeographicRegion().CodeTwoLetter;
            if (!string.IsNullOrWhiteSpace(code))
                return code;
        }
        catch { }

        return RegionInfo.CurrentRegion.TwoLetterISORegionName;
    }

    /// <summary>
    /// Reads all policy GUID states from the DMA policy JSON file in a single pass.
    /// Absent GUIDs are omitted from the returned dictionary.
    /// </summary>
    public static Dictionary<string, bool> ReadAllDmaFeatureStates()
    {
        var results = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        if (!File.Exists(PolicyFilePath))
            return results;

        string currentUserCountryCode = GetCurrentCountryCode();

        try
        {
            var json = JsonNode.Parse(File.ReadAllText(PolicyFilePath));
            var policies = json?["policies"]?.AsArray();

            if (policies == null)
                return results;

            foreach (var policyNode in policies)
            {
                if (policyNode is not JsonObject policy) continue;

                var locatedGuid = policy["guid"]?.ToString();
                if (string.IsNullOrEmpty(locatedGuid))
                    continue;

                results[locatedGuid] = EvaluatePolicyForRegion(policy, currentUserCountryCode);
            }
        }
        catch { }

        return results;
    }

    private static bool EvaluatePolicyForRegion(JsonObject policy, string currentUserCountryCode)
    {
        var regionNode = policy["conditions"]?["region"];
        var enabledRegions = regionNode?["enabled"]?.AsArray();
        var disabledRegions = regionNode?["disabled"]?.AsArray();

        if (enabledRegions != null && enabledRegions.Count > 0)
            return enabledRegions.Any(r => string.Equals(r?.ToString(), currentUserCountryCode, StringComparison.OrdinalIgnoreCase));

        if (disabledRegions != null && disabledRegions.Count > 0)
            return !disabledRegions.Any(r => string.Equals(r?.ToString(), currentUserCountryCode, StringComparison.OrdinalIgnoreCase));

        var defaultState = policy["defaultState"]?.ToString();
        return !string.IsNullOrEmpty(defaultState)
            && string.Equals(defaultState, "enabled", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Checks if a target DMA feature GUID is enabled for the current region.
    /// </summary>
    public static bool CheckIsDmaFeatureEnabled(string targetGuid)
    {
        if (string.IsNullOrEmpty(targetGuid))
            return false;

        return ReadAllDmaFeatureStates().TryGetValue(targetGuid, out var isEnabled) && isEnabled;
    }

    /// <summary>
    /// Grants temporary write access while preserving existing ACLs and updates the JSON policy file for a single feature.
    /// </summary>
    public static void ToggleDmaFeature(string targetGuid, bool enable)
    {
        if (string.IsNullOrEmpty(targetGuid))
            return;

        ToggleDmaFeatures(new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            [targetGuid] = enable
        });
    }

    /// <summary>
    /// Applies one or more DMA policy updates in a single read/write pass while preserving existing ACLs and restoring original ownership.
    /// </summary>
    public static void ToggleDmaFeatures(IReadOnlyDictionary<string, bool> updates)
    {
        if (updates == null || updates.Count == 0 || !File.Exists(PolicyFilePath))
            return;

        try
        {
            var currentUserCountryCode = GetCurrentCountryCode();
            var jsonStr = File.ReadAllText(PolicyFilePath);
            var json = JsonNode.Parse(jsonStr);
            var policies = json?["policies"]?.AsArray();

            if (policies == null)
                return;

            bool modified = false;

            foreach (var policyNode in policies)
            {
                if (policyNode is not JsonObject policy) continue;

                var locatedGuid = policy["guid"]?.ToString();
                if (string.IsNullOrEmpty(locatedGuid) || !updates.TryGetValue(locatedGuid, out bool enable))
                    continue;

                string defaultState = policy["defaultState"]?.ToString() ?? "disabled";
                bool isDefaultEnabled = string.Equals(defaultState, "enabled", StringComparison.OrdinalIgnoreCase);

                if (policy["conditions"] is not JsonObject conditionsNode)
                {
                    conditionsNode = [];
                    policy["conditions"] = conditionsNode;
                }

                if (conditionsNode["region"] is not JsonObject regionNode)
                {
                    regionNode = [];
                    conditionsNode["region"] = regionNode;
                }

                if (isDefaultEnabled)
                {
                    var disabledArray = regionNode["disabled"]?.AsArray();
                    if (disabledArray == null)
                    {
                        disabledArray = [];
                        regionNode["disabled"] = disabledArray;
                    }

                    var existingItem = disabledArray.FirstOrDefault(r => string.Equals(r?.ToString(), currentUserCountryCode, StringComparison.OrdinalIgnoreCase));

                    if (enable && existingItem != null)
                    {
                        disabledArray.Remove(existingItem);
                        modified = true;
                    }
                    else if (!enable && existingItem == null)
                    {
                        disabledArray.Add((JsonNode?)JsonValue.Create(currentUserCountryCode));
                        modified = true;
                    }
                }
                else
                {
                    var enabledArray = regionNode["enabled"]?.AsArray();
                    if (enabledArray == null)
                    {
                        enabledArray = [];
                        regionNode["enabled"] = enabledArray;
                    }

                    var existingItem = enabledArray.FirstOrDefault(r => string.Equals(r?.ToString(), currentUserCountryCode, StringComparison.OrdinalIgnoreCase));

                    if (enable && existingItem == null)
                    {
                        enabledArray.Add((JsonNode?)JsonValue.Create(currentUserCountryCode));
                        modified = true;
                    }
                    else if (!enable && existingItem != null)
                    {
                        enabledArray.Remove(existingItem);
                        modified = true;
                    }
                }
            }

            if (!modified || json == null)
                return;

            byte[] utf8Bytes = Encoding.UTF8.GetBytes(json.ToJsonString(SerializerOptions));
            WritePolicyFilePreservingAcl(PolicyFilePath, utf8Bytes);
        }
        catch { }
    }

    private static void WritePolicyFilePreservingAcl(string path, byte[] content)
    {
        bool canWrite;
        try
        {
            using var probe = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            canWrite = true;
        }
        catch
        {
            canWrite = false;
        }

        if (canWrite)
        {
            WriteBytesInPlace(path, content);
            return;
        }

        byte[]? originalDescriptor = null;
        bool aclModified = false;
        HANDLE hToken = HANDLE.NULL;
        bool hasToken = OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, &hToken);

        try
        {
            if (hasToken)
            {
                SetPrivilege(hToken, "SeTakeOwnershipPrivilege", true);
                SetPrivilege(hToken, "SeRestorePrivilege", true);
            }

            var fileInfo = new FileInfo(path);
            var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            originalDescriptor = fileInfo
                .GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
                .GetSecurityDescriptorBinaryForm();

            var ownerSecurity = new FileSecurity();
            ownerSecurity.SetOwner(adminSid);
            fileInfo.SetAccessControl(ownerSecurity);
            aclModified = true;

            // Merge Modify access for Administrators without stripping TrustedInstaller, SYSTEM, Users, or AppContainer ACEs.
            var daclSecurity = fileInfo.GetAccessControl(AccessControlSections.Access);
            daclSecurity.AddAccessRule(new FileSystemAccessRule(
                adminSid,
                FileSystemRights.Modify,
                AccessControlType.Allow));
            fileInfo.SetAccessControl(daclSecurity);

            WriteBytesInPlace(path, content);
        }
        finally
        {
            if (aclModified && originalDescriptor != null)
            {
                try
                {
                    var fileInfo = new FileInfo(path);

                    var restoreDacl = new FileSecurity();
                    restoreDacl.SetSecurityDescriptorBinaryForm(originalDescriptor, AccessControlSections.Access);
                    fileInfo.SetAccessControl(restoreDacl);

                    var restoreOwner = new FileSecurity();
                    restoreOwner.SetSecurityDescriptorBinaryForm(originalDescriptor, AccessControlSections.Owner);
                    fileInfo.SetAccessControl(restoreOwner);
                }
                catch { }
            }

            if (hasToken)
            {
                SetPrivilege(hToken, "SeTakeOwnershipPrivilege", false);
                SetPrivilege(hToken, "SeRestorePrivilege", false);
                CloseHandle(hToken);
            }
        }
    }

    private static void WriteBytesInPlace(string path, byte[] content)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
        fs.SetLength(content.Length);
        fs.Write(content, 0, content.Length);
        fs.Flush(flushToDisk: true);
    }

    private static void SetPrivilege(HANDLE hToken, string privilegeName, bool enable)
    {
        using StringPtr privName = privilegeName;
        using ObjectPtr<TOKEN_PRIVILEGES> tp = new();

        TOKEN_PRIVILEGES* pTp = tp.Get();
        pTp->PrivilegeCount = 1;

        LUID localLuid;
        if (LookupPrivilegeValueW(null, privName.GetChars(), &localLuid))
        {
            pTp->Privileges[0].Luid = localLuid;
            pTp->Privileges[0].Attributes = enable ? (uint)SE_PRIVILEGE_ENABLED : 0u;

            AdjustTokenPrivileges(hToken, FALSE, tp.Get(), (uint)sizeof(TOKEN_PRIVILEGES), null, null);
        }
    }
}