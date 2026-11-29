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
using ResQ.Viz.Web.Models;
using ResQ.Viz.Web.Services;
using ResQ.Viz.Web.Services.Assets;
using ResQ.Viz.Web.Services.Assets.Surface;
using Xunit;

namespace ResQ.Viz.Web.Tests;

// The berthing half of StationKeepDockTests: the docking state machine stated in literals, then a
// berthing approach flown end to end. Split from the station-keeping cases so neither file
// outgrows what a reviewer can hold; the type's summary lives on the primary declaration in
// StationKeepDockTests.cs.
public sealed partial class StationKeepDockTests
{
    // ─── The berthing state machine ─────────────────────────────────────────

    /// <summary>Each berthing stage applies its own speed ceiling.</summary>
    /// <remarks>
    /// The stages exist so the limit can tighten as the vessel closes; a stage wired to the wrong
    /// ceiling still produces a plausible-looking approach. Each ceiling is read back off the plan
    /// rather than from a literal, so the figures scale with the hull the way the plan documents.
    /// <para>
    /// The vessel is held at its stage's own ceiling, in slack water, on the centreline, so the
    /// ceiling is exactly what the law must command. This case used to fly every stage at the
    /// hull's top speed — six metres a second at eight metres from the berth, a coast of
    /// <c>v * tau_u</c> = 36 m — and assert that the law still commanded way ahead there. That is
    /// the run through the berth the approach law now takes off astern, and it is pinned the
    /// other way round in <c>SurfaceDockingHardeningTests.Set.cs</c>.
    /// </para>
    /// </remarks>
    /// <param name="rangeM">Range to the berth in metres.</param>
    /// <param name="expected">Stage the range must place the vessel in.</param>
    [Theory]
    [InlineData(60.0, DockingPhase.Approach)]
    [InlineData(25.0, DockingPhase.Corridor)]
    [InlineData(8.0, DockingPhase.Final)]
    public void Each_Berthing_Stage_Applies_Its_Own_Speed_Ceiling(double rangeM, DockingPhase expected)
    {
        var plan = BerthingPlan();
        double ceilingMps = CeilingFor(plan, expected);

        var outcome = Docking.Advance(
            DisplacementHull,
            plan,
            DockingProgress.Begin,
            OnTheCentreline(rangeM, surgeMps: ceilingMps),
            Dt,
            isApproachClear: true,
            hasPositionFix: true);

        outcome.Progress.Phase.Should().Be(expected);
        outcome.RangeM.Should().BeApproximately(rangeM, 1e-9);
        outcome.LateralOffsetM.Should().BeApproximately(0.0, 1e-9);
        outcome.HeadingErrorRad.Should().BeApproximately(0.0, 1e-9);

        outcome.SpeedLimitMps.Should().BeApproximately(ceilingMps, 1e-12);
        outcome.Setpoint.SurgeMps.Should().BeApproximately(
            ceilingMps, 1e-9, "in slack water the stage ceiling is exactly the throttle");
        outcome.HasAborted.Should().BeFalse();
        outcome.HasMoored.Should().BeFalse();
    }

    /// <summary>The staged ceilings tighten monotonically, ending below the speed that counts as secured.</summary>
    [Fact]
    public void The_Staged_Ceilings_Tighten_All_The_Way_To_The_Terminal_Speed()
    {
        var plan = BerthingPlan();

        plan.ApproachSpeedMps.Should().BeGreaterThan(plan.CorridorSpeedMps);
        plan.CorridorSpeedMps.Should().BeGreaterThan(plan.FinalSpeedMps);
        plan.FinalSpeedMps.Should().BeGreaterThan(plan.TerminalSpeedMps);

        plan.CorridorLengthM.Should().BeGreaterThan(plan.FinalLengthM);
        plan.FinalLengthM.Should().BeGreaterThan(plan.TerminalToleranceM);
        plan.CorridorHalfWidthM.Should().BeApproximately(
            DockingPlan.CorridorBeams * DisplacementHull.BeamM, 1e-12,
            "every dimension of the corridor is derived from the hull, not tuned");
    }

