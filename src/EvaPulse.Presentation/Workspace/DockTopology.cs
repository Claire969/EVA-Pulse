using System.Globalization;
using System.Text.Json.Nodes;

namespace EvaPulse.Presentation.Workspace;

/// <summary>
/// Phase 6.3: identity of a docking zone of the Dynamic Workspace. Stable across edits and sessions: modules are assigned
/// to a zone id, not to a position. The three zones of the former fixed layout keep their ids ("left", "right",
/// "bottom"); zones created by drawing get "zone-N".
/// </summary>
/// <param name="Id">Stable identifier (lower case, no spaces).</param>
public readonly record struct DockZone(string Id)
{
    /// <summary>Former fixed layout: top-left zone (also the default Access Point zone).</summary>
    public static DockZone Left { get; } = new("left");

    /// <summary>Former fixed layout: top-right zone (default zone of new IP instances).</summary>
    public static DockZone Right { get; } = new("right");

    /// <summary>Former fixed layout: bottom zone.</summary>
    public static DockZone Bottom { get; } = new("bottom");

    /// <summary>True for a usable id (a default struct has none).</summary>
    public bool IsValid => !string.IsNullOrWhiteSpace(Id);

    public override string ToString() => Id ?? "(none)";
}

/// <summary>Direction of a separator line.</summary>
public enum SeparatorAxis
{
    /// <summary>A horizontal line at Y = position, from X = start to X = end.</summary>
    Horizontal,

    /// <summary>A vertical line at X = position, from Y = start to Y = end.</summary>
    Vertical,
}

/// <summary>
/// One drawn separator. Its ends are anchored to the outer edge of the workspace (null) or to a perpendicular separator
/// (its id): moving that separator moves the end with it, so connected segments can never drift apart (no gap, no
/// overlap, no orphaned end).
/// </summary>
/// <param name="Id">Stable id (1, 2, …) — never reused while the separator exists.</param>
/// <param name="Axis">Direction.</param>
/// <param name="Position">Fixed coordinate, as a share of the workspace (0..1): Y for horizontal, X for vertical.</param>
/// <param name="Start">Low end anchor: null = outer edge (0), or the id of a perpendicular separator.</param>
/// <param name="End">High end anchor: null = outer edge (1), or the id of a perpendicular separator.</param>
public sealed record DockSeparator(int Id, SeparatorAxis Axis, double Position, int? Start, int? End);

/// <summary>A rectangle in workspace shares (0..1 on both axes).</summary>
public readonly record struct ZoneRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;

    public double Bottom => Y + Height;

    public double CenterX => X + (Width / 2);

    public double CenterY => Y + (Height / 2);

    public bool Contains(double x, double y) => x >= X && x <= Right && y >= Y && y <= Bottom;

    public double Overlap(ZoneRect other)
    {
        var w = Math.Min(Right, other.Right) - Math.Max(X, other.X);
        var h = Math.Min(Bottom, other.Bottom) - Math.Max(Y, other.Y);
        return w > 0 && h > 0 ? w * h : 0;
    }
}

/// <summary>One zone of a topology: its stable id and its rectangle.</summary>
public sealed record DockZoneArea(DockZone Zone, ZoneRect Rect);

/// <summary>A separator with its computed span (for drawing and hit-testing).</summary>
public sealed record SeparatorSegment(DockSeparator Separator, double Start, double End);

/// <summary>
/// Phase 6.3.1: minimum size of each zone for one operation, in shares of the workspace. Content-aware minimums come
/// from the widgets docked in a zone (see <see cref="WorkspaceViewModel"/>); every other zone only needs the small
/// structural minimum. Immutable.
/// </summary>
public sealed class ZoneLimits
{
    private readonly IReadOnlyDictionary<DockZone, (double Width, double Height)> _minimums;

    /// <param name="minimums">Per-zone minimums (shares); zones not listed use the structural minimum.</param>
    /// <param name="structuralWidth">Minimum width of any zone (share, &gt; 0).</param>
    /// <param name="structuralHeight">Minimum height of any zone (share, &gt; 0).</param>
    public ZoneLimits(IReadOnlyDictionary<DockZone, (double Width, double Height)>? minimums, double structuralWidth, double structuralHeight)
    {
        _minimums = minimums ?? new Dictionary<DockZone, (double Width, double Height)>();
        StructuralWidth = double.IsFinite(structuralWidth) && structuralWidth > 0 ? structuralWidth : DockTopology.MinimumZoneShare;
        StructuralHeight = double.IsFinite(structuralHeight) && structuralHeight > 0 ? structuralHeight : DockTopology.MinimumZoneShare;
    }

    /// <summary>Structural minimum only (no content information: tests, unknown workspace size).</summary>
    public static ZoneLimits Structural { get; } = new(null, DockTopology.MinimumZoneShare, DockTopology.MinimumZoneShare);

    public double StructuralWidth { get; }

    public double StructuralHeight { get; }

    /// <summary>Minimum width / height of a zone (shares).</summary>
    public (double Width, double Height) Of(DockZone zone) => _minimums.TryGetValue(zone, out var m)
        ? (Math.Max(StructuralWidth, m.Width), Math.Max(StructuralHeight, m.Height))
        : (StructuralWidth, StructuralHeight);

    /// <summary>
    /// The same limits, never stricter than the zones already are in <paramref name="baseline"/>: a layout that is
    /// already tighter than its content (small window, expanded widget) stays valid and can only be relieved, so a
    /// separator is never stuck in an "illegal" current position.
    /// </summary>
    public ZoneLimits RelaxedTo(DockTopology baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        var relaxed = new Dictionary<DockZone, (double Width, double Height)>();
        foreach (var (zone, m) in _minimums)
        {
            if (baseline.RectOf(zone) is { } r)
            {
                relaxed[zone] = (Math.Min(m.Width, r.Width), Math.Min(m.Height, r.Height));
            }
        }

        return new ZoneLimits(relaxed,
            Math.Min(StructuralWidth, baseline.Zones.Min(z => z.Rect.Width)),
            Math.Min(StructuralHeight, baseline.Zones.Min(z => z.Rect.Height)));
    }
}

/// <summary>Phase 6.3.1: result of a magnetic merge (dragging a separator onto a parallel one).</summary>
/// <param name="SourceId">Dragged separator (removed by the merge).</param>
/// <param name="TargetId">Parallel separator that stays.</param>
/// <param name="Result">New topology when the merge is possible, otherwise null.</param>
/// <param name="Eliminated">Zones between the two separators (they disappear; their widgets move).</param>
/// <param name="Destination">Where each eliminated zone's widgets go (zone of the result).</param>
/// <param name="Reason">Why the merge is refused, or null.</param>
public sealed record MergeCandidate(int SourceId, int TargetId, DockTopology? Result, IReadOnlyList<DockZone> Eliminated,
    IReadOnlyDictionary<DockZone, DockZone> Destination, string? Reason)
{
    public bool IsValid => Result is not null;
}

