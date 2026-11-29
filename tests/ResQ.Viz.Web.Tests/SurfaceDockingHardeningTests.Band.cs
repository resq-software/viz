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

using FluentAssertions;
using ResQ.Viz.Web.Services.Assets.Surface;
using Xunit;

namespace ResQ.Viz.Web.Tests;

/// <summary>The heading band and the aim-off, one term at a time, each against its closed form.</summary>
/// <remarks>
/// <b>How the band is observed.</b> Every case puts a cross-set on the hull that wants more crab
/// than the band allows, so the heading demanded is the band's edge and the rate of turn asked for
/// is the band itself times the heading gain. The band is then the expression its remarks state —
/// the terminal share of the tolerance, plus the water path the hull will still make ahead over
/// the turning radius, less what the helm's lag uses, and never more than the turn the time left
/// allows — and each case is placed where exactly one of those terms decides the number. Every
/// expected figure is a closed form over the shipped hull and the plan: no number is copied out of
/// a passing run.
/// </remarks>
public sealed partial class SurfaceDockingHardeningTests
{
    /// <summary>Seconds a proportional helm through a first-order yaw response takes to catch up with a demand.</summary>
    private static double HelmLagSec => (1.0 / DockingHeadingGainPerSec) + Hull.YawTimeConstantSec;

    /// <summary>The share of the terminal heading tolerance the band never narrows below, in radians.</summary>
    /// <param name="plan">Plan carrying the tolerance.</param>
    /// <returns>Half the tolerance.</returns>
    private static double TerminalBandRad(DockingPlan plan) => 0.5 * plan.TerminalHeadingToleranceRad;

    /// <summary>Range the coast limit brings the hull to rest at, restated from the guidance, in metres.</summary>
    /// <param name="plan">Plan carrying the terminal tolerance and speed.</param>
    /// <returns>The aim range.</returns>
    private static double CoastAimM(DockingPlan plan) =>
        plan.TerminalToleranceM - (0.5 * Hull.SurgeTimeConstantSec * plan.TerminalSpeedMps);

    /// <summary>Range below which the coast limit, not the final ceiling, sets the closure, in metres.</summary>
    /// <param name="plan">Plan carrying the final ceiling.</param>
    /// <returns>The knee of the final stage.</returns>
    private static double FinalKneeM(DockingPlan plan) =>
        CoastAimM(plan) + (plan.FinalSpeedMps * Hull.SurgeTimeConstantSec);

    /// <summary>Time the coast limit takes to bring the hull in from one range to a nearer one, in seconds.</summary>
    /// <param name="plan">Plan carrying the coast aim.</param>
    /// <param name="nearM">Nearer range, in metres.</param>
    /// <param name="farM">Farther range, in metres.</param>
    /// <returns><c>tau_u ln((far - aim) / (near - aim))</c>.</returns>
    private static double CoastSec(DockingPlan plan, double nearM, double farM) =>
        Hull.SurgeTimeConstantSec * Math.Log((farM - CoastAimM(plan)) / (nearM - CoastAimM(plan)));

    // ─── The heading band ───────────────────────────────────────────────────

    /// <summary>A hull with no way on near its berth is held to the terminal band: the helm's lag outlasts the time it has.</summary>
    /// <remarks>
    /// Stopped three metres out, its water term is generous — 0.85 m of path ahead and no speed to
    /// spend in the helm's lag — but the time the planned closure takes to bring it to the circle
    /// is shorter than that lag, so it has no time to turn back. The water term alone would let it
    /// crab four degrees further.
    /// </remarks>
    [Fact]
    public void The_Band_Does_Not_Outlast_The_Helms_Lag()
    {
        var plan = BerthingPlan();
        const double RangeM = 3.0;
        var state = HeadingNorth(RangeM, 0.0, surgeMps: 0.0);

        CoastSec(plan, plan.TerminalToleranceM, RangeM).Should().BeLessThan(HelmLagSec, "the premise of the case");
        ((RangeM - plan.TerminalToleranceM) / Hull.MinTurnRadiusM).Should().BeGreaterThan(0.05);

        var outcome = AdvanceInSet(state, Tracked(state, 0.0), SetOf(0.0, 0.3));

        DemandedTurnRad(outcome).Should().BeApproximately(-TerminalBandRad(plan), 1e-9);
    }