    /// <summary>Mooring needs the position, the heading and the speed inside tolerance together.</summary>
    /// <remarks>
    /// The asymmetry that makes a dock a structured operation rather than a <c>goTo</c> with a
    /// smaller tolerance: a transit checks the first of these and nothing else, so it can never
    /// satisfy the set. Each case carries a fix one step behind it, consistent with the surge it
    /// states, because a vessel is only ever secured on a measured track.
    /// </remarks>
    /// <param name="rangeM">Range to the berth in metres.</param>
    /// <param name="headingRad">Heading held, in radians clockwise from true north.</param>
    /// <param name="surgeMps">Water-relative speed along the bow, in metres per second.</param>
    /// <param name="moored">Whether the vessel must be reported as secured.</param>
    [Theory]
    [InlineData(1.0, 0.0, 0.10, true)]
    [InlineData(1.0, 0.0, 1.00, false)]
    [InlineData(1.0, 0.52, 0.10, false)]
    [InlineData(5.0, 0.0, 0.10, false)]
    public void Mooring_Needs_The_Position_The_Heading_And_The_Speed_Together(
        double rangeM, double headingRad, double surgeMps, bool moored)
    {
        var plan = BerthingPlan();
        var state = OnTheCentreline(rangeM, surgeMps, headingRad);
        var tracked = DockingProgress.Begin with
        {
            PreviousFix = new DockingFix(
                state.EastM - (surgeMps * Math.Sin(headingRad) * Dt),
                state.SouthM + (surgeMps * Math.Cos(headingRad) * Dt),
                Dt),
        };

        var outcome = Docking.Advance(
            DisplacementHull,
            plan,
            tracked,
            state,
            Dt,
            isApproachClear: true,
            hasPositionFix: true);

        outcome.HasMoored.Should().Be(moored);
        outcome.Progress.Phase.Should().Be(moored ? DockingPhase.Moored : DockingPhase.Final);
        outcome.Progress.IsMoored.Should().Be(moored);
        outcome.HasAborted.Should().BeFalse(
            "none of these is an abort — a vessel short of the pose is still berthing");
    }

    /// <summary>Every documented abort trigger fires, in its documented order of precedence.</summary>
    /// <remarks>
    /// Each of these calls for a different response from an operator, so each has to arrive by
    /// name. The corridor case is asserted twice over: a vessel off the centreline inside the
    /// corridor is abandoned, and the identical offset in the approach stage is not — because
    /// closing on the corridor entry from off to one side is exactly what that stage is for, and
    /// aborting it there would make a dock issuable only from a vessel already lined up.
    /// <para>
    /// The abort always leaves a stopped, inert machine: no thrust, no ceiling, and no further
    /// churn on the next call.
    /// </para>
    /// </remarks>
    /// <param name="eastM">Offset from the centreline in metres.</param>
    /// <param name="rangeM">Range to the berth in metres.</param>
    /// <param name="elapsedSeconds">Seconds the operation has already run for.</param>
    /// <param name="closestRangeM">Smallest range reached so far, in metres.</param>
    /// <param name="isApproachClear">False when the berth or the water to it is not navigable.</param>
    /// <param name="hasPositionFix">False once position quality has been lost.</param>
    /// <param name="expected">Reason the approach must be abandoned for, or none.</param>
    [Theory]
    [InlineData(0.0, 25.0, 0.0, double.PositiveInfinity, false, true, DockingAbortReason.ObstructedApproach)]
    [InlineData(0.0, 25.0, 0.0, double.PositiveInfinity, true, false, DockingAbortReason.PositionLost)]
    [InlineData(10.0, 25.0, 0.0, double.PositiveInfinity, true, true, DockingAbortReason.OutsideCorridor)]
    [InlineData(10.0, 60.0, 0.0, double.PositiveInfinity, true, true, DockingAbortReason.None)]
    [InlineData(0.0, 7.6, 0.0, 1.0, true, true, DockingAbortReason.Overshoot)]
    [InlineData(0.0, 25.0, 200.0, double.PositiveInfinity, true, true, DockingAbortReason.Timeout)]
    [InlineData(10.0, 25.0, 200.0, 1.0, false, false, DockingAbortReason.ObstructedApproach)]
    public void A_Berthing_Approach_Aborts_On_Each_Of_Its_Documented_Triggers(
        double eastM,
        double rangeM,
        double elapsedSeconds,
        double closestRangeM,
        bool isApproachClear,
        bool hasPositionFix,
        DockingAbortReason expected)
    {
        var plan = BerthingPlan();
        var state = OnTheCentreline(rangeM, surgeMps: 1.0, eastM: eastM);
        var progress = Running(elapsedSeconds, closestRangeM);

        var outcome = Docking.Advance(
            DisplacementHull, plan, progress, state, Dt, isApproachClear, hasPositionFix);

        if (expected == DockingAbortReason.None)
        {
            outcome.HasAborted.Should().BeFalse(
                "an approach still closing on the corridor entry is doing what that stage is for");
            outcome.Progress.IsActive.Should().BeTrue();
            return;
        }

        outcome.HasAborted.Should().BeTrue();
        outcome.Progress.Phase.Should().Be(DockingPhase.Aborted);
        outcome.Progress.AbortReason.Should().Be(expected);
        outcome.HasMoored.Should().BeFalse();

        Docking.ReasonCode(expected).Should().NotBe(
            "none", "an operator has to be told which of these happened, by name");

        outcome.Setpoint.Should().Be(SurfaceSetpoint.Drift, "an abort stops the propeller");
        outcome.SpeedLimitMps.Should().Be(0.0);

        var afterwards = Docking.Advance(
            DisplacementHull, plan, outcome.Progress, state, Dt, true, true);

        afterwards.Progress.Should().Be(
            outcome.Progress, "an abandoned operation is inert, not re-entered on the next step");
        afterwards.Setpoint.Should().Be(SurfaceSetpoint.Drift);
    }