/// <summary>
/// Phase 6.3.2-a1: a crossing where two collinear segments meet a continuous separator from both sides (a "+" whose
/// segment axis can be welded). <see cref="DockTopology.Reorient"/> makes the segments one separator and splits the other.
/// </summary>
/// <param name="ThroughId">The continuous separator the segments meet.</param>
/// <param name="LowId">The segment ending on it (left / above).</param>
/// <param name="HighId">The segment starting on it (right / below).</param>
/// <param name="SegmentAxis">Axis of the two segments (the axis that becomes continuous).</param>
/// <param name="X">Crossing X (share).</param>
/// <param name="Y">Crossing Y (share).</param>
/// <param name="IsAligned">Exactly aligned: can be welded now.</param>
public sealed record DockJunction(int ThroughId, int LowId, int HighId, SeparatorAxis SegmentAxis, double X, double Y, bool IsAligned)
{
    private static string Name(SeparatorAxis axis) => axis == SeparatorAxis.Horizontal ? "horizontal" : "vertical";

    /// <summary>Menu / accessible label: "Weld vertical segments here (split the horizontal separator)".</summary>
    public string ActionLabel => $"Weld {Name(SegmentAxis)} segments here (split the {Name(SegmentAxis == SeparatorAxis.Horizontal ? SeparatorAxis.Vertical : SeparatorAxis.Horizontal)} separator)";

    /// <summary>The same action seen from the continuous separator (inverse wording).</summary>
    public string SplitLabel => $"Split the {Name(SegmentAxis == SeparatorAxis.Horizontal ? SeparatorAxis.Vertical : SeparatorAxis.Horizontal)} separator here (make the {Name(SegmentAxis)} line continuous)";
}

/// <summary>Phase 6.3.2-a1: a plain crossing (neither separator ends on the other); either can be split there.</summary>
/// <param name="VerticalId">The vertical separator.</param>
/// <param name="HorizontalId">The horizontal separator.</param>
/// <param name="X">Crossing X (share).</param>
/// <param name="Y">Crossing Y (share).</param>
public sealed record DockCrossing(int VerticalId, int HorizontalId, double X, double Y);

/// <summary>Result of a drawing preview / commit (Phase 6.3: draw separator).</summary>
/// <param name="Axis">Direction chosen from the drag.</param>
/// <param name="Position">Fixed coordinate (share).</param>
/// <param name="Start">Low end as drawn (snapped when valid).</param>
/// <param name="End">High end as drawn (snapped when valid).</param>
/// <param name="Result">New topology when valid, otherwise null.</param>
/// <param name="Reason">Why the stroke cannot be committed (English, shown to the user), or null.</param>
public sealed record DrawCandidate(SeparatorAxis Axis, double Position, double Start, double End, DockTopology? Result, string? Reason)
{
    public bool IsValid => Result is not null;
}

/// <summary>
/// Phase 6.3 — Dynamic Workspace geometry: a rectangular partition of the work area made of at most
/// <see cref="MaxSeparators"/> axis-aligned separators, giving at most <see cref="MaxZones"/> zones. Immutable and
/// value-comparable; the single source of truth for zone rectangles and ids. Every operation returns a new, validated
/// topology or explains why it cannot (the current one is then kept: edits are transactional).
/// </summary>
/// <remarks>
/// Rules: every separator end lies on the outer edge or strictly inside a perpendicular separator (T junction; crossings
/// are allowed), so every zone is a rectangle; no two parallel separators overlap on the same line; every zone keeps
/// its <see cref="ZoneLimits"/> (Phase 6.3.1: content-aware minimum, or the small structural
/// <see cref="MinimumZoneShare"/>). Separators are counted as drawn (a full-width cut that crosses another separator is
/// still one separator, even though it borders several zones). Zone identity is structural (the four boundaries of a
/// zone), so resizing never hands a zone's id — and its widgets — to a neighbour.
/// </remarks>
public sealed class DockTopology : IEquatable<DockTopology>
{
    /// <summary>Capacity (Phase 6.3.1): drawn separators, migrated ones included.</summary>
    public const int MaxSeparators = 16;

    /// <summary>Capacity (Phase 6.3.1): rectangular zones.</summary>
    public const int MaxZones = 32;

    /// <summary>
    /// Phase 6.3.1: structural minimum of a zone (share) when nothing better is known. Zones holding widgets get
    /// content-aware minimums through <see cref="ZoneLimits"/>.
    /// </summary>
    public const double MinimumZoneShare = 0.02;

    /// <summary>A saved file with more separators than this is rejected before validation (bounded input).</summary>
    private const int MaxSavedSeparators = 64;

    /// <summary>Smallest drag that counts as drawing (share of the workspace).</summary>
    public const double MinimumStroke = 0.03;

    /// <summary>Undo history kept per edit session.</summary>
    public const int UndoLimit = 20;

    private const double Eps = 1e-6;

    private DockTopology(IReadOnlyList<DockSeparator> separators, IReadOnlyList<DockZoneArea> zones)
    {
        Separators = separators;
        Zones = zones;
    }

    /// <summary>Separators, by id.</summary>
    public IReadOnlyList<DockSeparator> Separators { get; }

    /// <summary>Zones in reading order (top to bottom, then left to right).</summary>
    public IReadOnlyList<DockZoneArea> Zones { get; }

    /// <summary>The former fixed layout: a full-width horizontal cut and a vertical cut in the top row.</summary>
    /// <param name="leftShare">Share of the top row's width given to the left zone.</param>
    /// <param name="topShare">Share of the height given to the top row.</param>
    public static DockTopology Classic(double leftShare, double topShare)
    {
        var left = Math.Round(ClampShare(leftShare, 0.5), 4);
        var top = Math.Round(ClampShare(topShare, 0.7), 4);
        var separators = new[]
        {
            new DockSeparator(1, SeparatorAxis.Horizontal, top, null, null),
            new DockSeparator(2, SeparatorAxis.Vertical, left, null, 1),
        };
        var zones = new[]
        {
            new DockZoneArea(DockZone.Left, Rect(0, 0, left, top)),
            new DockZoneArea(DockZone.Right, Rect(left, 0, 1 - left, top)),
            new DockZoneArea(DockZone.Bottom, Rect(0, top, 1, 1 - top)),
        };
        return new DockTopology(separators, zones);
    }

    /// <summary>Default layout (Reset layout): the former fixed layout at its default shares.</summary>
    public static DockTopology Default { get; } = Classic(0.5, 0.7);

