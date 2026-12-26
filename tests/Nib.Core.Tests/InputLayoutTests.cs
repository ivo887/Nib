using System;
using System.Collections.Generic;
using Nib.Core.Geometry;
using Nib.Core.Input;
using Nib.Core.Layout;
using Nib.Core.Model;
using Nib.Core.Rendering;
using Xunit;

namespace Nib.Core.Tests;

public class GestureTests
{
    private sealed class Rec : ITouchGestureHandler
    {
        public float Dx, Dy, Zoom = 1;
        public int Tap;
        public float Vx, Vy;
        public bool Ended;
        public void OnPan(float dx, float dy) { Dx += dx; Dy += dy; }
        public void OnZoom(float f, float cx, float cy) => Zoom *= f;
        public void OnPanEnd(float vx, float vy) { Vx = vx; Vy = vy; Ended = true; }
        public void OnMultiFingerTap(int n) => Tap = n;
    }

    [Fact]
    public void Two_finger_tap_is_undo_and_does_not_pan()
    {
        var r = new Rec();
        var g = new TouchGestureEngine(r);
        g.Down(1, 100, 100, 0); g.Down(2, 160, 100, 20);
        g.Move(1, 102, 101, 60); g.Move(2, 161, 99, 60);
        g.Up(1, 102, 101, 120); g.Up(2, 161, 99, 130);
        Assert.Equal(2, r.Tap);
        Assert.Equal(0f, r.Dx);
        Assert.Equal(1f, r.Zoom);
    }

    [Fact]
    public void Three_finger_tap_is_redo()
    {
        var r = new Rec();
        var g = new TouchGestureEngine(r);
        g.Down(1, 100, 100, 0); g.Down(2, 150, 100, 10); g.Down(3, 200, 100, 20);
        g.Up(1, 100, 100, 100); g.Up(2, 150, 100, 105); g.Up(3, 200, 100, 110);
        Assert.Equal(3, r.Tap);
    }

    [Fact]
    public void Slow_tap_is_not_a_tap()
    {
        var r = new Rec();
        var g = new TouchGestureEngine(r);
        g.Down(1, 100, 100, 0); g.Down(2, 150, 100, 10);
        g.Up(1, 100, 100, 700); g.Up(2, 150, 100, 710);
        Assert.Equal(0, r.Tap);
    }

    [Fact]
    public void Pinch_zooms_by_distance_ratio_and_pans_with_centroid()
    {
        var r = new Rec();
        var g = new TouchGestureEngine(r) { OneFingerPans = false };
        g.Down(1, 100, 100, 0); g.Down(2, 200, 100, 0);
        // Spread to double distance, centroid moves +50 in y.
        for (int i = 1; i <= 10; i++)
        {
            float t = i / 10f;
            g.Move(1, 100 - 50 * t, 100 + 50 * t, i * 8);
            g.Move(2, 200 + 50 * t, 100 + 50 * t, i * 8);
        }
        Assert.InRange(r.Zoom, 1.8f, 2.05f);
        Assert.InRange(r.Dy, 35f, 51f);
        g.Up(1, 50, 150, 100); g.Up(2, 250, 150, 100);
        Assert.Equal(0, r.Tap);
    }

    [Fact]
    public void Fling_reports_velocity_for_inertia()
    {
        var r = new Rec();
        var g = new TouchGestureEngine(r) { OneFingerPans = true };
        g.Down(1, 100, 500, 0);
        for (int i = 1; i <= 12; i++) g.Move(1, 100, 500 - i * 20, i * 8);
        g.Up(1, 100, 260, 100);
        Assert.True(r.Ended);
        Assert.InRange(r.Vy, -3000f, -2000f); // 20 DIPs per 8 ms = 2500 DIPs/s upward
    }

    [Fact]
    public void Lifting_fingers_one_after_the_other_after_a_pinch_does_not_fling()
    {
        // The fingers spread apart around a fixed centre (pure zoom), then lift 15 ms apart. The point that was tracked
        // jumps from the centre to the remaining finger; that jump is not a flick of the page.
        var r = new Rec();
        var g = new TouchGestureEngine(r) { OneFingerPans = true };
        g.Down(1, 100, 300, 0); g.Down(2, 300, 300, 0);
        for (int i = 1; i <= 10; i++) { g.Move(1, 100 - 5 * i, 300, i * 8); g.Move(2, 300 + 5 * i, 300, i * 8); }
        g.Up(1, 50, 300, 90);
        g.Up(2, 350, 300, 105);
        Assert.True(r.Ended);
        Assert.True(MathF.Sqrt(r.Vx * r.Vx + r.Vy * r.Vy) < 80f, $"spurious fling {r.Vx}, {r.Vy}"); // below InertiaAnimator's start speed
    }

