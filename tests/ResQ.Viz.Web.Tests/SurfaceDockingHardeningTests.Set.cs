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
using ResQ.Viz.Web.Services.Assets;
using ResQ.Viz.Web.Services.Assets.Surface;
using Xunit;

namespace ResQ.Viz.Web.Tests;

/// <summary>A berthing approach flown in a set, one term of the law at a time.</summary>
/// <remarks>
/// <see cref="Docking.Advance"/> used to be handed no drift at all. Its surge command was a
/// ground-closure rate commanded as a water-relative surge and floored at zero, and its heading
/// carried no crab, so — measured once, over 160 approaches from 150 m in steady uniform water —
/// it failed at 0.30 m/s of head set (stalled short and timed out), 0.14 m/s of fair set (carried
/// through the berth), 0.12 m/s of beam set (carried out of the corridor), and in a 9 m/s wind
/// with no current from every direction.
/// <para>
/// The plan is the suite's usual one: a berth at the scene origin approached from due south, so
/// the centreline runs due north, a set to the south is a head set, a set to the north a fair
/// one, and a set to the east is on the starboard beam. Each case states the ground velocity the
/// hull is making as a fix one step behind it, because the law reads its closure off the track,
/// not off the log.
/// </para>
/// </remarks>
public sealed partial class SurfaceDockingHardeningTests
{
    /// <summary>Gain from heading error to commanded rate of turn, restated from <see cref="Docking"/>, where it is private.</summary>
    private const double DockingHeadingGainPerSec = 0.6;

    /// <summary>Range inside the corridor stage where neither the coast limit nor the heading band binds, in metres.</summary>
    private const double CorridorRangeM = 25.0;

    /// <summary>Range inside the final stage where the coast limit is still above the stage ceiling, in metres.</summary>
    private const double FinalRangeM = 8.0;

    /// <summary>Share of the corridor half-width the law aims off by at most, restated from <see cref="Docking"/>.</summary>
    private const double AimOffShare = 0.75;

    /// <summary>Tolerance on a figure computed from a set that is not exact in single precision.</summary>
    /// <remarks>The set is carried as a <see cref="Vector3"/>, so 0.3 m/s is 0.3 to about one part in ten million.</remarks>
    private const double SetResolution = 1e-6;

    /// <summary>Range a set approach is flown from end to end, in metres: the envelope's own figure.</summary>
    private const double SetApproachRangeM = 150.0;

    /// <summary>Step budget for an end-to-end set approach: ten simulated minutes, twice the plan's own timeout.</summary>
    private const int SetApproachSteps = 36_000;

    /// <summary>Where the law aims off to when a cross-set to starboard saturates the offset, in metres east.</summary>
    private static double AimedLineEastM => -AimOffShare * DockingPlan.CorridorBeams * Hull.BeamM;

    /// <summary>A set of a stated speed, in the scene frame.</summary>
    /// <param name="northMps">Northward component, in metres per second.</param>
    /// <param name="eastMps">Eastward component, in metres per second.</param>
    /// <returns>The velocity in EUS, where north is <c>-Z</c>.</returns>
    private static Vector3 SetOf(double northMps, double eastMps) =>
        new((float)eastMps, 0f, (float)-northMps);

    /// <summary>A fresh approach whose last fix says the hull is making a stated ground velocity.</summary>
    /// <remarks>
    /// The fix also records the set that acted over the step since it, which is what the
    /// propulsive surge is measured against. A case whose answer depends on that surge in a
    /// steady set passes the set here as well as to the step; left out, the fix says the set
    /// has only just arrived.
    /// </remarks>
    /// <param name="state">Pose the step starts from.</param>
    /// <param name="northMps">Ground speed northward, towards the berth, in metres per second.</param>
    /// <param name="eastMps">Ground speed eastward, in metres per second.</param>
    /// <param name="setEus">Set that acted over the step since the fix, slack unless stated.</param>
    /// <returns>Progress carrying a fix one step behind <paramref name="state"/>.</returns>
    private static DockingProgress Tracked(
        in SurfaceMotionState state, double northMps, double eastMps = 0.0, Vector3 setEus = default) =>
        DockingProgress.Begin with
        {
            PreviousFix = new DockingFix(
                state.EastM - (eastMps * Dt), state.SouthM + (northMps * Dt), Dt, setEus),
        };