    /// <summary>Default shares of the former fixed layout, kept between these bounds (migration).</summary>
    public static double ClampShare(double share, double fallback) =>
        double.IsFinite(share) ? Math.Clamp(share, 0.15, 0.85) : fallback;

    /// <summary>Zone that holds a point (shares), or null.</summary>
    public DockZone? ZoneAt(double x, double y) => Zones.FirstOrDefault(z => z.Rect.Contains(x, y))?.Zone;

    /// <summary>True when the zone exists in this topology.</summary>
    public bool Contains(DockZone zone) => Zones.Any(z => z.Zone == zone);

    /// <summary>Rectangle of a zone, or null.</summary>
    public ZoneRect? RectOf(DockZone zone) => Zones.FirstOrDefault(z => z.Zone == zone)?.Rect;

    /// <summary>Computed spans of every separator (empty for an invalid topology, which never exists as an instance).</summary>
    public IReadOnlyList<SeparatorSegment> Segments() =>
        Separators.Select(s => Span(Separators, s, 0) is { } span ? new SeparatorSegment(s, span.Lo, span.Hi) : null)
            .OfType<SeparatorSegment>().ToList();

    // ----- Editing ---------------------------------------------------------------------------------------

    /// <summary>
    /// Phase 6.3: interprets a drag (shares) as a separator. Direction = the drag's main axis; the line is at the start
    /// point's coordinate; each end snaps to the outer edge or to a perpendicular separator crossing the line within the
    /// tolerance. A stroke whose end is not near such a boundary is invalid (never extended silently).
    /// </summary>
    /// <param name="x1">Press X (share).</param>
    /// <param name="y1">Press Y (share).</param>
    /// <param name="x2">Current / release X (share).</param>
    /// <param name="y2">Current / release Y (share).</param>
    /// <param name="toleranceX">Snapping distance along X (share; the view converts ~16 px).</param>
    /// <param name="toleranceY">Snapping distance along Y (share).</param>
    /// <returns>The candidate, or null when the drag is too short to mean anything yet.</returns>
    /// <param name="limits">Zone minimums (null: structural only).</param>
    public DrawCandidate? Draw(double x1, double y1, double x2, double y2, double toleranceX, double toleranceY, ZoneLimits? limits = null)
    {
        var dx = Math.Abs(x2 - x1);
        var dy = Math.Abs(y2 - y1);
        if (Math.Max(dx, dy) < MinimumStroke || !double.IsFinite(dx + dy))
        {
            return null;
        }

        var axis = dx >= dy ? SeparatorAxis.Horizontal : SeparatorAxis.Vertical;
        var position = Math.Clamp(axis == SeparatorAxis.Horizontal ? y1 : x1, 0, 1);
        var lo = Math.Clamp(Math.Min(axis == SeparatorAxis.Horizontal ? x1 : y1, axis == SeparatorAxis.Horizontal ? x2 : y2), 0, 1);
        var hi = Math.Clamp(Math.Max(axis == SeparatorAxis.Horizontal ? x1 : y1, axis == SeparatorAxis.Horizontal ? x2 : y2), 0, 1);
        var tolerance = axis == SeparatorAxis.Horizontal ? toleranceX : toleranceY;

        if (Separators.Count >= MaxSeparators)
        {
            return new DrawCandidate(axis, position, lo, hi, null, $"At most {MaxSeparators} separators: remove one first.");
        }

        // Boundaries the new line can end on: the two outer edges and every perpendicular separator crossing the line.
        var barriers = new List<(double At, int? Anchor)> { (0, null), (1, null) };
        foreach (var segment in Segments().Where(s => s.Separator.Axis != axis))
        {
            if (position > segment.Start + Eps && position < segment.End - Eps)
            {
                barriers.Add((segment.Separator.Position, segment.Separator.Id));
            }
        }

        var start = Nearest(barriers, lo, tolerance);
        var end = Nearest(barriers, hi, tolerance);
        if (start is null || end is null)
        {
            return new DrawCandidate(axis, position, lo, hi, null,
                "Start and end the separator on the workspace edge or on an existing separator.");
        }

        if (end.Value.At - start.Value.At < 2 * MinimumZoneShare - Eps)
        {
            return new DrawCandidate(axis, position, start.Value.At, end.Value.At, null, "This separator is too short.");
        }

        var id = Separators.Count == 0 ? 1 : Separators.Max(s => s.Id) + 1;
        var added = new DockSeparator(id, axis, position, start.Value.Anchor, end.Value.Anchor);
        var result = Build(Separators.Append(added).ToList(), this, limits, out var reason);
        return new DrawCandidate(axis, position, start.Value.At, end.Value.At, result, reason);
    }

    /// <summary>Removes a separator when the zones on both sides merge into rectangles; otherwise explains why not.</summary>
    /// <param name="separatorId">Separator.</param>
    /// <param name="reason">Why it cannot be removed, or null.</param>
    public DockTopology? Remove(int separatorId, out string? reason)
    {
        if (Separators.All(s => s.Id != separatorId))
        {
            reason = "This separator no longer exists.";
            return null;
        }

        var dependants = Separators.Where(s => s.Start == separatorId || s.End == separatorId).ToList();
        if (dependants.Count > 0)
        {
            reason = dependants.Count == 1
                ? "Another separator ends on this one: remove that separator first."
                : $"{dependants.Count} separators end on this one: remove them first.";
            return null;
        }

        return Build(Separators.Where(s => s.Id != separatorId).ToList(), this, null, out reason);
    }

    /// <summary>
    /// Moves a separator to <paramref name="position"/>, or as close to it as the rules allow (connected ends follow;
    /// zones never go below their limits). Geometry only: zone ids and assignments never change. Returns this topology
    /// when it cannot move at all.
    /// </summary>
    /// <param name="separatorId">Separator.</param>
    /// <param name="position">Wanted coordinate (share).</param>
    /// <param name="limits">Zone minimums (null: structural only).</param>
    public DockTopology Move(int separatorId, double position, ZoneLimits? limits = null)
    {
        if (LegalRange(separatorId, limits) is not { } range || !double.IsFinite(position))
        {
            return this;
        }

        var target = Math.Round(Math.Clamp(position, range.Min, range.Max), 4);
        var current = Separators.First(s => s.Id == separatorId).Position;
        return Math.Abs(target - current) < 1e-5 ? this : At(separatorId, target, limits) ?? this;
    }