    [Fact]
    public void Two_finger_flick_with_staggered_lift_keeps_its_velocity()
    {
        var r = new Rec();
        var g = new TouchGestureEngine(r) { OneFingerPans = true };
        g.Down(1, 150, 600, 0); g.Down(2, 250, 600, 0);
        for (int i = 1; i <= 12; i++) { g.Move(1, 150, 600 - i * 20, i * 8); g.Move(2, 250, 600 - i * 20, i * 8); }
        g.Up(1, 150, 360, 96);
        g.Move(2, 250, 340, 104);
        g.Up(2, 250, 330, 108);
        Assert.True(r.Ended);
        Assert.InRange(r.Vy, -3000f, -2000f); // still the 2500 DIPs/s upward flick
        Assert.InRange(r.Vx, -100f, 100f);    // and no sideways kick from the finger that lifted first
    }

    [Fact]
    public void A_lost_contact_leaves_no_phantom_finger_behind()
    {
        var r = new Rec();
        var g = new TouchGestureEngine(r) { OneFingerPans = true };
        g.Down(1, 100, 300, 0); g.Down(2, 300, 300, 0);
        for (int i = 1; i <= 5; i++) { g.Move(1, 100 - 10 * i, 300, i * 8); g.Move(2, 300 + 10 * i, 300, i * 8); }
        g.Cancel(2);               // capture lost: no release will come for this finger
        g.Up(1, 50, 300, 60);
        Assert.Equal(0, g.ContactCount);
        float zoom = r.Zoom;
        // The next single finger only pans; it is not pinching against finger 2's last position.
        g.Down(3, 600, 600, 1000);
        Assert.Equal(1, g.ContactCount);
        for (int i = 1; i <= 10; i++) g.Move(3, 600, 600 + 10 * i, 1000 + i * 8);
        Assert.Equal(zoom, r.Zoom);
    }

    [Fact]
    public void A_lost_contact_is_never_a_tap_and_does_not_jump_the_page()
    {
        var r = new Rec();
        var g = new TouchGestureEngine(r);
        g.Down(1, 100, 100, 0); g.Down(2, 160, 100, 20);
        g.Cancel(2);
        g.Up(1, 100, 100, 120);
        Assert.Equal(0, r.Tap); // a quick two-finger touch that lost a finger does not undo

        var p = new Rec();
        var h = new TouchGestureEngine(p) { OneFingerPans = true };
        h.Down(1, 100, 300, 0); h.Down(2, 300, 300, 0);
        for (int i = 1; i <= 5; i++) { h.Move(1, 100, 300 + 10 * i, i * 8); h.Move(2, 300, 300 + 10 * i, i * 8); }
        float before = p.Dx;
        h.Cancel(1);
        h.Move(2, 302, 350, 48); // the remaining finger moves 2 DIPs sideways
        Assert.InRange(p.Dx - before, 1.5f, 2.5f); // not the 100 DIP jump to the centroid of the old pair
    }

    [Fact]
    public void Inertia_decays_and_stops()
    {
        var a = new InertiaAnimator();
        a.Start(0, 2000);
        float total = 0;
        int frames = 0;
        while (a.Step(1 / 120f, out _, out float dy) && frames < 1000) { total += dy; frames++; }
        Assert.False(a.IsActive);
        Assert.InRange(total, 550f, 660f); // v·τ = 650
        Assert.InRange(frames, 100, 400);
    }

    [Fact]
    public void Palm_rejection_ignores_touch_near_pen_and_big_contacts()
    {
        var p = new PalmRejection();
        Assert.False(p.ShouldRejectTouch(0, 10, 10));
        Assert.True(p.ShouldRejectTouch(0, 50, 40));
        p.PenSeen(1000);
        Assert.True(p.ShouldRejectTouch(1100, 10, 10));
        p.PenLeft(1200);
        Assert.True(p.ShouldRejectTouch(1300, 10, 10));
        Assert.False(p.ShouldRejectTouch(1200 + PalmRejection.GraceMs + 1, 10, 10));
    }

    [Fact]
    public void Vertical_two_finger_parallel_pan_never_emits_spurious_half_scan_zoom()
    {
        int zoomCalls = 0;
        float totalDy = 0f;
        var handler = new CountingHandler(
            onPan: (_, dy) => totalDy += dy,
            onZoom: (f, _, _) => { if (MathF.Abs(f - 1f) > 1e-3f) zoomCalls++; });
        var g = new TouchGestureEngine(handler) { OneFingerPans = false };

        // Fingers stacked vertically (100 DIPs apart): moving both upward in the same digitizer scan
        // used to temporarily stretch/shrink their distance on the first finger's Move before the second arrived.
        g.Down(1, 200, 400, 0);
        g.Down(2, 200, 500, 0);
        for (int i = 1; i <= 10; i++)
        {
            long t = i * 8;
            g.Move(1, 200, 400 - i * 16, t);
            g.Move(2, 200, 500 - i * 16, t + 1); // even 1 ms split within the same scan
        }
        g.Up(1, 200, 240, 88);
        g.Up(2, 200, 340, 89);

        Assert.Equal(0, zoomCalls);
        Assert.InRange(totalDy, -160f, -140f);
    }