    /// <summary>A vessel heading north at a range and an easting, with a stated surge.</summary>
    /// <param name="rangeM">Distance south of the berth, in metres.</param>
    /// <param name="eastM">Easting, positive to starboard of the centreline, in metres.</param>
    /// <param name="surgeMps">Water-relative surge, in metres per second.</param>
    /// <returns>The state.</returns>
    private static SurfaceMotionState HeadingNorth(double rangeM, double eastM, double surgeMps) =>
        new(eastM, rangeM, North, surgeMps, 0.0, 0.0);

    /// <summary>One step of the berthing machine in a set.</summary>
    /// <param name="state">Pose and body velocities at the start of the step.</param>
    /// <param name="progress">Progress carried in.</param>
    /// <param name="setEus">Velocity an unpowered hull makes good, in the scene frame.</param>
    /// <param name="profile">Hull, the shipped one unless a case needs another.</param>
    /// <param name="plan">Plan, the shipped berthing plan unless a case needs another.</param>
    /// <returns>The outcome of the step.</returns>
    private static DockingOutcome AdvanceInSet(
        SurfaceMotionState state,
        DockingProgress progress,
        Vector3 setEus,
        SurfaceProfile? profile = null,
        DockingPlan? plan = null) =>
        Docking.Advance(
            profile ?? Hull, plan ?? BerthingPlan(), progress, state, Dt,
            isApproachClear: true, hasPositionFix: true, setEus);

    /// <summary>Progress whose smoothed set has caught up with a set the approach has been in for some time.</summary>
    /// <remarks>
    /// A fresh progress starts its smoothed set at slack water, so a single step in any set is never
    /// abandoned for it. A case about the abort states the set the approach has been flown in as
    /// well as the set this step.
    /// </remarks>
    /// <param name="progress">Progress to carry the set in.</param>
    /// <param name="setEus">Set the approach has been in, in the scene frame.</param>
    /// <returns>The progress, with its smoothed set at <paramref name="setEus"/>.</returns>
    private static DockingProgress Steadied(DockingProgress progress, Vector3 setEus) =>
        progress with { SmoothedSetEus = setEus };

    /// <summary>Heading the law demanded, relative to the hull's own, from the rate of turn it asked for.</summary>
    /// <param name="outcome">Outcome of a step that did not saturate the helm.</param>
    /// <returns>The demanded heading change, in radians, positive to starboard.</returns>
    private static double DemandedTurnRad(DockingOutcome outcome) =>
        outcome.Setpoint.YawRateRadPerSec / DockingHeadingGainPerSec;

    // ─── Along the track ────────────────────────────────────────────────────

    /// <summary>A head set is added to the throttle, so the ground closure is the one the stage asks for.</summary>
    /// <remarks>
    /// The stall in one call. Commanding the corridor ceiling as surge into a 0.5 m/s head set
    /// makes good 1.0 m/s, and as the coast limit falls the hull settles where it equals the set
    /// and holds station short of its berth until it times out.
    /// </remarks>
    [Fact]
    public void A_Head_Set_Is_Added_To_The_Throttle()
    {
        var plan = BerthingPlan();
        var state = HeadingNorth(CorridorRangeM, 0.0, surgeMps: plan.CorridorSpeedMps + 0.5);

        var set = SetOf(-0.5, 0.0);
        var outcome = AdvanceInSet(state, Tracked(state, plan.CorridorSpeedMps, setEus: set), set);

        outcome.Progress.Phase.Should().Be(DockingPhase.Corridor);
        outcome.Setpoint.SurgeMps.Should().BeApproximately(plan.CorridorSpeedMps + 0.5, 1e-9);
        outcome.Setpoint.YawRateRadPerSec.Should().BeApproximately(0.0, 1e-9, "a set dead ahead needs no crab");
    }

    /// <summary>A set that rises between two fixes is not read as a change of thrust.</summary>
    /// <remarks>
    /// The hull has been making the corridor ceiling in slack water, and a 0.5 m/s fair set
    /// arrives this step. The ground velocity measured since the last fix is still the 1.5 m/s
    /// the propeller made, because the set had not acted on it, so the speed loop takes that
    /// excess off the 1.0 m/s the water now needs: <c>1.0 - (1.5 - 1.0) = 0.5</c>. Taking the
    /// new set out of the old track instead reads the propeller as making 1.0, finds nothing to
    /// correct, and commands 1.0. The fix it hands on records the set, so the next step measures
    /// against the set that acted over it.
    /// </remarks>
    [Fact]
    public void A_Rising_Set_Is_Not_Read_As_Thrust()
    {
        const double FairSetMps = 0.5;
        var plan = BerthingPlan();
        double ceiling = plan.CorridorSpeedMps;
        var state = HeadingNorth(CorridorRangeM, 0.0, surgeMps: ceiling);
        var set = SetOf(FairSetMps, 0.0);

        var outcome = AdvanceInSet(state, Tracked(state, ceiling), set);

        double water = ceiling - FairSetMps;
        outcome.Progress.Phase.Should().Be(DockingPhase.Corridor);
        outcome.Setpoint.SurgeMps.Should().BeApproximately(water - (ceiling - water), 1e-9);
        outcome.Progress.PreviousFix.SetEus.Should().Be(set, "the next track is made in this set");
    }