    /// <summary>An approach whose clock runs out is abandoned exactly at its own time budget.</summary>
    /// <remarks>
    /// The budget is derived from the geometry — three times the run at corridor speed, floored at
    /// a minute — so a long approach is not abandoned halfway and a short one is not left running
    /// for minutes. Asserting against the plan's own figure rather than a literal keeps the
    /// documented budget and the enforced one the same one.
    /// </remarks>
    [Fact]
    public void A_Berthing_Approach_Times_Out_At_Its_Own_Derived_Budget()
    {
        var plan = BerthingPlan();
        var state = OnTheCentreline(25.0, surgeMps: 1.0);

        plan.TimeoutSeconds.Should().BeApproximately(
            3.0 * BerthingEntryM / plan.CorridorSpeedMps, 1e-9);

        var justInside = Docking.Advance(
            DisplacementHull,
            plan,
            Running(plan.TimeoutSeconds - Dt, double.PositiveInfinity),
            state,
            Dt / 2.0,
            isApproachClear: true,
            hasPositionFix: true);

        justInside.HasAborted.Should().BeFalse("the budget has not been spent yet");

        var justPast = Docking.Advance(
            DisplacementHull,
            plan,
            Running(plan.TimeoutSeconds, double.PositiveInfinity),
            state,
            Dt,
            isApproachClear: true,
            hasPositionFix: true);

        justPast.HasAborted.Should().BeTrue();
        justPast.Progress.AbortReason.Should().Be(DockingAbortReason.Timeout);
    }

    // ─── Berthing, integrated ───────────────────────────────────────────────

    /// <summary>A berthing approach runs its stages down the corridor and reaches the terminal pose.</summary>
    /// <remarks>
    /// The whole operation end to end: begun once, flown inside its corridor, secured at a pose
    /// rather than near a point, and announced once at each end. A secured vessel is also the one
    /// thing that can be told to leave, so <c>undock</c> lands here and nowhere else.
    /// </remarks>
    [Fact]
    public void A_Berthing_Approach_Reaches_The_Terminal_Pose_And_Only_Then_Reports_A_Berth()
    {
        var berth = Vector3.Zero;
        var entry = new Vector3(0f, 0f, (float)DockRunM);
        var rig = Rig(new Sea(), DisplacementHull, North, entry);

        rig.Asset.Apply(Command(AssetCommandKind.Dock, berth)).IsAccepted.Should().BeTrue();

        int steps = rig.RunUntil(Docking.MooredCode, MaxApproachSteps);

        steps.Should().BeLessThan(
            MaxApproachSteps, "the approach must berth inside its own time budget, not time out");

        rig.Log.Should().ContainSingle(e => e.Code == Docking.StartedCode);
        rig.Log.Should().ContainSingle(e => e.Code == Docking.MooredCode);
        rig.Log.Should().NotContain(e => e.Code == Docking.AbortedCode);

        var state = rig.Capture();
        var surface = SurfaceState(state);
        var plan = DockingPlan.For(DisplacementHull, entry, berth);

        Planar(rig.Asset.PositionEus, berth).Should().BeLessThanOrEqualTo(plan.TerminalToleranceM);
        Math.Abs(AngleDelta(surface.HeadingRad, plan.BerthHeadingRad))
            .Should().BeLessThanOrEqualTo(plan.TerminalHeadingToleranceRad);
        surface.SpeedThroughWaterMps.Should().BeLessThanOrEqualTo(plan.TerminalSpeedMps);

        state.Mode.Should().Be("moored");
        state.OperationalState.Should().Be(
            OperationalState.Standby, "a secured vessel is the one that can be told to leave");
        state.Mission.Should().BeNull("the approach is over, so nothing is being worked on");

        rig.Asset.Apply(Command(AssetCommandKind.Undock)).IsAccepted.Should().BeTrue();
    }

