/**
 * Copyright 2026 ResQ Systems, Inc.
 * SPDX-License-Identifier: Apache-2.0
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System.Numerics;

namespace ResQ.Viz.Web.Services.Assets.Surface;

/// <summary>How an approach reaches a berth that was turned head-to-stream: fixed when it is accepted.</summary>
/// <remarks>
/// Everything the navigability gate walked is here, and the steering reads it from here rather
/// than working it out again from the drift and position of the moment, so the water flown is the
/// water that was checked.
/// </remarks>
/// <param name="StandbyEus">Point down-stream of the berth, on its centreline, the approach is flown to first.</param>
/// <param name="StandOffRadiusM">Radius about the berth the route to the stand-by point keeps outside, in metres.</param>
/// <param name="Clockwise">Which way round the berth: true for a bearing from the berth that increases.</param>
public sealed record DockingRoute(Vector3 StandbyEus, double StandOffRadiusM, bool Clockwise);

// The re-planning half of DockingPlan: whether a berth with no commanded heading has to be turned
// into the stream, the route round it, and the water that route needs. Split from Docking.cs so
// the plan every approach is built from stays readable and unchanged by it.
public sealed partial record DockingPlan
{
    /// <summary>Distance of the stand-by point beyond the corridor gate, in centreline lookaheads.</summary>
    /// <remarks>
    /// Three lookaheads, 58.5 m on the shipped hull, so the stand-by point lies 97.5 m from the
    /// berth: room to come round onto the line and close it before the corridor, where leaving it
    /// becomes an abort.
    /// </remarks>
    public const double StandbyLookaheads = 3.0;

    /// <summary>Most vertices a route is walked in before it is given up on.</summary>
    /// <remarks>
    /// The figure is <see cref="WaterConstraints.MaxRouteSamples"/>, but it bounds vertices here
    /// and not samples of the water: 512 at the shipped hull's 3.25 m spacing is 1.6 km of route.
    /// The gate takes about 14 samples a vertex besides its discs and run-in, measured as 1,603
    /// for a berth 150 m away and 7,735 at 1.6 km for one way round, and up to about twice that
    /// when the first way is refused late. It runs once, inside the command, under the room's lock.
    /// </remarks>
    private const int MaxRouteVertices = WaterConstraints.MaxRouteSamples;

    /// <summary>Two steps at the world's 60 Hz: the reaction allowance in the look-ahead probe's reach.</summary>
    private const double ProbeReactionSec = 2.0 / 60.0;

    /// <summary>Turns a straight plan's berth head-to-stream when the set is beyond its terminal pose.</summary>
    /// <remarks>
    /// Only for a berth whose heading was the plan's own choice: the caller must not ask for one
    /// an operator commanded. The same instance comes back, so the approach is flown exactly as it
    /// would have been, unless all of these hold:
    /// <list type="bullet">
    ///   <item><description>
    ///     the drift puts <paramref name="straight"/>'s terminal pose beyond the steady bound of
    ///     <see cref="Docking.SetExceedsAuthority"/>, taken without the sideslip allowance: a
    ///     quarter set of 0.75 m/s is inside the allowance, so the abort lets it fly, and it is
    ///     still carried out of the corridor;
    ///   </description></item>
    ///   <item><description>
    ///     the vessel is more than a corridor and a turning radius from the berth;
    ///   </description></item>
    ///   <item><description>
    ///     the head-to-stream pose is itself inside the same steady bound: a set stronger than the
    ///     hull can stem bows-on has no heading to be turned to;
    ///   </description></item>
    ///   <item><description>
    ///     a stand-off circle is left once it is kept a turning radius short of the stand-by
    ///     point, which a hull that turns wider than its stand-by range does not have;
    ///   </description></item>
    ///   <item><description>
    ///     for one way round the berth or the other, the route fits the straight plan's time
    ///     budget and every sample of the water it needs is open.
    ///   </description></item>
    /// </list>
    /// <para>
    /// A pure function, given a pure predicate. Advisory: the water is a procedural bed sampled
    /// once, and nothing here asserts that the route is safe to navigate.
    /// </para>
    /// </remarks>
    /// <param name="straight">Plan laid from where the vessel is, along its approach bearing.</param>
    /// <param name="profile">Hull that will fly it.</param>
    /// <param name="vesselEus">Where the vessel is as the operation begins, in the scene frame.</param>
    /// <param name="driftEus">Velocity an unpowered hull makes good here, in metres per second.</param>
    /// <param name="isOpenWater">Whether a route may pass through a point of the scene.</param>
    /// <returns>The head-to-stream plan, or <paramref name="straight"/> itself.</returns>
    /// <exception cref="ArgumentNullException">A reference argument is null.</exception>
    public static DockingPlan Stemming(
        DockingPlan straight,
        SurfaceProfile profile,
        Vector3 vesselEus,
        Vector3 driftEus,
        Func<Vector3, bool> isOpenWater)
    {
        ArgumentNullException.ThrowIfNull(straight);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(isOpenWater);

        if (!Docking.SetExceedsAuthority(profile, straight, driftEus, withSideslipAllowance: false))
        {
            return straight;
        }

        var berth = straight.BerthEus;
        double runM = Horizontal(vesselEus - berth).Length();

        if (!(runM > straight.CorridorLengthM + profile.MinTurnRadiusM))
        {
            return straight;
        }

        double axisRad = CoordinateFrames.BearingFromEusVector(-Horizontal(driftEus), straight.BerthHeadingRad);
        var turned = straight with { BerthHeadingRad = axisRad };

        if (Docking.SetExceedsAuthority(profile, turned, driftEus, withSideslipAllowance: false))
        {
            return straight;
        }

        var standby = berth - CoordinateFrames.BearingToEusVector(
            axisRad, Docking.StandbyRangeM(straight.CorridorLengthM, profile));
        standby.Y = vesselEus.Y;

        double radiusM = Docking.StandOffRadiusM(
            straight.CorridorLengthM, profile, CoordinateFrames.SpeedOverGround(driftEus));

        // A hull that turns wider than its stand-by range has no circle left to keep outside.
        if (!(radiusM > 0.0))
        {
            return straight;
        }

        // The shorter way round first. Dead opposite, either is as short, and the other is tried.
        bool shorter = SurfaceNavigator.ShortestTurnRad(
            CoordinateFrames.BearingFromEusVector(Horizontal(standby - berth)),
            CoordinateFrames.BearingFromEusVector(Horizontal(vesselEus - berth))) >= 0.0;

        foreach (bool clockwise in (ReadOnlySpan<bool>)[shorter, !shorter])
        {
            var plan = turned with
            {
                EntryEus = standby,
                Route = new DockingRoute(standby, radiusM, clockwise),
            };

            if (plan.WalkRoute(profile, vesselEus) is { } route
                && plan.FitsBudget(profile, route)
                && plan.IsRouteOpen(profile, route, driftEus, isOpenWater))
            {
                return plan.Validated(nameof(profile));
            }
        }

        return straight;
    }

    private static Vector3 Horizontal(Vector3 v) => new(v.X, 0f, v.Z);

    /// <summary>The route the steering law will ask for from a point to the stand-by point.</summary>
    /// <remarks>
    /// Walked with <see cref="Docking.RouteCourse"/>, the function the law steers by, one route
    /// sample apart, so there is no second description of the route to fall out of step with it:
    /// the tangent to the stand-off circle, the arc round it and the leg off it, or the spiral out
    /// from inside it.
    /// </remarks>
    /// <param name="profile">Hull the spacing and lookahead are scaled from.</param>
    /// <param name="vesselEus">Where the walk starts.</param>
    /// <returns>Each vertex and the course flown from it, or null when the walk is too long.</returns>
    private List<(Vector3 Eus, double CourseRad)>? WalkRoute(SurfaceProfile profile, Vector3 vesselEus)
    {
        var route = Route!;
        double spacingM = WaterConstraints.RouteSampleSpacingM(VesselWaterProfile.From(profile));
        var walk = new List<(Vector3 Eus, double CourseRad)>();
        var at = vesselEus;
        double courseRad = BerthHeadingRad;

        while (walk.Count < MaxRouteVertices)
        {
            courseRad = Docking.RouteCourse(profile, BerthEus, route, at.X, at.Z, courseRad);
            walk.Add((at, courseRad));

            if (Horizontal(route.StandbyEus - at).Length() <= spacingM)
            {
                walk.Add((route.StandbyEus, courseRad));
                return walk;
            }

            at += CoordinateFrames.BearingToEusVector(courseRad, spacingM);
        }

        return null;
    }

    /// <summary>Whether the route and the approach after it can be flown inside the time budget.</summary>
    /// <remarks>
    /// Each leg at the ceiling of the stage it is flown in, plus half a turn at the approach speed
    /// to come round at the stand-by point. The budget is the straight run's and is not lengthened:
    /// at three times the corridor-speed time it covers the route from any range with room for one,
    /// short of the shortest.
    /// <para>
    /// <b>A screen, not a promise.</b> The estimate has no term for gathering way, for the drift on
    /// the legs that stem it or for coming round from the starting heading, so a route it accepts
    /// can still end in <see cref="DockingAbortReason.Timeout"/>.
    /// </para>
    /// </remarks>
    /// <param name="profile">Hull, read for its turning radius.</param>
    /// <param name="walk">Route from the vessel to the stand-by point.</param>
    /// <returns>True when the estimate is inside <see cref="TimeoutSeconds"/>.</returns>
    private bool FitsBudget(SurfaceProfile profile, List<(Vector3 Eus, double CourseRad)> walk)
    {
        double routedM = 0.0;
        for (int i = 1; i < walk.Count; i++)
        {
            routedM += Vector3.Distance(walk[i - 1].Eus, walk[i].Eus);
        }

        double standbyRangeM = Docking.StandbyRangeM(CorridorLengthM, profile);
        double seconds = ((routedM + standbyRangeM - CorridorLengthM) / ApproachSpeedMps)
            + ((CorridorLengthM - FinalLengthM) / CorridorSpeedMps)
            + (FinalLengthM / FinalSpeedMps)
            + (Math.PI * profile.MinTurnRadiusM / ApproachSpeedMps);

        return seconds <= TimeoutSeconds;
    }

    /// <summary>Whether all the water a routed approach needs is open.</summary>
    /// <remarks>
    /// Sampled a route-sweep spacing apart along, and no more than the hull's footprint diameter
    /// apart across:
    /// <list type="bullet">
    ///   <item><description>the route, a turning radius and a footprint either side of it;</description></item>
    ///   <item><description>
    ///     the same band as far ahead of each vertex as the per-step look-ahead probe reaches at
    ///     the approach speed, so the probe never looks at water nobody checked;
    ///   </description></item>
    ///   <item><description>
    ///     the water a hull reverses in, <see cref="Docking.TurnInRadiusM"/> about both the vessel
    ///     and the stand-by point, each drawn out down-stream by the way the set carries it in half
    ///     a turn and a surge time constant;
    ///   </description></item>
    ///   <item><description>
    ///     from the stand-by point to the berth, the corridor and a footprint either side of it,
    ///     flared at the stand-by end to the disc's width and closing by one e-fold per lookahead,
    ///     which is how a hull joining at the edge of the disc comes onto the line.
    ///   </description></item>
    /// </list>
    /// <para>
    /// The reversals are the part a line cannot show. Flown with only a disc at the stand-by point,
    /// a hull starting turned away from its course, or arriving with a 2.8 m/s set behind it, was
    /// up to 40 m from the nearest sample while it came round.
    /// </para>
    /// <para>
    /// <b>It is still not every point the hull can reach.</b> Where the course turns sharply in a
    /// strong set the bow has to come round much further than the track does, and the hull is set
    /// off the route while it does: with up to 1.84 m/s of drift, measured up to 9 m from the
    /// nearest sample starting toward the berth and 22 m starting turned away, and up to 32 m at
    /// 2.8 m/s. The per-step probe and the water mask still act there.
    /// </para>
    /// </remarks>
    /// <param name="profile">Hull the margins are scaled from.</param>
    /// <param name="walk">Route from the vessel to the stand-by point.</param>
    /// <param name="driftEus">Velocity an unpowered hull makes good as the plan is made.</param>
    /// <param name="isOpenWater">Whether a route may pass through a point.</param>
    /// <returns>True when every sample is open.</returns>
    private bool IsRouteOpen(
        SurfaceProfile profile,
        List<(Vector3 Eus, double CourseRad)> walk,
        Vector3 driftEus,
        Func<Vector3, bool> isOpenWater)
    {
        double spacingM = WaterConstraints.RouteSampleSpacingM(VesselWaterProfile.From(profile));
        double footprintM = profile.FootprintRadiusM;
        double marginM = profile.MinTurnRadiusM + footprintM;
        double reachM = footprintM
            + (ApproachSpeedMps * (profile.SurgeTimeConstantSec + ProbeReactionSec));

        foreach (var (at, courseRad) in walk)
        {
            var ahead = CoordinateFrames.BearingToEusVector(courseRad, reachM);

            if (!IsOpenAcross(at, courseRad, marginM, footprintM, isOpenWater)
                || !IsOpenAcross(at + ahead, courseRad, marginM, footprintM, isOpenWater))
            {
                return false;
            }
        }

        var standby = Route!.StandbyEus;
        double turnInM = Docking.TurnInRadiusM(profile);
        var carried = Horizontal(driftEus) * (float)(
            (Math.PI * profile.MinTurnRadiusM / ApproachSpeedMps) + profile.SurgeTimeConstantSec);

        foreach (var turn in (ReadOnlySpan<Vector3>)[walk[0].Eus, standby])
        {
            if (!IsOpenSwept(turn, carried, turnInM, footprintM, spacingM, isOpenWater))
            {
                return false;
            }
        }

        var run = Horizontal(BerthEus - standby);
        double runM = run.Length();
        double lineRad = CoordinateFrames.BearingFromEusVector(run, BerthHeadingRad);
        int steps = (int)Math.Ceiling(runM / spacingM);

        for (int i = 0; i <= steps; i++)
        {
            double alongM = runM * i / steps;
            var at = standby + CoordinateFrames.BearingToEusVector(lineRad, alongM);
            double flareM = turnInM * Math.Exp(-alongM / (LookaheadLengths * profile.LengthM));
            double halfWidthM = footprintM + Math.Max(CorridorHalfWidthM, flareM);

            if (!IsOpenAcross(at, lineRad, halfWidthM, footprintM, isOpenWater))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether a line across a course is open, sampled no more than a footprint diameter apart.</summary>
    private static bool IsOpenAcross(
        Vector3 at, double courseRad, double halfWidthM, double footprintM, Func<Vector3, bool> isOpenWater)
    {
        var abeam = CoordinateFrames.BearingToEusVector(courseRad + (0.5 * Math.PI), 1.0);
        int each = (int)Math.Ceiling(halfWidthM / (2.0 * footprintM));

        for (int i = -each; i <= each; i++)
        {
            if (!isOpenWater(at + (abeam * (float)(halfWidthM * i / each))))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether the water a disc passes over is open, moved from a centre along a vector.</summary>
    private static bool IsOpenSwept(
        Vector3 centre,
        Vector3 along,
        double radiusM,
        double footprintM,
        double spacingM,
        Func<Vector3, bool> isOpenWater)
    {
        double lengthM = along.Length();
        double courseRad = CoordinateFrames.BearingFromEusVector(along);
        int steps = (int)Math.Ceiling(lengthM / spacingM);

        for (int i = 1; i < steps; i++)
        {
            if (!IsOpenAcross(
                centre + (along * ((float)i / steps)), courseRad, radiusM, footprintM, isOpenWater))
            {
                return false;
            }
        }

        return IsOpenDisc(centre, radiusM, footprintM, spacingM, isOpenWater)
            && IsOpenDisc(centre + along, radiusM, footprintM, spacingM, isOpenWater);
    }

    /// <summary>Whether a disc is open, sampled in rings no more than a footprint diameter apart.</summary>
    private static bool IsOpenDisc(
        Vector3 centre, double radiusM, double footprintM, double spacingM, Func<Vector3, bool> isOpenWater)
    {
        int rings = (int)Math.Ceiling(radiusM / (2.0 * footprintM));

        for (int ring = 1; ring <= rings; ring++)
        {
            double r = radiusM * ring / rings;
            int points = (int)Math.Ceiling(2.0 * Math.PI * r / spacingM);

            for (int i = 0; i < points; i++)
            {
                if (!isOpenWater(centre + CoordinateFrames.BearingToEusVector(2.0 * Math.PI * i / points, r)))
                {
                    return false;
                }
            }
        }

        return true;
    }
}