    [Fact]
    public void Single_moving_finger_with_stationary_second_finger_still_pinches_cleanly()
    {
        var r = new Rec();
        var g = new TouchGestureEngine(r) { OneFingerPans = false };
        g.Down(1, 100, 200, 0);
        g.Down(2, 200, 200, 0);
        // Finger 1 stays completely stationary (no Move events sent by OS); only Finger 2 spreads right.
        for (int i = 1; i <= 10; i++)
            g.Move(2, 200 + i * 10, 200, i * 8);
        g.Up(2, 300, 200, 90);
        g.Up(1, 100, 200, 92);

        Assert.InRange(r.Zoom, 1.80f, 2.05f);
    }

    [Fact]
    public void Touchpad_fast_flick_crossing_120_delta_conserves_100_percent_distance_and_never_stalls()
    {
        var w = new WheelScrollAnimator();
        int[] deltas = { -18, -45, -92, -138, -150, -120, -84, -36, -12, -3 };
        float expectedDy = 0f;
        foreach (int d in deltas) expectedDy += d * WheelScrollAnimator.ScrollDipsPerUnit;

        float actualDy = 0f;
        long nowMs = 100;
        foreach (int d in deltas)
        {
            w.OnWheel(d, isHorizontal: false, ctrl: false, shift: false, 400f, 300f, nowMs, smoothEnabled: true);
            Assert.True(w.IsTouchpadStream);
            if (w.Step(1f / 120f, out _, out float dy, out _, out _, out _))
                actualDy += dy;
            nowMs += 8;
        }
        int guard = 0;
        while (w.IsActive && guard++ < 200)
        {
            if (w.Step(1f / 120f, out _, out float dy, out _, out _, out _))
                actualDy += dy;
        }

        Assert.False(w.IsActive);
        Assert.Equal(expectedDy, actualDy, 1);
    }

    [Fact]
    public void Touchpad_packets_apply_100_percent_immediately_with_zero_post_stop_buffering()
    {
        var w = new WheelScrollAnimator();
        for (int i = 0; i < 6; i++)
        {
            w.OnWheel(-24, isHorizontal: false, ctrl: false, shift: false, 500f, 400f, 1000 + i * 16, smoothEnabled: true);
            Assert.True(w.IsTouchpadStream);
            bool stepped = w.Step(1f / 120f, out _, out float dy, out _, out _, out _);
            Assert.True(stepped);
            Assert.Equal(-24f * WheelScrollAnimator.ScrollDipsPerUnit, dy, 3);
            // Zero residual buffered after Step(): stopping fingers stops motion immediately.
            Assert.False(w.IsActive);
        }
    }

    [Fact]
    public void Touchpad_diagonal_and_pinch_zoom_preserve_directions_and_focal_anchor()
    {
        var v = new ViewController();
        v.SetViewport(1200, 800);
        v.SetPage(new PageLayout { Mode = PageMode.Infinite }, null);
        var startState = v.State;
        var w = new WheelScrollAnimator();

        // Diagonal swipe: vertical down (-30) + horizontal right (+20) arriving in the same millisecond.
        w.OnWheel(-30, isHorizontal: false, ctrl: false, shift: false, 320f, 240f, 500, smoothEnabled: true);
        w.OnWheel(+20, isHorizontal: true, ctrl: false, shift: false, 320f, 240f, 500, smoothEnabled: true);
        while (w.Step(1f / 60f, out float dx, out float dy, out _, out _, out _))
            v.Pan(dx, dy);

        Assert.Equal(startState.OffsetX - 20f * WheelScrollAnimator.ScrollDipsPerUnit, v.State.OffsetX, 1);
        Assert.Equal(startState.OffsetY - 30f * WheelScrollAnimator.ScrollDipsPerUnit, v.State.OffsetY, 1);

        // Pinch zoom around off-center cursor (320, 240) keeps page point under cursor fixed.
        var pageUnderCursorBefore = v.State.ToPage(320f, 240f);
        for (int i = 0; i < 8; i++)
        {
            w.OnWheel(+28, isHorizontal: false, ctrl: true, shift: false, 320f, 240f, 600 + i * 8, smoothEnabled: true);
            Assert.True(w.IsZooming);
            if (w.Step(1f / 120f, out float dx, out float dy, out float zf, out float ax, out float ay))
            {
                if (dx != 0f || dy != 0f) v.Pan(dx, dy);
                if (MathF.Abs(zf - 1f) > 1e-6f) v.ZoomAt(zf, ax, ay);
            }
        }
        while (w.IsActive)
        {
            if (w.Step(1f / 120f, out _, out _, out float zf, out float ax, out float ay) && MathF.Abs(zf - 1f) > 1e-6f)
                v.ZoomAt(zf, ax, ay);
        }
        var pageUnderCursorAfter = v.State.ToPage(320f, 240f);
        Assert.True(v.State.Zoom > 1.35f);
        Assert.InRange(pageUnderCursorAfter.X, pageUnderCursorBefore.X - 0.05f, pageUnderCursorBefore.X + 0.05f);
        Assert.InRange(pageUnderCursorAfter.Y, pageUnderCursorBefore.Y - 0.05f, pageUnderCursorBefore.Y + 0.05f);
    }