    /// <summary>A plain transit to the berth position never reports the vessel as docked.</summary>
    /// <remarks>
    /// The same point, reached by the command that is <em>not</em> a berthing approach. It
    /// arrives, it announces its arrival, and nothing about it is a berth: no approach was begun,
    /// no pose was checked, nothing moored, and <c>undock</c> refuses because there is nothing to
    /// leave. That refusal is a fact about this moment rather than about the build — dock the
    /// vessel properly and the same command lands.
    /// </remarks>
    [Fact]
    public void A_Plain_Transit_To_The_Berth_Position_Never_Reports_The_Dock_As_Complete()
    {
        var berth = Vector3.Zero;
        var rig = Rig(new Sea(), DisplacementHull, North, new Vector3(0f, 0f, (float)DockRunM));

        rig.Asset.Apply(Command(AssetCommandKind.GoTo, berth)).IsAccepted.Should().BeTrue();

        int steps = rig.RunUntil(SurfaceAsset.TargetReachedCode, MaxApproachSteps);

        steps.Should().BeLessThan(MaxApproachSteps, "the transit has to actually arrive");
        rig.Log.Should().ContainSingle(e => e.Code == SurfaceAsset.TargetReachedCode);
        rig.Log.Should().NotContain(e => e.Code == Docking.StartedCode);
        rig.Log.Should().NotContain(
            e => e.Code == Docking.MooredCode,
            "only the berthing machine can moor a vessel, however close a transit stops");

        var state = rig.Capture();

        state.Mode.Should().Be("idle");
        state.OperationalState.Should().Be(
            OperationalState.Ready, "Standby is reserved for a vessel actually secured at a berth");
        state.Mission.Should().BeNull();

        var undock = rig.Asset.Apply(Command(AssetCommandKind.Undock));

        undock.IsAccepted.Should().BeFalse();
        undock.Reason.Should().Be(Docking.NotDockedReason);
    }

    /// <summary>An aborted approach leaves the vessel stopped, unfaulted and fully commandable.</summary>
    /// <remarks>
    /// The abort is triggered the only way this simulation can trigger one on a live vessel: the
    /// water it is in stops giving it a position fix. Everything after that is the recovery
    /// contract — the operational state stays inside the policy that permits retasking, no fault
    /// is latched, and every command an operator would reach for is accepted <em>while the fix is
    /// still missing</em>. A vessel that answered nothing here would not even stay where it was
    /// abandoned.
    /// </remarks>
    [Fact]
    public void An_Aborted_Approach_Leaves_The_Vessel_Safe_And_Fully_Commandable()
    {
        var sea = new Sea();
        var rig = Rig(sea, DisplacementHull, North, new Vector3(0f, 0f, (float)DockRunM));

        rig.Asset.Apply(Command(AssetCommandKind.Dock, Vector3.Zero)).IsAccepted.Should().BeTrue();
        rig.Run(UnderWaySteps);
        rig.Log.Should().ContainSingle(e => e.Code == Docking.StartedCode);

        sea.IsPositionDenied = true;
        rig.Run(2);

        var aborted = rig.Log.Should().ContainSingle(e => e.Code == Docking.AbortedCode).Which;

        aborted.Message.Should().Contain(
            Docking.ReasonCode(DockingAbortReason.PositionLost),
            "an abort names its own reason in the vocabulary the rest of the domain uses");
        aborted.Severity.Should().Be(AssetEventSeverity.Warning);

        // Left alone, the propeller really is stopped: the abandoned approach does not keep driving.
        rig.Run(DriftSteps);

        var state = rig.Capture();

        SurfaceState(state).SpeedThroughWaterMps.Should().BeLessThan(0.05);
        state.Health.Overall.Should().Be(
            ComponentHealthStatus.Nominal, "an abandoned approach is not a fault in the vessel");
        state.OperationalState.Should().NotBe(OperationalState.Faulted);
        state.OperationalState.Should().NotBe(OperationalState.Emergency);

        CommandCatalog.All
            .Should().ContainSingle(d => d.Kind == CommandKinds.TransitTo).Which
            .PermitsState(state.OperationalState).Should().BeTrue(
                "the published state has to be one the commands that recover the vessel are "
                + "allowed in — a fault here would refuse exactly those commands");

        rig.Log.Should().ContainSingle(
            e => e.Code == Docking.AbortedCode, "the abort is an edge, not a level");

        var undock = rig.Asset.Apply(Command(AssetCommandKind.Undock));
        undock.IsAccepted.Should().BeFalse("an abandoned approach never secured anything");
        undock.Reason.Should().Be(Docking.NotDockedReason);

        // Still no position fix, and still every command an operator would reach for.
        rig.Asset.Apply(Command(AssetCommandKind.Hold)).IsAccepted.Should().BeTrue();
        rig.Asset.Apply(Command(AssetCommandKind.ResumeAutonomy)).IsAccepted.Should().BeTrue();
        rig.Asset.Apply(Command(AssetCommandKind.TransitTo, new Vector3(0f, 0f, 200f)))
            .IsAccepted.Should().BeTrue();
        rig.Asset.Apply(Command(AssetCommandKind.Dock, Vector3.Zero)).IsAccepted.Should().BeTrue();
        rig.Asset.Apply(Command(AssetCommandKind.Stop)).IsAccepted.Should().BeTrue();
    }
}
