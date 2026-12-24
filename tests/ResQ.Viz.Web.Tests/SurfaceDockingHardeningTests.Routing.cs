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
using FluentAssertions;
using ResQ.Viz.Web.Services;
using ResQ.Viz.Web.Services.Assets;
using ResQ.Viz.Web.Services.Assets.Surface;
using Xunit;

namespace ResQ.Viz.Web.Tests;

// How a berth turned head-to-stream is flown: the route to the stand-by point, the latch onto the
// centreline, and a whole approach on the second hull. When it is turned at all is in Stemming.cs.
public sealed partial class SurfaceDockingHardeningTests
{
    /// <summary>The route keeps outside the stored circle on the stored side, at the approach speed.</summary>
    /// <remarks>
    /// Each case is a hull already heading along the course the route asks for, in slack water, so
    /// the law must ask for no turn. The radius and side are ones no recomputation from this
    /// state would give. The last two are flown nearly opposite the berth heading, where the
    /// terminal heading band, if applied to the route, would pull the bow round.
    /// </remarks>
    /// <param name="eastM">Easting of the vessel; the berth is at (0, -150) with the stand-by point east of it.</param>
    /// <param name="southM">Southing of the vessel.</param>
    /// <param name="radiusM">Stand-off radius stored with the plan.</param>
    /// <param name="isClockwise">Side stored with the plan.</param>
    /// <param name="courseDeg">Course the route must ask for.</param>
    [Theory]
    [InlineData(-80.0, -150.0, 70.0, true, 28.955)]    // tangent from outside, by the north
    [InlineData(-80.0, -150.0, 70.0, false, 151.045)]  // and by the south
    [InlineData(-50.0, -150.0, 70.0, true, 314.27)]    // inside the circle: leaning back out
    [InlineData(0.0, -195.0, 45.0, true, 90.0)]        // on it, down-stream leg
    [InlineData(0.0, -105.0, 45.0, false, 90.0)]
    public void The_Route_Is_Flown_On_The_Stored_Radius_And_Side(
        double eastM, double southM, double radiusM, bool isClockwise, double courseDeg)
    {
        var plan = RoutedPlan() with
        {
            Route = new DockingRoute(new Vector3(97.5f, 0f, -150f), radiusM, isClockwise),
        };
        var state = new SurfaceMotionState(eastM, southM, courseDeg * Math.PI / 180.0, 2.5, 0.0, 0.0);

        var outcome = Advance(plan, DockingProgress.Begin, state);

        outcome.Progress.HasJoinedCentreline.Should().BeFalse();
        outcome.Setpoint.YawRateRadPerSec.Should().BeApproximately(0.0, 1e-4);
        outcome.Setpoint.SurgeMps.Should().BeApproximately(
            plan.ApproachSpeedMps + (plan.ApproachSpeedMps - 2.5), 1e-3, "the route is flown at the approach ceiling");
    }

    /// <summary>A routed approach joins its centreline near the stand-by point, lined up, and not before.</summary>
    /// <param name="eastM">Easting; the line runs west along southing -150 from the stand-by point at 97.5.</param>
    /// <param name="southM">Southing.</param>
    /// <param name="headingDeg">Heading; 270 is down the line.</param>
    /// <param name="hasJoined">Whether the step must latch.</param>
    [Theory]
    [InlineData(97.5, -150.0, 270.0, true)]
    [InlineData(80.0, -168.0, 270.0, true)]
    [InlineData(80.0, -170.0, 270.0, false)]   // too far off the line for the room left
    [InlineData(80.0, -150.0, 90.0, false)]    // on it, but facing the wrong way
    [InlineData(300.0, -150.0, 270.0, false)]  // lined up, but beyond the water the gate checked
    [InlineData(0.0, -185.0, 0.0, true)]       // inside the corridor range the corridor is the law
    public void The_Centreline_Is_Joined_Only_When_It_Can_Be_Followed(
        double eastM, double southM, double headingDeg, bool hasJoined)
    {
        var state = new SurfaceMotionState(eastM, southM, headingDeg * Math.PI / 180.0, 1.0, 0.0, 0.0);

        var outcome = Advance(RoutedPlan(), DockingProgress.Begin, state);

        outcome.Progress.HasJoinedCentreline.Should().Be(hasJoined);
    }

    /// <summary>Once joined, a routed approach is never sent back to its stand-by point.</summary>
    [Fact]
    public void Once_Joined_The_Centreline_Is_Kept()
    {
        var plan = RoutedPlan();
        var state = new SurfaceMotionState(300.0, -150.0, 1.5 * Math.PI, 3.0, 0.0, 0.0);
        var joined = DockingProgress.Begin with { HasJoinedCentreline = true };

        var outcome = Advance(plan, joined, state);

        outcome.Progress.HasJoinedCentreline.Should().BeTrue();
        outcome.Setpoint.YawRateRadPerSec.Should().BeApproximately(0.0, 1e-9, "it steers down the line, not at a point");
    }

    /// <summary>A plan with no route never latches: it is on its centreline from the first step.</summary>
    [Fact]
    public void A_Straight_Plan_Carries_No_Latch()
    {
        var outcome = Advance(BerthingPlan(), DockingProgress.Begin, OnTheCentreline(30.0, 1.0));

        outcome.Progress.HasJoinedCentreline.Should().BeFalse();
    }

    /// <summary>The second hull that can dock is turned and moored too.</summary>
    /// <remarks>
    /// No asset profile spawns a sailboat, so it is flown on the dynamics directly. It goes astern
    /// at half the workboat's speed and answers over twice the time.
    /// </remarks>
    /// <param name="currentEastMps">Current on the beam of a northbound approach.</param>
    [Theory]
    [InlineData(0.75)]
    [InlineData(1.5)]
    public void A_Sailboat_Is_Moored_Head_To_Stream(double currentEastMps)
    {
        var hull = SurfaceProfile.Sailboat;
        var dynamics = SurfaceDynamics.For(hull);
        var conditions = new SurfaceConditions(East(currentEastMps), Vector3.Zero, double.PositiveInfinity);
        var state = SurfaceMotionState.DeadInTheWater(0.0, 0.0, North);
        var drift = dynamics.Resolve(state, conditions).DriftVelocityEus;
        var berth = new Vector3(0f, 0f, -200f);
        var straight = DockingPlan.For(hull, Vector3.Zero, berth);
        var plan = DockingPlan.Stemming(straight, hull, Vector3.Zero, drift, _ => true);
        var outcome = default(DockingOutcome);
        var progress = DockingProgress.Begin;

        for (int step = 0; step < SetApproachSteps && progress.IsActive; step++)
        {
            outcome = Docking.Advance(
                hull, plan, progress, state, Dt, isApproachClear: true, hasPositionFix: true, drift);
            progress = outcome.Progress;
            state = dynamics.Step(state, outcome.Setpoint, Dt, conditions);
        }

        plan.Should().NotBeSameAs(straight);
        progress.IsMoored.Should().BeTrue($"the approach ended {progress.Phase}, {progress.AbortReason}");
        outcome.GroundSpeedMps.Should().BeLessThanOrEqualTo(plan.TerminalSpeedMps);
    }

    /// <summary>A northward berth turned to stem an east-going drift of 0.92 m/s.</summary>
    private static DockingPlan RoutedPlan() =>
        DockingPlan.Stemming(NorthBerth(), Hull, Vector3.Zero, East(0.92), _ => true);
}
