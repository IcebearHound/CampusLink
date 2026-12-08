using System.Drawing;
using System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace CampusLink.App;

internal sealed class TrayMenu : Forms.ContextMenuStrip
{
    internal TrayMenu()
    {
        ShowImageMargin = false;
        Padding = new Forms.Padding(5);
        Renderer = new MenuRenderer();
    }

    protected override void OnItemAdded(Forms.ToolStripItemEventArgs e)
    {
        if (e.Item is { } item) item.Padding = new Forms.Padding(12,4,12,4);
        base.OnItemAdded(e);
    }

    protected override void OnOpening(System.ComponentModel.CancelEventArgs e)
    {
        ForeColor = ColorFor("Ink");
        base.OnOpening(e);
        Shape();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Visible) Shape();
    }

    private void Shape()
    {
        if (Width < 2 || Height < 2) return;
        using var path = Outline(new Rectangle(0,0,Width,Height), Radius);
        var previous = Region;
        Region = new Region(path);
        previous?.Dispose();
    }

    private int Radius => (int)Math.Round(((CornerRadius)Application.Current.FindResource("PopupMenuRadius")).TopLeft * DeviceDpi / 96);

    private static GraphicsPath Outline(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        path.AddRoundedRectangle(bounds, new System.Drawing.Size(Math.Min(radius,bounds.Width/2),Math.Min(radius,bounds.Height/2)));
        return path;
    }

    private static Color ColorFor(string resource)
    {
        var color = ((SolidColorBrush)Application.Current.FindResource(resource)).Color;
        return Color.FromArgb(color.A,color.R,color.G,color.B);
    }

    private sealed class MenuRenderer : Forms.ToolStripRenderer
    {
        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e)
        {
            using var fill = new SolidBrush(ColorFor("Panel"));
            e.Graphics.FillRectangle(fill,e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
        {
            var menu = (TrayMenu)e.ToolStrip;
            using var path = Outline(new Rectangle(0,0,menu.Width-1,menu.Height-1),menu.Radius);
            using var border = new Pen(ColorFor("Line"));
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawPath(border,path);
        }

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected && !e.Item.Pressed) return;
            using var path = Outline(new Rectangle(System.Drawing.Point.Empty,e.Item.Size),5);
            using var fill = new SolidBrush(ColorFor("Hover"));
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.FillPath(fill,path);
        }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = ColorFor("Ink");
            base.OnRenderItemText(e);
        }
    }
}
