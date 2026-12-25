namespace RobotCommand.Models;

/// <summary>A global map location selected for an operator command.</summary>
public sealed record MapCommandTarget(double LatitudeDegrees, double LongitudeDegrees);

public enum MapContextScopeKind
{
    Unit,
    UnitSelection,
    Team
}

/// <summary>Immutable selection identity captured when a map context menu opens.</summary>
public sealed record MapContextScope(
    MapContextScopeKind Kind,
    IReadOnlyList<string> UnitIds,
    string? TeamId = null,
    string? FormationLockId = null,
    bool IsFormationLocked = false)
{
    public bool Matches(MapContextScope? other)
        => other is not null &&
           Kind == other.Kind &&
           string.Equals(TeamId, other.TeamId, StringComparison.Ordinal) &&
           string.Equals(FormationLockId, other.FormationLockId, StringComparison.Ordinal) &&
           IsFormationLocked == other.IsFormationLocked &&
           UnitIds.SequenceEqual(other.UnitIds, StringComparer.Ordinal);
}

public sealed record MapAssemblyRequest(
    string FormationId,
    MapCommandTarget Start,
    MapCommandTarget End,
    MapContextScope? Scope = null);

/// <summary>Transient map geometry describing a formation preview.</summary>
public sealed record FormationPreviewPath(
    IReadOnlyList<MapCommandTarget> Points,
    bool Closed = false);

public sealed record MapGoToTargetVisual(
    string VehicleId,
    double LatitudeDegrees,
    double LongitudeDegrees)
{
    public bool Selected { get; init; }
    public bool PreviewOnly { get; init; }
}

/// <summary>Stable virtual position for a locked local Team formation.</summary>
public sealed record MapTeamPositionVisual(
    string TeamId,
    string TeamName,
    double LatitudeDegrees,
    double LongitudeDegrees,
    double? TargetLatitudeDegrees,
    double? TargetLongitudeDegrees,
    bool Moving,
    IReadOnlyList<MapTeamMemberTargetVisual>? MemberTargets = null,
    bool Transforming = false);

public sealed record MapTeamMemberTargetVisual(
    string UnitId,
    double LatitudeDegrees,
    double LongitudeDegrees);
