using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Linq;

namespace CampusLink.UI;

/// <summary>Renders the same 24-unit outline icons as the web workspace.</summary>
public sealed class Glyph : Control
{
    private static readonly Dictionary<string, Geometry> Shapes = ReadShapes();
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(string), typeof(Glyph), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    // Button and navigation templates use the attached value without replacing the text label.
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached(
        "Icon", typeof(string), typeof(Glyph));

    public static void SetIcon(DependencyObject target, string value) => target.SetValue(IconProperty, value);
    public static string GetIcon(DependencyObject target) => (string)target.GetValue(IconProperty);

    static Glyph()
    {
        WidthProperty.OverrideMetadata(typeof(Glyph), new FrameworkPropertyMetadata(18d));
        HeightProperty.OverrideMetadata(typeof(Glyph), new FrameworkPropertyMetadata(18d));
        FocusableProperty.OverrideMetadata(typeof(Glyph), new FrameworkPropertyMetadata(false));
        IsHitTestVisibleProperty.OverrideMetadata(typeof(Glyph), new FrameworkPropertyMetadata(false));
        ForegroundProperty.OverrideMetadata(typeof(Glyph), new FrameworkPropertyMetadata(SystemColors.ControlTextBrush,
            FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));
    }

    public string? Kind { get => (string?)GetValue(KindProperty); set => SetValue(KindProperty, value); }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        double scale = Math.Min(ActualWidth, ActualHeight) / 24;
        if (Kind is not { } kind || scale <= 0 || !Shapes.TryGetValue(kind, out var shape)) return;
        drawing.PushTransform(new MatrixTransform(scale, 0, 0, scale,
            (ActualWidth - 24 * scale) / 2, (ActualHeight - 24 * scale) / 2));
        drawing.DrawGeometry(null, new Pen(Foreground, 1.7)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
        }, shape);
        drawing.Pop();
    }

    private static Dictionary<string, Geometry> ReadShapes()
    {
        using var stream = typeof(Glyph).Assembly.GetManifestResourceStream("CampusLink.UI.icons.svg")
            ?? throw new InvalidOperationException("CampusLink icon artwork is missing.");
        XNamespace svg = "http://www.w3.org/2000/svg";
        return XDocument.Load(stream).Root!.Elements(svg + "symbol").ToDictionary(
            symbol => symbol.Attribute("id")!.Value,
            symbol =>
            {
                var geometry = Geometry.Parse(symbol.Element(svg + "path")!.Attribute("d")!.Value);
                geometry.Freeze();
                return geometry;
            }, StringComparer.Ordinal);
    }
}