    [Fact]
    public void Discrete_mouse_wheel_notches_accumulate_additively_with_smooth_glide()
    {
        var w = new WheelScrollAnimator();
        // 3 discrete mouse wheel clicks spaced 35 ms apart (after >400 ms idle).
        float totalDy = 0f;
        for (int click = 0; click < 3; click++)
        {
            w.OnWheel(-120, isHorizontal: false, ctrl: false, shift: false, 600f, 400f, 2000 + click * 35, smoothEnabled: true);
            Assert.False(w.IsTouchpadStream);
            for (int f = 0; f < 4; f++)
                if (w.Step(1f / 120f, out _, out float dy, out _, out _, out _)) totalDy += dy;
        }
        int guard = 0;
        while (w.IsActive && guard++ < 300)
            if (w.Step(1f / 120f, out _, out float dy, out _, out _, out _)) totalDy += dy;

        Assert.Equal(-360f * WheelScrollAnimator.ScrollDipsPerUnit, totalDy, 1);
    }

    [Fact]
    public void Touchpad_at_60Hz_applies_over_97_percent_on_first_frame_with_zero_rubberband_lag()
    {
        var w = new WheelScrollAnimator();
        w.OnWheel(-36, isHorizontal: false, ctrl: false, shift: false, 500f, 400f, 1000, smoothEnabled: true);
        Assert.True(w.IsTouchpadStream);
        Assert.True(w.Step(1f / 60f, out _, out float dy, out _, out _, out _));
        float full = -36f * WheelScrollAnimator.ScrollDipsPerUnit;
        Assert.InRange(dy / full, 0.97f, 1.001f);
    }

    [Fact]
    public void TouchpadTrackerMath_decomposes_simultaneous_pan_and_pinch_preserving_exact_cursor_focal_point()
    {
        var v = new ViewController();
        v.SetViewport(1200, 800);
        v.SetPage(new PageLayout { Mode = PageMode.Infinite }, null);

        var cursor = new System.Numerics.Vector2(420f, 290f);
        var pageUnderCursorBefore = v.State.ToPage(cursor.X, cursor.Y);

        // Simulate InteractionTracker pure pinch k = 1.4 from arbitrary non-zero tracker Position P0 = (3400, 2100):
        // P1 = P0 * k + cursor * (k - 1).
        var p0 = new System.Numerics.Vector2(3400f, 2100f);
        float s0 = 1.25f;
        float k = 1.4f;
        float s1 = s0 * k;
        var p1 = p0 * k + cursor * (k - 1f);

        Assert.True(TouchpadTrackerMath.ComputeStep(p0, s0, p1, s1, cursor, out float dx, out float dy, out float zf));
        v.ZoomAt(zf, cursor.X, cursor.Y);
        v.Pan(dx, dy);

        var pageUnderCursorAfter = v.State.ToPage(cursor.X, cursor.Y);
        Assert.Equal(1.4f, v.State.Zoom, 4);
        Assert.Equal(pageUnderCursorBefore.X, pageUnderCursorAfter.X, 2);
        Assert.Equal(pageUnderCursorBefore.Y, pageUnderCursorAfter.Y, 2);

        // Also verify pure pan (Scale unchanged): View Offset moves by -(P1 - P0).
        var p2 = new System.Numerics.Vector2(p1.X + 48.5f, p1.Y - 92.25f);
        float beforeX = v.State.OffsetX, beforeY = v.State.OffsetY;
        Assert.True(TouchpadTrackerMath.ComputeStep(p1, s1, p2, s1, cursor, out float pdx, out float pdy, out float pzf));
        Assert.Equal(1f, pzf);
        v.Pan(pdx, pdy);
        Assert.Equal(beforeX - 48.5f, v.State.OffsetX, 3);
        Assert.Equal(beforeY + 92.25f, v.State.OffsetY, 3);
    }

    [Fact]
    public void Panning_reports_only_what_the_page_edge_allowed()
    {
        var v = new ViewController();
        v.SetPage(new PageLayout { Mode = PageMode.Fixed }, new ViewState(1f, 0, 0));
        v.SetViewport(400, 300);
        v.SetOffset(0, -200);
        Assert.Equal(-30f, TouchpadTrackerMath.PanBy(v, new System.Numerics.Vector2(0, -30)).Y, 2);
        v.SetOffset(0, 1e6f); // the top edge
        float top = v.State.OffsetY;
        v.SetOffset(0, top - 5);
        var moved = TouchpadTrackerMath.PanBy(v, new System.Numerics.Vector2(0, 40));
        Assert.Equal(5f, moved.Y, 2);
        v.Pan(-moved.X, -moved.Y); // paying it back ends where it began
        Assert.Equal(top - 5, v.State.OffsetY, 2);
        Assert.Equal(0f, TouchpadTrackerMath.PanBy(v, default).Y);
    }

