using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PlayVault
{
    public enum BevelKind { Raised, Sunken, Flat }

    // Method: the one drawing primitive all themes share. In the Windows 95 / 98 themes it draws the classic two-line 3D edge (raised for buttons
    //         and windows, sunken for text boxes and lists). In the Japan and Terminal themes UseBevel is false and it draws a thin rounded
    //         (or square) outline instead. The colours come from the active theme's resources, so changing theme redraws everything.
    // Inputs: Kind, Fill and (optionally) any of the edge brushes; everything not set is taken from the theme.
    // Outputs: a decorator that draws its frame and lays its single child out inside it.
    public class BevelFrame : Decorator
    {
        private static DependencyProperty Prop<T>(string name, T def, bool measure = false) =>
            DependencyProperty.Register(name, typeof(T), typeof(BevelFrame),
                new FrameworkPropertyMetadata(def, FrameworkPropertyMetadataOptions.AffectsRender | (measure ? FrameworkPropertyMetadataOptions.AffectsMeasure : 0)));

        public static readonly DependencyProperty KindProperty = Prop("Kind", BevelKind.Raised);
        public static readonly DependencyProperty FillProperty = Prop<Brush>("Fill", null);
        public static readonly DependencyProperty HighlightProperty = Prop<Brush>("Highlight", null);
        public static readonly DependencyProperty LightProperty = Prop<Brush>("Light", null);
        public static readonly DependencyProperty ShadowProperty = Prop<Brush>("Shadow", null);
        public static readonly DependencyProperty DarkProperty = Prop<Brush>("Dark", null);
        public static readonly DependencyProperty LineProperty = Prop<Brush>("Line", null);
        public static readonly DependencyProperty UseBevelProperty = Prop("UseBevel", true, measure: true);
        public static readonly DependencyProperty RadiusProperty = Prop("Radius", 0.0);

        public BevelKind Kind { get => (BevelKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
        public Brush Fill { get => (Brush)GetValue(FillProperty); set => SetValue(FillProperty, value); }
        public Brush Highlight { get => (Brush)GetValue(HighlightProperty); set => SetValue(HighlightProperty, value); }
        public Brush Light { get => (Brush)GetValue(LightProperty); set => SetValue(LightProperty, value); }
        public Brush Shadow { get => (Brush)GetValue(ShadowProperty); set => SetValue(ShadowProperty, value); }
        public Brush Dark { get => (Brush)GetValue(DarkProperty); set => SetValue(DarkProperty, value); }
        public Brush Line { get => (Brush)GetValue(LineProperty); set => SetValue(LineProperty, value); }
        public bool UseBevel { get => (bool)GetValue(UseBevelProperty); set => SetValue(UseBevelProperty, value); }
        public double Radius { get => (double)GetValue(RadiusProperty); set => SetValue(RadiusProperty, value); }

        public BevelFrame() { SnapsToDevicePixels = true; }

        // Defaults follow the theme. They are applied after the XAML / template has set its own values (and only to properties still at their
        // default), because a value set in the constructor would be "local" and beat the values a control template sets.
        protected override void OnInitialized(EventArgs e)
        {
            base.OnInitialized(e);
            Default(FillProperty, "PanelBg"); Default(HighlightProperty, "Highlight"); Default(LightProperty, "Light"); Default(ShadowProperty, "Shadow");
            Default(DarkProperty, "Dark"); Default(LineProperty, "Line"); Default(UseBevelProperty, "UseBevel"); Default(RadiusProperty, "Radius");
        }

        private void Default(DependencyProperty p, string key)
        {
            if (DependencyPropertyHelper.GetValueSource(this, p).BaseValueSource == BaseValueSource.Default) SetResourceReference(p, key);
        }

        private double Inset => UseBevel ? 2 : 1;

        protected override Size MeasureOverride(Size constraint)
        {
            double i = Inset * 2;
            if (Child == null) return new Size(i, i);
            Child.Measure(new Size(Math.Max(0, constraint.Width - i), Math.Max(0, constraint.Height - i)));
            return new Size(Child.DesiredSize.Width + i, Child.DesiredSize.Height + i);
        }

        protected override Size ArrangeOverride(Size arrange)
        {
            double n = Inset, i = n * 2;
            Child?.Arrange(new Rect(n, n, Math.Max(0, arrange.Width - i), Math.Max(0, arrange.Height - i)));
            return arrange;
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 2 || h < 2) return;
            if (!UseBevel)
            {
                var pen = Line != null ? new Pen(Line, 1) : null;
                dc.DrawRoundedRectangle(Fill, pen, new Rect(0.5, 0.5, w - 1, h - 1), Radius, Radius);
                return;
            }
            dc.DrawRectangle(Fill, null, new Rect(0, 0, w, h));
            if (Kind == BevelKind.Flat) return;
            // Win95 rules. raised: outer top/left white, bottom/right black; inner top/left light grey, bottom/right dark grey. sunken: the reverse.
            Brush oTL, oBR, iTL, iBR;
            if (Kind == BevelKind.Raised) { oTL = Highlight; oBR = Dark; iTL = Light; iBR = Shadow; }
            else { oTL = Shadow; oBR = Highlight; iTL = Dark; iBR = Light; }
            Edges(dc, new Rect(0, 0, w, h), oTL, oBR);
            Edges(dc, new Rect(1, 1, w - 2, h - 2), iTL, iBR);
        }

        private static void Edges(DrawingContext dc, Rect r, Brush tl, Brush br)
        {
            dc.DrawRectangle(tl, null, new Rect(r.Left, r.Top, r.Width, 1));
            dc.DrawRectangle(tl, null, new Rect(r.Left, r.Top, 1, r.Height));
            dc.DrawRectangle(br, null, new Rect(r.Left, r.Bottom - 1, r.Width, 1));
            dc.DrawRectangle(br, null, new Rect(r.Right - 1, r.Top, 1, r.Height));
        }
    }
}