    /// <summary>A head set adds the water it makes while the final ceiling, not the coast limit, sets the closure.</summary>
    /// <remarks>
    /// Eight metres out the final stage runs at its ceiling until the knee and coasts from there, so
    /// the time to go has a cruise part and a coast part. In a 0.3 m/s head set the hull makes that
    /// time times 0.3 more water than ground, and the band counts it.
    /// </remarks>
    [Fact]
    public void The_Band_Counts_The_Water_A_Head_Set_Adds_At_The_Stage_Ceiling()
    {
        var plan = BerthingPlan();
        const double RangeM = 8.0;
        const double HeadSetMps = 0.3;
        const double SurgeMps = 2.0;
        double knee = FinalKneeM(plan);
        var state = HeadingNorth(RangeM, 0.0, SurgeMps);

        RangeM.Should().BeGreaterThan(knee, "the premise: the ceiling binds here");

        double timeToGoSec = CoastSec(plan, plan.TerminalToleranceM, knee) + ((RangeM - knee) / plan.FinalSpeedMps);
        double waterM = (RangeM - plan.TerminalToleranceM) + (HeadSetMps * timeToGoSec);
        double bandRad = TerminalBandRad(plan) + ((waterM - (SurgeMps * HelmLagSec)) / Hull.MinTurnRadiusM);

        var outcome = AdvanceInSet(state, Tracked(state, plan.FinalSpeedMps), SetOf(-HeadSetMps, 0.3));

        DemandedTurnRad(outcome).Should().BeApproximately(-bandRad, SetResolution);
    }

    /// <summary>In a fair set the band counts only the water made where the closure out-runs it.</summary>
    /// <remarks>
    /// A 0.5 m/s fair set is out-run by the planned closure only outside the range where the coast
    /// limit falls to 0.5, <c>aim + 0.5 tau_u</c>; inside it the hull is held back astern. The
    /// water path ahead is the ground from here to that crossing less the set times the time it
    /// takes, and the hull, with no way on, spends none of it in the helm's lag.
    /// </remarks>
    [Fact]
    public void The_Band_Counts_Only_The_Water_Made_Where_The_Closure_Outruns_A_Fair_Set()
    {
        var plan = BerthingPlan();
        const double RangeM = 6.0;
        const double FairSetMps = 0.5;
        double knee = FinalKneeM(plan);
        double crossM = CoastAimM(plan) + (FairSetMps * Hull.SurgeTimeConstantSec);
        var state = HeadingNorth(RangeM, 0.0, surgeMps: 0.0);

        crossM.Should().BeInRange(plan.TerminalToleranceM, knee, "the premise: the crossing is inside the final stage");

        double outsideSec = CoastSec(plan, crossM, knee) + ((RangeM - knee) / plan.FinalSpeedMps);
        double waterM = (RangeM - crossM) - (FairSetMps * outsideSec);
        double bandRad = TerminalBandRad(plan) + (waterM / Hull.MinTurnRadiusM);

        var outcome = AdvanceInSet(state, Tracked(state, plan.FinalSpeedMps), SetOf(FairSetMps, 0.2));

        DemandedTurnRad(outcome).Should().BeApproximately(-bandRad, SetResolution);
    }

    /// <summary>A fair set stronger than the final ceiling is out-run only in the corridor, so the crossing is the final gate.</summary>
    /// <remarks>
    /// A metre a second is more than the final stage ever closes at, so wherever the coast limit
    /// would fall to it inside that stage is no crossing at all: the closure exceeds the set only in
    /// the corridor, at its 1.5 m/s ceiling. Twenty metres out the water path ahead is the seven
    /// metres to the final gate less the set times the time they take.
    /// </remarks>
    [Fact]
    public void The_Band_Finds_A_Fair_Set_Stronger_Than_The_Final_Ceiling_Out_Run_Only_In_The_Corridor()
    {
        var plan = BerthingPlan();
        const double RangeM = 20.0;
        const double FairSetMps = 1.0;
        var state = HeadingNorth(RangeM, 0.0, surgeMps: 0.0);

        FairSetMps.Should().BeInRange(plan.FinalSpeedMps, plan.CorridorSpeedMps, "the premise of the case");

        double runM = RangeM - plan.FinalLengthM;
        double waterM = runM - (FairSetMps * runM / plan.CorridorSpeedMps);
        double bandRad = TerminalBandRad(plan) + (waterM / Hull.MinTurnRadiusM);

        var outcome = AdvanceInSet(state, Tracked(state, plan.CorridorSpeedMps), SetOf(FairSetMps, 0.3));

        DemandedTurnRad(outcome).Should().BeApproximately(-bandRad, SetResolution);
    }

