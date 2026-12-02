#region

using DemoViewer.NET.Playback2D.Compositing;
using DemoViewer.NET.Playback2D.Layers;
using SkiaSharp;

#endregion

namespace DemoViewer.NET.Playback2D.Pipeline.Layers;

/// <summary>
///     One team-coloured disc per player, with a yaw stub, an event-driven ring and an initials label.
///     Port of <c>DrawMarker</c> (viewport lines 1155-1205); the smoothing half of
///     <c>AdvanceMarkers</c> lives in the shared <see cref="MarkerSmoother" />.
///     <para>
///         <b>Draw position is smoothed; level assignment is raw</b> (parity invariant 3). A dot glides
///         between pushes, but the band it is drawn on is decided by the sampled Z. Otherwise a player
///         crossing floors would visibly slide off one band before appearing on the other.
///     </para>
/// </summary>
public sealed class MarkerLayer : ISceneLayer
{
    private readonly SKPaint _cone;
    private readonly SKPaint _fill;
    private readonly SKPaint _heading;
    private readonly SKPaint _label;
    private readonly bool _ownsText;
    private readonly SKPaint _ring;
    private readonly SKPaint _route;
    private readonly SKPath _routePath = new();
    private readonly List<(int Start, int End)> _routeRuns = new(4);
    private readonly SKPath _wedge = new();
    private readonly TextBlobCache _text;