    /// <summary>
    /// Phase 6.3.1: the interval of legal positions of a separator (it contains the current position): every zone on
    /// either side — directly or through attached separators, T and cross junctions included — keeps its limits.
    /// Computed once per drag; each pointer move then only clamps (no topology rebuild on mouse move).
    /// </summary>
    /// <param name="separatorId">Separator.</param>
    /// <param name="limits">Zone minimums (null: structural only).</param>
    public (double Min, double Max)? LegalRange(int separatorId, ZoneLimits? limits = null)
    {
        var separator = Separators.FirstOrDefault(s => s.Id == separatorId);
        if (separator is null)
        {
            return null;
        }

        double Search(double valid, double invalid)
        {
            if (At(separatorId, invalid, limits) is not null)
            {
                return invalid;
            }

            for (var i = 0; i < 24 && Math.Abs(invalid - valid) > 2e-4; i++)
            {
                var middle = (valid + invalid) / 2;
                if (At(separatorId, middle, limits) is not null)
                {
                    valid = middle;
                }
                else
                {
                    invalid = middle;
                }
            }

            return valid;
        }

        var p = separator.Position;
        double low = Search(p, 0), high = Search(p, 1);
        return (Math.Min(p, Math.Ceiling(low * 1e4) / 1e4), Math.Max(p, Math.Floor(high * 1e4) / 1e4)); // rounded inwards
    }

    /// <summary>This geometry with one separator at another position, ids kept; null when not legal.</summary>
    private DockTopology? At(int separatorId, double position, ZoneLimits? limits)
    {
        var list = Separators.Select(s => s.Id == separatorId ? s with { Position = position } : s).ToList();
        return Build(list, this, limits, out _);
    }

    /// <summary>Zones whose side lies on a separator: low side (left / above) and high side (right / below).</summary>
    public (IReadOnlyList<DockZoneArea> Low, IReadOnlyList<DockZoneArea> High) ZonesBeside(int separatorId)
    {
        if (Segments().FirstOrDefault(s => s.Separator.Id == separatorId) is not { } segment)
        {
            return (Array.Empty<DockZoneArea>(), Array.Empty<DockZoneArea>());
        }

        var horizontal = segment.Separator.Axis == SeparatorAxis.Horizontal;
        var at = segment.Separator.Position;
        bool Within(ZoneRect r) => horizontal
            ? r.X >= segment.Start - Eps && r.Right <= segment.End + Eps
            : r.Y >= segment.Start - Eps && r.Bottom <= segment.End + Eps;
        var low = Zones.Where(z => Within(z.Rect) && Math.Abs((horizontal ? z.Rect.Bottom : z.Rect.Right) - at) < 1e-5).ToList();
        var high = Zones.Where(z => Within(z.Rect) && Math.Abs((horizontal ? z.Rect.Y : z.Rect.X) - at) < 1e-5).ToList();
        return (low, high);
    }

    /// <summary>
    /// Phase 6.3.1 magnetic merge: the result of dragging <paramref name="sourceId"/> onto the parallel separator
    /// <paramref name="targetId"/>. The zones between them disappear and the zones behind the source grow to the target;
    /// separators that ended on the source end on the target instead. Refused (with a reason, nothing changed) when the
    /// separators are not parallel and overlapping, when a separator lies or ends between them (it would be deleted
    /// silently), or when the result is not a valid rectangular layout within the limits.
    /// </summary>
    public MergeCandidate Merge(int sourceId, int targetId, ZoneLimits? limits = null)
    {
        var empty = new Dictionary<DockZone, DockZone>();
        MergeCandidate Refuse(string reason) => new(sourceId, targetId, null, [], empty, reason);
        var segments = Segments();
        var source = segments.FirstOrDefault(s => s.Separator.Id == sourceId);
        var target = segments.FirstOrDefault(s => s.Separator.Id == targetId);
        if (source is null || target is null || sourceId == targetId)
        {
            return Refuse("No separator to merge with.");
        }

        if (source.Separator.Axis != target.Separator.Axis)
        {
            return Refuse("Only parallel separators can merge.");
        }

        if (Math.Min(source.End, target.End) - Math.Max(source.Start, target.Start) < 2 * MinimumZoneShare)
        {
            return Refuse("These separators do not face each other.");
        }

        double from = source.Separator.Position, to = target.Separator.Position;
        double lo = Math.Min(from, to), hi = Math.Max(from, to);
        var axis = source.Separator.Axis;

        // A separator between the two (parallel, inside the gap, facing the source) would vanish silently: refuse.
        foreach (var other in segments.Where(s => s.Separator.Id != sourceId && s.Separator.Id != targetId && s.Separator.Axis == axis))
        {
            if (other.Separator.Position > lo + Eps && other.Separator.Position < hi - Eps
                && Math.Min(other.End, source.End) - Math.Max(other.Start, source.Start) > Eps)
            {
                return Refuse("Another separator lies between them: remove it first.");
            }
        }

        // Perpendicular separators that end on the source are re-attached to the target below; one lying inside the gap
        // would then have no length and the result is refused by the validation (never deleted silently).

        // The zones in the gap, facing the source.
        var eliminated = Zones.Where(z =>
        {
            var r = z.Rect;
            double a = axis == SeparatorAxis.Horizontal ? r.Y : r.X, b = axis == SeparatorAxis.Horizontal ? r.Bottom : r.Right;
            double c = axis == SeparatorAxis.Horizontal ? r.X : r.Y, d = axis == SeparatorAxis.Horizontal ? r.Right : r.Bottom;
            return a >= lo - Eps && b <= hi + Eps && c >= source.Start - Eps && d <= source.End + Eps;
        }).Select(z => z.Zone).ToList();

        var rewired = Separators.Where(s => s.Id != sourceId)
            .Select(s => s with { Start = s.Start == sourceId ? targetId : s.Start, End = s.End == sourceId ? targetId : s.End })
            .ToList();
        var result = Build(rewired, this, limits, out var reason);
        if (result is null)
        {
            return Refuse("These separators cannot merge here: " + (reason ?? "the result would not be valid."));
        }

        var destination = eliminated.ToDictionary(z => z, z => result.MapFrom(this, z));
        if (result.Separators.Count != Separators.Count - 1)
        {
            return Refuse("The merge would remove more than the dragged separator.");
        }

        return new MergeCandidate(sourceId, targetId, result, eliminated, destination, null);
    }

    // ----- Phase 6.3.2-a1: aligned junctions — weld / split --------------------------------------------------------

    /// <summary>Two segments are aligned (weldable) when their coordinates differ by less than this (share, 4-decimal storage).</summary>
    public const double AlignedTolerance = 1e-4;