    /// <summary>A plan that validates is steered without throwing, however its stages relate.</summary>
    /// <remarks>
    /// <see cref="DockingPlan.Validated"/> checks that each term is finite and that the ones that
    /// must be positive are, not how they relate. A final stage that ends inside the terminal
    /// tolerance leaves no final-stage water to aim off over, and a negative heading tolerance
    /// gives a negative half-band; each used to reach <c>Math.Clamp</c> with its bounds inverted,
    /// which throws in the middle of a simulation step.
    /// </remarks>
    /// <param name="shortFinalStage">Whether the final stage ends inside the terminal tolerance.</param>
    /// <param name="negativeHeadingTolerance">Whether the heading tolerance is negative.</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_Plan_That_Validates_Is_Steered_Without_Throwing(bool shortFinalStage, bool negativeHeadingTolerance)
    {
        var shipped = BerthingPlan();
        var plan = (shipped with
        {
            FinalLengthM = shortFinalStage ? shipped.TerminalToleranceM / 2.0 : shipped.FinalLengthM,
            TerminalHeadingToleranceRad = negativeHeadingTolerance ? -0.1 : shipped.TerminalHeadingToleranceRad,
        }).Validated("plan");
        var state = HeadingNorth(2.5, 0.0, surgeMps: plan.TerminalSpeedMps);

        var act = () => AdvanceInSet(state, Tracked(state, plan.TerminalSpeedMps), SetOf(0.0, 0.2), plan: plan);

        act.Should().NotThrow();
    }

    /// <summary>A fair set stronger than the closure is stemmed by going astern.</summary>
    /// <remarks>
    /// The overshoot in one call. A 1 m/s fair set in the final stage, whose ceiling is 0.72 m/s,
    /// needs the hull to make 0.28 m/s astern through the water to close at the ceiling. The old
    /// law floored the throttle at zero and the set carried the hull through its berth.
    /// </remarks>
    [Fact]
    public void A_Fair_Set_Stronger_Than_The_Closure_Is_Stemmed_Astern()
    {
        var plan = BerthingPlan();
        var state = HeadingNorth(FinalRangeM, 0.0, surgeMps: plan.FinalSpeedMps - 1.0);

        var set = SetOf(1.0, 0.0);
        var outcome = AdvanceInSet(state, Tracked(state, plan.FinalSpeedMps, setEus: set), set);

        outcome.Progress.Phase.Should().Be(DockingPhase.Final);
        outcome.Setpoint.SurgeMps.Should().BeApproximately(plan.FinalSpeedMps - 1.0, 1e-9);
    }

    /// <summary>Astern is commanded only to a hull that has it; one that does not is floored at zero.</summary>
    /// <remarks>
    /// The gate the astern command is behind, on a hull running a little fast in a gentle fair set:
    /// the law wants astern to take the overspeed off. A profile declaring no reverse would
    /// otherwise be asked for one and have the integrator silently zero it.
    /// </remarks>
    [Fact]
    public void Astern_Is_Commanded_Only_To_A_Hull_That_Has_It()
    {
        var noAstern = Hull with { MaxReverseSpeedMps = 0.0 };
        var state = HeadingNorth(FinalRangeM, 0.0, surgeMps: 0.8);
        var progress = Tracked(state, 1.2);
        var set = SetOf(0.4, 0.0);

        noAstern.CanGoAstern.Should().BeFalse("the case only means anything for a hull that cannot");

        AdvanceInSet(state, progress, set).Setpoint.SurgeMps.Should().BeNegative();
        AdvanceInSet(state, progress, set, noAstern).Setpoint.SurgeMps.Should().Be(0.0);
    }