    /// <summary>A hull being carried by a fair set it cannot out-run is given no room to straighten: astern water does not count.</summary>
    /// <remarks>
    /// Eight metres out in a 1 m/s fair set, every closure the plan has left is slower than the set,
    /// so the hull is held back astern all the way in, and its crab reverses with its way rather
    /// than coming off. Counting that astern water as room to straighten in let a hull carried by a
    /// strong fair set keep a line-of-sight crab into the gate where the ceiling halves, and lose
    /// the line there; the band holds it to the terminal share. Going astern, the bow is turned
    /// towards the set, so the edge it is held to is the starboard one.
    /// </remarks>
    [Fact]
    public void The_Band_Gives_A_Hull_Carried_By_A_Fair_Set_No_Astern_Water_To_Straighten_In()
    {
        var plan = BerthingPlan();
        const double FairSetMps = 1.0;
        var state = HeadingNorth(8.0, 0.0, surgeMps: plan.FinalSpeedMps - FairSetMps);

        var set = SetOf(FairSetMps, 0.3);
        var outcome = AdvanceInSet(state, Tracked(state, plan.FinalSpeedMps, setEus: set), set);

        DemandedTurnRad(outcome).Should().BeApproximately(TerminalBandRad(plan), 1e-9);
    }

    // ─── The aim-off ────────────────────────────────────────────────────────

    /// <summary>Beyond the final gate the aim-off is the final gate's, not one that keeps growing with the range.</summary>
    /// <remarks>
    /// The offset is the residual cross-set times the seconds the final stage has left at its
    /// ceiling, and beyond the final gate that is the whole stage, so a hull 25 m out aims for the
    /// same line as one at the gate. A 0.15 m/s beam set keeps the offset inside the corridor cap,
    /// so the case reads the seconds-to-go term rather than the cap. On that line the course is the
    /// centreline's and the heading demanded is the crab alone.
    /// </remarks>
    [Fact]
    public void Far_Out_The_Aim_Off_Is_The_Final_Gates()
    {
        var plan = BerthingPlan();
        const double CrossSetMps = 0.15;
        double closure = plan.CorridorSpeedMps;
        double ease = 0.5 * plan.TerminalSpeedMps;
        double residual = CrossSetMps - (plan.TerminalSpeedMps * Math.Tan(TerminalBandRad(plan)));
        double aimedEastM = -residual * (plan.FinalLengthM - plan.TerminalToleranceM) / plan.FinalSpeedMps;

        Math.Abs(aimedEastM).Should().BeLessThan(AimOffShare * plan.CorridorHalfWidthM, "the premise: the cap does not bind");

        var state = HeadingNorth(CorridorRangeM, aimedEastM, surgeMps: closure);
        var outcome = AdvanceInSet(state, Tracked(state, closure), SetOf(0.0, CrossSetMps));

        DemandedTurnRad(outcome).Should().BeApproximately(
            Math.Atan2(-CrossSetMps * closure, (closure * closure) + (ease * ease)), SetResolution);
    }

    /// <summary>A cross-set the crab on the terminal band can answer needs no aim-off, and a head set widens what it can answer.</summary>
    /// <remarks>
    /// The terminal crab buys <c>(TerminalSpeed - set along) tan(band)</c> sideways: 0.03 m/s in
    /// slack water, 0.12 m/s stemming a metre a second. A 0.1 m/s cross-set is beyond the first and
    /// inside the second, so stemming it the hull on the centreline is on its aimed line already
    /// and the heading demanded is the crab alone.
    /// </remarks>
    [Fact]
    public void A_Cross_Set_The_Terminal_Crab_Answers_Needs_No_Aim_Off()
    {
        var plan = BerthingPlan();
        const double HeadSetMps = 1.0;
        const double CrossSetMps = 0.1;
        double closure = plan.CorridorSpeedMps;
        double ease = 0.5 * plan.TerminalSpeedMps;
        double band = Math.Tan(TerminalBandRad(plan));

        CrossSetMps.Should().BeGreaterThan(plan.TerminalSpeedMps * band, "beyond the terminal crab in slack water");
        CrossSetMps.Should().BeLessThan((plan.TerminalSpeedMps + HeadSetMps) * band, "and inside it stemming the head set");

        double waterAlong = closure + HeadSetMps;
        var state = HeadingNorth(CorridorRangeM, 0.0, surgeMps: waterAlong);
        var outcome = AdvanceInSet(state, Tracked(state, closure), SetOf(-HeadSetMps, CrossSetMps));

        DemandedTurnRad(outcome).Should().BeApproximately(
            Math.Atan2(-CrossSetMps * waterAlong, (waterAlong * waterAlong) + (ease * ease)), SetResolution);
    }
}
