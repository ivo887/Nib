using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Nib.Core.Model;

namespace Nib.App.Shell;

/// <summary>
/// Central, ultra-lightweight GPU Composition animation helper.
/// <list type="bullet">
/// <item>Runs 100% on the DWM compositor (Opacity, Translation, Scale, RotationAngleInDegrees) with zero UI-thread
///   per-frame callbacks and zero synchronous <c>UpdateLayout()</c> stalls.</item>
/// <item>Never inserts explicit <c>0f</c> keyframes into <c>StartAnimation</c>, so interrupting or re-targeting any
///   in-flight animation smoothly inherits the live compositor value &amp; velocity without snapping.</item>
/// <item>Parks hidden visuals at <c>Opacity = 0</c> until next show so <c>Visibility.Collapsed</c> never causes a
///   1-frame full-opacity ghost flash across XAML/Composition channel commits.</item>
/// <item>Caches <see cref="CubicBezierEasingFunction"/> per <see cref="Compositor"/> for zero COM allocations on hover/press.</item>
/// </list>
/// </summary>
internal static class UiAnimator
{
    private sealed class AnimState
    {
        public int Generation;
        public bool IsHiding;
        public bool DisabledHitTest;
        public bool HasTargetOpacity;
        public float TargetOpacity = 1f;
        public bool PressHooked;
        public bool IsPressed;
        public bool IsHovered;
        public float TargetScale = 1f;
        public bool CenterSyncHooked;
        public float OriginX = 0.5f;
        public float OriginY = 0.5f;
    }

    private sealed class CachedEasings
    {
        // One strong ease-out for every enter AND exit (never ease-in on UI: it delays the moment the user is watching).
        // Mirrored on the CPU by Nib.Core.Input.MotionCurve.Out for the canvas view, which the compositor can't animate.
        // (Removed: an unused ease-in "DrawerOut" token and a "DrawerIn" duplicate of Out.)
        public readonly CubicBezierEasingFunction Out;