    /// <summary>
    /// Phase 6.3.2-a1: the crossings where a continuous separator (<see cref="DockJunction.ThroughId"/>) is met from both
    /// sides by two segments of the other axis (<see cref="DockJunction.LowId"/> ends on it, <see cref="DockJunction.HighId"/>
    /// starts on it) whose coordinates differ by at most <paramref name="tolerance"/>. Only <see cref="DockJunction.IsAligned"/>
    /// junctions can be welded; nearly aligned ones are offered for magnetic alignment only.
    /// </summary>
    /// <param name="tolerance">Largest coordinate difference (share).</param>
    public IReadOnlyList<DockJunction> Junctions(double tolerance = AlignedTolerance)
    {
        var result = new List<DockJunction>();
        foreach (var through in Separators)
        {
            foreach (var low in Separators.Where(s => s.Axis != through.Axis && s.End == through.Id))
            {
                foreach (var high in Separators.Where(s => s.Axis == low.Axis && s.Start == through.Id))
                {
                    var difference = Math.Abs(low.Position - high.Position);
                    if (difference <= tolerance + 1e-9)
                    {
                        var along = low.Position;
                        var (x, y) = through.Axis == SeparatorAxis.Horizontal ? (along, through.Position) : (through.Position, along);
                        result.Add(new DockJunction(through.Id, low.Id, high.Id, low.Axis, x, y, difference < AlignedTolerance - 1e-9));
                    }
                }
            }
        }

        return result.OrderBy(j => Math.Round(j.Y, 4)).ThenBy(j => Math.Round(j.X, 4)).ThenBy(j => j.ThroughId).ToList();
    }

    /// <summary>
    /// Phase 6.3.2-a1 — weld / split at an aligned junction (one structural transaction, geometry unchanged): the two
    /// aligned segments become one continuous separator (it keeps <see cref="DockJunction.LowId"/>) and the separator they
    /// met is split there into two independent segments (the low part keeps its id, the high part gets a new one).
    /// Applied to the junction this creates, it is its own inverse. Separators that ended on a former piece end on the
    /// piece now under them; every zone keeps its rectangle and its id (exact geometry), so no widget moves. Refused
    /// (null, with a reason, nothing changed) when the segments are not exactly aligned, the junction no longer exists,
    /// or the result would not be a valid layout with the same zones.
    /// </summary>
    /// <param name="junction">An aligned junction of this topology.</param>
    /// <param name="reason">Why it is refused, or null.</param>
    public DockTopology? Reorient(DockJunction junction, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(junction);
        var through = Separators.FirstOrDefault(s => s.Id == junction.ThroughId);
        var low = Separators.FirstOrDefault(s => s.Id == junction.LowId);
        var high = Separators.FirstOrDefault(s => s.Id == junction.HighId);
        if (through is null || low is null || high is null
            || low.End != through.Id || high.Start != through.Id || low.Axis != high.Axis || low.Axis == through.Axis)
        {
            reason = "This junction no longer exists.";
            return null;
        }

        if (Math.Abs(low.Position - high.Position) >= AlignedTolerance - 1e-9)
        {
            reason = "The two segments are not aligned: drag one onto the other first.";
            return null;
        }

        var at = low.Position;
        var newId = Separators.Max(s => s.Id) + 1;
        var welded = low with { End = high.End };
        var lowPart = through with { End = welded.Id };
        var highPart = new DockSeparator(newId, through.Axis, through.Position, welded.Id, through.End);
        int? Rewire(int? anchor, DockSeparator owner)
        {
            if (anchor == high.Id)
            {
                return welded.Id;
            }

            if (anchor == through.Id)
            {
                return owner.Position < at ? lowPart.Id : highPart.Id; // ends on the piece now under it
            }

            return anchor;
        }

        var list = Separators
            .Where(s => s.Id != through.Id && s.Id != low.Id && s.Id != high.Id)
            .Select(s => s with { Start = Rewire(s.Start, s), End = Rewire(s.End, s) })
            .Append(welded with { Start = Rewire(welded.Start, welded), End = Rewire(welded.End, welded) })
            .Append(lowPart)
            .Append(highPart)
            .ToList();
        // Exact geometry: the same rectangles, each keeping its zone id (structural keys changed at the junction).
        var built = Build(list, this, null, out reason);
        return SameZones(built, ref reason, "This junction cannot be welded");
    }

    /// <summary>
    /// Phase 6.3.2-a1: plain crossings — a vertical and a horizontal separator that cross with neither ending on the
    /// other (both continuous through the point, e.g. drawn edge to edge). Either one can be split there.
    /// </summary>
    public IReadOnlyList<DockCrossing> Crossings()
    {
        var segments = Segments();
        var result = new List<DockCrossing>();
        foreach (var v in segments.Where(s => s.Separator.Axis == SeparatorAxis.Vertical))
        {
            foreach (var h in segments.Where(s => s.Separator.Axis == SeparatorAxis.Horizontal))
            {
                if (v.Separator.Start == h.Separator.Id || v.Separator.End == h.Separator.Id
                    || h.Separator.Start == v.Separator.Id || h.Separator.End == v.Separator.Id)
                {
                    continue;
                }

                if (h.Separator.Position > v.Start + Eps && h.Separator.Position < v.End - Eps
                    && v.Separator.Position > h.Start + Eps && v.Separator.Position < h.End - Eps)
                {
                    result.Add(new DockCrossing(v.Separator.Id, h.Separator.Id, v.Separator.Position, h.Separator.Position));
                }
            }
        }

        return result.OrderBy(c => Math.Round(c.Y, 4)).ThenBy(c => Math.Round(c.X, 4)).ToList();
    }

    /// <summary>
    /// Phase 6.3.2-a1 — split at a plain crossing: <paramref name="separatorId"/> becomes two independent segments that
    /// end on / start from <paramref name="crossingId"/> (which stays continuous). The low part keeps the id, the high
    /// part gets a new one (one more separator: refused at <see cref="MaxSeparators"/>). Geometry, zones and zone ids are
    /// unchanged; separators that ended on the split one end on the piece now under them. Null with a reason otherwise.
    /// </summary>
    public DockTopology? SplitAt(int separatorId, int crossingId, out string? reason)
    {
        var split = Separators.FirstOrDefault(s => s.Id == separatorId);
        var across = Separators.FirstOrDefault(s => s.Id == crossingId);
        if (split is null || across is null
            || !Crossings().Any(c => (c.VerticalId == separatorId && c.HorizontalId == crossingId) || (c.VerticalId == crossingId && c.HorizontalId == separatorId)))
        {
            reason = "These separators no longer cross here.";
            return null;
        }

        if (Separators.Count >= MaxSeparators)
        {
            reason = $"At most {MaxSeparators} separators: splitting adds one. Remove one first.";
            return null;
        }

        var at = across.Position;
        var newId = Separators.Max(s => s.Id) + 1;
        var low = split with { End = across.Id };
        var high = new DockSeparator(newId, split.Axis, split.Position, across.Id, split.End);
        int? Rewire(int? anchor, DockSeparator owner) => anchor == split.Id ? (owner.Position < at ? low.Id : high.Id) : anchor;
        var list = Separators
            .Where(s => s.Id != split.Id)
            .Select(s => s with { Start = Rewire(s.Start, s), End = Rewire(s.End, s) })
            .Append(low)
            .Append(high)
            .ToList();
        var built = Build(list, this, null, out reason);
        return SameZones(built, ref reason, "This separator cannot be split here");
    }

