// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.ComponentModel;
using Rebound.Core;
using Rebound.Core.Settings;
using System.Collections.ObjectModel;

namespace Rebound.Forge;

/// <summary>
/// Info bar severity for Rebound settings, equivalent of <see cref="InfoBarSeverity"/>
/// </summary>
public enum ModInfoBarSeverity
{
    /// <summary>
    /// Equivalent of <see cref="InfoBarSeverity.Informational"/>.
    /// </summary>
    Informational,

    /// <summary>
    /// Equivalent of <see cref="InfoBarSeverity.Success"/>.
    /// </summary>
    Success,

    /// <summary>
    /// Equivalent of <see cref="InfoBarSeverity.Warning"/>.
    /// </summary>
    Warning,

    /// <summary>
    /// Equivalent of <see cref="InfoBarSeverity.Error"/>.
    /// </summary>
    Error,
}

/// <summary>
/// Interface used to query items that are represented as a settings item.
/// </summary>
#pragma warning disable CA1040 // Avoid empty interfaces
public interface IModSetting : IModItem { }

/// <summary>
/// Interface used to query items that appear in the settings list.
/// </summary>
public interface IModItem { }
#pragma warning restore CA1040 // Avoid empty interfaces

/// <summary>
/// Converts to <see cref="InfoBar"/>.
/// </summary>
public partial class ModInfoBar : ObservableObject, IModItem
{
    [ObservableProperty] public partial string Title { get; set; }
    [ObservableProperty] public partial string Message { get; set; }
    [ObservableProperty] public partial ModInfoBarSeverity Severity { get; set; }
    [ObservableProperty] public partial bool IsClosable { get; set; }
}

/// <summary>
/// Converts to <see cref="TextBlock"/>.
/// </summary>
public partial class ModLabel : ObservableObject, IModItem
{
    [ObservableProperty] public partial string Text { get; set; }
}

/// <summary>
/// Converts to a settings item with a boolean value.
/// </summary>
public partial class ModBoolSetting : ObservableObject, IModSetting
{
    private readonly bool _defaultValue;
    private bool _isLoading;

    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Description { get; set; } = "";
    [ObservableProperty] public partial string Identifier { get; set; } = "";
    [ObservableProperty] public partial string AppName { get; set; } = "";
    [ObservableProperty] public partial string IconGlyph { get; set; } = "";

    [ObservableProperty] public partial bool Value { get; set; } = false;

    /// <summary>
    /// Creates an instance of the <see cref="ModBoolSetting"/> class.
    /// </summary>
    /// <param name="defaultValue">Default value for the stored setting.</param>
    public ModBoolSetting(bool defaultValue = default)
    {
        _defaultValue = defaultValue;
        _isLoading = true;
        Value = defaultValue;
        _isLoading = false;
    }

    partial void OnIdentifierChanged(string value) => LoadFromSettings();
    partial void OnAppNameChanged(string value) => LoadFromSettings();

    private void LoadFromSettings()
    {
        if (string.IsNullOrWhiteSpace(Identifier) || string.IsNullOrWhiteSpace(AppName))
            return;

        _isLoading = true;
        try
        {
            Value = SettingsManager.GetValue(Identifier, AppName, _defaultValue);
        }
        finally
        {
            _isLoading = false;
        }
    }

    partial void OnValueChanged(bool value)
    {
        if (_isLoading || string.IsNullOrWhiteSpace(Identifier) || string.IsNullOrWhiteSpace(AppName))
            return;

        SettingsManager.SetValue(Identifier, AppName, value);
    }
}

/// <summary>
/// Converts to a settings item with a string value.
/// </summary>
public partial class ModStringSetting : ObservableObject, IModSetting
{
    private readonly string _defaultValue;
    private bool _isLoading;

    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Description { get; set; } = "";
    [ObservableProperty] public partial string Identifier { get; set; } = "";
    [ObservableProperty] public partial string AppName { get; set; } = "";
    [ObservableProperty] public partial string IconGlyph { get; set; } = "";

    [ObservableProperty] public partial string PlaceholderText { get; set; } = "";
    [ObservableProperty] public partial string Value { get; set; } = "";

    /// <summary>
    /// Creates an instance of the <see cref="ModStringSetting"/> class.
    /// </summary>
    /// <param name="defaultValue">Default value for the stored setting.</param>
    public ModStringSetting(string defaultValue = "")
    {
        _defaultValue = defaultValue ?? string.Empty;
        _isLoading = true;
        Value = _defaultValue;
        _isLoading = false;
    }

    partial void OnIdentifierChanged(string value) => LoadFromSettings();
    partial void OnAppNameChanged(string value) => LoadFromSettings();

    private void LoadFromSettings()
    {
        if (string.IsNullOrWhiteSpace(Identifier) || string.IsNullOrWhiteSpace(AppName))
            return;

        _isLoading = true;
        try
        {
            Value = SettingsManager.GetValue(Identifier, AppName, _defaultValue) ?? _defaultValue;
        }
        finally
        {
            _isLoading = false;
        }
    }

    partial void OnValueChanged(string value)
    {
        if (_isLoading || string.IsNullOrWhiteSpace(Identifier) || string.IsNullOrWhiteSpace(AppName))
            return;

        SettingsManager.SetValue(Identifier, AppName, value);
    }
}

/// <summary>
/// Converts to a settings item with an enum index value.
/// </summary>
public partial class ModEnumSetting : ObservableObject, IModSetting
{
    private readonly int _defaultValue;
    private bool _isLoading;

    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Description { get; set; } = "";
    [ObservableProperty] public partial string Identifier { get; set; } = "";
    [ObservableProperty] public partial string AppName { get; set; } = "";
    [ObservableProperty] public partial string IconGlyph { get; set; } = "";

    [ObservableProperty] public partial int Value { get; set; }
    public ObservableCollection<string> Options { get; } = [];

    /// <summary>
    /// Creates an instance of the <see cref="ModEnumSetting"/> class.
    /// </summary>
    /// <param name="defaultValue">Default value for the stored setting.</param>
    public ModEnumSetting(int defaultValue = default)
    {
        _defaultValue = defaultValue;
        _isLoading = true;
        Value = defaultValue;
        _isLoading = false;
    }

    partial void OnIdentifierChanged(string value) => LoadFromSettings();
    partial void OnAppNameChanged(string value) => LoadFromSettings();

    private void LoadFromSettings()
    {
        if (string.IsNullOrWhiteSpace(Identifier) || string.IsNullOrWhiteSpace(AppName))
            return;

        _isLoading = true;
        try
        {
            Value = SettingsManager.GetValue(Identifier, AppName, _defaultValue);
        }
        finally
        {
            _isLoading = false;
        }
    }

    partial void OnValueChanged(int value)
    {
        if (_isLoading || string.IsNullOrWhiteSpace(Identifier) || string.IsNullOrWhiteSpace(AppName))
            return;

        SettingsManager.SetValue(Identifier, AppName, value);
    }
}