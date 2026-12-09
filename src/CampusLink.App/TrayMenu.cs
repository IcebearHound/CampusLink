using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using CampusLink.UI;
using Forms = System.Windows.Forms;
using Media = System.Windows.Media;
using SystemColors = System.Drawing.SystemColors;

namespace CampusLink.App;

internal sealed class TrayMenu : Forms.ContextMenuStrip
{
    private readonly Icon icon;
    private readonly Func<(bool Visible, bool Available)> widgetState;
    private readonly Func<int> requestCount;
    private readonly Forms.ToolStripLabel brand = new("CampusLink");
    private readonly Forms.ToolStripMenuItem open = new("打开主窗口");
    private readonly Forms.ToolStripMenuItem requests = new();
    private readonly Forms.ToolStripMenuItem widget = new();
    private readonly Forms.ToolStripMenuItem quit = new("退出 CampusLink");
    private readonly Font textFont = new("Segoe UI", 10);
    private readonly Font brandFont = new("Segoe UI", 10, System.Drawing.FontStyle.Bold);
    private readonly Dictionary<Forms.ToolStripItem, Bitmap> images = new();
    private bool highContrast;
    private int menuDpi;

    internal TrayMenu(Icon icon, Action showMain, Action toggleWidget, Action exit,
        Func<(bool Visible, bool Available)> widgetState, Func<int> requestCount, Action openRequest)
    {
        this.icon = icon;
        this.widgetState = widgetState;
        this.requestCount = requestCount;
        ShowImageMargin = false;
        ShowItemToolTips = false;
        Font = textFont;
        brand.Font = brandFont;
        open.Click += (_, _) => showMain();
        requests.Click += (_, _) => openRequest();
        widget.Click += (_, _) => toggleWidget();
        quit.Click += (_, _) => exit();
        Items.AddRange([brand, new Forms.ToolStripSeparator(), open, requests, widget, new Forms.ToolStripSeparator(), quit]);
        Renderer = new MenuRenderer(this);
    }

    protected override void OnOpening(CancelEventArgs e)
    {
        (bool visible, bool available) = widgetState();
        widget.Text = visible ? "隐藏小组件" : "显示小组件";
        widget.Enabled = available;
        int count = requestCount();
        requests.Available = count > 0;
        requests.Text = $"查看设备请求（{count}）";
        highContrast = Forms.SystemInformation.HighContrast;
        LayoutRows();
        base.OnOpening(e);
    }

