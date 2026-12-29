using System.Windows.Automation;
using System.Windows.Media;
using CampusLink.UI;

namespace CampusLink.App;

/// <summary>A local filter. The prompt is not part of the value and Esc clears only this field.</summary>
internal sealed class SearchField : Border
{
    private readonly TextBox input=new()
    {
        Padding=new(0), BorderThickness=new(0), Background=Brushes.Transparent,
        MaxLength=256, MinHeight=28, VerticalContentAlignment=VerticalAlignment.Center
    };
    internal string Query { get => input.Text.Trim(); set => input.Text=value; }
    internal event Action? Changed;

    private readonly TextBlock hint = new() { VerticalAlignment=VerticalAlignment.Center,
        TextTrimming=TextTrimming.CharacterEllipsis,IsHitTestVisible=false,Margin=new(2,0,2,0) };
    private readonly bool escapeClears;

    internal SearchField(string name,string prompt,bool escapeClears=true)
    {
        this.escapeClears=escapeClears;
        CornerRadius=new(8);
        BorderThickness=new(1);
        MinHeight=34;
        SetResourceReference(BackgroundProperty,"Inset");
        SetResourceReference(BorderBrushProperty,"Line");
        var body=new DockPanel();
        Child=body;
        var icon=new Glyph { Kind="search",Width=15,Height=15,Margin=new(9,0,7,0) };
        icon.SetResourceReference(Control.ForegroundProperty,"Soft");
        body.Children.Add(icon);
        var clear=new Button { Width=28,MinHeight=26,Padding=new(4),Margin=new(0,2,2,2),ToolTip=escapeClears ? "清除搜索 · Esc" : "清除搜索",
            Visibility=Visibility.Collapsed };
        clear.SetResourceReference(StyleProperty,"Quiet");
        Glyph.SetIcon(clear,"close");
        AutomationProperties.SetName(clear,"清除"+name);
        clear.Click+=(_,_)=>{ Clear(); input.Focus(); };
        DockPanel.SetDock(clear,Dock.Right);
        body.Children.Add(clear);

        hint.SetResourceReference(StyleProperty,"Low");
        AutomationProperties.SetName(input,name);
        SetPrompt(prompt);
        input.TextChanged+=(_,_)=>
        {
            bool empty=input.Text.Length==0;
            hint.Visibility=empty ? Visibility.Visible : Visibility.Collapsed;
            clear.Visibility=empty ? Visibility.Collapsed : Visibility.Visible;
            Changed?.Invoke();
        };
        input.PreviewKeyDown+=(_,e)=>
        {
            if (!escapeClears || e.Key!=Key.Escape || input.Text.Length==0) return;
            Clear();
            e.Handled=true;
        };
        body.Children.Add(new Grid { Children={input,hint} });
        IsKeyboardFocusWithinChanged+=(_,_)=>SetResourceReference(BorderBrushProperty,IsKeyboardFocusWithin ? "Accent" : "Line");
        MouseLeftButtonDown+=(_,_)=>input.Focus();
    }

    internal void SetPrompt(string prompt)
    {
        hint.Text=prompt;
        AutomationProperties.SetHelpText(input,prompt);
        input.ToolTip=prompt+(escapeClears ? " · Esc 清除" : " · Esc 关闭");
    }

    internal void Clear() => input.Clear();
    internal void FocusSearch()
    {
        BringIntoView();
        input.Focus();
        input.SelectAll();
    }
}