    [Theory]
    [InlineData(1, 1f)] [InlineData(2, 1f)] [InlineData(2, 1.3f)] [InlineData(4, 0.8f)]
    public void A_touchpad_step_spread_over_frames_moves_the_view_like_the_whole_step(int frames, float zoom)
    {
        var whole = new ViewController(); whole.SetPage(new PageLayout { Mode = PageMode.Infinite }, new ViewState(1.2f, 30, -40));
        var spread = new ViewController(); spread.SetPage(new PageLayout { Mode = PageMode.Infinite }, new ViewState(1.2f, 30, -40));
        whole.ZoomAt(zoom, 200, 150); whole.Pan(37, -81);
        float px = 37, py = -81, z = zoom;
        for (int left = frames; left > 0; left--)
        {
            TouchpadTrackerMath.TakeShare(ref px, ref py, ref z, left, out float dx, out float dy, out float f);
            Assert.True(MathF.Abs(dx) + MathF.Abs(dy) > 1);
            spread.ZoomAt(f, 200, 150); spread.Pan(dx, dy);
        }
        Assert.Equal((0f, 0f, 1f), (px, py, z));
        Assert.Equal(whole.State.Zoom, spread.State.Zoom, 3);
        Assert.Equal(whole.State.OffsetX, spread.State.OffsetX, 2);
        Assert.Equal(whole.State.OffsetY, spread.State.OffsetY, 2);
    }

    [Theory]
    [InlineData(60, 60, 1)] [InlineData(45, 60, 1)] [InlineData(90, 60, 2)] [InlineData(120, 60, 2)] [InlineData(119.88, 59.94, 2)] [InlineData(240, 120, 2)] [InlineData(240, 60, 4)]
    public void Touchpad_steps_are_spread_only_above_the_refresh_rate(double fps, double hz, int frames) =>
        Assert.Equal(frames, TouchpadTrackerMath.FramesPerStep(fps, hz));

    [Fact]
    public void TouchpadTrackerMath_accumulated_steps_applied_once_as_ZoomAt_then_Pan_match_applying_each_step()
    {
        // The ink engine coalesces tracker steps that arrive between two frames (Accumulate) and then applies them as one
        // ZoomAt(zoom, cursor) followed by one Pan. That must land exactly where applying each step in turn would.
        var cursor = new System.Numerics.Vector2(640f, 360f);
        var stepwise = new ViewController();
        var coalesced = new ViewController();
        foreach (var v in new[] { stepwise, coalesced })
        {
            v.SetViewport(1280, 800);
            v.SetPage(new PageLayout { Mode = PageMode.Infinite }, null);
        }

        // Tracker samples: pan only, pan + pinch out, pinch in, pan only.
        var samples = new (System.Numerics.Vector2 P, float S)[]
        {
            (new(0f, 0f), 1f),
            (new(12f, -40f), 1f),
            (new(30f, -10f), 1.15f),
            (new(-5f, 25f), 1.05f),
            (new(-60f, 90f), 1.05f),
        };
        float accX = 0f, accY = 0f, accZ = 1f;
        for (int i = 1; i < samples.Length; i++)
        {
            Assert.True(TouchpadTrackerMath.ComputeStep(samples[i - 1].P, samples[i - 1].S, samples[i].P, samples[i].S, cursor,
                out float dx, out float dy, out float zf));
            stepwise.ZoomAt(zf, cursor.X, cursor.Y);
            stepwise.Pan(dx, dy);
            TouchpadTrackerMath.Accumulate(ref accX, ref accY, ref accZ, dx, dy, zf, cursor);
        }
        coalesced.ZoomAt(accZ, cursor.X, cursor.Y);
        coalesced.Pan(accX, accY);

        Assert.Equal(stepwise.State.Zoom, coalesced.State.Zoom, 4);
        Assert.Equal(stepwise.State.OffsetX, coalesced.State.OffsetX, 2);
        Assert.Equal(stepwise.State.OffsetY, coalesced.State.OffsetY, 2);
    }

    private sealed class CountingHandler : ITouchGestureHandler
    {
        private readonly Action<float, float> _onPan;
        private readonly Action<float, float, float> _onZoom;
        public CountingHandler(Action<float, float> onPan, Action<float, float, float> onZoom)
        {
            _onPan = onPan;
            _onZoom = onZoom;
        }
        public void OnPan(float dx, float dy) => _onPan(dx, dy);
        public void OnZoom(float factor, float centerX, float centerY) => _onZoom(factor, centerX, centerY);
        public void OnPanEnd(float velocityX, float velocityY) { }
        public void OnMultiFingerTap(int fingers) { }
    }
}