    /// <summary>The built result with this topology's zone ids by exact geometry, or null (with a reason) when zones changed.</summary>
    private DockTopology? SameZones(DockTopology? built, ref string? reason, string refusal)
    {
        if (built is null)
        {
            reason = refusal + ": " + (reason ?? "the result would not be valid.");
            return null;
        }

        var byRect = Zones.ToDictionary(z => z.Rect, z => z.Zone);
        if (built.Zones.Count != Zones.Count || built.Zones.Any(z => !byRect.ContainsKey(z.Rect)))
        {
            reason = refusal + " without changing the zones.";
            return null;
        }

        reason = null;
        return new DockTopology(built.Separators, built.Zones.Select(z => new DockZoneArea(byRect[z.Rect], z.Rect)).ToList());
    }

    /// <summary>
    /// Where each zone of <paramref name="previous"/> goes in this topology: itself when it still exists, otherwise the
    /// zone that covers most of its former area (merge). Deterministic.
    /// </summary>
    public DockZone MapFrom(DockTopology previous, DockZone zone)
    {
        ArgumentNullException.ThrowIfNull(previous);
        if (Contains(zone))
        {
            return zone;
        }

        if (previous.RectOf(zone) is { } rect)
        {
            var best = Zones.OrderByDescending(z => z.Rect.Overlap(rect)).ThenBy(z => z.Rect.Y).ThenBy(z => z.Rect.X).First();
            return best.Zone;
        }

        return Zones[0].Zone;
    }

    /// <summary>This geometry with the zone ids of <paramref name="previous"/> wherever the zones still overlap.</summary>
    internal DockTopology WithIdsFrom(DockTopology? previous) => previous is null ? this : Build(Separators.ToList(), previous, null, out _) ?? this;

    /// <summary>Human label of a zone in this topology ("Zone 2 — top right").</summary>
    public string LabelOf(DockZone zone)
    {
        var index = Zones.ToList().FindIndex(z => z.Zone == zone);
        if (index < 0)
        {
            return "Zone";
        }

        var r = Zones[index].Rect;
        string horizontal = r.Width > 0.9 ? string.Empty : r.CenterX < 0.34 ? "left" : r.CenterX > 0.66 ? "right" : "centre";
        string vertical = r.Height > 0.9 ? string.Empty : r.CenterY < 0.34 ? "top" : r.CenterY > 0.66 ? "bottom" : "middle";
        var where = string.Join(' ', new[] { vertical, horizontal }.Where(w => w.Length > 0));
        if (where.Length == 0)
        {
            where = "whole workspace";
        }
        else if (r.Width > 0.9)
        {
            where += " (full width)";
        }
        else if (r.Height > 0.9)
        {
            where += " (full height)";
        }

        return string.Create(CultureInfo.InvariantCulture, $"Zone {index + 1} — {where}");
    }

    // ----- Validation and zones --------------------------------------------------------------------------

    /// <summary>
    /// Validates a separator set and computes its zones, keeping the ids of <paramref name="previous"/>'s zones where
    /// they overlap most. Null (with a reason) when invalid.
    /// </summary>
    internal static DockTopology? Build(IReadOnlyList<DockSeparator> separators, DockTopology? previous, ZoneLimits? limits, out string? reason)
    {
        separators = separators.Select(s => s with { Position = Math.Round(s.Position, 4) }).ToList(); // stable through JSON
        reason = Validate(separators);
        if (reason is not null)
        {
            return null;
        }

        var rects = ZonesOf(separators, out reason);
        if (rects is null)
        {
            return null;
        }

        if (rects.Count > MaxZones)
        {
            reason = $"This would make {rects.Count} zones; the workspace allows {MaxZones} for now.";
            return null;
        }

        var ordered = separators.OrderBy(s => s.Id).ToList();
        var zones = AssignIds(rects, previous, ordered);
        limits ??= ZoneLimits.Structural;
        foreach (var zone in zones)
        {
            var (minWidth, minHeight) = limits.Of(zone.Zone);
            if (zone.Rect.Width < minWidth - 1e-4 || zone.Rect.Height < minHeight - 1e-4)
            {
                reason = zone.Rect.Width < MinimumZoneShare || zone.Rect.Height < MinimumZoneShare
                    ? "A zone would be too small: keep more space between separators."
                    : "A zone would be smaller than the widgets it holds.";
                return null;
            }
        }

        return new DockTopology(ordered, zones);
    }

    private static string? Validate(IReadOnlyList<DockSeparator> separators)
    {
        if (separators.Count > MaxSeparators)
        {
            return $"At most {MaxSeparators} separators.";
        }

        // Every separator needs a structural gap from the edges; validated before spans (bounded work).

        if (separators.Select(s => s.Id).Distinct().Count() != separators.Count)
        {
            return "Duplicate separator ids.";
        }

        foreach (var s in separators)
        {
            if (!double.IsFinite(s.Position) || s.Position < MinimumZoneShare - Eps || s.Position > 1 - MinimumZoneShare + Eps)
            {
                return "A separator is too close to the workspace edge.";
            }

            foreach (var anchor in new[] { s.Start, s.End })
            {
                if (anchor is not { } id)
                {
                    continue;
                }

                var other = separators.FirstOrDefault(o => o.Id == id);
                if (other is null || other.Id == s.Id || other.Axis == s.Axis)
                {
                    return "A separator ends on a missing or parallel separator.";
                }

                if (Span(separators, other, 0) is not { } span || s.Position <= span.Lo + Eps || s.Position >= span.Hi - Eps)
                {
                    return "A separator would end outside the separator it is attached to.";
                }
            }

            if (Span(separators, s, 0) is not { } own || own.Hi - own.Lo < 2 * MinimumZoneShare - Eps)
            {
                return "A separator would be too short.";
            }
        }

        // No two parallel separators on the same line with overlapping spans.
        for (var i = 0; i < separators.Count; i++)
        {
            for (var j = i + 1; j < separators.Count; j++)
            {
                var a = separators[i];
                var b = separators[j];
                if (a.Axis == b.Axis && Math.Abs(a.Position - b.Position) < MinimumZoneShare - Eps
                    && Span(separators, a, 0) is { } sa && Span(separators, b, 0) is { } sb
                    && Math.Min(sa.Hi, sb.Hi) - Math.Max(sa.Lo, sb.Lo) > Eps)
                {
                    return "Two separators would be too close to each other.";
                }
            }
        }

        return null;
    }