        public CachedEasings(Compositor c)
        {
            Out = c.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));
        }
    }

    private static readonly ConditionalWeakTable<UIElement, AnimState> States = new();
    private static readonly ConditionalWeakTable<Compositor, CachedEasings> Easings = new();
    private static AnimationSettings s_settings = new();
    private static PerformanceProfile s_profile = PerformanceProfile.Auto;
    private static bool s_systemAnimationsEnabled = true;

    /// <summary>Optional hook invoked when major shell animations start so DRR panels boost to high refresh rate.</summary>
    public static Action? OnMotionStarted;

    public static void Configure(AnimationSettings settings, PerformanceProfile profile, bool systemAnimationsEnabled = true)
    {
        s_settings = settings ?? new AnimationSettings();
        s_profile = profile;
        s_systemAnimationsEnabled = systemAnimationsEnabled;
    }

    public static bool PanesEnabled => s_settings.AllowPanes(s_profile);
    public static bool OverlaysEnabled => s_settings.AllowOverlays(s_profile);
    public static bool MicroEnabled => s_systemAnimationsEnabled && s_settings.AllowMicro(s_profile);

    /// <summary>Glass style: pressable controls also lift (scale up) while gazed at. Set by the window with the style.</summary>
    public static bool HoverLift { get; set; }
    /// <summary>Spec: <c>.button:hover { transform: scale(1.04) }</c>.</summary>
    private const float HoverScale = 1.04f;
    private static bool HoverLiftActive => HoverLift && MicroEnabled;
    private static bool ReducedMotion => !s_systemAnimationsEnabled;
    public static int DurationMs => s_settings.DurationMs;
    private static TimeSpan EnterDuration => ReducedMotion ? TimeSpan.FromMilliseconds(110) : TimeSpan.FromMilliseconds(Math.Clamp(DurationMs, 110, 220));
    private static TimeSpan ExitDuration => ReducedMotion ? TimeSpan.FromMilliseconds(90) : TimeSpan.FromMilliseconds(Math.Clamp((int)(DurationMs * 0.68), 85, 150));
    private static TimeSpan DrawerEnterDuration => ReducedMotion ? TimeSpan.FromMilliseconds(115) : TimeSpan.FromMilliseconds(Math.Clamp(DurationMs + 10, 135, 210));
    private static TimeSpan DrawerExitDuration => ReducedMotion ? TimeSpan.FromMilliseconds(95) : TimeSpan.FromMilliseconds(Math.Clamp((int)(DurationMs * 0.72), 100, 150));
    private static TimeSpan ModalEnterDuration => ReducedMotion ? TimeSpan.FromMilliseconds(105) : TimeSpan.FromMilliseconds(Math.Clamp((int)(DurationMs * 0.68), 90, 140));
    private static TimeSpan ModalExitDuration => ReducedMotion ? TimeSpan.FromMilliseconds(85) : TimeSpan.FromMilliseconds(Math.Clamp((int)(DurationMs * 0.52), 70, 105));

    private static AnimState StateFor(UIElement el) => States.GetOrCreateValue(el);
    private static CachedEasings EasingsFor(Compositor c) => Easings.GetValue(c, static comp => new CachedEasings(comp));

    public static bool IsHiding(UIElement el) => States.TryGetValue(el, out var st) && st.IsHiding;

    /// <summary>
    /// Glides an indicator (e.g. the navigator's tab underline) to <paramref name="x"/> along GPU Translation. Starts from
    /// wherever it is now, so rapid tab changes retarget smoothly; jumps when motion is off or <paramref name="animate"/> is false.
    /// </summary>
    public static void SlideX(UIElement el, float x, bool animate)
    {
        var v = PrepareVisual(el);
        v.StopAnimation("Translation");
        if (!animate || ReducedMotion || !MicroEnabled)
        {
            v.Properties.InsertVector3("Translation", new Vector3(x, 0f, 0f));
            return;
        }
        var c = v.Compositor;
        var tr = c.CreateVector3KeyFrameAnimation();
        tr.Target = "Translation";
        tr.InsertKeyFrame(1f, new Vector3(x, 0f, 0f), EasingsFor(c).Out);
        tr.Duration = TimeSpan.FromMilliseconds(Math.Clamp(DurationMs, 140, 200));
        v.StartAnimation("Translation", tr);
    }

    private static void DisableHitTestDuringHide(UIElement el, AnimState st)
    {
        if (el.IsHitTestVisible)
        {
            el.IsHitTestVisible = false;
            st.DisabledHitTest = true;
        }
    }

    private static void RestoreHitTest(UIElement el, AnimState st)
    {
        if (st.DisabledHitTest)
        {
            el.IsHitTestVisible = true;
            st.DisabledHitTest = false;
        }
    }

    private static Visual PrepareVisual(UIElement el)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(el, true);
        return ElementCompositionPreview.GetElementVisual(el);
    }

    private static void ResetVisual(UIElement el)
    {
        if (States.TryGetValue(el, out var st))
        {
            st.HasTargetOpacity = true;
            st.TargetOpacity = 1f;
        }
        try
        {
            // Without Translation enabled, stopping it throws and the rest of this would be skipped.
            var v = PrepareVisual(el);
            v.StopAnimation("Opacity");
            v.StopAnimation("Translation");
            v.StopAnimation("Scale");
            v.Opacity = 1f;
            v.Properties.InsertVector3("Translation", Vector3.Zero);
            v.Scale = Vector3.One;
        }
        catch (Exception) { }
    }

    /// <summary>
    /// Keeps a freshly collapsed visual at Opacity = 0 on the compositor so XAML's async Visibility.Collapsed commit
    /// can never flash a 1-frame ghost at full opacity.
    /// </summary>
    private static void ParkHiddenVisual(UIElement el, AnimState st)
    {
        st.HasTargetOpacity = true;
        st.TargetOpacity = 0f;
        try
        {
            // Without Translation enabled, stopping it throws and the rest of this would be skipped.
            var v = PrepareVisual(el);
            v.StopAnimation("Opacity");
            v.StopAnimation("Translation");
            v.StopAnimation("Scale");
            v.Opacity = 0f;
            v.Properties.InsertVector3("Translation", Vector3.Zero);
            v.Scale = Vector3.One;
        }
        catch (Exception) { }
    }

    /// <summary>Resolves CenterPoint without EVER calling synchronous full-window UpdateLayout().</summary>
    private static void ApplyScaleOrigin(Visual v, FrameworkElement fe, AnimState st, float originX, float originY, float fallbackW = 160f, float fallbackH = 40f)
    {
        st.OriginX = originX;
        st.OriginY = originY;
        double w = fe.ActualWidth;
        double h = fe.ActualHeight;
        if (w <= 0 || h <= 0)
        {
            if (fe.Width > 0 && !double.IsNaN(fe.Width)) w = fe.Width;
            if (fe.Height > 0 && !double.IsNaN(fe.Height)) h = fe.Height;
        }
        if (w <= 0 || h <= 0)
        {
            if (fe.DesiredSize.Width <= 0 || fe.DesiredSize.Height <= 0)
            {
                try { fe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity)); }
                catch (Exception) { }
            }
            if (w <= 0) w = fe.DesiredSize.Width > 0 ? fe.DesiredSize.Width : fallbackW;
            if (h <= 0) h = fe.DesiredSize.Height > 0 ? fe.DesiredSize.Height : fallbackH;
        }
        v.CenterPoint = new Vector3((float)(w * originX), (float)(h * originY), 0f);

        if (!st.CenterSyncHooked)
        {
            st.CenterSyncHooked = true;
            fe.SizeChanged += (_, e) =>
            {
                if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
                if (!States.TryGetValue(fe, out var cur)) return;
                try
                {
                    var vis = ElementCompositionPreview.GetElementVisual(fe);
                    vis.CenterPoint = new Vector3((float)(e.NewSize.Width * cur.OriginX), (float)(e.NewSize.Height * cur.OriginY), 0f);
                }
                catch (Exception) { }
            };
        }
    }

    /// <summary>Reveals an overlay (Toast, SelectionBar, Minimap, Zoom pill, floating dock) with fade + directional slide (and optional origin-aware scale).</summary>
    public static void ShowOverlay(UIElement el, float slideY = 8f, float slideX = 0f, float originX = 0.5f, float originY = 0.5f, bool scaleFromOrigin = false)
    {
        var st = StateFor(el);
        st.Generation++;
        bool wasVisibleLive = el.Visibility == Visibility.Visible && (st.IsHiding || !st.HasTargetOpacity || st.TargetOpacity > 0.02f);
        st.IsHiding = false;
        st.HasTargetOpacity = true;
        st.TargetOpacity = 1f;
        RestoreHitTest(el, st);
        if (!OverlaysEnabled)
        {
            el.Visibility = Visibility.Visible;
            ResetVisual(el);
            return;
        }
        try
        {
            var v = PrepareVisual(el);
            bool gentle = ReducedMotion;
            if (!wasVisibleLive)
            {
                v.StopAnimation("Opacity");
                v.StopAnimation("Translation");
                v.StopAnimation("Scale");
                v.Opacity = 0f;
                v.Properties.InsertVector3("Translation", gentle ? Vector3.Zero : new Vector3(slideX, slideY, 0f));
                v.Scale = (!gentle && scaleFromOrigin) ? new Vector3(0.97f, 0.97f, 1f) : Vector3.One;
            }
            el.Visibility = Visibility.Visible;
            var c = v.Compositor;
            var dur = EnterDuration;
            var ease = EasingsFor(c).Out;

            var op = c.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(1f, 1f, ease);
            op.Duration = dur;
            v.StartAnimation("Opacity", op);

            if (!gentle)
            {
                var tr = c.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(1f, Vector3.Zero, ease);
                tr.Duration = dur;
                v.StartAnimation("Translation", tr);

                if (scaleFromOrigin && el is FrameworkElement fe)
                {
                    ApplyScaleOrigin(v, fe, st, originX, originY);
                    var sc = c.CreateVector3KeyFrameAnimation();
                    sc.InsertKeyFrame(1f, Vector3.One, ease);
                    sc.Duration = dur;
                    v.StartAnimation("Scale", sc);
                }
            }
        }
        catch (Exception) { el.Visibility = Visibility.Visible; ResetVisual(el); }
    }

    /// <summary>Hides an overlay with a fast GPU fade + subtle slide, disabling hit-testing immediately and collapsing on completion.</summary>
    public static void HideOverlay(UIElement el, float slideY = 6f, float slideX = 0f, Action? onCollapsed = null, float originX = 0.5f, float originY = 0.5f, bool scaleFromOrigin = false)
    {
        var st = StateFor(el);
        int gen = ++st.Generation;
        if (el.Visibility != Visibility.Visible)
        {
            st.IsHiding = false;
            RestoreHitTest(el, st);
            onCollapsed?.Invoke();
            return;
        }
        if (!OverlaysEnabled)
        {
            st.IsHiding = false;
            ParkHiddenVisual(el, st);
            el.Visibility = Visibility.Collapsed;
            RestoreHitTest(el, st);
            onCollapsed?.Invoke();
            return;
        }
        try
        {
            st.IsHiding = true;
            st.HasTargetOpacity = true;
            st.TargetOpacity = 0f;
            DisableHitTestDuringHide(el, st);
            var v = PrepareVisual(el);
            var c = v.Compositor;
            var dur = ExitDuration;
            var ease = EasingsFor(c).Out;
            bool gentle = ReducedMotion;

            var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                batch.Dispose();
                if (st.Generation != gen) return;
                st.IsHiding = false;
                ParkHiddenVisual(el, st);
                el.Visibility = Visibility.Collapsed;
                RestoreHitTest(el, st);
                onCollapsed?.Invoke();
            };
            var op = c.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(1f, 0f, ease);
            op.Duration = dur;
            v.StartAnimation("Opacity", op);

            if (!gentle)
            {
                var tr = c.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(1f, new Vector3(slideX, slideY, 0f), ease);
                tr.Duration = dur;
                v.StartAnimation("Translation", tr);

                if (scaleFromOrigin && el is FrameworkElement fe)
                {
                    ApplyScaleOrigin(v, fe, st, originX, originY);
                    var sc = c.CreateVector3KeyFrameAnimation();
                    sc.InsertKeyFrame(1f, new Vector3(0.97f, 0.97f, 1f), ease);
                    sc.Duration = dur;
                    v.StartAnimation("Scale", sc);
                }
            }
            batch.End();
        }
        catch (Exception)
        {
            st.IsHiding = false;
            ParkHiddenVisual(el, st);
            el.Visibility = Visibility.Collapsed;
            RestoreHitTest(el, st);
            onCollapsed?.Invoke();
        }
    }

    /// <summary>Pure GPU opacity fade-in for backdrop scrims and snap guides.</summary>
    public static void FadeIn(UIElement el, bool isPane = true, bool instant = false)
    {
        var st = StateFor(el);
        st.Generation++;
        bool wasVisibleLive = el.Visibility == Visibility.Visible && (st.IsHiding || !st.HasTargetOpacity || st.TargetOpacity > 0.02f);
        st.IsHiding = false;
        st.HasTargetOpacity = true;
        st.TargetOpacity = 1f;
        RestoreHitTest(el, st);
        bool enabled = !instant && (isPane ? PanesEnabled : OverlaysEnabled);
        if (!enabled)
        {
            el.Visibility = Visibility.Visible;
            ResetVisual(el);
            return;
        }
        try
        {
            var v = PrepareVisual(el);
            if (!wasVisibleLive)
            {
                v.StopAnimation("Opacity");
                v.Opacity = 0f;
            }
            el.Visibility = Visibility.Visible;
            var c = v.Compositor;
            var op = c.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(1f, 1f, EasingsFor(c).Out);
            op.Duration = isPane ? DrawerEnterDuration : ModalEnterDuration;
            v.StartAnimation("Opacity", op);
        }
        catch (Exception) { el.Visibility = Visibility.Visible; ResetVisual(el); }
    }

    /// <summary>Pure GPU opacity fade-out for backdrop scrims and snap guides, collapsing on completion.</summary>
    public static void FadeOut(UIElement el, bool isPane = true, Action? onCollapsed = null, bool instant = false)
    {
        var st = StateFor(el);
        int gen = ++st.Generation;
        if (el.Visibility != Visibility.Visible)
        {
            st.IsHiding = false;
            RestoreHitTest(el, st);
            onCollapsed?.Invoke();
            return;
        }
        bool enabled = !instant && (isPane ? PanesEnabled : OverlaysEnabled);
        if (!enabled)
        {
            st.IsHiding = false;
            ParkHiddenVisual(el, st);
            el.Visibility = Visibility.Collapsed;
            RestoreHitTest(el, st);
            onCollapsed?.Invoke();
            return;
        }
        try
        {
            st.IsHiding = true;
            st.HasTargetOpacity = true;
            st.TargetOpacity = 0f;
            DisableHitTestDuringHide(el, st);
            var v = PrepareVisual(el);
            var c = v.Compositor;
            var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                batch.Dispose();
                if (st.Generation != gen) return;
                st.IsHiding = false;
                ParkHiddenVisual(el, st);
                el.Visibility = Visibility.Collapsed;
                RestoreHitTest(el, st);
                onCollapsed?.Invoke();
            };
            var op = c.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(1f, 0f, EasingsFor(c).Out);
            op.Duration = isPane ? DrawerExitDuration : ModalExitDuration;
            v.StartAnimation("Opacity", op);
            batch.End();
        }
        catch (Exception)
        {
            st.IsHiding = false;
            ParkHiddenVisual(el, st);
            el.Visibility = Visibility.Collapsed;
            RestoreHitTest(el, st);
            onCollapsed?.Invoke();
        }
    }

    /// <summary>Reveals a modal card (Command Palette) with crisp Fluent fade + subtle slide + 0.985→1.0 scale (zero UpdateLayout stall).</summary>
    public static void ShowModal(FrameworkElement el, float slideY = -6f, bool instant = false)
    {
        var st = StateFor(el);
        st.Generation++;
        bool wasVisibleLive = el.Visibility == Visibility.Visible && (st.IsHiding || !st.HasTargetOpacity || st.TargetOpacity > 0.02f);
        st.IsHiding = false;
        st.HasTargetOpacity = true;
        st.TargetOpacity = 1f;
        RestoreHitTest(el, st);
        if (instant || !OverlaysEnabled)
        {
            el.Visibility = Visibility.Visible;
            ResetVisual(el);
            return;
        }
        OnMotionStarted?.Invoke();
        try
        {
            var v = PrepareVisual(el);
            bool gentle = ReducedMotion;
            if (!wasVisibleLive)
            {
                v.StopAnimation("Opacity");
                v.StopAnimation("Translation");
                v.StopAnimation("Scale");
                v.Opacity = 0f;
                v.Properties.InsertVector3("Translation", gentle ? Vector3.Zero : new Vector3(0f, slideY, 0f));
                v.Scale = gentle ? Vector3.One : new Vector3(0.985f, 0.985f, 1f);
            }
            el.Visibility = Visibility.Visible;
            double maxW = el.MaxWidth > 0 && !double.IsInfinity(el.MaxWidth) ? el.MaxWidth : 540;
            ApplyScaleOrigin(v, el, st, 0.5f, 0.2f, (float)maxW, 280f);

            var c = v.Compositor;
            var dur = ModalEnterDuration;
            var ease = EasingsFor(c).Out;

            var op = c.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(1f, 1f, ease);
            op.Duration = dur;
            v.StartAnimation("Opacity", op);

            if (!gentle)
            {
                var tr = c.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(1f, Vector3.Zero, ease);
                tr.Duration = dur;

                var sc = c.CreateVector3KeyFrameAnimation();
                sc.InsertKeyFrame(1f, Vector3.One, ease);
                sc.Duration = dur;

                v.StartAnimation("Translation", tr);
                v.StartAnimation("Scale", sc);
            }
        }
        catch (Exception) { el.Visibility = Visibility.Visible; ResetVisual(el); }
    }

    /// <summary>Closes a modal card cleanly with inverse slide + scale + opacity fade.</summary>
    public static void HideModal(FrameworkElement el, float slideY = -4f, Action? onCollapsed = null, bool instant = false)
    {
        var st = StateFor(el);
        int gen = ++st.Generation;
        if (el.Visibility != Visibility.Visible)
        {
            st.IsHiding = false;
            RestoreHitTest(el, st);
            onCollapsed?.Invoke();
            return;
        }
        if (instant || !OverlaysEnabled)
        {
            st.IsHiding = false;
            ParkHiddenVisual(el, st);
            el.Visibility = Visibility.Collapsed;
            RestoreHitTest(el, st);
            onCollapsed?.Invoke();
            return;
        }
        OnMotionStarted?.Invoke();
        try
        {
            st.IsHiding = true;
            st.HasTargetOpacity = true;
            st.TargetOpacity = 0f;
            DisableHitTestDuringHide(el, st);
            var v = PrepareVisual(el);
            var c = v.Compositor;
            var dur = ModalExitDuration;
            var ease = EasingsFor(c).Out;
            bool gentle = ReducedMotion;
            ApplyScaleOrigin(v, el, st, 0.5f, 0.2f, 540f, 280f);

            var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                batch.Dispose();
                if (st.Generation != gen) return;
                st.IsHiding = false;
                ParkHiddenVisual(el, st);
                el.Visibility = Visibility.Collapsed;
                RestoreHitTest(el, st);
                onCollapsed?.Invoke();
            };
            var op = c.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(1f, 0f, ease);
            op.Duration = dur;
            v.StartAnimation("Opacity", op);

            if (!gentle)
            {
                var tr = c.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(1f, new Vector3(0f, slideY, 0f), ease);
                tr.Duration = dur;

                var sc = c.CreateVector3KeyFrameAnimation();
                sc.InsertKeyFrame(1f, new Vector3(0.985f, 0.985f, 1f), ease);
                sc.Duration = dur;

                v.StartAnimation("Translation", tr);
                v.StartAnimation("Scale", sc);
            }
            batch.End();
        }
        catch (Exception)
        {
            st.IsHiding = false;
            ParkHiddenVisual(el, st);
            el.Visibility = Visibility.Collapsed;
            RestoreHitTest(el, st);
            onCollapsed?.Invoke();
        }
    }

    /// <summary>Stagger step for lists revealing several rows at once (30–80 ms reads as a cascade; less reads as a blur).</summary>
    public const int StaggerStepMs = 30;
    /// <summary>Last stagger slot: rows past it share its delay so a long expansion never takes longer than ~150 ms to start.</summary>
    public const int StaggerMaxSlots = 5;

    /// <summary>Delay for the <paramref name="index"/>-th row of a staggered reveal (capped, so long lists don't crawl in).</summary>
    public static int StaggerDelayMs(int index) => Math.Clamp(index, 0, StaggerMaxSlots) * StaggerStepMs;

    /// <summary>
    /// Smoothly reveals pane/section/tree rows solely on GPU opacity + translation. <paramref name="delayMs"/> staggers
    /// rows that enter together; the row is parked invisible during the delay (the compositor holds the start value).
    /// </summary>
    public static void RevealPane(UIElement el, float offsetX = 0f, float offsetY = 6f, bool isOverlay = false, int delayMs = 0)
    {
        var st = StateFor(el);
        st.Generation++;
        st.IsHiding = false;
        st.HasTargetOpacity = true;
        st.TargetOpacity = 1f;
        RestoreHitTest(el, st);
        bool enabled = isOverlay ? OverlaysEnabled : PanesEnabled;
        if (!enabled)
        {
            ResetVisual(el);
            return;
        }
        try
        {
            var v = PrepareVisual(el);
            bool gentle = ReducedMotion;
            v.StopAnimation("Opacity");
            v.StopAnimation("Translation");
            v.Opacity = 0f;
            v.Properties.InsertVector3("Translation", gentle ? Vector3.Zero : new Vector3(offsetX, offsetY, 0f));
            var c = v.Compositor;
            var dur = EnterDuration;
            var ease = EasingsFor(c).Out;

            // Reduced motion keeps the fade but drops the cascade along with the movement.
            var delay = !gentle && delayMs > 0 ? TimeSpan.FromMilliseconds(delayMs) : TimeSpan.Zero;

            var op = c.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(1f, 1f, ease);
            op.Duration = dur;
            op.DelayTime = delay;
            v.StartAnimation("Opacity", op);

            if (!gentle)
            {
                var tr = c.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(1f, Vector3.Zero, ease);
                tr.Duration = dur;
                tr.DelayTime = delay;
                v.StartAnimation("Translation", tr);
            }
        }
        catch (Exception) { ResetVisual(el); }
    }

    /// <summary>Opens an overlay drawer smoothly along X using GPU opacity + translation (zero layout passes).</summary>
    public static void ShowDrawer(UIElement el, float slideX, bool instant = false)
    {
        var st = StateFor(el);
        st.Generation++;
        bool wasVisibleLive = el.Visibility == Visibility.Visible && (st.IsHiding || !st.HasTargetOpacity || st.TargetOpacity > 0.02f);
        st.IsHiding = false;
        st.HasTargetOpacity = true;
        st.TargetOpacity = 1f;
        RestoreHitTest(el, st);
        if (instant || !PanesEnabled)
        {
            el.Visibility = Visibility.Visible;
            ResetVisual(el);
            return;
        }
        OnMotionStarted?.Invoke();
        try
        {
            var v = PrepareVisual(el);
            bool gentle = ReducedMotion;
            if (!wasVisibleLive)
            {
                v.StopAnimation("Opacity");
                v.StopAnimation("Translation");
                v.Opacity = 0f;
                v.Properties.InsertVector3("Translation", gentle ? Vector3.Zero : new Vector3(slideX, 0f, 0f));
            }
            el.Visibility = Visibility.Visible;
            var c = v.Compositor;
            var dur = DrawerEnterDuration;
            var ease = EasingsFor(c).Out;

            var op = c.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(1f, 1f, ease);
            op.Duration = dur;
            v.StartAnimation("Opacity", op);

            if (!gentle)
            {
                var tr = c.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(1f, Vector3.Zero, ease);
                tr.Duration = dur;
                v.StartAnimation("Translation", tr);
            }
        }
        catch (Exception) { el.Visibility = Visibility.Visible; ResetVisual(el); }
    }

    /// <summary>Closes an overlay drawer along X on the GPU compositor without touching layout.</summary>
    public static void HideDrawer(UIElement el, float slideX, Action? onCollapsed = null, bool instant = false)
    {
        var st = StateFor(el);
        int gen = ++st.Generation;
        if (el.Visibility != Visibility.Visible)
        {
            st.IsHiding = false;
            RestoreHitTest(el, st);
            onCollapsed?.Invoke();
            return;
        }
        if (instant || !PanesEnabled)
        {
            st.IsHiding = false;
            ParkHiddenVisual(el, st);
            el.Visibility = Visibility.Collapsed;
            RestoreHitTest(el, st);
            onCollapsed?.Invoke();
            return;
        }
        OnMotionStarted?.Invoke();
        try
        {
            st.IsHiding = true;
            st.HasTargetOpacity = true;
            st.TargetOpacity = 0f;
            DisableHitTestDuringHide(el, st);
            var v = PrepareVisual(el);
            var c = v.Compositor;
            var dur = DrawerExitDuration;
            var easings = EasingsFor(c);
            bool gentle = ReducedMotion;

            var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                batch.Dispose();
                if (st.Generation != gen) return;
                st.IsHiding = false;
                ParkHiddenVisual(el, st);
                el.Visibility = Visibility.Collapsed;
                RestoreHitTest(el, st);
                onCollapsed?.Invoke();
            };
            var op = c.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(1f, 0f, easings.Out);
            op.Duration = dur;
            v.StartAnimation("Opacity", op);

            if (!gentle)
            {
                var tr = c.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(1f, new Vector3(slideX, 0f, 0f), easings.Out);
                tr.Duration = dur;
                v.StartAnimation("Translation", tr);
            }
            batch.End();
        }
        catch (Exception)
        {
            st.IsHiding = false;
            ParkHiddenVisual(el, st);
            el.Visibility = Visibility.Collapsed;
            RestoreHitTest(el, st);
            onCollapsed?.Invoke();
        }
    }

    /// <summary>Cancels any pending GPU animation batch on an element and resets its visual state cleanly.</summary>
    public static void Cancel(UIElement el)
    {
        var st = StateFor(el);
        st.Generation++;
        st.IsHiding = false;
        RestoreHitTest(el, st);
        ResetVisual(el);
    }

    /// <summary>Sets visual opacity immediately on the compositor without allocating an animation.</summary>
    public static void SetOpacity(UIElement el, float opacity)
    {
        float clamped = Math.Clamp(opacity, 0f, 1f);
        var st = StateFor(el);
        st.HasTargetOpacity = true;
        st.TargetOpacity = clamped;
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(el);
            v.StopAnimation("Opacity");
            v.Opacity = clamped;
        }
        catch (Exception) { }
    }

    /// <summary>Sets visual translation directly on the DWM compositor (zero XAML RenderTransform / layout overhead).</summary>
    public static void SetTranslation(UIElement el, float x, float y)
    {
        try
        {
            var v = PrepareVisual(el);
            v.StopAnimation("Translation");
            v.Properties.InsertVector3("Translation", new Vector3(x, y, 0f));
        }
        catch (Exception) { }
    }

    /// <summary>Smoothly animates visual opacity to <paramref name="targetOpacity"/> without layout passes or restart jitter.</summary>
    public static void FadeOpacity(UIElement el, float targetOpacity, bool isMicro = false)
    {
        float clamped = Math.Clamp(targetOpacity, 0f, 1f);
        var st = StateFor(el);
        if (st.HasTargetOpacity && MathF.Abs(st.TargetOpacity - clamped) < 0.005f) return;
        st.HasTargetOpacity = true;
        st.TargetOpacity = clamped;
        bool enabled = isMicro ? MicroEnabled : OverlaysEnabled;
        if (!enabled)
        {
            try
            {
                var v = ElementCompositionPreview.GetElementVisual(el);
                v.StopAnimation("Opacity");
                v.Opacity = clamped;
            }
            catch (Exception) { }
            return;
        }
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(el);
            var c = v.Compositor;
            var op = c.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(1f, clamped, EasingsFor(c).Out);
            op.Duration = isMicro
                ? TimeSpan.FromMilliseconds(Math.Clamp((int)(DurationMs * 0.62), 75, 130))
                : (clamped > 0.01f ? EnterDuration : ExitDuration);
            v.StartAnimation("Opacity", op);
        }
        catch (Exception) { SetOpacity(el, clamped); }
    }

    /// <summary>Glides an element released from a manual drag or edge snap back to rest along GPU Translation with spring physics.</summary>
    /// <param name="velocity">Speed at release, in DIPs per second: the glide goes on from it, and only then it may overshoot a little.</param>
    public static void SpringBack(UIElement el, float fromX, float fromY, Vector2 velocity = default, int periodMs = 42, float damping = 0.82f)
    {
        if (!OverlaysEnabled || ReducedMotion || (MathF.Abs(fromX) < 0.5f && MathF.Abs(fromY) < 0.5f))
        {
            SetTranslation(el, 0f, 0f);
            return;
        }
        OnMotionStarted?.Invoke();
        try
        {
            var v = PrepareVisual(el);
            v.StopAnimation("Translation");
            v.Properties.InsertVector3("Translation", new Vector3(fromX, fromY, 0f));
            var c = v.Compositor;
            var spring = c.CreateSpringVector3Animation();
            spring.Target = "Translation";
            spring.FinalValue = Vector3.Zero;
            spring.DampingRatio = damping;
            spring.Period = TimeSpan.FromMilliseconds(periodMs);
            spring.InitialVelocity = new Vector3(velocity, 0f);
            v.StartAnimation("Translation", spring);
        }
        catch (Exception) { SetTranslation(el, 0f, 0f); }
    }

    /// <summary>Smoothly rotates a tree disclosure chevron on the GPU compositor (0° collapsed ↔ 90° expanded).</summary>
    public static void RotateChevron(FrameworkElement el, float angleDegrees, bool instant = false)
    {
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(el);
            double w = el.ActualWidth > 0 ? el.ActualWidth : (el.Width > 0 && !double.IsNaN(el.Width) ? el.Width : 24);
            double h = el.ActualHeight > 0 ? el.ActualHeight : (el.Height > 0 && !double.IsNaN(el.Height) ? el.Height : 24);
            v.CenterPoint = new Vector3((float)(w * 0.5), (float)(h * 0.5), 0f);
            v.RotationAxis = new Vector3(0f, 0f, 1f);
            if (instant || !MicroEnabled || ReducedMotion)
            {
                v.StopAnimation("RotationAngleInDegrees");
                v.RotationAngleInDegrees = angleDegrees;
                return;
            }
            var c = v.Compositor;
            var rot = c.CreateScalarKeyFrameAnimation();
            rot.InsertKeyFrame(1f, angleDegrees, EasingsFor(c).Out);
            rot.Duration = TimeSpan.FromMilliseconds(135);
            v.StartAnimation("RotationAngleInDegrees", rot);
        }
        catch (Exception) { }
    }

    /// <summary>
    /// Attaches immediate physical press-down/release scale feedback on pointer interaction (GPU-only, deduplicated).
    /// Under the Glass style (<see cref="HoverLift"/>) the control also lifts to 1.04 while the mouse or a hovering pen is
    /// over it, on a critically damped spring so it can be crossed quickly without wobbling; touch never hovers. The press
    /// stays a short ease-out (feedback on pointer-down must be instant), and release springs back to the hover height.
    /// </summary>
    public static void AttachPressFeedback(FrameworkElement el, float pressScale = 0.97f)
    {
        var st = StateFor(el);
        if (st.PressHooked) return;
        st.PressHooked = true;
        float downScale = Math.Clamp(pressScale, 0.95f, 0.985f);
        el.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, e) =>
        {
            if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch) return;
            st.IsHovered = true;
            if (!st.IsPressed && HoverLiftActive) AnimateScale(el, st, HoverScale, 0, spring: true);
        }), handledEventsToo: true);
        el.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            if (st.IsPressed) return;
            st.IsPressed = true;
            AnimateScale(el, st, downScale, 110);
        }), handledEventsToo: true);
        void Release(object _, PointerRoutedEventArgs __)
        {
            if (!st.IsPressed) return;
            st.IsPressed = false;
            if (st.IsHovered && HoverLiftActive) AnimateScale(el, st, HoverScale, 0, spring: true);
            else AnimateScale(el, st, 1f, 145);
        }
        el.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(Release), handledEventsToo: true);
        el.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(Release), handledEventsToo: true);
        el.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(Release), handledEventsToo: true);
        el.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) =>
        {
            bool wasPressed = st.IsPressed;
            st.IsHovered = false;
            st.IsPressed = false;
            if (wasPressed || st.TargetScale != 1f) AnimateScale(el, st, 1f, 145, spring: !wasPressed && HoverLiftActive);
        }), handledEventsToo: true);
    }

    private static void AnimateScale(FrameworkElement el, AnimState st, float targetScale, int ms, bool spring = false)
    {
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(el);
            if (!MicroEnabled)
            {
                st.TargetScale = 1f;
                v.StopAnimation("Scale");
                v.Scale = Vector3.One;
                return;
            }
            st.TargetScale = targetScale;
            ApplyScaleOrigin(v, el, st, 0.5f, 0.5f, 36f, 36f);
            var c = v.Compositor;
            if (spring)
            {
                // Starts from the live scale, so crossing a row of buttons or pressing mid-lift never snaps.
                var sp = c.CreateSpringVector3Animation();
                sp.FinalValue = new Vector3(targetScale, targetScale, 1f);
                sp.DampingRatio = 1f;
                sp.Period = TimeSpan.FromMilliseconds(45);
                v.StartAnimation("Scale", sp);
                return;
            }
            var sc = c.CreateVector3KeyFrameAnimation();
            sc.InsertKeyFrame(1f, new Vector3(targetScale, targetScale, 1f), EasingsFor(c).Out);
            sc.Duration = TimeSpan.FromMilliseconds(ms);
            v.StartAnimation("Scale", sc);
        }
        catch (Exception) { }
    }

    /// <summary>Subtle programmatic confirmation pulse (e.g. updating an already-visible toast) without snapping at t=0.</summary>
    public static void PulseSelect(FrameworkElement el, float pressScale = 0.97f)
    {
        if (!MicroEnabled) return;
        var st = StateFor(el);
        float s = Math.Clamp(pressScale, 0.95f, 0.99f);
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(el);
            ApplyScaleOrigin(v, el, st, 0.5f, 0.5f, 160f, 36f);
            var c = v.Compositor;
            var ease = EasingsFor(c).Out;
            var sc = c.CreateVector3KeyFrameAnimation();
            sc.InsertKeyFrame(0.32f, new Vector3(s, s, 1f), ease);
            sc.InsertKeyFrame(1f, Vector3.One, ease);
            sc.Duration = TimeSpan.FromMilliseconds(140);
            v.StartAnimation("Scale", sc);
        }
        catch (Exception) { }
    }
}