public class ViewTests
{
    [Fact]
    public void Page_width_preset_fits_and_resizing_keeps_reading_position()
    {
        var v = new ViewController();
        v.SetViewport(1200, 800);
        v.SetPage(new PageLayout { Paper = PaperSize.A4, SheetCount = 3 }, null);
        float pageW = new PageLayout().SheetWidth;
        Assert.Equal((1200 - 2 * v.Margin) / pageW, v.State.Zoom, 3);
        v.Pan(0, -900);
        float topBefore = v.State.ToPage(600, 0).Y;
        v.SetViewport(800, 1200); // rotate to portrait
        Assert.Equal((800 - 2 * v.Margin) / pageW, v.State.Zoom, 3);
        Assert.InRange(v.State.ToPage(400, 0).Y, topBefore - 2, topBefore + 2);
    }

    [Fact]
    public void Zoom_keeps_point_under_fingers_and_clamps()
    {
        var v = new ViewController();
        v.SetViewport(1000, 800);
        v.SetPage(new PageLayout { Mode = PageMode.Infinite }, null);
        var before = v.State.ToPage(300, 200);
        v.ZoomAt(2f, 300, 200);
        var after = v.State.ToPage(300, 200);
        Assert.InRange(after.X, before.X - 0.01f, before.X + 0.01f);
        Assert.InRange(after.Y, before.Y - 0.01f, before.Y + 0.01f);
        v.ZoomAt(1000f, 0, 0);
        Assert.Equal(ViewController.MaxZoom, v.State.Zoom);
        Assert.Null(v.StickyPreset);
    }

    [Fact]
    public void Fixed_page_cannot_be_scrolled_away()
    {
        var v = new ViewController();
        v.SetViewport(1000, 800);
        v.SetPage(new PageLayout(), null);
        v.Pan(5000, 5000);
        Assert.True(v.State.OffsetY <= v.Margin + 0.01f);
        v.Pan(-50000, -50000);
        var b = new PageLayout().Bounds;
        Assert.True(v.State.OffsetY + b.Height * v.State.Zoom >= 800 - v.Margin - 0.01f);
    }

    [Fact]
    public void Fit_page_shows_whole_sheet()
    {
        var v = new ViewController();
        v.SetViewport(1600, 900);
        v.SetPage(new PageLayout(), null);
        v.ApplyPreset(ZoomPreset.FitPage);
        var l = new PageLayout();
        Assert.True(l.SheetHeight * v.State.Zoom <= 900 - 2 * v.Margin + 0.01f);
        Assert.True(v.State.OffsetY >= 0);
    }

    [Fact]
    public void Ensure_visible_scrolls_caret_above_keyboard()
    {
        var v = new ViewController();
        v.SetViewport(1000, 800);
        v.SetPage(new PageLayout { SheetCount = 2 }, null);
        v.SetViewport(1000, 450); // touch keyboard took the bottom 350 DIPs
        var caret = RectF.FromXYWH(100, 900, 2, 20);
        v.EnsureVisible(caret);
        var screen = v.State.ToScreen(100, 920);
        Assert.True(screen.Y <= 450 - 15);
    }

    [Fact]
    public void Infinite_canvas_preserves_horizontal_scroll_across_resize()
    {
        var v = new ViewController();
        v.SetViewport(1000, 800);
        v.SetPage(new PageLayout { Mode = PageMode.Infinite }, null);
        v.Pan(-1800, -400); // scroll far right and down
        var centerBefore = v.State.ToPage(500, 0);
        v.SetViewport(1200, 800); // e.g. toggling sidebar or resizing window
        var centerAfter = v.State.ToPage(600, 0);
        Assert.InRange(centerAfter.X, centerBefore.X - 1f, centerBefore.X + 1f);
        Assert.InRange(centerAfter.Y, centerBefore.Y - 1f, centerBefore.Y + 1f);
    }

    [Fact]
    public void Infinite_canvas_scrollbars_support_endless_horizontal_scrolling_left_and_right()
    {
        var layout = new PageLayout { Mode = PageMode.Infinite };
        var v = new ViewController();
        v.SetViewport(1000, 800);
        v.SetPage(layout, null);
        var extent = RectF.Empty;

        var s0 = CanvasScrollMath.Compute(layout, RectF.Empty, v.State, 1000, 800, v.Margin, ref extent, lockExtent: false);
        Assert.True(s0.Horizontal.Visible);
        Assert.True(s0.Vertical.Visible);
        Assert.True(s0.Horizontal.Maximum > s0.Horizontal.Minimum);

        // Dragging right with extent locked keeps the scrollbar track stable while scrolling right.
        double rightEdge = s0.Horizontal.Maximum;
        v.SetOffset(-(float)rightEdge * v.State.Zoom, v.State.OffsetY);
        var sDrag = CanvasScrollMath.Compute(layout, RectF.Empty, v.State, 1000, 800, v.Margin, ref extent, lockExtent: true);
        Assert.Equal(s0.Horizontal.Maximum, sDrag.Horizontal.Maximum, 3);
        Assert.Equal(rightEdge, sDrag.Horizontal.Value, 1);

        // Releasing expands the right range so the user can keep scrolling further right.
        var sReleased = CanvasScrollMath.Compute(layout, RectF.Empty, v.State, 1000, 800, v.Margin, ref extent, lockExtent: false);
        Assert.True(sReleased.Horizontal.Maximum > rightEdge + 100);

        // Scrolling left into negative X expands the left range too.
        v.SetOffset(-((float)sReleased.Horizontal.Minimum - 500f) * v.State.Zoom, v.State.OffsetY);
        var sLeft = CanvasScrollMath.Compute(layout, RectF.Empty, v.State, 1000, 800, v.Margin, ref extent, lockExtent: false);
        Assert.True(sLeft.Horizontal.Minimum < sReleased.Horizontal.Minimum);
    }

