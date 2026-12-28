using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CsHighlights.Heat;

namespace CsHighlights.Player;

internal sealed class HeatSurface : FrameworkElement
{
    private HeatPicture? model;
    private HeatSurface? twin;
    private Point? pin, hover, down;
    private Vector pan, dragFrom;
    private double zoom=1;
    private bool dragged;
    private DrawingGroup? marks;
    private readonly List<(Point At, Geometry Shape)> sites = [];
    private static Pen Line(string color,double width)
    {
        var p=new Pen(new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)),width);
        p.Freeze();
        return p;
    }
    private static readonly Pen GridLine=Line("#152F3843",1), Tick=Line("#33445560",1),
        White=Line("#F0FFFFFF",1.25), Shadow=Line("#9A050911",3), Dot=Line("#C00C121C",.95),
        Accent=Line("#FF63DFCD",1.75), Outline=Line("#AD050911",2.6);
    public bool Dots { get; private set; }
    internal Point? Spot => model is { Scale: >0 } ? pin ?? hover ?? model.Peak : null;
    internal void Link(HeatSurface? partner) => twin=partner;
    public event Action<double, HeatTotals?, string>? Inspect;

    public HeatSurface()
    {
        ClipToBounds=true;
        Focusable=true;
        Cursor=Cursors.Cross;
        RenderOptions.SetBitmapScalingMode(this,BitmapScalingMode.Linear);
        LostMouseCapture+=(_,_)=>{down=null; Cursor=Cursors.Cross;};
        MouseLeave+=(_,_)=>{hover=null; Update();};
        MouseRightButtonDown+=(_,e)=>{pin=null;hover=null;Update();e.Handled=true;};
    }
    internal void Show(HeatPicture? result,bool reset)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
        model=result;
        hover=null;
        marks=null;
        sites.Clear();
        if (result?.Radar.Image!=null)
            foreach(var (label,u,v) in HeatMaps.Sites(result.Radar.Key,result.Radar.Lower))
            {
                var text=new FormattedText(label,System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,new Typeface(new FontFamily("Segoe UI"),FontStyles.Normal,
                        FontWeights.Black,FontStretches.Normal),16,Brushes.White,VisualTreeHelper.GetDpi(this).PixelsPerDip);
                var shape=text.BuildGeometry(new Point(-text.Width/2,-text.Height/2));
                shape.Freeze();
                sites.Add((new Point(u,v),shape));
            }
        if (reset || result==null) {zoom=1; pan=new();pin=null;}
        if (result?.Kind is HeatKind kind && kind!=HeatKind.Time)
        {
            marks=new DrawingGroup();
            using (var d=marks.Open())
                foreach(var p in result.Field.Events(kind))
                    d.DrawEllipse(Brushes.White,Dot,new Point(p.U*1024,p.V*1024),2.25,2.25);
            marks.Freeze();
        }
        Update();
    }
    internal void ToggleDots(bool show) { Dots=show;InvalidateVisual(); }

    private Point Center => new(ActualWidth/2,ActualHeight/2);
    private Rect ImageRect()
    {
        var b=model?.Bounds ?? new Rect(0,0,1,1);
        double border=2*HeatField.Radius/(model?.Field.Frame.Span ?? 4096);
        double length=Math.Max(1,Math.Min((ActualWidth-8)/(b.Width+border),(ActualHeight-8)/(b.Height+border))*zoom);
        var c=Center + pan;
        return new(c.X-(b.X+b.Width/2)*length,c.Y-(b.Y+b.Height/2)*length,length,length);
    }
    private Point ToMap(Point point)
    {
        var rect=ImageRect();
        return new((point.X-rect.Left)/rect.Width,(point.Y-rect.Top)/rect.Height);
    }
    private static Point ToView(Rect rect,Point p) => new(rect.Left+p.X*rect.Width,rect.Top+p.Y*rect.Height);
    private void Constrain()
    {
        if (model==null) return;
        double edge=ImageRect().Width;
        double x=Math.Max(0,(edge*model.Bounds.Width-ActualWidth)/2+12);
        double y=Math.Max(0,(edge*model.Bounds.Height-ActualHeight)/2+12);
        pan=new(Math.Clamp(pan.X,-x,x),Math.Clamp(pan.Y,-y,y));
    }
    private void Update()
    {
        InvalidateVisual();
        if (twin!=null)
        {
            // Both panes have identical map bounds. Copy the state once
            // without generating a reciprocal mouse or focus event.
            twin.zoom=zoom;
            twin.pan=pan;
            twin.pin=pin;
            twin.hover=hover;
            twin.InvalidateVisual();
        }
        if (model==null || model.Scale==0) { Inspect?.Invoke(zoom,null,"局部"); return; }
        Point p=pin ?? hover ?? model.Peak;
        Inspect?.Invoke(zoom,model.Field.Near(p.X,p.Y),pin.HasValue?"已固定":hover.HasValue?"指针区域":"热点区域");
    }
    public void Reset()
    {
        zoom=1;
        pan=new();
        pin=null;
        hover=null;
        Update();
    }
    internal void Locate(HeatLocation at)
    {
        pin=new(at.U,at.V);
        pan+=Center-ToView(ImageRect(),pin.Value);
        Constrain();
        Update();
    }
    public void Zoom(double amount,Point? anchor=null)
    {
        if (model==null) return;
        double old=zoom;
        Vector v=(anchor ?? (pin.HasValue ? ToView(ImageRect(),pin.Value) : Center))-Center;
        zoom=Math.Clamp(zoom*amount,1,6);
        pan=pan*(zoom/old)-v*(zoom/old-1);
        Constrain();
        Update();
    }
    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        Constrain();
        if (twin!=null)
        {
            twin.pan=pan;
            twin.InvalidateVisual();
        }
        InvalidateVisual();
    }
    protected override void OnRender(DrawingContext d)
    {
        base.OnRender(d);
        d.DrawRectangle(Brushes.Transparent,null,new Rect(RenderSize));
        for (double x=Center.X%40+.5;x<ActualWidth;x+=40)
            d.DrawLine(GridLine,new(x,0),new(x,ActualHeight));
        for (double y=Center.Y%40+.5;y<ActualHeight;y+=40)
            d.DrawLine(GridLine,new(0,y),new(ActualWidth,y));
        for (double x=Center.X%120+.5;x<ActualWidth;x+=120)
        for (double y=Center.Y%120+.5;y<ActualHeight;y+=120)
        {
            d.DrawLine(Tick,new(x-2,y),new(x+2,y));
            d.DrawLine(Tick,new(x,y-2),new(x,y+2));
        }
        if (model==null) return;
        Rect rect=ImageRect();
        if (model.Radar.Image!=null) d.DrawImage(model.Radar.Image,rect);
        d.PushOpacity(.89);
        d.DrawImage(model.Colors,rect);
        d.Pop();
        if (model.Radar.Details!=null) d.DrawImage(model.Radar.Details,rect);
        foreach (var (at,shape) in sites)
        {
            var p=ToView(rect,at);
            if ((p-ToView(rect,pin ?? hover ?? model.Peak)).Length<14) continue;
            d.PushTransform(new TranslateTransform(p.X,p.Y));
            d.DrawGeometry(null,Outline,shape);
            d.DrawGeometry(Brushes.White,null,shape);
            d.Pop();
        }
        if (Dots && marks!=null)
        {
            d.PushTransform(new MatrixTransform(rect.Width/1024,0,0,rect.Height/1024,rect.X,rect.Y));
            d.DrawDrawing(marks);
            d.Pop();
        }
        if (model.Scale<=0) return;
        Point spot=ToView(rect,pin ?? hover ?? model.Peak);
        double radius=rect.Width*HeatField.Radius/model.Field.Frame.Span;
        d.DrawEllipse(null,Shadow,spot,radius,radius);
        d.DrawEllipse(null,pin.HasValue?Accent:White,spot,radius,radius);
        d.DrawEllipse(Brushes.White,Dot,spot,2,2);
    }
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        Zoom(Math.Pow(1.24,e.Delta/120d),e.GetPosition(this));
        e.Handled=true;
    }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        if (e.ClickCount==2) {Reset();return;}
        down=e.GetPosition(this);
        dragged=false;
        dragFrom=pan;
        CaptureMouse();
        e.Handled=true;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        Point mouse=e.GetPosition(this);
        if (down is Point origin && IsMouseCaptured && zoom>1)
        {
            Vector offset=mouse-origin;
            if (!dragged && offset.Length>4) {dragged=true; Cursor=Cursors.SizeAll;}
            if (dragged) { pan=dragFrom+offset; Constrain(); }
        }
        var p=ToMap(mouse);
        hover=p.X is >=0 and <1 && p.Y is >=0 and <1 ? p : null;
        Update();
    }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (down==null) return;
        if (!dragged)
        {
            Point p=ToMap(e.GetPosition(this));
            pin=p.X is <0 or >=1 || p.Y is <0 or >=1 || pin.HasValue && (pin.Value-p).Length*ImageRect().Width<5 ? null : p;
        }
        ReleaseMouseCapture();
        Update();
        e.Handled=true;
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (model==null) return;
        var delta=e.Key switch
        {
            Key.Left => new Vector(-1,0), Key.Right => new Vector(1,0),
            Key.Up => new Vector(0,-1), Key.Down => new Vector(0,1), _=>default
        };
        if (delta.LengthSquared>0)
        {
            var p=(pin ?? hover ?? model.Peak)+delta*(8/ImageRect().Width);
            pin=new(Math.Clamp(p.X,0,.99999),Math.Clamp(p.Y,0,.99999));
            Update();
        }
        else if (e.Key is Key.Add or Key.OemPlus) Zoom(1.3);
        else if (e.Key is Key.Subtract or Key.OemMinus) Zoom(1/1.3);
        else if (e.Key is Key.Home or Key.D0 or Key.NumPad0) Reset();
        else return;
        e.Handled=true;
    }
}
