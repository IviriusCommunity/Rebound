// Copyright (c) Microsoft Corporation and Contributors.
// Licensed under the MIT License.

using System;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.WinUI;
using CommunityToolkit.WinUI.Animations;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;
using Colors = Microsoft.UI.Colors;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace WinUIGallery.Controls
{
    // ATTRIBUTION: @RykenApps
    public sealed partial class HomePageHeaderImage : UserControl, INotifyPropertyChanged
    {
        public static readonly DependencyProperty ImageHorizontalAlignmentProperty =
    DependencyProperty.Register("ImageHorizontalAlignment", typeof(HorizontalAlignment), typeof(HomePageHeaderImage), new PropertyMetadata(HorizontalAlignment.Left));

        public HorizontalAlignment ImageHorizontalAlignment
        {
            get => (HorizontalAlignment)GetValue(ImageHorizontalAlignmentProperty);
            set => SetValue(ImageHorizontalAlignmentProperty, value);
        }
        public static readonly DependencyProperty ImageProperty =
            DependencyProperty.Register("Image", typeof(ImageSource), typeof(HomePageHeaderImage), new PropertyMetadata(null));

        public static readonly DependencyProperty HorizontalAlignmentRatioProperty =
            DependencyProperty.Register("HorizontalAlignmentRatio", typeof(double), typeof(HomePageHeaderImage), new PropertyMetadata((double)0));

        private Compositor? _compositor;
        private CompositionLinearGradientBrush? _imageGridBottomGradientBrush;
        private CompositionEffectBrush? _imageGridEffectBrush;
        private ExpressionAnimation? _imageGridSizeAnimation;
        private ExpressionAnimation? _bottomGradientStartPointAnimation;
        private ExpressionAnimation? _bottomGradientEndPointAnimation;
        private SpriteVisual? _imageGridSpriteVisual;
        private CompositionSurfaceBrush? _imageGridSurfaceBrush;
        private Visual? _imageGridVisual;
        private CompositionVisualSurface? _imageGridVisualSurface;
        private const string GradientSizeKey = "GradientSize";
        public HomePageHeaderImage()
        {
            this.InitializeComponent();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            CleanupComposition();

            _imageGridVisual = ElementCompositionPreview.GetElementVisual(ImageGrid);
            _compositor = _imageGridVisual.Compositor;

            _imageGridSizeAnimation = _compositor.CreateExpressionAnimation("Visual.Size");
            _imageGridSizeAnimation.SetReferenceParameter("Visual", _imageGridVisual);

            _imageGridVisualSurface = _compositor.CreateVisualSurface();
            _imageGridVisualSurface.SourceVisual = _imageGridVisual;
            _imageGridVisualSurface.StartAnimation(nameof(CompositionVisualSurface.SourceSize), _imageGridSizeAnimation);

            _imageGridSurfaceBrush = _compositor.CreateSurfaceBrush(_imageGridVisualSurface);
            _imageGridSurfaceBrush.Stretch = CompositionStretch.UniformToFill;
            _imageGridSurfaceBrush.HorizontalAlignmentRatio = (float)HorizontalAlignmentRatio;

            _bottomGradientStartPointAnimation = CreateExpressionAnimation(nameof(CompositionLinearGradientBrush.StartPoint), $"Vector2(0.5, Visual.Size.Y - this.{GradientSizeKey})");
            SetBottomGradientStartPoint();
            _bottomGradientEndPointAnimation = CreateExpressionAnimation(nameof(CompositionLinearGradientBrush.EndPoint), "Vector2(0.5, Visual.Size.Y)");

            _imageGridBottomGradientBrush = _compositor.CreateLinearGradientBrush();
            _imageGridBottomGradientBrush.MappingMode = CompositionMappingMode.Absolute;
            _imageGridBottomGradientBrush.StartAnimation(_bottomGradientStartPointAnimation!);
            _imageGridBottomGradientBrush.StartAnimation(_bottomGradientEndPointAnimation!);
            _imageGridBottomGradientBrush.CreateColorStopsWithEasingFunction(EasingType.Sine, EasingMode.EaseInOut, 0f, 1f);

            using var alphaMask = new AlphaMaskEffect
            {
                Source = new CompositionEffectSourceParameter("ImageGrid"),
                AlphaMask = new CompositionEffectSourceParameter("Gradient")
            };

            using var effectFactory = _compositor.CreateEffectFactory(alphaMask);
            _imageGridEffectBrush = effectFactory.CreateBrush();
            _imageGridEffectBrush.SetSourceParameter("ImageGrid", _imageGridSurfaceBrush);
            _imageGridEffectBrush.SetSourceParameter("Gradient", _imageGridBottomGradientBrush);

            _imageGridSpriteVisual = _compositor.CreateSpriteVisual();
            _imageGridSpriteVisual.RelativeSizeAdjustment = Vector2.One;
            _imageGridSpriteVisual.Brush = _imageGridEffectBrush;

            ElementCompositionPreview.GetElementVisual(ImageGridSurfaceRec).ParentForTransform = _imageGridVisual;

            ElementCompositionPreview.SetElementChildVisual(ImageGridSurfaceRec, _imageGridSpriteVisual);
        }

        public double HorizontalAlignmentRatio
        {
            get
            {
                return (double)GetValue(HorizontalAlignmentRatioProperty);
            }
            set
            {
                SetValue(HorizontalAlignmentRatioProperty, value);
                OnPropertyChanged();
                if (_imageGridSurfaceBrush != null)
                    _imageGridSurfaceBrush.HorizontalAlignmentRatio = (float)value;
            }
        }

        public ImageSource? Image
        {
            get
            {
                return (ImageSource?)GetValue(ImageProperty);
            }
            set
            {
                SetValue(ImageProperty, value);
                OnPropertyChanged();
                AnimateImage();
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            CleanupComposition();
        }

        private void CleanupComposition()
        {
            ElementCompositionPreview.SetElementChildVisual(ImageGridSurfaceRec, null);
            ElementCompositionPreview.GetElementVisual(ImageGridSurfaceRec).ParentForTransform = null;

            _imageGridSpriteVisual?.Dispose();
            _imageGridSpriteVisual = null;

            _imageGridEffectBrush?.Dispose();
            _imageGridEffectBrush = null;

            if (_imageGridBottomGradientBrush is not null)
            {
                var stops = _imageGridBottomGradientBrush.ColorStops;
                for (var i = stops.Count - 1; i >= 0; i--)
                {
                    var stop = stops[i];
                    stops.RemoveAt(i);
                    stop.Dispose();
                }

                _imageGridBottomGradientBrush.Dispose();
                _imageGridBottomGradientBrush = null;
            }

            _imageGridSurfaceBrush?.Dispose();
            _imageGridSurfaceBrush = null;

            _imageGridVisualSurface?.Dispose();
            _imageGridVisualSurface = null;

            _imageGridSizeAnimation?.Dispose();
            _imageGridSizeAnimation = null;

            _bottomGradientStartPointAnimation?.Dispose();
            _bottomGradientStartPointAnimation = null;

            _bottomGradientEndPointAnimation?.Dispose();
            _bottomGradientEndPointAnimation = null;

            _imageGridVisual = null;
            _compositor = null;
        }
        private void OnLoading(FrameworkElement sender, object args)
        {
            if (HeroImage.Source == null)
            {
                HeroImage.GetVisual().Opacity = 0;
            }
            else
            {
                AnimateImage();
            }
        }
        private void SetBottomGradientStartPoint() => _bottomGradientStartPointAnimation?.Properties.InsertScalar(GradientSizeKey, 180);

        private void OnImageOpened(object sender, RoutedEventArgs e) => AnimateImage();

        private void AnimateImage()
        {
            AnimationBuilder.Create()
                .Opacity(1, 0, duration: TimeSpan.FromMilliseconds(300), easingMode: EasingMode.EaseOut)
                .Scale(1, 1.1f, duration: TimeSpan.FromMilliseconds(400), easingMode: EasingMode.EaseOut)
                .Start(HeroImage);

            AnimationBuilder.Create()
                .Opacity(0.5, 0, duration: TimeSpan.FromMilliseconds(300), easingMode: EasingMode.EaseOut)
                .Scale(1, 1.1f, duration: TimeSpan.FromMilliseconds(400), easingMode: EasingMode.EaseOut)
                .Start(HeroOverlayImage);
        }


        private ExpressionAnimation? CreateExpressionAnimation(string target, string expression)
        {
            var ani = _compositor?.CreateExpressionAnimation(expression);
            ani?.SetReferenceParameter("Visual", _imageGridVisual);
            ani?.Target = target;
            return ani ?? _compositor?.CreateExpressionAnimation(expression);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    public static class CompositionGradientBrushExtensions
    {
        /// <summary>
        /// Create color stops by using easing function
        /// </summary>
        public static void CreateColorStopsWithEasingFunction(this CompositionGradientBrush compositionGradientBrush, EasingType easingType, EasingMode easingMode, float colorStopBegin, float colorStopEnd, float gap = 0.05f)
        {
            var compositor = compositionGradientBrush?.Compositor;
            var easingFunc = easingType.ToEasingFunction(easingMode);
            if (easingFunc != null)
            {
                for (var i = colorStopBegin; i < colorStopEnd; i += gap)
                {
                    var progress = (i - colorStopBegin) / (colorStopEnd - colorStopBegin);

                    var colorStop = compositor?.CreateColorGradientStop(i, Color.FromArgb((byte)(0xff * easingFunc.Ease(1 - progress)), 0, 0, 0));
                    compositionGradientBrush?.ColorStops.Add(colorStop);
                }
            }
            else
            {
                compositionGradientBrush?.ColorStops.Add(compositor?.CreateColorGradientStop(colorStopBegin, Colors.Black));
            }

            compositionGradientBrush?.ColorStops.Add(compositor?.CreateColorGradientStop(colorStopEnd, Colors.Transparent));
        }
    }
}