    [Fact]
    public void Fixed_page_horizontal_scrollbar_shows_only_when_wider_than_viewport()
    {
        var layout = new PageLayout { Mode = PageMode.Fixed, Paper = PaperSize.A4 };
        var v = new ViewController();
        v.SetViewport(1000, 800);
        v.SetPage(layout, null); // PageWidth preset: fits horizontally
        var extent = RectF.Empty;

        var fit = CanvasScrollMath.Compute(layout, RectF.Empty, v.State, 1000, 800, v.Margin, ref extent, lockExtent: false);
        Assert.False(fit.Horizontal.Visible);

        v.ZoomAt(2f, 500, 400); // zoomed wider than viewport
        var zoomed = CanvasScrollMath.Compute(layout, RectF.Empty, v.State, 1000, 800, v.Margin, ref extent, lockExtent: false);
        Assert.True(zoomed.Horizontal.Visible);
        Assert.True(zoomed.Horizontal.Maximum > zoomed.Horizontal.Minimum);
    }
}

public class SafeAreaTests
{
    private static readonly RectI Monitor = new(0, 0, 2880, 1920);

    private static ScreenContext Ctx(RectI client, RectI work, bool max = true, ScreenEdge auto = ScreenEdge.None, RectI pane = default, double scale = 2) =>
        new(client, Monitor, work, false, max, auto, pane, scale);

    [Theory]
    [InlineData("bottom")]
    [InlineData("top")]
    [InlineData("left")]
    [InlineData("right")]
    public void Restored_window_under_taskbar_gets_inset_on_that_side(string edge)
    {
        RectI work = edge switch
        {
            "bottom" => new(0, 0, 2880, 1824),
            "top" => new(0, 96, 2880, 1824),
            "left" => new(96, 0, 2784, 1920),
            _ => new(0, 0, 2784, 1920),
        };
        var client = new RectI(0, 0, 2880, 1920); // e.g. restored to an old full-screen size
        var i = SafeAreaCalculator.Compute(Ctx(client, work, max: false));
        switch (edge)
        {
            case "bottom": Assert.Equal(48, i.Bottom); Assert.Equal(0, i.Top); break;
            case "top": Assert.Equal(48, i.Top); Assert.Equal(0, i.Bottom); break;
            case "left": Assert.Equal(48, i.Left); Assert.Equal(0, i.Right); break;
            case "right": Assert.Equal(48, i.Right); Assert.Equal(0, i.Left); break;
        }
    }

    [Fact]
    public void Maximized_window_inside_work_area_needs_no_inset()
    {
        var work = new RectI(0, 0, 2880, 1824);
        Assert.Equal(Insets.Zero, SafeAreaCalculator.Compute(Ctx(work, work)));
    }

    [Theory]
    [InlineData(ScreenEdge.Bottom)]
    [InlineData(ScreenEdge.Top)]
    [InlineData(ScreenEdge.Left)]
    [InlineData(ScreenEdge.Right)]
    public void Auto_hide_taskbar_keeps_reveal_strip(ScreenEdge edge)
    {
        var i = SafeAreaCalculator.Compute(Ctx(Monitor, Monitor, auto: edge));
        double v = edge switch { ScreenEdge.Bottom => i.Bottom, ScreenEdge.Top => i.Top, ScreenEdge.Left => i.Left, _ => i.Right };
        Assert.Equal(SafeAreaCalculator.AutoHideStrip, v);
    }

    [Fact]
    public void Full_screen_ignores_taskbar_and_auto_hide()
    {
        var c = new ScreenContext(Monitor, Monitor, new RectI(0, 0, 2880, 1824), true, false, ScreenEdge.Bottom, default, 2);
        Assert.Equal(Insets.Zero, SafeAreaCalculator.Compute(c));
    }

    [Fact]
    public void Docked_touch_keyboard_insets_bottom()
    {
        var work = new RectI(0, 0, 2880, 1824);
        var pane = new RectI(0, 1224, 2880, 600);
        var i = SafeAreaCalculator.Compute(Ctx(work, work, pane: pane));
        Assert.Equal(300, i.Bottom);
    }

    [Fact]
    public void Placement_is_clamped_and_restored_relative_to_work_area()
    {
        var work = new RectI(0, 0, 1920, 1040);
        var r = PlacementCalculator.ClampToWorkArea(new RectI(1500, 900, 800, 600), work);
        Assert.True(work.Contains(r));
        var saved = PlacementCalculator.ToSaved(new RectI(100, 50, 960, 520), work, false, false);
        // Taskbar moved to the left: work area shifts and shrinks.
        var newWork = new RectI(48, 0, 1872, 1080);
        var restored = PlacementCalculator.FromSaved(saved, newWork);
        Assert.True(newWork.Contains(restored));
        Assert.Equal(936, restored.Width);
    }
}

