using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Styling;
using Avalonia.Threading;
using SkiaSharp;

namespace StabilityMatrix.Avalonia.Controls;

/// <summary>
/// Falling snow that slowly settles along the bottom edge.
/// </summary>
public sealed class SnowfallControl : Control
{
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(33);

    private const double AreaPerFlake = 9000;
    private const int MaxFlakes = 220;
    private const float MaxDriftHeight = 26;
    private const double DriftGrowthSeconds = 180;

    public static readonly StyledProperty<bool> IsPlayingProperty = AvaloniaProperty.Register<
        SnowfallControl,
        bool
    >(nameof(IsPlaying));

    private readonly DispatcherTimer timer;
    private readonly Stopwatch clock = new();
    private bool isAttached;

    static SnowfallControl()
    {
        IsHitTestVisibleProperty.OverrideDefaultValue<SnowfallControl>(false);
        ClipToBoundsProperty.OverrideDefaultValue<SnowfallControl>(true);
    }

    public SnowfallControl()
    {
        timer = new DispatcherTimer(FrameInterval, DispatcherPriority.Background, (_, _) =>
            InvalidateVisual()
        );
        timer.Stop();
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>
    /// Whether the snow is moving. When false the last frame stays on screen and nothing is redrawn.
    /// </summary>
    public bool IsPlaying
    {
        get => GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        isAttached = true;
        UpdateTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        isAttached = false;
        UpdateTimer();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsPlayingProperty || change.Property == IsVisibleProperty)
        {
            UpdateTimer();
        }
    }

    private void UpdateTimer()
    {
        if (isAttached && IsVisible && IsPlaying)
        {
            clock.Start();
            timer.Start();
        }
        else
        {
            clock.Stop();
            timer.Stop();
        }
    }

    public override void Render(DrawingContext context)
    {
        // White snow would vanish on the light theme.
        var color =
            ActualThemeVariant == ThemeVariant.Light
                ? new SKColor(0x7F, 0xA6, 0xCC)
                : new SKColor(0xF2, 0xF7, 0xFF);

        context.Custom(new SnowDrawOperation(new Rect(Bounds.Size), clock.Elapsed.TotalSeconds, color));
    }

    /// <summary>
    /// Draws the snow as it looks after <paramref name="seconds"/> of falling.
    /// </summary>
    internal static void RenderFrame(SKCanvas canvas, SKSize size, double seconds, SKColor color)
    {
        if (size.Width <= 0 || size.Height <= 0)
            return;

        using var paint = new SKPaint { IsAntialias = true };

        var count = Math.Min(MaxFlakes, (int)(size.Width * size.Height / AreaPerFlake));
        for (var i = 0; i < count; i++)
        {
            // Nearer flakes are larger, brighter and faster.
            var depth = Hash(i, 1);
            var radius = 0.9f + 2.1f * depth;
            var speed = 16 + 34 * depth;
            var sway =
                (6 + 14 * Hash(i, 2)) * Math.Sin(seconds * (0.25 + 0.5 * Hash(i, 3)) + 6.28 * Hash(i, 4));
            var travel = size.Height + 2 * radius;

            var x = (float)(Hash(i, 5) * size.Width + sway);
            var y = (float)((Hash(i, 6) * travel + seconds * speed) % travel) - radius;

            paint.Color = color.WithAlpha((byte)(70 + 130 * depth));
            canvas.DrawCircle(x, y, radius, paint);
        }

        DrawDrift(canvas, size, seconds, color, paint);
    }

    private static void DrawDrift(SKCanvas canvas, SKSize size, double seconds, SKColor color, SKPaint paint)
    {
        var height = MaxDriftHeight * (float)(1 - Math.Exp(-seconds / DriftGrowthSeconds));
        if (height < 0.5f)
            return;

        using var path = new SKPath();
        path.MoveTo(0, size.Height);
        for (var x = 0f; x <= size.Width + 8; x += 8)
        {
            var bumps = 0.62 + 0.24 * Math.Sin(x * 0.011 + 1.3) + 0.14 * Math.Sin(x * 0.037 + 4.1);
            path.LineTo(x, size.Height - height * (float)bumps);
        }
        path.LineTo(size.Width + 8, size.Height);
        path.Close();

        paint.Color = color.WithAlpha(200);
        canvas.DrawPath(path, paint);
    }

    /// <summary>A fixed pseudo-random value in [0, 1) for one trait of one flake.</summary>
    private static float Hash(int flake, int trait)
    {
        var h = (uint)(flake * 374761393 + trait * 668265263);
        h = (h ^ (h >> 13)) * 1274126177;
        return ((h ^ (h >> 16)) & 0xFFFFFF) / (float)0x1000000;
    }

    private sealed class SnowDrawOperation(Rect bounds, double seconds, SKColor color) : ICustomDrawOperation
    {
        public Rect Bounds { get; } = bounds;

        public void Dispose() { }

        public bool Equals(ICustomDrawOperation? other) => false;

        public bool HitTest(Point p) => false;

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } leaseFeature)
                return;

            using var lease = leaseFeature.Lease();
            RenderFrame(
                lease.SkCanvas,
                new SKSize((float)Bounds.Width, (float)Bounds.Height),
                seconds,
                color
            );
        }
    }
}