    /// <summary>A hull closing faster than wanted is braked astern by both terms of the speed loop.</summary>
    /// <remarks>
    /// The closed loop pinned exactly. Closing at <c>v</c> against a closure wanted of <c>c</c>,
    /// the overspeed brake asks for <c>2c - v</c> and the speed loop doubles that surge's
    /// shortfall against the hull's own <c>v</c>, so the command is <c>4c - 3v</c>: the
    /// critically damped loop. Either term alone leaves this hull going ahead — <c>2c - v</c>
    /// with the loop and no brake, <c>c</c> with neither.
    /// </remarks>
    [Fact]
    public void A_Hull_Closing_Faster_Than_Wanted_Is_Braked_By_Both_Terms_Of_The_Speed_Loop()
    {
        var plan = BerthingPlan();
        var state = HeadingNorth(FinalRangeM, 0.0, surgeMps: 1.0);

        var outcome = AdvanceInSet(state, Tracked(state, 1.0), Vector3.Zero);

        outcome.Setpoint.SurgeMps.Should().BeApproximately((4.0 * plan.FinalSpeedMps) - 3.0, 1e-9);
        outcome.Setpoint.SurgeMps.Should().BeNegative();
    }

    /// <summary>A hull closing slower than wanted is driven harder than the closure, not left to creep up on it.</summary>
    /// <remarks>
    /// The other side of the same loop, which a one-sided brake does not have: below the closure
    /// wanted the command is <c>c + (c - v)</c>, so the surge answers on half its own time constant.
    /// </remarks>
    [Fact]
    public void A_Hull_Closing_Slower_Than_Wanted_Is_Driven_Harder()
    {
        var plan = BerthingPlan();
        var state = HeadingNorth(FinalRangeM, 0.0, surgeMps: 0.5);

        var outcome = AdvanceInSet(state, Tracked(state, 0.5), Vector3.Zero);

        outcome.Setpoint.SurgeMps.Should().BeApproximately((2.0 * plan.FinalSpeedMps) - 0.5, 1e-9);
    }

    /// <summary>A hull at full speed near the berth has the overspeed taken off with all the astern it has.</summary>
    [Fact]
    public void Overspeed_Near_The_Berth_Is_Taken_Off_Astern()
    {
        var state = HeadingNorth(FinalRangeM, 0.0, surgeMps: Hull.MaxSpeedMps);

        var outcome = AdvanceInSet(state, DockingProgress.Begin, Vector3.Zero);

        outcome.Setpoint.SurgeMps.Should().Be(-Hull.MaxReverseSpeedMps);
    }

    /// <summary>The speed loop counts the wind's leeway once, not twice.</summary>
    /// <remarks>
    /// The log's surge contains the leeway along the bow, and so does the set the law subtracts.
    /// This hull is exactly where it should be — closing at the final ceiling with 0.3 m/s of
    /// following leeway — so the command is the 0.42 m/s of propeller that makes that good. A loop
    /// closed on the log reads 0.72 m/s, takes the 0.30 difference for an overspeed, and commands
    /// 0.12, and the envelope-edge wind cases in <c>SurfaceDockingHardeningTests.Envelope.cs</c>
    /// stop mooring.
    /// </remarks>
    [Fact]
    public void The_Speed_Loop_Counts_The_Leeway_Once()
    {
        var plan = BerthingPlan();
        var state = HeadingNorth(FinalRangeM, 0.0, surgeMps: plan.FinalSpeedMps);

        var set = SetOf(0.3, 0.0);
        var outcome = AdvanceInSet(state, Tracked(state, plan.FinalSpeedMps, setEus: set), set);

        outcome.Setpoint.SurgeMps.Should().BeApproximately(plan.FinalSpeedMps - 0.3, SetResolution);
    }

    // ─── Across the track ───────────────────────────────────────────────────

    /// <summary>A beam set is met by pointing the bow up into it.</summary>
    /// <remarks>
    /// On the aimed-off line, so the course is the centreline's own bearing and the demanded heading
    /// is the crab alone: the angle that lays the required water velocity along the bow, eased
    /// only below half the terminal speed, so here within a percent of <c>atan(0.3 / 1.5)</c>.
    /// Nothing answered the cross-set before; the hull was simply carried across the corridor.
    /// </remarks>
    [Fact]
    public void A_Beam_Set_Is_Met_With_A_Crab_Into_It()
    {
        var plan = BerthingPlan();
        double closure = plan.CorridorSpeedMps;
        double ease = 0.5 * plan.TerminalSpeedMps;
        var state = HeadingNorth(CorridorRangeM, AimedLineEastM, surgeMps: closure);

        var outcome = AdvanceInSet(state, Tracked(state, closure), SetOf(0.0, 0.3));

        double crab = Math.Atan2(-0.3 * closure, (closure * closure) + (ease * ease));

        crab.Should().BeNegative("a set to starboard is met with the bow turned to port");
        DemandedTurnRad(outcome).Should().BeApproximately(crab, SetResolution);
        outcome.Setpoint.SurgeMps.Should().BeGreaterThan(closure, "the throttle has to cover the cross-set too");
        outcome.HasAborted.Should().BeFalse();
    }

