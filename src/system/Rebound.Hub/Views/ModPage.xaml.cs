// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Rebound.Core;
using Rebound.Core.UI;
using Rebound.Forge;
using System;
using System.ComponentModel;
using System.Threading.Tasks;
using Windows.UI.Text;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Hub.Views;

internal partial class VariantSettingsConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is int index && parameter is Mod mod)
        {
            if (index >= 0 && index < mod.Variants.Count)
            {
                return mod.Variants[index].Settings;
            }
        }
        return null;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotImplementedException();
}

internal partial class ModToTasksListConverter_Page : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, string language)
        => value is Mod mod ? BuildTasksList(mod) : null;

    internal static TextBlock BuildTasksList(Mod mod)
    {
        TextBlock tb = new()
        {
            TextWrapping = TextWrapping.WrapWholeWords,
            Margin = new(0, 0, 24, 24),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        if (mod.SelectedVariantIndex >= 0 && mod.SelectedVariantIndex < mod.Variants.Count)
        {
            var selectedVariant = mod.Variants[mod.SelectedVariantIndex];
            bool firstLine = true;

            if (mod.Variants.Count > 1)
            {
                tb.Inlines.Add(new Run()
                {
                    Text = $"[{selectedVariant.Name}]\n",
                    FontStyle = FontStyle.Italic,
                });
                firstLine = false;
            }

            foreach (var cog in selectedVariant.Cogs)
            {
                tb.Inlines.Add(new Run()
                {
                    Text = firstLine
                        ? $"\u2022   {cog.CogDescription}"
                        : $"\n\u2022   {cog.CogDescription}",
                });
                firstLine = false;
            }
        }
        else
        {
            tb.Inlines.Add(new Run()
            {
                Text = LocalizedResource.GetLocalizedString("NoVariantSelected"),
                FontStyle = FontStyle.Italic,
            });
        }

        return tb;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotImplementedException();
}

internal partial class GlyphToIconSourceConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is string s)
        {
            if (string.IsNullOrWhiteSpace(s))
                return null;

            return new FontIcon
            {
                Glyph = s
            };
        }
        else return null;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotImplementedException();
}

internal partial class ModSeverityToInfoBarSeverityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        return value is ModInfoBarSeverity severity
            ? (InfoBarSeverity)(int)severity
            : InfoBarSeverity.Informational;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        return value is InfoBarSeverity severity
            ? (ModInfoBarSeverity)(int)severity
            : ModInfoBarSeverity.Informational;
    }
}

internal partial class ModSettingTemplateSelector : DataTemplateSelector
{
    public DataTemplate? BoolSettingTemplate { get; set; }
    public DataTemplate? StringSettingTemplate { get; set; }
    public DataTemplate? EnumSettingTemplate { get; set; }
    public DataTemplate? InfoBarTemplate { get; set; }
    public DataTemplate? LabelTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container)
    {
        return item switch
        {
            ModBoolSetting => BoolSettingTemplate,
            ModStringSetting => StringSettingTemplate,
            ModEnumSetting => EnumSettingTemplate,
            ModInfoBar => InfoBarTemplate,
            ModLabel => LabelTemplate,
            _ => base.SelectTemplateCore(item, container)
        };
    }
}

internal sealed partial class ModPage : Page
{
    public Mod? Mod { get; private set; }
    private bool _isLoaded;
    private bool _isNavigated;
    private bool _isActive;
    private bool _isSubscribed;

    public ModPage()
    {
        InitializeComponent();
        Unloaded += ModPage_Unloaded;
    }

    private void AttachModHandler()
    {
        if (Mod != null && !_isSubscribed)
        {
            Mod.PropertyChanged += Mod_PropertyChanged;
            _isSubscribed = true;
        }
    }

    private void DetachModHandler()
    {
        if (Mod != null && _isSubscribed)
        {
            Mod.PropertyChanged -= Mod_PropertyChanged;
            _isSubscribed = false;
        }
    }

    private void Mod_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Mod.SelectedVariantIndex))
        {
            if (DispatcherQueue.HasThreadAccess)
                UpdateSettings();
            else
                DispatcherQueue.TryEnqueue(UpdateSettings);
        }
    }

    private void ItemsControl_Loaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        AttachModHandler();
        TryUpdateSettings();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        DetachModHandler();
        _isActive = true;
        _isNavigated = false;

        if (e?.Parameter is Mod mod)
        {
            Mod = mod;
            DataContext = Mod;
            AttachModHandler();

            try
            {
                await Task.Run(mod.UpdateIntegrityAsync).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                ReboundLogger.WriteToLog(
                    "ModPage",
                    $"Failed to update integrity for {mod.Name}.",
                    LogMessageSeverity.Error,
                    ex);
            }

            if (!_isActive || !ReferenceEquals(Mod, mod))
                return;

            _isNavigated = true;
            TryUpdateSettings();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isActive = false;
        DetachModHandler();
    }

    private void ModPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _isActive = false;
        _isLoaded = false;
        DetachModHandler();
    }

    private void TryUpdateSettings()
    {
        if (_isLoaded && _isNavigated)
        {
            UpdateSettings();
        }
    }

    private void UpdateSettings()
    {
        if (!_isActive || Mod == null)
            return;

        var tasksPresenter = FindTasksPresenterInVisualTree(Content);
        if (tasksPresenter != null)
        {
            tasksPresenter.Content = ModToTasksListConverter_Page.BuildTasksList(Mod);
        }

        var itemsControl = FindItemsControlInVisualTree(Content);
        var progressRing = FindProgressRingInVisualTree(Content);

        if (itemsControl != null && progressRing != null)
        {
            progressRing.Visibility = Visibility.Visible;
            itemsControl.Visibility = Visibility.Collapsed;

            if (Mod.SelectedVariantIndex >= 0 && Mod.SelectedVariantIndex < Mod.Variants.Count)
            {
                itemsControl.ItemsSource = Mod.Variants[Mod.SelectedVariantIndex].Settings;
            }
            else
            {
                itemsControl.ItemsSource = null;
            }

            itemsControl.Visibility = Visibility.Visible;
            progressRing.Visibility = Visibility.Collapsed;
        }
    }

    private ContentPresenter? FindTasksPresenterInVisualTree(DependencyObject? parent)
    {
        if (parent == null) return null;

        int childCount = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < childCount; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);

            if (child is ContentPresenter presenter && presenter.Tag is "TasksPresenter")
            {
                return presenter;
            }

            var result = FindTasksPresenterInVisualTree(child);
            if (result != null)
                return result;
        }

        return null;
    }

    private ItemsControl? FindItemsControlInVisualTree(DependencyObject? parent)
    {
        if (parent == null) return null;

        int childCount = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < childCount; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);

            // Match against THIS page's Mod instance specifically
            if (child is ItemsControl itemsControl && ReferenceEquals(itemsControl.Tag, Mod))
            {
                return itemsControl;
            }

            var result = FindItemsControlInVisualTree(child);
            if (result != null)
                return result;
        }

        return null;
    }

    private Microsoft.UI.Xaml.Controls.ProgressRing? FindProgressRingInVisualTree(DependencyObject? parent)
    {
        if (parent == null) return null;

        int childCount = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < childCount; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);

            if (child is Microsoft.UI.Xaml.Controls.ProgressRing progressRing && progressRing.Tag is "ItemsControlRing")
            {
                return progressRing;
            }

            var result = FindProgressRingInVisualTree(child);
            if (result != null)
                return result;
        }

        return null;
    }
}
