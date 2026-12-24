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

// The routing half of Docking: how a plan whose berth was turned head-to-stream is flown until it
// is on the centreline. A plan with no route never reaches any of it. The type's summary lives on
// the primary declaration in Docking.cs.
public static partial class Docking
{
    /// <summary>Distance from the berth to the stand-by point, in metres.</summary>
    /// <param name="corridorLengthM">Range at which the plan's corridor begins.</param>
    /// <param name="profile">Hull the lookahead is scaled from.</param>
    /// <returns>The corridor plus <see cref="DockingPlan.StandbyLookaheads"/> lookaheads.</returns>
    internal static double StandbyRangeM(double corridorLengthM, SurfaceProfile profile) =>
        corridorLengthM + (DockingPlan.StandbyLookaheads * LookaheadM(profile));

    /// <summary>Radius about the berth that the route to the stand-by point keeps outside, in metres.</summary>
    /// <remarks>
    /// The corridor and a turning radius, widened by the way a hull carries over one surge time
    /// constant at the drift's speed, and never closer to the stand-by point than a turning radius.
    /// </remarks>
    /// <param name="corridorLengthM">Range at which the plan's corridor begins.</param>
    /// <param name="profile">Hull, read for its turning radius and surge time constant.</param>
    /// <param name="driftSpeedMps">Speed an unpowered hull makes good as the plan is made.</param>
    /// <returns>The radius in metres.</returns>
    internal static double StandOffRadiusM(
        double corridorLengthM, SurfaceProfile profile, double driftSpeedMps) =>
        Math.Min(
            corridorLengthM + profile.MinTurnRadiusM
                + (Math.Max(0.0, driftSpeedMps) * profile.SurgeTimeConstantSec),
            StandbyRangeM(corridorLengthM, profile) - profile.MinTurnRadiusM);

    /// <summary>Radius about the stand-by point inside which a routed approach may join its centreline, in metres.</summary>
    /// <remarks>
    /// Two turning radii, the width a hull reverses in, and its footprint: 27.45 m on the shipped
    /// hull. The navigability gate checks this water, so a join can only be made where it looked.
    /// </remarks>
    /// <param name="profile">Hull, read for its turning radius and footprint.</param>
    /// <returns>The radius in metres.</returns>
    internal static double TurnInRadiusM(SurfaceProfile profile) =>
        (2.0 * profile.MinTurnRadiusM) + profile.FootprintRadiusM;

    /// <summary>Course to steer for the stand-by point from a position, keeping outside the stand-off circle.</summary>
    /// <remarks>
    /// Straight for the point when that leg clears the circle. Otherwise the tangent to the circle
    /// on the route's side, or, on or inside it, the circle's own tangent corrected back out onto
    /// it over a lookahead. The radius and the side are the route's, never worked out again here.
    /// The navigability gate walks this same function, so it is what was checked.
    /// </remarks>
    /// <param name="profile">Hull the lookahead is scaled from.</param>
    /// <param name="berthEus">Centre of the stand-off circle.</param>
    /// <param name="route">Stand-by point, radius and side, fixed with the plan.</param>
    /// <param name="eastM">Easting of the position.</param>
    /// <param name="southM">Southing of the position.</param>
    /// <param name="fallbackRad">Course returned where a bearing is undefined.</param>
    /// <returns>The course in radians clockwise from north.</returns>
    internal static double RouteCourse(
        SurfaceProfile profile,
        Vector3 berthEus,
        DockingRoute route,
        double eastM,
        double southM,
        double fallbackRad)
    {
        double outEast = eastM - berthEus.X;
        double outSouth = southM - berthEus.Z;
        double rangeM = Math.Sqrt((outEast * outEast) + (outSouth * outSouth));
        double legEast = route.StandbyEus.X - eastM;
        double legSouth = route.StandbyEus.Z - southM;

        if (!LegPassesInside(outEast, outSouth, legEast, legSouth, Math.Min(route.StandOffRadiusM, rangeM)))
        {
            return CoordinateFrames.BearingFromEusVector(
                new Vector3((float)legEast, 0f, (float)legSouth), fallbackRad);
        }

        double outwardRad = CoordinateFrames.BearingFromEusVector(
            new Vector3((float)outEast, 0f, (float)outSouth), fallbackRad);
        double side = route.Clockwise ? 1.0 : -1.0;

        // From outside: the tangent on the route's side, off the line to the berth. From on or
        // inside: square to the radius, leant outwards in proportion to how far inside.
        return rangeM > route.StandOffRadiusM
            ? outwardRad + Math.PI + (side * -Math.Asin(route.StandOffRadiusM / rangeM))
            : outwardRad + (side * ((0.5 * Math.PI) - Math.Atan2(route.StandOffRadiusM - rangeM, LookaheadM(profile))));
    }