    /// <summary>The crab passes through zero with the along-track water speed rather than swinging square.</summary>
    /// <remarks>
    /// A fair set exactly equal to the closure wanted leaves nothing to make good along the track.
    /// The unregularised crab is then a right angle — the bow put square to its berth on a hull
    /// with no way on to turn with — and swings through two right angles as the demand changes
    /// sign. Eased, it is zero there.
    /// </remarks>
    [Fact]
    public void The_Crab_Eases_Out_As_The_Along_Track_Water_Speed_Falls_To_Zero()
    {
        var plan = BerthingPlan();
        var state = HeadingNorth(CorridorRangeM, AimedLineEastM, surgeMps: 0.0);

        var outcome = AdvanceInSet(
            state, Tracked(state, plan.CorridorSpeedMps), SetOf(plan.CorridorSpeedMps, 0.4));

        outcome.HasAborted.Should().BeFalse();
        outcome.Setpoint.YawRateRadPerSec.Should().BeApproximately(0.0, 1e-9);
    }

    /// <summary>Which way to crab follows the way the hull is making through the water, not the command.</summary>
    /// <remarks>
    /// Astern the stern leads and the same bow angle sets the hull the other way, so the crab
    /// flips. A 2 m/s fair set against a 1.5 m/s corridor ceiling asks for astern either way here,
    /// while one hull still has way on ahead; taking the branch from the command would swing its
    /// heading through twice the crab while it is set bodily across the corridor.
    /// </remarks>
    /// <param name="surgeMps">Surge the hull is making.</param>
    /// <param name="expectedTurnSign">Sign of the rate of turn demanded: negative to port.</param>
    [Theory]
    [InlineData(1.0, -1)]
    [InlineData(-0.5, 1)]
    public void The_Crab_Follows_The_Way_The_Hull_Is_Making(double surgeMps, int expectedTurnSign)
    {
        var state = HeadingNorth(CorridorRangeM, AimedLineEastM, surgeMps);

        var outcome = AdvanceInSet(state, DockingProgress.Begin, SetOf(2.0, 0.5));

        outcome.HasAborted.Should().BeFalse();
        outcome.Setpoint.SurgeMps.Should().BeNegative("the command is astern either way");
        Math.Sign(outcome.Setpoint.YawRateRadPerSec).Should().Be(expectedTurnSign);
    }

    /// <summary>The crab's sense is read off the propeller, not off a log that contains the leeway.</summary>
    /// <remarks>
    /// This hull's log reads 0.2 m/s ahead because the wind is pushing it through the water, but
    /// its track says the propeller is driving it 0.2 m/s astern: a crab pushes sideways through
    /// the thrust, so it is the astern sense that applies.
    /// </remarks>
    [Fact]
    public void The_Crab_Sense_Is_Read_Off_The_Propeller_Not_The_Leeway()
    {
        var state = HeadingNorth(CorridorRangeM, AimedLineEastM, surgeMps: 0.2);

        var set = SetOf(2.0, 0.5);
        var outcome = AdvanceInSet(state, Tracked(state, 1.8, 0.5, setEus: set), set);

        outcome.HasAborted.Should().BeFalse();
        outcome.Setpoint.YawRateRadPerSec.Should().BePositive("astern, the stern leads up into the set");
    }

    /// <summary>At the berth the heading is held inside half the terminal tolerance, however hard the set pulls.</summary>
    [Fact]
    public void At_The_Berth_The_Heading_Is_Held_Inside_The_Terminal_Band()
    {
        var plan = BerthingPlan();
        var state = HeadingNorth(plan.TerminalToleranceM + 0.3, 0.0, surgeMps: 0.1);

        var outcome = AdvanceInSet(state, Tracked(state, 0.2), SetOf(0.0, 0.4));

        outcome.HasMoored.Should().BeFalse();
        DemandedTurnRad(outcome).Should().BeApproximately(-0.5 * plan.TerminalHeadingToleranceRad, 1e-9);
    }