    /// <summary>Span of a separator from its anchors (null for a broken or cyclic anchor chain).</summary>
    private static (double Lo, double Hi)? Span(IReadOnlyList<DockSeparator> separators, DockSeparator s, int depth)
    {
        if (depth > separators.Count + 1)
        {
            return null;
        }

        double? Anchor(int? id, double edge) =>
            id is not { } anchorId ? edge : separators.FirstOrDefault(o => o.Id == anchorId) is { } o && o.Axis != s.Axis ? o.Position : null;

        var lo = Anchor(s.Start, 0);
        var hi = Anchor(s.End, 1);
        if (lo is null || hi is null || hi <= lo)
        {
            return null;
        }

        // The anchors must themselves have a valid span (detects cycles and broken chains).
        foreach (var id in new[] { s.Start, s.End })
        {
            if (id is { } anchorId && separators.FirstOrDefault(o => o.Id == anchorId) is { } other && Span(separators, other, depth + 1) is null)
            {
                return null;
            }
        }

        return (lo.Value, hi.Value);
    }

    /// <summary>Zone rectangles of a valid separator set (grid cells joined where no separator divides them).</summary>
    private static List<ZoneRect>? ZonesOf(IReadOnlyList<DockSeparator> separators, out string? reason)
    {
        reason = null;
        var spans = separators.ToDictionary(s => s.Id, s => Span(separators, s, 0)!.Value);
        var xs = Coordinates(separators.Where(s => s.Axis == SeparatorAxis.Vertical).Select(s => s.Position));
        var ys = Coordinates(separators.Where(s => s.Axis == SeparatorAxis.Horizontal).Select(s => s.Position));
        int columns = xs.Count - 1, rows = ys.Count - 1;
        var parent = Enumerable.Range(0, columns * rows).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
        void Union(int a, int b) => parent[Find(a)] = Find(b);

        bool Blocked(SeparatorAxis axis, double at, double from, double to) => separators.Any(s =>
            s.Axis == axis && Math.Abs(s.Position - at) < Eps && spans[s.Id].Lo <= from + Eps && spans[s.Id].Hi >= to - Eps);

        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < columns; c++)
            {
                if (c + 1 < columns && !Blocked(SeparatorAxis.Vertical, xs[c + 1], ys[r], ys[r + 1]))
                {
                    Union((r * columns) + c, (r * columns) + c + 1);
                }

                if (r + 1 < rows && !Blocked(SeparatorAxis.Horizontal, ys[r + 1], xs[c], xs[c + 1]))
                {
                    Union((r * columns) + c, ((r + 1) * columns) + c);
                }
            }
        }

        var result = new List<ZoneRect>();
        foreach (var group in Enumerable.Range(0, columns * rows).GroupBy(Find))
        {
            var cells = group.ToList();
            int c0 = cells.Min(i => i % columns), c1 = cells.Max(i => i % columns);
            int r0 = cells.Min(i => i / columns), r1 = cells.Max(i => i / columns);
            if (cells.Count != (c1 - c0 + 1) * (r1 - r0 + 1))
            {
                reason = "The zones would not be rectangles.";
                return null;
            }

            result.Add(Rect(xs[c0], ys[r0], xs[c1 + 1] - xs[c0], ys[r1 + 1] - ys[r0]));
        }

        return result;
    }

    /// <summary>Rectangles rounded to 6 decimals, so the same geometry always gives equal values (JSON, recomputation).</summary>
    private static ZoneRect Rect(double x, double y, double w, double h) =>
        new(Math.Round(x, 6), Math.Round(y, 6), Math.Round(w, 6), Math.Round(h, 6));

    private static List<double> Coordinates(IEnumerable<double> inner)
    {
        var list = new List<double> { 0, 1 };
        foreach (var value in inner.OrderBy(v => v))
        {
            if (list.All(v => Math.Abs(v - value) > Eps))
            {
                list.Add(value);
            }
        }

        list.Sort();
        return list;
    }

    /// <summary>
    /// Zone ids: each former zone keeps its id on the new zone it overlaps most (largest overlaps first, each id and each
    /// zone used once); other zones get the smallest free "zone-N". Zones are then listed in reading order.
    /// </summary>
    private static List<DockZoneArea> AssignIds(List<ZoneRect> rects, DockTopology? previous, IReadOnlyList<DockSeparator> separators)
    {
        var ids = new DockZone?[rects.Count];
        var claimed = new HashSet<DockZone>();

        // Phase 6.3.1 — structural identity first: a zone bounded by the same four separators / edges is the same zone,
        // wherever those separators moved. This is what keeps widgets in place during a resize (overlap alone would hand
        // a shrinking zone's id to the neighbour that grows over its former area).
        if (previous is not null && previous.Separators.Count > 0)
        {
            var previousKeys = new Dictionary<(int, int, int, int), DockZone>();
            foreach (var z in previous.Zones)
            {
                if (SidesOf(previous.Separators, z.Rect) is { } key)
                {
                    previousKeys.TryAdd(key, z.Zone);
                }
            }

            for (var n = 0; n < rects.Count; n++)
            {
                if (SidesOf(separators, rects[n]) is { } key && previousKeys.TryGetValue(key, out var zone) && claimed.Add(zone))
                {
                    ids[n] = zone;
                }
            }
        }

        if (previous is not null)
        {
            var pairs = from n in Enumerable.Range(0, rects.Count)
                        from old in previous.Zones
                        let overlap = rects[n].Overlap(old.Rect)
                        where overlap > Eps
                        orderby Math.Round(overlap, 6) descending, old.Rect.Y, old.Rect.X, rects[n].Y, rects[n].X
                        select (Index: n, old.Zone);
            foreach (var pair in pairs.ToList())
            {
                if (ids[pair.Index] is null && !claimed.Contains(pair.Zone))
                {
                    claimed.Add(pair.Zone);
                    ids[pair.Index] = pair.Zone;
                }
            }
        }

        var taken = new HashSet<DockZone>(ids.OfType<DockZone>());
        if (previous is not null)
        {
            taken.UnionWith(previous.Zones.Select(z => z.Zone)); // never give a merged-away id a new meaning in one step
        }

        var next = 1;
        for (var i = 0; i < ids.Length; i++)
        {
            if (ids[i] is null)
            {
                DockZone candidate;
                do
                {
                    candidate = new DockZone(string.Create(CultureInfo.InvariantCulture, $"zone-{next++}"));
                }
                while (taken.Contains(candidate));
                taken.Add(candidate);
                ids[i] = candidate;
            }
        }

        return Enumerable.Range(0, rects.Count)
            .Select(i => new DockZoneArea(ids[i]!.Value, rects[i]))
            .OrderBy(z => Math.Round(z.Rect.Y, 4)).ThenBy(z => Math.Round(z.Rect.X, 4))
            .ToList();
    }

    /// <summary>
    /// Structural key of a zone: the separator (id) or edge (-1 left, -2 right, -3 top, -4 bottom) under the middle of
    /// each of its four sides. Null when a side cannot be resolved.
    /// </summary>
    private static (int, int, int, int)? SidesOf(IReadOnlyList<DockSeparator> separators, ZoneRect r)
    {
        int? Side(SeparatorAxis axis, double at, double middle, int edgeLow, int edgeHigh)
        {
            if (at < 1e-5)
            {
                return edgeLow;
            }

            if (at > 1 - 1e-5)
            {
                return edgeHigh;
            }

            foreach (var s in separators)
            {
                if (s.Axis == axis && Math.Abs(s.Position - at) < 1e-5 && Span(separators, s, 0) is { } span
                    && middle > span.Lo - 1e-9 && middle < span.Hi + 1e-9)
                {
                    return s.Id;
                }
            }

            return null;
        }

        var left = Side(SeparatorAxis.Vertical, r.X, r.CenterY, -1, -2);
        var right = Side(SeparatorAxis.Vertical, r.Right, r.CenterY, -1, -2);
        var top = Side(SeparatorAxis.Horizontal, r.Y, r.CenterX, -3, -4);
        var bottom = Side(SeparatorAxis.Horizontal, r.Bottom, r.CenterX, -3, -4);
        return left is { } a && right is { } b && top is { } c && bottom is { } d ? (a, b, c, d) : null;
    }

    private static (double At, int? Anchor)? Nearest(List<(double At, int? Anchor)> barriers, double value, double tolerance)
    {
        (double At, int? Anchor)? best = null;
        foreach (var b in barriers)
        {
            if (Math.Abs(b.At - value) <= tolerance + Eps && (best is null || Math.Abs(b.At - value) < Math.Abs(best.Value.At - value)))
            {
                best = b;
            }
        }

        return best;
    }

    // ----- JSON --------------------------------------------------------------------------------------------

    /// <summary>Versioned JSON ("topology" of the "workspace" section).</summary>
    public JsonObject ToJson()
    {
        var separators = new JsonArray();
        foreach (var s in Separators)
        {
            separators.Add(new JsonObject
            {
                ["id"] = s.Id,
                ["axis"] = s.Axis == SeparatorAxis.Horizontal ? "horizontal" : "vertical",
                ["position"] = Math.Round(s.Position, 4),
                ["start"] = s.Start,
                ["end"] = s.End,
            });
        }

        var zones = new JsonArray();
        foreach (var z in Zones)
        {
            zones.Add(new JsonObject
            {
                ["id"] = z.Zone.Id,
                ["x"] = Math.Round(z.Rect.X, 4),
                ["y"] = Math.Round(z.Rect.Y, 4),
                ["width"] = Math.Round(z.Rect.Width, 4),
                ["height"] = Math.Round(z.Rect.Height, 4),
            });
        }

        return new JsonObject { ["version"] = 1, ["separators"] = separators, ["zones"] = zones };
    }

    /// <summary>
    /// Reads a saved topology; null when missing, of a later version, inconsistent or invalid (the caller keeps a safe
    /// fallback and reports it). Zone ids are taken from the saved zones where they still match.
    /// </summary>
    public static DockTopology? FromJson(JsonNode? node)
    {
        if (node is not JsonObject root || root["version"] is not JsonValue v || !v.TryGetValue(out int version) || version != 1
            || root["separators"] is not JsonArray list)
        {
            return null;
        }

        if (list.Count > MaxSavedSeparators)
        {
            return null; // bounded malformed input
        }

        var separators = new List<DockSeparator>();
        foreach (var item in list)
        {
            if (item is not JsonObject o
                || o["id"] is not JsonValue idValue || !idValue.TryGetValue(out int id)
                || o["axis"] is not JsonValue axisValue || !axisValue.TryGetValue(out string? axisText)
                || o["position"] is not JsonValue posValue || !posValue.TryGetValue(out double position))
            {
                return null;
            }

            SeparatorAxis axis;
            if (string.Equals(axisText, "horizontal", StringComparison.OrdinalIgnoreCase))
            {
                axis = SeparatorAxis.Horizontal;
            }
            else if (string.Equals(axisText, "vertical", StringComparison.OrdinalIgnoreCase))
            {
                axis = SeparatorAxis.Vertical;
            }
            else
            {
                return null;
            }

            if (!TryAnchor(o["start"], out var start) || !TryAnchor(o["end"], out var end))
            {
                return null;
            }

            separators.Add(new DockSeparator(id, axis, position, start, end));
        }

        // Saved zone ids: matched on the recomputed rectangles (largest overlap), so ids survive a round trip.
        DockTopology? saved = null;
        if (root["zones"] is JsonArray zoneList)
        {
            var zones = new List<DockZoneArea>();
            foreach (var item in zoneList.OfType<JsonObject>().Take(MaxZones * 2))
            {
                if (item["id"] is JsonValue zid && zid.TryGetValue(out string? zoneId) && !string.IsNullOrWhiteSpace(zoneId)
                    && Number(item, "x") is { } x && Number(item, "y") is { } y && Number(item, "width") is { } w && Number(item, "height") is { } h)
                {
                    zones.Add(new DockZoneArea(new DockZone(zoneId.Trim().ToLowerInvariant()), new ZoneRect(x, y, w, h)));
                }
            }

            if (zones.Select(z => z.Zone).Distinct().Count() == zones.Count && zones.Count > 0)
            {
                saved = new DockTopology([], zones);
            }
        }

        return Build(separators, saved, null, out _);
    }

    private static bool TryAnchor(JsonNode? node, out int? anchor)
    {
        anchor = null;
        if (node is null)
        {
            return true;
        }

        if (node is JsonValue value && value.TryGetValue(out int id))
        {
            anchor = id;
            return true;
        }

        return false;
    }

    private static double? Number(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue(out double d) && double.IsFinite(d) ? d : null;

    // ----- Equality ----------------------------------------------------------------------------------------

    public bool Equals(DockTopology? other) =>
        other is not null && Separators.SequenceEqual(other.Separators) && Zones.SequenceEqual(other.Zones);

    public override bool Equals(object? obj) => Equals(obj as DockTopology);

    public override int GetHashCode() => HashCode.Combine(Separators.Count, Zones.Count);

    public static bool operator ==(DockTopology? left, DockTopology? right) => left is null ? right is null : left.Equals(right);

    public static bool operator !=(DockTopology? left, DockTopology? right) => !(left == right);

    /// <summary>For logs: "3 zones, 2 separators".</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Zones.Count} zones, {Separators.Count} separators");
}
