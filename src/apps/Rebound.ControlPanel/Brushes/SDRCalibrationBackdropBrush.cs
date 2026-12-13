// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.WinUI;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Rebound.Core.ICC.Display;
using System;
using System.Diagnostics;

namespace Rebound.ControlPanel.Brushes;

/// <summary>
/// A composition backdrop brush that takes the values of the current display color profile 
/// and inverts them to render the display's native colors.
/// </summary>
internal partial class SDRCalibrationBackdropBrush : XamlCompositionBrushBase, IDisposable
{
    private CompositionEffectBrush? _brush;
    private CompositionBackdropBrush? _backdropBrush;
    private CompositionEffectFactory? _factory;
    private LinearTransferEffect? _linearEffect;
    private GammaTransferEffect? _gamma;

    // Baseline calibration (queried from current active display profile)
    private double _baselineGamma = 1.0;
    private double _baselineRedGain = 1.0;
    private double _baselineGreenGain = 1.0;
    private double _baselineBlueGain = 1.0;

    // Modified calibration values
    [GeneratedDependencyProperty(DefaultValue = 1.0F)] public partial float Gamma { get; set; }
    [GeneratedDependencyProperty(DefaultValue = 1.0F)] public partial float RedGain { get; set; }
    [GeneratedDependencyProperty(DefaultValue = 1.0F)] public partial float GreenGain { get; set; }
    [GeneratedDependencyProperty(DefaultValue = 1.0F)] public partial float BlueGain { get; set; }

    protected override void OnConnected()
    {
        ReloadCurrentColorProfile(false);
        BuildBrush();
    }

    public void ReloadCurrentColorProfile(bool updateBrush = true)
    {
        // Read baseline parameters from active ICC profile
        var profilePath = DisplayProfile.GetCurrentProfilePath();
        if (profilePath != null)
        {
            var calibration = DisplayProfile.ReadCalibrationValues(profilePath);
            if (calibration.HasValue)
            {
                Debug.WriteLine(calibration.Value.greenGain);

                _baselineGamma = calibration.Value.gamma;
                _baselineRedGain = calibration.Value.redGain;
                _baselineGreenGain = calibration.Value.greenGain;
                _baselineBlueGain = calibration.Value.blueGain;
            }
        }

        if (updateBrush)
            UpdateBrushProperties();
    }

    protected override void OnDisconnected()
        => Dispose();

    partial void OnPropertyChanged(DependencyPropertyChangedEventArgs e) 
        => UpdateBrushProperties();

    partial void OnGammaChanged(float newValue)
        => UpdateBrushProperties();

    partial void OnRedGainChanged(float newValue)
        => UpdateBrushProperties();

    partial void OnGreenGainChanged(float newValue)
        => UpdateBrushProperties();

    partial void OnBlueGainChanged(float newValue)
        => UpdateBrushProperties();

    private void BuildBrush()
    {
        Dispose();

        var compositor = CompositionTarget.GetCompositorForCurrentThread();

        // 1. Gain scaling runs FIRST on incoming pixels
        _linearEffect = new LinearTransferEffect
        {
            Name = "Linear",
            RedSlope = 1.0f,
            GreenSlope = 1.0f,
            BlueSlope = 1.0f,
            RedOffset = 0.0f,
            GreenOffset = 0.0f,
            BlueOffset = 0.0f,
            Source = new CompositionEffectSourceParameter("backdrop")
        };

        // 2. Gamma exponent runs SECOND
        _gamma = new GammaTransferEffect
        {
            Name = "Gamma",
            RedExponent = 1.0f,
            GreenExponent = 1.0f,
            BlueExponent = 1.0f,
            RedAmplitude = 1.0f,
            GreenAmplitude = 1.0f,
            BlueAmplitude = 1.0f,
            Source = _linearEffect
        };

        var animatableProperties = new[]
        {
            "Gamma.RedExponent", "Gamma.GreenExponent", "Gamma.BlueExponent",
            "Linear.RedSlope",   "Linear.GreenSlope",   "Linear.BlueSlope"
        };

        _factory = compositor.CreateEffectFactory(_gamma, animatableProperties);
        _brush = _factory.CreateBrush();
        _backdropBrush = compositor.CreateBackdropBrush();
        _brush.SetSourceParameter("backdrop", _backdropBrush);
        CompositionBrush = _brush;

        UpdateBrushProperties();
    }

    private void UpdateBrushProperties()
    {
        if (_brush == null || _gamma == null) return;

        double safeBaselineGamma = _baselineGamma > 0.01 ? _baselineGamma : 1.0;
        float effectiveGamma = (float)Math.Clamp(Gamma / safeBaselineGamma, 0.05, 10.0);

        _brush.Properties.InsertScalar("Gamma.RedExponent", effectiveGamma);
        _brush.Properties.InsertScalar("Gamma.GreenExponent", effectiveGamma);
        _brush.Properties.InsertScalar("Gamma.BlueExponent", effectiveGamma);

        double safeRed = _baselineRedGain > 0.01 ? _baselineRedGain : 1.0;
        double safeGreen = _baselineGreenGain > 0.01 ? _baselineGreenGain : 1.0;
        double safeBlue = _baselineBlueGain > 0.01 ? _baselineBlueGain : 1.0;

        _brush.Properties.InsertScalar("Linear.RedSlope", (float)Math.Clamp(RedGain / safeRed, 0.0, 4.0));
        _brush.Properties.InsertScalar("Linear.GreenSlope", (float)Math.Clamp(GreenGain / safeGreen, 0.0, 4.0));
        _brush.Properties.InsertScalar("Linear.BlueSlope", (float)Math.Clamp(BlueGain / safeBlue, 0.0, 4.0));
    }

    public void Dispose()
    {
        CompositionBrush = null;

        _brush?.Dispose();
        _brush = null;

        _backdropBrush?.Dispose();
        _backdropBrush = null;

        _factory?.Dispose();
        _factory = null;

        _gamma?.Dispose();
        _gamma = null;

        _linearEffect?.Dispose();
        _linearEffect = null;
    }
}