    /// <summary>The heading band is measured in path through the water, so a head set leaves more of it than a fair one.</summary>
    /// <remarks>
    /// A turn costs <c>R_min</c> per radian of path through the <em>water</em>. Four metres out, a
    /// hull stemming 0.2 m/s still has three metres of water to straighten in and may crab well
    /// past the terminal band; one carried by 0.2 m/s has almost none and is held to the band.
    /// The same hull, at the same range and the same closure, in a band measured in metres of
    /// ground — or in yaw authority at its present speed times the time to go — gets the same
    /// band either way.
    /// </remarks>
    [Fact]
    public void The_Heading_Band_Is_Measured_In_Path_Through_The_Water()
    {
        var plan = BerthingPlan();
        const double RangeM = 4.0;
        double coastAimM = plan.TerminalToleranceM - (0.5 * Hull.SurgeTimeConstantSec * plan.TerminalSpeedMps);
        double closure = (RangeM - coastAimM) / Hull.SurgeTimeConstantSec;
        var state = HeadingNorth(RangeM, 0.0, surgeMps: 0.3);
        var progress = Tracked(state, closure);

        var stemming = AdvanceInSet(state, progress, SetOf(-0.2, 0.4));
        var carried = AdvanceInSet(state, progress, SetOf(0.2, 0.4));

        stemming.HasAborted.Should().BeFalse();
        carried.HasAborted.Should().BeFalse();
        DemandedTurnRad(carried).Should().BeApproximately(-0.5 * plan.TerminalHeadingToleranceRad, 1e-9);
        DemandedTurnRad(stemming).Should().BeLessThan(DemandedTurnRad(carried) - 0.1);
    }

    // ─── The named abort ────────────────────────────────────────────────────

    /// <summary>A cross-set no crab inside the terminal heading tolerance can stand against is abandoned by name, at the gate.</summary>
    /// <remarks>
    /// Half a metre a second on the beam, against a terminal speed of 0.36: inside ten degrees of
    /// the terminal heading the bow can buy at most <c>u sin(10 deg)</c> sideways, so the hull is
    /// carried across its berth faster than it may be secured however the approach is flown. This
    /// approach used to fly on into the final stage and leave the corridor a minute later.
    /// </remarks>
    [Fact]
    public void A_Cross_Set_Beyond_The_Hulls_Authority_Is_Abandoned_By_Name_At_The_Corridor_Gate()
    {
        var corridor = HeadingNorth(CorridorRangeM, 0.0, surgeMps: 1.5);
        var approach = HeadingNorth(60.0, 0.0, surgeMps: 1.5);
        var set = SetOf(0.0, 0.5);

        var atGate = AdvanceInSet(corridor, Steadied(Tracked(corridor, 1.5), set), set);

        atGate.HasAborted.Should().BeTrue();
        atGate.Progress.AbortReason.Should().Be(DockingAbortReason.SetExceedsAuthority);
        atGate.Setpoint.Should().Be(SurfaceSetpoint.Drift, "an abort stops the propeller");
        Docking.ReasonCode(DockingAbortReason.SetExceedsAuthority).Should().Be("docking.setExceedsAuthority");

        AdvanceInSet(approach, Steadied(Tracked(approach, 1.5), set), set).HasAborted.Should().BeFalse(
            "the set near the berth is the one that matters, and the approach stage is not there yet");
    }

    /// <summary>A set the hull cannot stand against is named ahead of the corridor departure it causes.</summary>
    /// <remarks>
    /// The precedence the abort conditions document: a set beyond the hull's authority makes the
    /// berth unreachable, which is the more useful thing to tell an operator than that the hull it
    /// carried sideways has left the corridor. The same hull, as far off the line, in slack water
    /// is abandoned for the corridor alone.
    /// </remarks>
    [Fact]
    public void A_Set_Beyond_The_Hulls_Authority_Is_Named_Ahead_Of_The_Corridor_Departure_It_Causes()
    {
        var state = HeadingNorth(CorridorRangeM, 2.0 * DockingPlan.CorridorBeams * Hull.BeamM, surgeMps: 1.5);
        var progress = Tracked(state, 1.5);

        AdvanceInSet(state, Steadied(progress, SetOf(0.0, 0.5)), SetOf(0.0, 0.5)).Progress.AbortReason
            .Should().Be(DockingAbortReason.SetExceedsAuthority);
        AdvanceInSet(state, progress, Vector3.Zero).Progress.AbortReason
            .Should().Be(DockingAbortReason.OutsideCorridor);
    }

