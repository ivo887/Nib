using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Nib.App.Ink;
using Nib.Core.Model;

namespace Nib.App.Shell;

/// <summary>
/// Light and depth for the Glass style, all on the compositor so nothing here touches layout or the ink thread:
/// <list type="bullet">
/// <item><b>Pointer light</b>: each glass panel carries a soft sheen (an 18rem radial highlight, 12 % white on dark glass)
///   that rests near the top-left edge and sits exactly under the mouse or hovering pen. The compositor places it from
///   Windows' own pointer-position property set, so tracking costs no UI-thread work per move; only crossing the edge
///   animates (a short blend between the parked spot and the pointer). Touch never moves it.</item>
/// <item><b>Brighter edge</b>: large panels brighten their rim instead of scaling: half way while the pointer is over them
///   or focus is inside, fully while keyboard focus is inside (the :focus-visible case, 3:1 against the panel).</item>
/// <item><b>Depth</b>: floating panels get a ThemeShadow at an elevation that orders them (Windows 11 renders it as a drop
///   shadow), and small cards lift 3 DIPs with a deeper shadow while gazed at.</item>
/// </list>
/// Everything is attached once and switched by <see cref="Configure"/>; under the Fluent style the visuals are hidden and
/// the elements keep exactly the shadow and translation they had before. Reduced motion (Windows' "Animation effects" off)
/// keeps the light parked and drops the lift; the edge still fades, since an opacity change isn't vestibular motion.
/// </summary>
internal static class GlassEffects
{
    private sealed class PanelState
    {
        public FrameworkElement El = null!;
        public ContainerVisual Root = null!;
        public SpriteVisual SheenVisual = null!;
        public CompositionRadialGradientBrush Sheen = null!;
        public CompositionColorGradientStop SheenIn = null!, SheenOut = null!;
        public CompositionRoundedRectangleGeometry ClipGeometry = null!, RimGeometry = null!;
        public ShapeVisual Rim = null!;
        public CompositionColorBrush RimBrush = null!;
        /// <summary>"Rest" (the parked light, Vector2) and "Mix" (0 parked, 1 on the pointer); read by <see cref="LightExpression"/>.</summary>
        public CompositionPropertySet Props = null!;
        public ExpressionAnimation LightExpression = null!;
        public bool LightRunning;
        /// <summary>The edge glint: the pointer light caught by the panel's rim (a radial brush on a stroke-only shape).</summary>
        public CompositionRadialGradientBrush Glint = null!;
        public CompositionColorGradientStop GlintIn = null!, GlintOut = null!;
        public ShapeVisual GlintVisual = null!;
        /// <summary>The light's own layer: a hit-test-invisible Border placed under the panel's content (see <see cref="AttachPanel"/>).</summary>
        public Border Host = null!;
        public Vector2 HostSize;
        public float Radius;
        public bool Hovered, PointerFocus, KeyboardFocus;
        public float RimTarget = -1f;
        public Vector2 Size;
    }

    private sealed class LiftState
    {
        public float RestZ, LiftZ;
        public bool Hovered;
    }

    private static readonly ConditionalWeakTable<FrameworkElement, PanelState> s_panels = new();
    private static readonly List<WeakReference<FrameworkElement>> s_attached = new();
    private static readonly ConditionalWeakTable<FrameworkElement, LiftState> s_lifts = new();
    private static readonly List<WeakReference<FrameworkElement>> s_lifted = new();
    private static readonly List<(WeakReference<UIElement> El, float Z)> s_depths = new();
    private static ThemeShadow? s_shadow;
    private static CubicBezierEasingFunction? s_easeOut;
    private static bool s_enabled, s_motion;

    /// <summary>Glass style showing.</summary>
    public static bool Enabled => s_enabled;
    /// <summary>Pointer-following light and hover lift allowed (Glass on, micro-interactions on, Windows animations on).</summary>
    public static bool Motion => s_enabled && s_motion;