    protected override void OnOpened(EventArgs e)
    {
        if (menuDpi != DeviceDpi) LayoutRows();
        // The native menu can be wider than its manually sized action rows.
        foreach (var item in Items.OfType<Forms.ToolStripMenuItem>()) item.Width = ClientSize.Width - item.Bounds.Left;
        Shape();
        base.OnOpened(e);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Visible) Shape();
    }

    private int Scale(int units) => (int)Math.Round(units * DeviceDpi / 96.0);
    private int Radius => highContrast ? 0 : Scale((int)((CornerRadius)Application.Current.FindResource("PopupMenuRadius")).TopLeft);

    private void LayoutRows()
    {
        menuDpi = DeviceDpi;
        SuspendLayout();
        try
        {
            foreach (Forms.ToolStripItem item in Items)
            {
                item.AutoSize = false;
                item.Margin = Forms.Padding.Empty;
                item.Size = new(Scale(214), Scale(item == brand ? 34 : item is Forms.ToolStripSeparator ? 9 : 38));
            }
            DisposeImages();
            if (!highContrast)
            {
                using var smallIcon = new Icon(icon, Scale(18), Scale(18));
                images[brand] = smallIcon.ToBitmap();
                images[open] = DrawGlyph("monitor", TextColor(open, false), Scale(19));
                if (requests.Available) images[requests] = DrawGlyph("devices", TextColor(requests, false), Scale(19));
                images[widget] = DrawGlyph("widget", TextColor(widget, false), Scale(19));
                images[quit] = DrawGlyph("close", TextColor(quit, false), Scale(19));
            }
        }
        finally { ResumeLayout(true); }
    }

    private void Shape()
    {
        if (Width < 2 || Height < 2) return;
        var previous = Region;
        using var path = Outline(new(0, 0, Width, Height), Radius);
        Region = Radius == 0 ? null : new Region(path);
        previous?.Dispose();
    }

    private static GraphicsPath Outline(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        if (radius == 0) path.AddRectangle(bounds);
        else path.AddRoundedRectangle(bounds, new System.Drawing.Size(Math.Min(radius, bounds.Width / 2), Math.Min(radius, bounds.Height / 2)));
        return path;
    }

    private static Bitmap DrawGlyph(string kind, Color color, int size)
    {
        var glyph = new Glyph { Kind = kind, Width = size, Height = size,
            Foreground = new Media.SolidColorBrush(Media.Color.FromArgb(color.A, color.R, color.G, color.B)) };
        glyph.Measure(new System.Windows.Size(size, size));
        glyph.Arrange(new Rect(0, 0, size, size));
        var render = new Media.Imaging.RenderTargetBitmap(size, size, 96, 96, Media.PixelFormats.Pbgra32);
        render.Render(glyph);
        var image = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        var data = image.LockBits(new(0, 0, size, size), ImageLockMode.WriteOnly, image.PixelFormat);
        try { render.CopyPixels(Int32Rect.Empty, data.Scan0, data.Stride * size, data.Stride); }
        finally { image.UnlockBits(data); }
        return image;
    }

    private static Color ColorFor(string resource)
    {
        var color = ((Media.SolidColorBrush)Application.Current.FindResource(resource)).Color;
        return Color.FromArgb(color.A, color.R, color.G, color.B);
    }

    private Color TextColor(Forms.ToolStripItem item, bool selected) => highContrast
        ? !item.Enabled ? SystemColors.GrayText : selected ? SystemColors.HighlightText : SystemColors.MenuText
        : ColorFor(!item.Enabled ? "Soft" : item == open || item == requests ? "Accent" : item == quit ? "Warn" : "Ink");

    private void DisposeImages()
    {
        foreach (var image in images.Values) image.Dispose();
        images.Clear();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) DisposeImages();
        base.Dispose(disposing);
        if (disposing) { brandFont.Dispose(); textFont.Dispose(); }
    }

    private sealed class MenuRenderer(TrayMenu menu) : Forms.ToolStripRenderer
    {
        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e)
        {
            using var fill = new SolidBrush(menu.highContrast ? SystemColors.Menu : ColorFor("Panel"));
            e.Graphics.FillRectangle(fill, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
        {
            using var path = Outline(new(0, 0, menu.Width - 1, menu.Height - 1), menu.Radius);
            using var border = new Pen(menu.highContrast ? SystemColors.MenuText : ColorFor("Line"));
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawPath(border, path);
        }

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Enabled || (!e.Item.Selected && !e.Item.Pressed)) return;
            int inset = menu.Scale(6);
            int left = inset - e.Item.Bounds.Left;
            using var path = Outline(new(left, 1, menu.ClientSize.Width - 2 * inset, e.Item.Height - 2),
                menu.highContrast ? 0 : menu.Scale(7));
            using var fill = new SolidBrush(menu.highContrast ? SystemColors.Highlight
                : ColorFor(e.Item == menu.quit ? "WarnFill" : e.Item == menu.open || e.Item == menu.requests ? "Tint" : "Hover"));
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.FillPath(fill, path);
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
        {
            int inset = menu.Scale(12);
            using var pen = new Pen(menu.highContrast ? SystemColors.MenuText : ColorFor("Line"));
            e.Graphics.DrawLine(pen, inset, e.Item.Height / 2, e.Item.Width - inset, e.Item.Height / 2);
        }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            if (menu.images.TryGetValue(e.Item, out var image))
                e.Graphics.DrawImageUnscaled(image, menu.Scale(12), (e.Item.Height - image.Height) / 2);
            int left = menu.Scale(menu.highContrast ? 13 : 41);
            var text = new Rectangle(left, 0, e.Item.Width - left - menu.Scale(10), e.Item.Height);
            Forms.TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, text, menu.TextColor(e.Item, e.Item.Selected),
                Forms.TextFormatFlags.Left | Forms.TextFormatFlags.VerticalCenter | Forms.TextFormatFlags.SingleLine
                | Forms.TextFormatFlags.NoPadding | Forms.TextFormatFlags.EndEllipsis);
        }
    }
}