    /// <summary>The set check allows for the sideslip a turn leaves behind, and no more.</summary>
    /// <remarks>
    /// The steady bound for a beam set is <c>TerminalSpeedMps / cos(tolerance)</c>, 0.3656 m/s. An
    /// abeam current of 0.40 m/s, 0.368 after the hull's coupling, moors on the residual sway of
    /// its crab coming off, so the bound carries a margin of the pivot arm times the yaw ceiling at
    /// the terminal speed, 0.049 m/s. A set of 0.37 is inside it and flies on; 0.43 is outside it
    /// and is named.
    /// </remarks>
    /// <param name="eastMps">Beam set, in metres per second.</param>
    /// <param name="isNamed">Whether the set must be abandoned by name.</param>
    [Theory]
    [InlineData(0.37, false)]
    [InlineData(0.43, true)]
    public void The_Set_Check_Allows_For_The_Sideslip_Of_A_Turn(double eastMps, bool isNamed)
    {
        var state = HeadingNorth(CorridorRangeM, 0.0, surgeMps: 1.5);

        var set = SetOf(0.0, eastMps);

        var outcome = AdvanceInSet(state, Steadied(Tracked(state, 1.5), set), set);

        outcome.HasAborted.Should().Be(isNamed);
    }

    /// <summary>Along the terminal heading the check is the hull's astern and ahead limits.</summary>
    /// <remarks>
    /// A hull that cannot go astern cannot slow below a fair set, so a fair set beyond the terminal
    /// speed is a berth it can never be secured at; the same set is stemmed by a hull with two
    /// metres a second astern. A head set beyond the top speed cannot be closed against at all.
    /// </remarks>
    [Fact]
    public void Along_The_Terminal_Heading_The_Check_Is_The_Hulls_Astern_And_Ahead_Limits()
    {
        var noAstern = Hull with { MaxReverseSpeedMps = 0.0 };
        var state = HeadingNorth(CorridorRangeM, 0.0, surgeMps: 0.5);
        var progress = Tracked(state, 1.5);

        var fair = SetOf(1.0, 0.0);
        var head = SetOf(-(Hull.MaxSpeedMps + 0.5), 0.0);

        AdvanceInSet(state, Steadied(progress, fair), fair, noAstern).Progress.AbortReason
            .Should().Be(DockingAbortReason.SetExceedsAuthority);
        AdvanceInSet(state, Steadied(progress, fair), fair).HasAborted.Should().BeFalse();
        AdvanceInSet(state, Steadied(progress, head), head).Progress.AbortReason
            .Should().Be(DockingAbortReason.SetExceedsAuthority);
    }

    // ─── End to end, through the asset ──────────────────────────────────────

    /// <summary>In slack water the hull is secured as it crosses the terminal circle, not after coasting onto the berth.</summary>
    /// <remarks>
    /// The coast aim, pinned. The coast line used to reach zero at the terminal tolerance itself,
    /// and the old law then coasted on to 9 cm from the berth before it was slow enough; with the
    /// speed loop closing on that line the hull would creep up on the circle and never cross it.
    /// Aimed half the terminal speed's coast inside the circle, it crosses at about half the
    /// terminal speed and is secured there.
    /// </remarks>
    [Fact]
    public void In_Slack_Water_The_Hull_Is_Secured_Crossing_The_Terminal_Circle()
    {
        var plan = DockingPlan.For(Hull, Vector3.Zero, new Vector3(0f, 0f, -(float)SetApproachRangeM));

        var flight = FlySetApproach(0.0, currentEastMps: 0.0, windEastMps: 0.0);

        flight.Moored.Should().BeTrue();
        flight.ClosingAtToleranceMps.Should().BeLessThanOrEqualTo(plan.TerminalSpeedMps);
        flight.RangeAtEndM.Should().BeGreaterThan(
            0.5 * plan.TerminalToleranceM, "secured as it crossed the circle, not after running on to the berth");
    }

    /// <summary>Head and fair sets that defeated the old law moor, and the fair one is stemmed astern.</summary>
    /// <param name="bearingDeg">Bearing of the berth from the vessel; the current always sets east.</param>
    /// <param name="currentEastMps">Surface current, in metres per second.</param>
    [Theory]
    [InlineData(270.0, 1.0)]
    [InlineData(90.0, 1.0)]
    public void An_Approach_Moors_In_A_Head_Or_Fair_Set_That_Defeated_It(double bearingDeg, double currentEastMps)
    {
        var flight = FlySetApproach(bearingDeg, currentEastMps, windEastMps: 0.0);

        flight.Moored.Should().BeTrue($"the approach must moor rather than abort ({flight.Abort})");

        if (bearingDeg == 90.0)
        {
            flight.MaxAsternMps.Should().BePositive("a fair set stronger than the final ceiling is stemmed astern");
        }
    }