    /// <summary>Creates the layer.</summary>
    /// <param name="smoother">The shared marker smoothing. A fresh one when null.</param>
    /// <param name="text">The shared blob cache. A private one when null, disposed with the layer.</param>
    public MarkerLayer(MarkerSmoother? smoother = null, TextBlobCache? text = null)
    {
        Smoother = smoother ?? new MarkerSmoother();
        _ownsText = text is null;
        _text = text ?? new TextBlobCache();

        _fill = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        _cone = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        _heading = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 2, IsAntialias = true };
        _ring = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true };
        _label = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        _route = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 3,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true
        };
    }

    /// <summary>The shared smoothing state.</summary>
    private MarkerSmoother Smoother { get; }

    /// <summary>
    ///     Diagnostics for the live playback capture: what the draws since <see cref="ResetDrawCounts" />
    ///     did with their markers, summed over panes. A marker the frame carried can fail to reach the
    ///     screen two ways, by belonging on another floor or by being placed outside the pane, and these
    ///     say which.
    /// </summary>
    internal (int Considered, int Placed, int OnScreen) DrawCounts =>
        (_considered, _placed, _onScreen);

    private int _considered;
    private int _onScreen;
    private int _placed;

    /// <summary>Zeroes <see cref="DrawCounts" />. Called by the capturing host just before a draw.</summary>
    internal void ResetDrawCounts()
    {
        _considered = 0;
        _placed = 0;
        _onScreen = 0;
    }

    /// <summary>
    ///     Whether to draw the initials labels. Off is what the byte-exact golden tier renders with:
    ///     text metrics are a review gate, not an assert, so Tier A takes text out
    ///     of the comparison entirely rather than loosening the tolerance for everything else.
    /// </summary>
    public bool DrawLabels { get; set; } = true;

    /// <summary>
    ///     Whether each live marker draws a view cone along its yaw: the strat canvas's editing affordance, whose
    ///     drag turns the token (<see cref="DemoViewer.NET.Playback2D.Input.TokenHitTest" />). Off for replays and exports.
    /// </summary>
    public bool DrawViewCones { get; set; }

    /// <inheritdoc />
    public string Id => SceneLayerIds.Markers;

    /// <inheritdoc />
    public LayerSlot Slot => LayerSlot.World;

    /// <inheritdoc />
    public int Order => 40;

    /// <inheritdoc />
    public LayerCacheHint Cache => LayerCacheHint.Dynamic;

    /// <inheritdoc />
    public bool IsEnabled { get; set; } = true;

    /// <inheritdoc />
    public int ContentVersion => 0;

    /// <inheritdoc />
    /// <remarks>
    ///     <b>The sole owner of the shared smoothing.</b> The vision layer reads the same positions but
    ///     never advances them. See <see cref="MarkerSmoother.Advance" /> for why that ownership is
    ///     single rather than shared.
    /// </remarks>
    public bool Advance(in SceneTime time, Scene2DFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return Smoother.AdvanceAt(frame.Markers, time.DeltaSeconds, time.IsDiscontinuity, time.Tick);
    }

    /// <inheritdoc />
    public void Render(SKCanvas canvas, SceneRenderContext ctx)
    {
        ArgumentNullException.ThrowIfNull(canvas);

        // Under the discs, so a token never sits beneath its own way ahead.
        IReadOnlyList<TokenRouteLine> routes = ctx.Frame.Routes;
        for (int i = 0; i < routes.Count; i++)
        {
            DrawRoute(canvas, routes[i], in ctx);
        }

        IReadOnlyList<PlayerMarker> markers = ctx.Frame.Markers;
        for (int i = 0; i < markers.Count; i++)
        {
            PlayerMarker marker = markers[i];
            _considered++;
            if (!ctx.BelongsHere(marker.WorldZ))
            {
                continue;
            }

            _placed++;
            if (DrawMarker(canvas, marker, in ctx))
            {
                _onScreen++;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _fill.Dispose();
        _cone.Dispose();
        _wedge.Dispose();
        _heading.Dispose();
        _ring.Dispose();
        _label.Dispose();
        _route.Dispose();
        _routePath.Dispose();
        if (_ownsText)
        {
            _text.Dispose();
        }
    }

    // Each leg is drawn on the pane of either end, as a grenade trail is, so a route down a ramp reads as one line.
    private void DrawRoute(SKCanvas canvas, TokenRouteLine route, in SceneRenderContext ctx)
    {
        TrailGeometry.FloorSegmentRuns(route.Points, in ctx, _routeRuns);
        if (_routeRuns.Count == 0)
        {
            return;
        }

        _routePath.Reset();
        foreach ((int start, int end) in _routeRuns)
        {
            (double sx, double sy) = ctx.Transform.WorldToScreen(route.Points[start].X, route.Points[start].Y);
            _routePath.MoveTo((float)sx, (float)sy);
            for (int i = start + 1; i <= end; i++)
            {
                (double x, double y) = ctx.Transform.WorldToScreen(route.Points[i].X, route.Points[i].Y);
                _routePath.LineTo((float)x, (float)y);
            }
        }

        _route.Color = ctx.Palette.RouteFill(route.Team);
        canvas.DrawPath(_routePath, _route);
    }

    // Returns whether the disc landed inside the pane.
    private bool DrawMarker(SKCanvas canvas, PlayerMarker marker, in SceneRenderContext ctx)
    {
        (float dx, float dy) = Smoother.Position(marker.Slot) ?? (marker.WorldX, marker.WorldY);
        (double sx, double sy) = ctx.Transform.WorldToScreen(dx, dy);
        float cx = (float)sx, cy = (float)sy;
        const float Radius = SceneDefaults.MarkerRadius;
        bool onScreen = cx + Radius >= ctx.PaneBounds.Left && cx - Radius <= ctx.PaneBounds.Right &&
            cy + Radius >= ctx.PaneBounds.Top && cy - Radius <= ctx.PaneBounds.Bottom;

        SKColor teamFill = ctx.Palette.TeamFill(marker.Team);

        if (marker.IsAlive && DrawViewCones)
        {
            DrawCone(canvas, cx, cy, marker.YawDegrees, teamFill);
        }

        // Heading stub from YAW (not velocity), drawn behind the disc so the disc occludes its root.
        if (marker.IsAlive)
        {
            double yawRad = marker.YawDegrees * Math.PI / 180.0;
            // World yaw 0 = +X (east); screen Y is inverted, hence the minus on the sine.
            float tipX = cx + (float)(Math.Cos(yawRad) * (Radius + SceneDefaults.MarkerHeadingLength));
            float tipY = cy - (float)(Math.Sin(yawRad) * (Radius + SceneDefaults.MarkerHeadingLength));
            _heading.Color = teamFill;
            canvas.DrawLine(cx, cy, tipX, tipY, _heading);
        }

        // Disc fill: hollow when dead (the pre-v2 code filled with Brushes.Transparent, which draws
        // nothing; skipping the call is the same pixels and one less blend).
        if (marker.IsAlive)
        {
            _fill.Color = teamFill;
            canvas.DrawCircle(cx, cy, Radius, _fill);
        }

        SKColor ringColour = marker.Ring switch
        {
            RingState.Shooting => ctx.Palette.RingShooting,
            RingState.TakingDamage => ctx.Palette.RingDamage,
            RingState.Blinded => ctx.Palette.RingBlinded,
            RingState.Dead => ctx.Palette.RingDead,
            _ => RingColourForTeam(marker.Team, ctx.Palette)
        };

        byte alpha = (byte)Math.Clamp(marker.RingAlpha * 255, 0, 255);
        _ring.Color = ringColour.WithAlpha(alpha);
        _ring.StrokeWidth = marker.Ring == RingState.Team ? 1.5f : 2.5f;
        canvas.DrawCircle(cx, cy, Radius, _ring);

        if (!DrawLabels || _text.Get(marker.Label, SceneDefaults.MarkerLabelSize) is not { } shaped)
        {
            return onScreen;
        }

        _label.Color = marker.IsAlive ? SKColors.Black : ctx.Palette.Label;
        (float ox, float oy) = shaped.OriginForCentre(cx, cy);
        canvas.DrawText(shaped.Blob, ox, oy, _label);
        return onScreen;
    }

    // A translucent wedge in the team colour, from the disc's edge out to the cone length.
    private void DrawCone(SKCanvas canvas, float cx, float cy, float yawDegrees, SKColor team)
    {
        const float Reach = SceneDefaults.MarkerRadius + SceneDefaults.MarkerConeLength;
        SKPath wedge = _wedge;
        wedge.Rewind();
        wedge.MoveTo(cx, cy);

        // Screen Y is inverted, so a world yaw of a turns the screen arc by -a.
        wedge.ArcTo(new SKRect(cx - Reach, cy - Reach, cx + Reach, cy + Reach),
            -yawDegrees - SceneDefaults.MarkerConeHalfAngle, 2 * SceneDefaults.MarkerConeHalfAngle, false);
        wedge.Close();
        _cone.Color = team.WithAlpha(56);
        canvas.DrawPath(wedge, _cone);
    }

    private static SKColor RingColourForTeam(int team, ScenePalette palette) => team switch
    {
        2 => palette.MarkerRingT,
        3 => palette.MarkerRingCt,
        _ => palette.MarkerRingNeutral
    };
}