    /// <summary>Switches every attached effect on or off (style change, theme change, animation settings change).</summary>
    public static void Configure(bool enabled, bool motion)
    {
        s_enabled = enabled;
        s_motion = motion;
        ForEach(s_attached, el => { if (s_panels.TryGetValue(el, out var st)) Refresh(st); });
        ForEach(s_lifted, el => { if (s_lifts.TryGetValue(el, out var lt)) Rest(el, lt, instant: true); });
        for (int i = s_depths.Count - 1; i >= 0; i--)
        {
            if (!s_depths[i].El.TryGetTarget(out var el)) { s_depths.RemoveAt(i); continue; }
            ApplyDepth(el, s_depths[i].Z);
        }
    }

    private static void ForEach(List<WeakReference<FrameworkElement>> list, Action<FrameworkElement> act)
    {
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (!list[i].TryGetTarget(out var el)) { list.RemoveAt(i); continue; }
            try { act(el); } catch (Exception e) { System.Diagnostics.Debug.WriteLine("GlassEffects: " + e.Message); }
        }
    }

    // ------------------------------------------------------------------ pointer light + edge

    /// <summary>
    /// Gives a glass panel its pointer light and focus edge. <paramref name="cornerRadius"/> must match the panel's own
    /// (update it with <see cref="SetCornerRadius"/> when the panel's radius changes). Safe to call more than once.
    /// </summary>
    public static void AttachPanel(Border el, float cornerRadius, float sheenRadius = 288f)
    {
        if (s_panels.TryGetValue(el, out var existing)) { SetCornerRadius(el, cornerRadius); FitHost(existing); return; }
        try
        {
            var c = CompositionTarget.GetCompositorForCurrentThread();
            var st = new PanelState { El = el, Radius = cornerRadius };
            st.Sheen = c.CreateRadialGradientBrush();
            st.Sheen.MappingMode = CompositionMappingMode.Absolute;
            st.Sheen.EllipseRadius = new Vector2(sheenRadius, sheenRadius);
            st.SheenIn = c.CreateColorGradientStop(0f, Windows.UI.Color.FromArgb(0, 255, 255, 255));
            st.SheenOut = c.CreateColorGradientStop(0.7f, Windows.UI.Color.FromArgb(0, 255, 255, 255));
            st.Sheen.ColorStops.Add(st.SheenIn);
            st.Sheen.ColorStops.Add(st.SheenOut);
            st.SheenVisual = c.CreateSpriteVisual();
            st.SheenVisual.Brush = st.Sheen;
            st.ClipGeometry = c.CreateRoundedRectangleGeometry();
            st.SheenVisual.Clip = c.CreateGeometricClip(st.ClipGeometry);

            st.RimGeometry = c.CreateRoundedRectangleGeometry();
            st.RimGeometry.Offset = new Vector2(0.5f, 0.5f);
            st.RimBrush = c.CreateColorBrush(Windows.UI.Color.FromArgb(0, 255, 255, 255));
            var rimShape = c.CreateSpriteShape(st.RimGeometry);
            rimShape.StrokeBrush = st.RimBrush;
            rimShape.StrokeThickness = 1f;
            st.Rim = c.CreateShapeVisual();
            st.Rim.Shapes.Add(rimShape);
            st.Rim.Opacity = 0f;

            // The glint rides the same 1 DIP edge, lit only near the pointer, so the light reads on every panel without
            // ever sitting on top of text.
            st.Glint = c.CreateRadialGradientBrush();
            st.Glint.MappingMode = CompositionMappingMode.Absolute;
            st.Glint.EllipseRadius = new Vector2(sheenRadius * 0.75f, sheenRadius * 0.75f);
            st.GlintIn = c.CreateColorGradientStop(0f, Windows.UI.Color.FromArgb(0, 255, 255, 255));
            st.GlintOut = c.CreateColorGradientStop(1f, Windows.UI.Color.FromArgb(0, 255, 255, 255));
            st.Glint.ColorStops.Add(st.GlintIn);
            st.Glint.ColorStops.Add(st.GlintOut);
            var glintShape = c.CreateSpriteShape(st.RimGeometry);
            glintShape.StrokeBrush = st.Glint;
            glintShape.StrokeThickness = 1.25f;
            st.GlintVisual = c.CreateShapeVisual();
            st.GlintVisual.Shapes.Add(glintShape);

            st.Root = c.CreateContainerVisual();
            st.Root.Children.InsertAtTop(st.Rim);
            st.Root.Children.InsertAtTop(st.GlintVisual);
            st.Root.IsVisible = false;

            // The light is placed by the compositor itself: Windows keeps the pointer's position over this element in a
            // property set, and an expression blends the parked spot toward it. No pointer-move events, no per-frame code
            // and no allocations on the UI thread; the light is exactly where the pointer is on every frame, and costs
            // nothing while the pointer is elsewhere (an expression only re-evaluates when its inputs change).
            st.Props = c.CreatePropertySet();
            st.Props.InsertVector2("Rest", Vector2.Zero);
            st.Props.InsertScalar("Mix", 0f);
            var pointer = ElementCompositionPreview.GetPointerPositionPropertySet(el);
            st.LightExpression = c.CreateExpressionAnimation("Lerp(props.Rest, Vector2(pointer.Position.X, pointer.Position.Y), props.Mix)");
            st.LightExpression.SetReferenceParameter("props", st.Props);
            st.LightExpression.SetReferenceParameter("pointer", pointer);

            ElementCompositionPreview.SetElementChildVisual(el, st.Root); // edge + glint: above the content (strokes only)

            // The light itself lies UNDER the panel's content, on the glass, like the spec's background radial-gradient:
            // the panel's child moves into a Grid whose first child is an empty, hit-test-invisible host for the sheen.
            // Text is drawn on top of the light, so it lights the whole panel without ever veiling words.
            var content = el.Child;
            el.Child = null;
            var stack = new Grid();
            st.Host = new Border { IsHitTestVisible = false };
            stack.Children.Add(st.Host);
            if (content is not null) stack.Children.Add(content);
            el.Child = stack;
            FitHost(st);
            ElementCompositionPreview.SetElementChildVisual(st.Host, st.SheenVisual);
            st.Host.SizeChanged += (_, e) => ResizeHost(st, (float)e.NewSize.Width, (float)e.NewSize.Height);
            s_panels.Add(el, st);
            s_attached.Add(new WeakReference<FrameworkElement>(el));

            el.SizeChanged += (_, e) => Resize(st, (float)e.NewSize.Width, (float)e.NewSize.Height);
            el.ActualThemeChanged += (_, _) => Refresh(st);
            el.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, e) =>
            {
                if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
                st.Hovered = true;
                UpdateRim(st);
                MixLight(st, on: true);
            }), handledEventsToo: true);
            void Leave(object _, PointerRoutedEventArgs __)
            {
                if (!st.Hovered) return;
                st.Hovered = false;
                UpdateRim(st);
                MixLight(st, on: false);
            }
            el.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(Leave), handledEventsToo: true);
            el.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(Leave), handledEventsToo: true);
            el.GotFocus += (_, _) => SyncFocus(st); // routed: bubbles up from whatever inside the panel took focus
            el.LostFocus += (_, _) => SyncFocus(st);

            Resize(st, (float)el.ActualWidth, (float)el.ActualHeight);
            Refresh(st);
        }
        catch (Exception e) { System.Diagnostics.Debug.WriteLine("GlassEffects.AttachPanel: " + e.Message); }
    }

    public static void SetCornerRadius(FrameworkElement el, float radius)
    {
        if (!s_panels.TryGetValue(el, out var st) || st.Radius == radius) return;
        st.Radius = radius;
        Resize(st, st.Size.X, st.Size.Y);
    }

    private static void Resize(PanelState st, float w, float h)
    {
        if (!(w > 0) || !(h > 0)) return;
        st.Size = new Vector2(w, h);
        var size = st.Size;
        st.Root.Size = size;
        st.Rim.Size = size;
        st.GlintVisual.Size = size;
        float r = Math.Clamp(st.Radius, 0f, Math.Min(w, h) * 0.5f);
        st.RimGeometry.Size = new Vector2(Math.Max(0, w - 1f), Math.Max(0, h - 1f));
        st.RimGeometry.CornerRadius = new Vector2(Math.Max(0, r - 0.5f), Math.Max(0, r - 0.5f));
        st.Props.InsertVector2("Rest", RestPoint(st));
    }

    /// <summary>Stretches the light host over the panel's padding so the light reaches the glass edge, not just the content box.</summary>
    private static void FitHost(PanelState st)
    {
        if (st.Host is null || st.El is not Border b) return;
        var p = b.Padding;
        var m = new Thickness(-p.Left, -p.Top, -p.Right, -p.Bottom);
        if (st.Host.Margin != m) st.Host.Margin = m;
    }

    private static void ResizeHost(PanelState st, float w, float h)
    {
        if (!(w > 0) || !(h > 0)) return;
        st.HostSize = new Vector2(w, h);
        st.SheenVisual.Size = st.HostSize;
        float r = Math.Clamp(st.Radius - 1f, 0f, Math.Min(w, h) * 0.5f); // inside the 1 DIP border
        st.ClipGeometry.Size = st.HostSize;
        st.ClipGeometry.CornerRadius = new Vector2(r, r);
    }

    private static Vector2 RestPoint(PanelState st) => new(st.Size.X * 0.3f, 0f); // the spec's --mx 30%, --my 0%

    private static ScalarKeyFrameAnimation? s_mixIn, s_mixOut;

    /// <summary>
    /// Slides the light from its parked spot onto the pointer (and back when the pointer leaves) with a short ease-out on the
    /// blend, so crossing a panel's edge never makes the light jump. Two shared animation objects, reused for every panel.
    /// </summary>
    private static void MixLight(PanelState st, bool on)
    {
        if (!st.Root.IsVisible) return;
        if (on && !Motion) return; // reduced motion / micro-interactions off: the light stays parked
        var c = st.Props.Compositor;
        s_easeOut ??= c.CreateCubicBezierEasingFunction(new Vector2(0.23f, 1f), new Vector2(0.32f, 1f));
        if (s_mixIn is null)
        {
            s_mixIn = c.CreateScalarKeyFrameAnimation();
            s_mixIn.InsertKeyFrame(1f, 1f, s_easeOut);
            s_mixIn.Duration = TimeSpan.FromMilliseconds(140);
            s_mixOut = c.CreateScalarKeyFrameAnimation();
            s_mixOut.InsertKeyFrame(1f, 0f, s_easeOut);
            s_mixOut.Duration = TimeSpan.FromMilliseconds(320);
        }
        StartLight(st);
        st.Props.StartAnimation("Mix", on ? s_mixIn : s_mixOut!);
    }

    private static void StartLight(PanelState st)
    {
        if (st.LightRunning) return;
        st.LightRunning = true;
        st.Sheen.StartAnimation("EllipseCenter", st.LightExpression);
        st.Glint.StartAnimation("EllipseCenter", st.LightExpression);
    }

    private static void ParkLight(PanelState st)
    {
        st.Props.StopAnimation("Mix");
        st.Props.InsertScalar("Mix", 0f);
        st.Props.InsertVector2("Rest", RestPoint(st));
        StartLight(st);
    }

    private static void SyncFocus(PanelState st)
    {
        st.KeyboardFocus = st.PointerFocus = false;
        if (st.El.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject focused && IsWithin(focused, st.El))
        {
            var state = (focused as Control)?.FocusState ?? FocusState.Programmatic;
            if (state == FocusState.Keyboard) st.KeyboardFocus = true;
            else st.PointerFocus = true;
        }
        UpdateRim(st);
    }

    private static bool IsWithin(DependencyObject? d, DependencyObject ancestor)
    {
        for (; d is not null; d = VisualTreeHelper.GetParent(d))
            if (ReferenceEquals(d, ancestor)) return true;
        return false;
    }

    private static void UpdateRim(PanelState st)
    {
        float target = !s_enabled ? 0f : st.KeyboardFocus ? 1f : (st.Hovered || st.PointerFocus) ? 0.55f : 0f;
        if (target == st.RimTarget) return;
        st.RimTarget = target;
        var c = st.Rim.Compositor;
        s_easeOut ??= c.CreateCubicBezierEasingFunction(new Vector2(0.23f, 1f), new Vector2(0.32f, 1f));
        var a = c.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(1f, target, s_easeOut);
        // Brighten quickly (the system is responding), dim a little slower (nothing is asking for attention).
        a.Duration = TimeSpan.FromMilliseconds(target > st.Rim.Opacity ? 160 : 240);
        st.Rim.StartAnimation("Opacity", a);
    }

    private static void Refresh(PanelState st)
    {
        st.Root.IsVisible = s_enabled;
        st.SheenVisual.IsVisible = s_enabled; // hangs under the content, not under Root: it stayed lit after switching to Fluent
        if (!s_enabled) { st.Hovered = false; st.RimTarget = -1f; st.Rim.Opacity = 0f; return; }
        bool dark = st.El.ActualTheme == ElementTheme.Dark;
        // The sheen lies under the content: on dark glass it is capped so dimmed text keeps 4.5:1 at its brightest point;
        // on light glass a white sheen only raises contrast.
        uint sheen = dark ? GlassPalette.SheenDark : GlassPalette.SheenLight;
        uint glint = dark ? 0xA6FFFFFFu : 0xFFFFFFFFu;
        st.GlintIn.Color = Colors2D.From(glint);
        st.GlintOut.Color = Colors2D.From(glint & 0x00FFFFFFu);
        uint rim = DesignTokens.GlassFocusEdgeArgb(dark);
        st.SheenIn.Color = Colors2D.From(sheen);
        st.SheenOut.Color = Colors2D.From(sheen & 0x00FFFFFFu);
        st.RimBrush.Color = Colors2D.From(rim);
        st.RimTarget = -1f;
        UpdateRim(st);
        ParkLight(st);
    }

    // ------------------------------------------------------------------ depth

    /// <summary>
    /// Floats an element at <paramref name="z"/> DIPs with a ThemeShadow while Glass is on (Windows 11 draws it as a drop
    /// shadow that grows softer with height). Only for elements no other animation translates.
    /// </summary>
    public static void SetDepth(UIElement el, float z)
    {
        bool found = false;
        for (int i = s_depths.Count - 1; i >= 0; i--)
        {
            if (!s_depths[i].El.TryGetTarget(out var t)) { s_depths.RemoveAt(i); continue; }
            if (ReferenceEquals(t, el)) { s_depths[i] = (s_depths[i].El, z); found = true; }
        }
        if (!found) s_depths.Add((new WeakReference<UIElement>(el), z));
        ApplyDepth(el, z);
    }

    private static void ApplyDepth(UIElement el, float z)
    {
        try
        {
            if (s_enabled)
            {
                el.Shadow ??= s_shadow ??= new ThemeShadow();
                if (!(el is FrameworkElement fe && s_lifts.TryGetValue(fe, out var lt) && lt.Hovered))
                    el.Translation = new Vector3(0f, 0f, z);
            }
            else
            {
                if (el.Shadow is not null) el.Shadow = null;
                if (el.Translation != Vector3.Zero) el.Translation = Vector3.Zero;
            }
        }
        catch (Exception e) { System.Diagnostics.Debug.WriteLine("GlassEffects.SetDepth: " + e.Message); }
    }

    /// <summary>
    /// Gaze-hover lift for a small card: up 3 DIPs and higher off the page (deeper shadow) while the mouse or a hovering pen
    /// is over it, back down when it leaves or is pressed. Uses the element's own Translation, so the card must not be
    /// animated by anything else; pair with <see cref="SetDepth"/> for the resting height.
    /// </summary>
    public static void AttachLift(FrameworkElement card, float restZ, float liftZ)
    {
        if (s_lifts.TryGetValue(card, out _)) return;
        var lt = new LiftState { RestZ = restZ, LiftZ = liftZ };
        s_lifts.Add(card, lt);
        s_lifted.Add(new WeakReference<FrameworkElement>(card));
        try { card.TranslationTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(260) }; }
        catch (Exception) { }
        card.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, e) =>
        {
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch || !Motion) return;
            lt.Hovered = true;
            card.Translation = new Vector3(0f, -3f, lt.LiftZ);
        }), handledEventsToo: true);
        void Down(object _, PointerRoutedEventArgs __) { if (lt.Hovered) { lt.Hovered = false; Rest(card, lt, instant: false); } }
        card.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(Down), handledEventsToo: true);
        card.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(Down), handledEventsToo: true);
        card.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(Down), handledEventsToo: true);
    }

    private static void Rest(FrameworkElement card, LiftState lt, bool instant)
    {
        lt.Hovered = false;
        var tr = card.TranslationTransition;
        if (instant) card.TranslationTransition = null;
        card.Translation = new Vector3(0f, 0f, s_enabled ? lt.RestZ : 0f);
        if (instant) card.TranslationTransition = tr;
    }
}