    /// <summary>Whether a leg from a point passes closer to the berth than a radius.</summary>
    /// <param name="outEast">Easting of the leg's start from the berth.</param>
    /// <param name="outSouth">Southing of the leg's start from the berth.</param>
    /// <param name="legEast">Easting of the leg's end from its start.</param>
    /// <param name="legSouth">Southing of the leg's end from its start.</param>
    /// <param name="radiusM">Radius about the berth.</param>
    /// <returns>True when the closest point of the leg is inside the radius.</returns>
    private static bool LegPassesInside(
        double outEast, double outSouth, double legEast, double legSouth, double radiusM)
    {
        double legSquared = (legEast * legEast) + (legSouth * legSouth);
        double t = legSquared > 0.0
            ? Math.Clamp(-((outEast * legEast) + (outSouth * legSouth)) / legSquared, 0.0, 1.0)
            : 0.0;
        double nearEast = outEast + (t * legEast);
        double nearSouth = outSouth + (t * legSouth);

        // A millimetre of grace: a leg leaving a point on the circle outwards touches it there.
        return Math.Sqrt((nearEast * nearEast) + (nearSouth * nearSouth)) < radiusM - 1e-3;
    }

    /// <summary>Latches a routed approach onto its centreline once it can be followed from here.</summary>
    /// <remarks>
    /// Past the approach stage the corridor is already the law. A plan with no route is returned
    /// untouched: it is on its centreline from the first step.
    /// <para>
    /// A hull the set carries to corridor range before it has come round latches there too, lined
    /// up or not, and is abandoned as <see cref="DockingAbortReason.OutsideCorridor"/> if it is
    /// outside the corridor: the stand-off radius allows for way carried, not for coming round.
    /// </para>
    /// </remarks>
    private static DockingProgress Joined(
        SurfaceProfile profile,
        DockingPlan plan,
        in DockingProgress progress,
        in SurfaceMotionState state,
        double crossTrackM) =>
        plan.Route is null || progress.HasJoinedCentreline
            ? progress
            : progress with
            {
                HasJoinedCentreline = progress.Phase != DockingPhase.Approach
                    || IsLinedUp(profile, plan, in state, crossTrackM),
            };

    /// <summary>Whether a hull up-range of the corridor can turn onto the line and close it in time.</summary>
    /// <remarks>
    /// The cross-track error, plus what turning from the present heading to the line's swings the
    /// hull, inside half the corridor grown by one e-fold per lookahead of room left before the
    /// corridor: line-of-sight guidance closes an error at about that rate.
    /// <para>
    /// <b>And only within <see cref="TurnInRadiusM"/> of the stand-by point.</b> That allowance
    /// grows without limit down-stream, so on its own it joined a hull 300 m from its berth on the
    /// spot, from where it steered across to the centreline through water nothing had checked,
    /// measured at up to 89 m from the nearest sample of the gate.
    /// </para>
    /// </remarks>
    private static bool IsLinedUp(
        SurfaceProfile profile, DockingPlan plan, in SurfaceMotionState state, double crossTrackM)
    {
        var standby = plan.Route!.StandbyEus;
        double offEast = state.EastM - standby.X;
        double offSouth = state.SouthM - standby.Z;
        double turnInM = TurnInRadiusM(profile);

        if ((offEast * offEast) + (offSouth * offSouth) > turnInM * turnInM)
        {
            return false;
        }

        var line = plan.CentrelineEus;
        double roomM = -(((state.EastM - plan.BerthEus.X) * line.X)
            + ((state.SouthM - plan.BerthEus.Z) * line.Z)) - plan.CorridorLengthM;
        double lineRad = CoordinateFrames.BearingFromEusVector(line, plan.BerthHeadingRad);
        double swingM = profile.MinTurnRadiusM
            * (1.0 - Math.Cos(SurfaceNavigator.ShortestTurnRad(lineRad, state.HeadingRad)));

        return Math.Abs(crossTrackM) + swingM
            <= 0.5 * plan.CorridorHalfWidthM * Math.Exp(roomM / LookaheadM(profile));
    }

    /// <summary>Steers for the stand-by point until the centreline is joined, and down the centreline from then.</summary>
    /// <remarks>
    /// The route is flown at the approach ceiling with no terminal heading band: the band is about
    /// the berth heading, and the leg down-stream of the berth is flown nearly opposite to it.
    /// </remarks>
    private static SurfaceSetpoint Guide(
        SurfaceProfile profile,
        DockingPlan plan,
        in DockingProgress progress,
        in SurfaceMotionState state,
        double rangeM,
        double crossTrackM,
        (double EastMps, double SouthMps) ground,
        Vector3 setEus,
        in DockingFix track) =>
        plan.Route is { } route && !progress.HasJoinedCentreline
            ? SteerCourse(
                profile,
                plan,
                in state,
                RouteCourse(profile, plan.BerthEus, route, state.EastM, state.SouthM, state.HeadingRad),
                plan.ApproachSpeedMps,
                bandRad: null,
                ground,
                setEus,
                in track)
            : Steer(profile, plan, progress.Phase, in state, rangeM, crossTrackM, ground, setEus, in track);

    /// <summary>Line-of-sight lookahead for this hull, in metres.</summary>
    private static double LookaheadM(SurfaceProfile profile) =>
        DockingPlan.LookaheadLengths * profile.LengthM;
}
