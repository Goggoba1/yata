using System;
using System.Windows;

namespace Yata.Views;

/// <summary>
/// Keeps the pixel art on whole device pixels. The display's scale isn't enough for that: the notch
/// size setting scales everything inside the notch too, so whoever applies it says so here.
/// </summary>
public static class PixelGrid
{
    /// <summary>The scale of the layout transform the sprites are under; inherited down the tree.</summary>
    public static readonly DependencyProperty ScaleProperty = DependencyProperty.RegisterAttached(
        "Scale", typeof(double), typeof(PixelGrid),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.Inherits
            | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static double GetScale(DependencyObject element) => (double)element.GetValue(ScaleProperty);

    public static void SetScale(DependencyObject element, double value) => element.SetValue(ScaleProperty, value);

    /// <summary>The size closest to <paramref name="size"/> that is a whole number of device pixels (at least one).</summary>
    public static double Snap(double size, double scale) => Math.Max(1, Math.Round(size * scale)) / scale;
}
