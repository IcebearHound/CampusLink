using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Controls.Primitives;

namespace CampusLink.App;

// Keep a real text editor for paste, IME, keyboard selection and invitation links.
internal sealed class PairCodeInput : Grid
{
    private readonly UniformGrid slots=new() { Columns=8, Height=50, IsHitTestVisible=false };
    private readonly Border[] cells=new Border[8];
    private sealed class CodeGlyph : TextBlock
    {
        protected override AutomationPeer? OnCreateAutomationPeer() => null;
    }

    private readonly CodeGlyph[] letters=new CodeGlyph[8];
    private bool? segmented;
    private readonly Ellipse[] dots=new Ellipse[8];
    internal TextBox Editor { get; }=new() { MaxLength=46_000, MinHeight=50 };

    internal PairCodeInput()
    {
        Margin=new(0,5,0,0);
        AutomationProperties.SetName(Editor,"8 位配对码或邀请链接");

        Children.Add(slots);
        for (int i=0;i<cells.Length;i++)
        {
            var content=new Grid();
            var letter=letters[i]=new CodeGlyph
            {
                HorizontalAlignment=HorizontalAlignment.Center, VerticalAlignment=VerticalAlignment.Center,
                FontFamily=new("Consolas"), FontSize=20, FontWeight=FontWeights.Bold
            };
            var dot=dots[i]=new Ellipse { Width=6, Height=6, HorizontalAlignment=HorizontalAlignment.Center, VerticalAlignment=VerticalAlignment.Center };
            dot.SetResourceReference(Shape.FillProperty,"InputLine");
            content.Children.Add(letter);
            content.Children.Add(dot);
            var cell=cells[i]=new Border
            {
                Child=content, CornerRadius=new(8), BorderThickness=new(1),
                Margin=new(i==0?0:i==4?5:2,0,i==7?0:i==3?5:2,0)
            };
            slots.Children.Add(cell);
        }
        Children.Add(Editor);
        Editor.TextChanged+=(_,_)=>Paint();
        Editor.SelectionChanged+=(_,_)=>Paint();
        Editor.IsKeyboardFocusedChanged+=(_,_)=>Paint();
        Editor.PreviewMouseLeftButtonDown+=(_,e)=>
        {
            if (slots.Visibility!=Visibility.Visible || e.ClickCount!=1 || Keyboard.Modifiers!=ModifierKeys.None) return;
            int index=0;
            foreach (var cell in cells)
            {
                if (e.GetPosition(cell).X<cell.ActualWidth/2) break;
                index++;
            }
            int cursor=0;
            while (cursor<Editor.Text.Length && (!char.IsAsciiLetterOrDigit(Editor.Text[cursor]) || index-->0))
                cursor++;
            Editor.Focus();
            Editor.Select(cursor,0);
            e.Handled=true;
        };
        Paint();
    }

    private static bool Separator(char c) => char.IsWhiteSpace(c) || c=='-';

    private void Paint()
    {
        var raw=Editor.Text;
        var code=string.Concat(raw.Where(c=>!Separator(c))).ToUpperInvariant().Replace('O','0').Replace('I','1').Replace('L','1');
        bool showSlots=code.Length<=cells.Length && code.All(char.IsAsciiLetterOrDigit);
        if (segmented!=showSlots)
        {
            segmented=showSlots;
            slots.Visibility=showSlots ? Visibility.Visible : Visibility.Collapsed;
            if (showSlots) Editor.SetResourceReference(StyleProperty,"PairCodeEditor");
            else Editor.ClearValue(StyleProperty);
        }
        if (!showSlots) return;
        int start=raw.Take(Editor.SelectionStart).Count(c=>!Separator(c));
        int end=start+raw.Skip(Editor.SelectionStart).Take(Editor.SelectionLength).Count(c=>!Separator(c));
        for (int i=0;i<cells.Length;i++)
        {
            bool filled=i<code.Length;
            bool selected=Editor.IsKeyboardFocused && i>=start && i<end;
            bool active=Editor.IsKeyboardFocused && i==Math.Min(end,cells.Length-1);
            cells[i].BorderThickness=new(active?2:1);
            cells[i].SetResourceReference(Border.BorderBrushProperty,active?"Accent":"Line");
            cells[i].SetResourceReference(Border.BackgroundProperty,selected?"Accent":filled?"Tint":"Inset");
            letters[i].SetResourceReference(TextBlock.ForegroundProperty,selected?"AccentInk":"Ink");
            letters[i].Text=filled?code[i].ToString():"";
            dots[i].Visibility=filled?Visibility.Collapsed:Visibility.Visible;
        }
    }
}