public class BackgroundTests
{
    private sealed class Count : IBackgroundSink
    {
        public int Lines, Dots, Fills;
        public List<float> Ys = new();
        public void FillRect(RectF r, uint c) => Fills++;
        public void Line(float x0, float y0, float x1, float y1, float w, uint c) { Lines++; Ys.Add(y0); }
        public void Dot(float cx, float cy, float r, uint c) => Dots++;
    }

    [Fact]
    public void College_ruled_a4_sheet_has_expected_rules()
    {
        var layout = new PageLayout { Background = BackgroundSpec.CollegeRuled with { MarginLine = false } };
        var sink = new Count();
        BackgroundPattern.Emit(layout, layout.SheetRect(0), 1f, sink);
        int expected = (int)((layout.SheetHeight - BackgroundPattern.HeaderHeight) / BackgroundSpec.Rules.College);
        Assert.InRange(sink.Lines, expected - 1, expected + 1);
        Assert.Equal(BackgroundPattern.HeaderHeight, sink.Ys[0], 2);
    }

    [Fact]
    public void Only_visible_region_is_emitted_and_minor_lines_drop_when_zoomed_out()
    {
        var layout = new PageLayout { Mode = PageMode.Infinite, Background = BackgroundSpec.Squares5mm };
        var near = new Count();
        BackgroundPattern.Emit(layout, RectF.FromXYWH(0, 0, 200, 200), 1f, near);
        Assert.InRange(near.Lines, 20, 24);
        var far = new Count();
        BackgroundPattern.Emit(layout, RectF.FromXYWH(0, 0, 20000, 20000), 0.1f, far);
        Assert.Equal(0, far.Lines);
    }

    [Fact]
    public void Cornell_has_structure_lines_and_dots_grid_has_dots()
    {
        var cornell = new PageLayout { Background = BackgroundSpec.Cornell };
        var s = new Count();
        BackgroundPattern.Emit(cornell, cornell.SheetRect(0), 1f, s);
        Assert.True(s.Lines > 20);
        var dots = new PageLayout { Background = BackgroundSpec.DotGrid5mm };
        var d = new Count();
        BackgroundPattern.Emit(dots, RectF.FromXYWH(0, 0, 189, 189), 1f, d);
        Assert.InRange(d.Dots, 100, 121);
    }

    [Fact]
    public void Defaults_inherit_section_then_notebook_then_app()
    {
        var nb = new PageDefaults { Background = BackgroundSpec.DotGrid5mm, Paper = "Letter" };
        var sec = new PageDefaults { Background = BackgroundSpec.Cornell };
        var l = PageDefaults.ResolveNewPage(nb, sec);
        Assert.Equal(BackgroundKind.Cornell, l.Background.Kind);
        Assert.Equal(PaperSize.Letter, l.Paper);
        Assert.Equal(PageMode.Fixed, l.Mode);
        var app = PageDefaults.ResolveNewPage(null, null);
        Assert.Equal(PaperSize.A4, app.Paper);
    }

    [Fact]
    public void Tile_math_is_consistent()
    {
        float ppu = TileMath.PixelsPerUnit(TileMath.ZoomKey(1.5f));
        Assert.InRange(ppu, 1.47f, 1.53f);
        TileMath.TileRange(RectF.FromXYWH(0, 0, 1000, 1000), ppu, out int x0, out int y0, out int x1, out int y1);
        var last = TileMath.TileRect(x1, y1, ppu);
        Assert.True(last.Right >= 1000 && last.Left <= 1000);
        Assert.Equal(0, x0);
        Assert.Equal(0, y0);
        float snapped = TileMath.SnapZoom(1.234f, 2f);
        Assert.Equal(TileMath.ZoomKey(snapped * 2f), TileMath.ZoomKey(1.234f * 2f));
        foreach (int k in new[] { -220, -192, -64, 0, 32, 192, 220 })
            Assert.Equal(MathF.Pow(2f, k / 32f), TileMath.PixelsPerUnit(k), 5);
    }

    [Fact]
    public void Infinite_lined_margin_line_does_not_repeat_across_horizontal_tiles()
    {
        var layout = new PageLayout { Mode = PageMode.Infinite, Background = BackgroundSpec.CollegeRuled with { MarginLine = true } };
        var tile0 = new Count();
        BackgroundPattern.Emit(layout, RectF.FromXYWH(0, 0, 512, 200), 1f, tile0);
        var tile1 = new Count();
        BackgroundPattern.Emit(layout, RectF.FromXYWH(512, 0, 512, 200), 1f, tile1);
        // Tile 0 contains x = MarginX (120) so it has one extra vertical margin line compared to tile 1 [512..1024].
        Assert.Equal(tile1.Lines + 1, tile0.Lines);
    }
}