    /// <summary>A beam set is answered by aiming off up-set, so the set carries the hull onto the berth.</summary>
    /// <remarks>
    /// The hull has to start the final stage well up-set, which is what distinguishes aiming off
    /// from merely surviving: on the centreline it is carried past the berth outside the terminal
    /// tolerance. An east-going set on a northbound approach sets the hull to starboard, positive
    /// cross-track; up-set is to port.
    /// </remarks>
    [Fact]
    public void A_Beam_Set_Is_Answered_By_Aiming_Off_Up_Set()
    {
        var flight = FlySetApproach(0.0, currentEastMps: 0.3, windEastMps: 0.0);

        flight.Moored.Should().BeTrue($"the approach must moor rather than abort ({flight.Abort})");
        flight.CrossTrackAtFinalGateM.Should().BeLessThan(-0.5 * DockingPlan.CorridorBeams * Hull.BeamM);
    }

    /// <summary>What one end-to-end set approach did.</summary>
    /// <param name="Moored">Whether it reached the terminal pose.</param>
    /// <param name="Abort">The abort message, or null.</param>
    /// <param name="CrossTrackAtFinalGateM">Signed cross-track error as the final stage began, positive to starboard.</param>
    /// <param name="ClosingAtToleranceMps">Closing rate over the step that first crossed the terminal tolerance.</param>
    /// <param name="RangeAtEndM">Range to the berth on the step that ended the approach.</param>
    /// <param name="MaxAsternMps">Greatest speed astern through the water reached.</param>
    private sealed record SetFlight(
        bool Moored,
        string? Abort,
        double CrossTrackAtFinalGateM,
        double ClosingAtToleranceMps,
        double RangeAtEndM,
        double MaxAsternMps);

    /// <summary>Flies one approach from the origin to a berth on a bearing, and reports how it went.</summary>
    /// <param name="bearingDeg">Bearing of the berth from the origin, in degrees.</param>
    /// <param name="currentEastMps">East-setting surface current, in metres per second.</param>
    /// <param name="windEastMps">East-blowing wind, in metres per second.</param>
    /// <returns>What the approach did.</returns>
    private static SetFlight FlySetApproach(double bearingDeg, double currentEastMps, double windEastMps)
    {
        double bearingRad = bearingDeg * Math.PI / 180.0;
        var berth = new Vector3(
            (float)(SetApproachRangeM * Math.Sin(bearingRad)), 0f, (float)(-SetApproachRangeM * Math.Cos(bearingRad)));
        var plan = DockingPlan.For(Hull, Vector3.Zero, berth);
        double lineEast = Math.Sin(bearingRad);
        double lineSouth = -Math.Cos(bearingRad);

        var rig = new VesselRig(new Sea(currentEastMps, windEastMps), bearingRad, Vector3.Zero);
        rig.Asset.Apply(Command(AssetCommandKind.Dock, berth)).IsAccepted.Should().BeTrue();

        double crossAtGate = double.NaN;
        double closingAtTolerance = double.NaN;
        double maxAstern = 0.0;
        double range = double.NaN;
        var previous = rig.Asset.PositionEus;

        for (int step = 0; step < SetApproachSteps; step++)
        {
            var here = rig.Asset.PositionEus;
            double east = here.X - berth.X;
            double south = here.Z - berth.Z;
            range = Math.Sqrt((east * east) + (south * south));

            if (double.IsNaN(crossAtGate) && range <= plan.FinalLengthM)
            {
                crossAtGate = (east * -lineSouth) + (south * lineEast);
            }

            if (double.IsNaN(closingAtTolerance) && step > 0 && range <= plan.TerminalToleranceM)
            {
                closingAtTolerance = -((((here.X - previous.X) * east) + ((here.Z - previous.Z) * south)) / Dt) / range;
            }

            if (rig.Log.Exists(e => e.Code is Docking.MooredCode or Docking.AbortedCode))
            {
                break;
            }

            previous = here;
            rig.Step();
            maxAstern = Math.Max(maxAstern, -SurfaceState(rig.Capture()).SurgeMps);
        }

        return new SetFlight(
            rig.Log.Exists(e => e.Code == Docking.MooredCode),
            rig.Log.Find(e => e.Code == Docking.AbortedCode)?.Message,
            crossAtGate,
            closingAtTolerance,
            range,
            maxAstern);
    }
}
