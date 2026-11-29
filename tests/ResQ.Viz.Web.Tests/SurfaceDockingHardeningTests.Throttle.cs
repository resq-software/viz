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
using ResQ.Viz.Web.Services.Assets.Surface;
using Xunit;

namespace ResQ.Viz.Web.Tests;

/// <summary>The throttle's own terms, and the guards the setpoint passes through, each pinned on its own.</summary>
/// <remarks>
/// These terms decide only a few edge approaches on their own, so the envelope cannot be trusted
/// to notice one going missing: each is stated here as the single-step figure it produces.
/// </remarks>
public sealed partial class SurfaceDockingHardeningTests
{
    /// <summary>Once the band is narrower than the crab, the throttle is the water velocity along the heading demanded, not its magnitude.</summary>
    /// <remarks>
    /// Just outside the terminal circle in a 0.4 m/s beam set, the crab that would hold the line is
    /// far wider than the band, so the bow is held at the band's edge. The water velocity wanted is
    /// the closure north and 0.4 m/s west; along a bow five degrees to port that is 0.26 m/s, and
    /// the speed loop doubles its shortfall against the 0.2 m/s the propeller is making. Thrusting
    /// at the magnitude, 0.46 m/s, would turn the effort meant for the cross-set into closure the
    /// hull cannot take off in the metre it has left.
    /// </remarks>
    [Fact]
    public void Once_The_Band_Binds_The_Throttle_Is_The_Water_Velocity_Along_The_Heading_Demanded()
    {
        var plan = BerthingPlan();
        const double CrossSetMps = 0.4;
        const double PropulsiveMps = 0.2;
        double rangeM = plan.TerminalToleranceM + 0.3;
        double residual = CrossSetMps - (plan.TerminalSpeedMps * Math.Tan(TerminalBandRad(plan)));
        double aimedEastM = -residual * (rangeM - plan.TerminalToleranceM) / plan.FinalSpeedMps;

        // On the aimed line at exactly that range, so the offset and the closure are the ones stated.
        var state = HeadingNorth(Math.Sqrt((rangeM * rangeM) - (aimedEastM * aimedEastM)), aimedEastM, surgeMps: 0.1);

        var outcome = AdvanceInSet(state, Tracked(state, PropulsiveMps), SetOf(0.0, CrossSetMps));

        double heading = -TerminalBandRad(plan);
        double closure = (rangeM - CoastAimM(plan)) / Hull.SurgeTimeConstantSec;
        double alongHeading = (-CrossSetMps * Math.Sin(heading)) + (closure * Math.Cos(heading));

        DemandedTurnRad(outcome).Should().BeApproximately(heading, SetResolution, "the premise: the band binds");
        outcome.Setpoint.SurgeMps.Should().BeApproximately((2.0 * alongHeading) - PropulsiveMps, SetResolution);
        alongHeading.Should().BeLessThan(Math.Sqrt((CrossSetMps * CrossSetMps) + (closure * closure)) - 0.1);
    }

    /// <summary>Inside the coast aim the closure wanted is zero, so a hull short of its heading is not backed off its berth.</summary>
    /// <remarks>
    /// The coast limit aims a little inside the terminal circle, and a hull can come to rest inside
    /// that aim without being secured — here because it is twenty degrees off its terminal heading.
    /// The coast limit there is negative; floored, the closure wanted is nothing and so is the
    /// throttle, rather than a deliberate step astern away from the berth it has reached.
    /// </remarks>
    [Fact]
    public void Inside_The_Coast_Aim_The_Hull_Is_Not_Backed_Off_Its_Berth()
    {
        var plan = BerthingPlan();
        double rangeM = 0.75 * CoastAimM(plan);
        var state = new SurfaceMotionState(0.0, rangeM, 2.0 * plan.TerminalHeadingToleranceRad, 0.0, 0.0, 0.0);

        var outcome = AdvanceInSet(state, Tracked(state, 0.0), Vector3.Zero);

        outcome.HasMoored.Should().BeFalse("the premise: off its terminal heading");
        outcome.HasAborted.Should().BeFalse();
        outcome.Setpoint.SurgeMps.Should().BeApproximately(0.0, 1e-12);
    }

    /// <summary>A hull that cannot go astern does not crab for astern water it cannot make.</summary>
    /// <remarks>
    /// Overspeeding through the corridor in a gentle fair set, the law wants this hull to take way
    /// off astern, and a hull with astern crabs into the 0.2 m/s cross-set for it. A hull without
    /// astern can make no water velocity along the course below zero, so the crab is figured on
    /// zero, which eases it out: on its aimed line it steers the course alone.
    /// </remarks>
    [Fact]
    public void A_Hull_Without_Astern_Does_Not_Crab_For_Astern_It_Cannot_Make()
    {
        var plan = BerthingPlan();
        var noAstern = Hull with { MaxReverseSpeedMps = 0.0 };
        const double FairSetMps = 0.3;
        const double CrossSetMps = 0.2;
        double band = Math.Tan(TerminalBandRad(plan));
        double residual = CrossSetMps - (Math.Abs(plan.TerminalSpeedMps - FairSetMps) * band);
        double aimedEastM = -residual * (plan.FinalLengthM - plan.TerminalToleranceM) / plan.FinalSpeedMps;
        var state = HeadingNorth(20.0, aimedEastM, surgeMps: 3.0);
        var progress = Tracked(state, 3.0);
        var set = SetOf(FairSetMps, CrossSetMps);

        AdvanceInSet(state, progress, set).Setpoint.YawRateRadPerSec.Should().BeNegative(
            "the premise: a hull with astern crabs into the set here");
        AdvanceInSet(state, progress, set, noAstern).Setpoint.YawRateRadPerSec.Should().BeApproximately(0.0, SetResolution);
    }

    /// <summary>A set that is not a usable number is flown as slack water, and a smoothed set that is not restarts from slack.</summary>
    /// <remarks>
    /// The asset clamps a non-finite current or wind to zero before it forms the set, so this is a
    /// guard on the public entry point. Without it the crab's sign of a NaN throws.
    /// </remarks>
    [Fact]
    public void A_Set_That_Is_Not_A_Number_Is_Flown_As_Slack_Water()
    {
        var state = HeadingNorth(CorridorRangeM, 0.0, surgeMps: 1.5);
        var progress = Tracked(state, 1.5);
        var slack = AdvanceInSet(state, progress, Vector3.Zero);

        foreach (var unusable in new[] { new Vector3(float.NaN, 0f, 0f), new Vector3(0f, 0f, float.PositiveInfinity) })
        {
            var outcome = AdvanceInSet(state, progress, unusable);

            outcome.Setpoint.Should().Be(slack.Setpoint);
            outcome.Progress.SmoothedSetEus.Should().Be(Vector3.Zero);
        }

        var poisoned = progress with { SmoothedSetEus = new Vector3(float.NaN, 0f, float.NaN) };

        AdvanceInSet(state, poisoned, Vector3.Zero).Progress.SmoothedSetEus.Should().Be(Vector3.Zero);
    }
}
