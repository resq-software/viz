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

/// <summary>
/// The two structured surface manoeuvres — holding a station and securing to a berth — and the
/// four ways each of them has to stay honest with an operator.
/// </summary>
/// <remarks>
/// Station keeping and docking are where the surface domain stops resembling the other two. A
/// multirotor asked to hold a point holds it; a hull asked to hold one is in a fight with the
/// water it floats in, and whether it wins depends on a set nobody controls. A rover asked to
/// drive to a point arrives when it is near it; a vessel asked to berth arrives only when it is
/// at a <em>pose</em>, having come down a corridor slowly enough to stop. The cases below are
/// grouped by the four failures those differences invite:
/// <list type="number">
///   <item><description>
///     <b>A hold that fails silently.</b> The interesting states are the ones between "holding"
///     and "not holding": saturated while still on station, and degraded because the vessel has
///     stopped knowing where it is. Both have to reach an operator with the drift they are losing
///     to and the authority they have left, not as a position error that starts growing later.
///   </description></item>
///   <item><description>
///     <b>An advertised command that is always refused.</b> <c>stationKeep</c> must never be
///     offered to a hull that cannot hold one, and <c>hold</c> — the domain-neutral "stop working
///     the mission" — must never require the capability, because the assets that most need it are
///     exactly the ones that cannot pin a position.
///   </description></item>
///   <item><description>
///     <b>A dock that is really a transit.</b> Mooring needs range, heading and speed inside their
///     tolerances at once, along a corridor, inside a time budget. A plain <c>goTo</c> to the same
///     point satisfies none of that and must never be reported as having berthed.
///   </description></item>
///   <item><description>
///     <b>A state that cannot be left.</b> An aborted approach, a saturated hold and a latched
///     emergency stop all have to leave a vessel that still accepts the commands which recover it
///     — and an all-stop on a displacement hull must never be published as the vessel being
///     stationary, because it is not: it drifts.
///   </description></item>
/// </list>
/// <para>
/// Deterministic by construction: a fixed 60 Hz timestep, a seeded generator, literal timestamps
/// derived from a fixed epoch, and an analytic sea of constant depth, set and wind. No sleeps, no
/// ambient clock, and no assertion whose expectation was copied out of a passing run — every
/// figure is derived from the profile or from the plan that produced it.
/// </para>
/// </remarks>
public sealed partial class StationKeepDockTests
{
    // ─── The station-keeping law: bands ─────────────────────────────────────

    /// <summary>
    /// A hold reports <see cref="StationKeepPhase.InsideRadius"/> on station and
    /// <see cref="StationKeepPhase.Correcting"/> once it is pushed outside the tolerance radius.
    /// </summary>
    /// <remarks>
    /// Correcting is deliberately not a degraded state: closing on a station is the hold working,
    /// and reporting it as a failure would have an operator retasking a vessel that is doing
    /// exactly what it was told.
    /// </remarks>
    [Fact]
    public void A_Hold_Reports_Inside_The_Radius_And_Correcting_Once_It_Is_Pushed_Out()
    {
        var goal = StationKeepGoal.For(HoldingHull, Vector3.Zero);

        goal.ToleranceRadiusM.Should().BeApproximately(
            HoldingHull.LengthM, 1e-12, "a station is described in ship lengths");

        var onStation = Evaluate(goal, At(0.0, 0.0), ModerateCurrentMps);

        onStation.Phase.Should().Be(StationKeepPhase.InsideRadius);
        onStation.IsOnStation.Should().BeTrue();
        onStation.IsDegraded.Should().BeFalse();
        onStation.DegradedReason.Should().BeNull();
        onStation.PositionErrorM.Should().BeApproximately(0.0, 1e-12);

        double pushedM = goal.ToleranceRadiusM + 5.0;
        var pushed = Evaluate(goal, At(pushedM, 0.0), ModerateCurrentMps);

        pushed.Phase.Should().Be(StationKeepPhase.Correcting);
        pushed.IsOnStation.Should().BeFalse();
        pushed.IsDegraded.Should().BeFalse(
            "closing on a station is the hold working, not the hold failing");
        pushed.PositionErrorM.Should().BeApproximately(pushedM, 1e-9);
        pushed.RemainingAuthorityFraction.Should().BeGreaterThan(
            0.0, "a moderate set leaves effort in hand");
        pushed.Setpoint.SurgeMps.Should().BeGreaterThan(
            onStation.Setpoint.SurgeMps, "being off station adds a closure demand to the set");
    }

    /// <summary>
    /// A set beyond the hold's permitted effort reports <see cref="StationKeepPhase.Saturated"/>
    /// while the vessel is still exactly on station, and publishes the drift it is losing to and
    /// the authority it has left.
    /// </summary>
    /// <remarks>
    /// The whole point of the band. A hold that only reported a position error would tell an
    /// operator nothing until the vessel had already left, whereas saturation fires while it is
    /// still where they put it and there is thrust in hand to act on the warning. Silence here —
    /// reporting <see cref="StationKeepPhase.InsideRadius"/> because the error happens to be zero
    /// — is the failure this case exists to catch.
    /// </remarks>
    [Fact]
    public void A_Set_Past_The_Holds_Authority_Reports_Saturated_On_Station_With_Its_Drift()
    {
        var goal = StationKeepGoal.For(HoldingHull, Vector3.Zero);
        var outcome = Evaluate(goal, At(0.0, 0.0), OverwhelmingCurrentMps);

        double expectedDriftMps = CoupledDriftMps(HoldingHull, OverwhelmingCurrentMps);
        double expectedEffortMps = HoldingHull.MaxSpeedMps * goal.MaxEffortFraction;

        outcome.PositionErrorM.Should().BeApproximately(
            0.0, 1e-12,
            "the vessel has not moved off station yet — which is exactly why the warning is useful");
        outcome.Phase.Should().Be(StationKeepPhase.Saturated);
        outcome.IsOnStation.Should().BeFalse();
        outcome.IsDegraded.Should().BeTrue();
        outcome.DegradedReason.Should().Be(StationKeeping.SaturatedReason);

        outcome.DriftSpeedMps.Should().BeApproximately(expectedDriftMps, 1e-6);
        outcome.DriftVelocityEus.X.Should().BeApproximately((float)expectedDriftMps, 1e-4f);
        outcome.DriftVelocityEus.Z.Should().BeApproximately(0f, 1e-6f);
        outcome.DriftDirectionRad.Should().BeApproximately(East, 1e-6);

        outcome.MaxEffortMps.Should().BeApproximately(expectedEffortMps, 1e-12);
        outcome.RemainingAuthorityFraction.Should().Be(
            0.0, "the disturbance has taken every metre per second the hold was allowed");
        outcome.Setpoint.SurgeMps.Should().BeApproximately(
            expectedEffortMps, 1e-9,
            "a saturated hold keeps pushing at best effort rather than giving up the instant it saturates");
    }

    /// <summary>
    /// A hold that loses position quality reports <see cref="StationKeepPhase.Degraded"/> ahead of
    /// saturation, and its loss-of-position policy decides whether it keeps thrusting.
    /// </summary>
    /// <remarks>
    /// Lost position outranks saturation because a hold that does not know where it is cannot
    /// truthfully say how well it is doing. The disturbance is still published either way: an
    /// operator working out where a released vessel has gone needs the set even though the hold
    /// has stopped fighting it.
    /// </remarks>
    [Fact]
    public void A_Hold_That_Loses_Its_Fix_Reports_Degraded_Ahead_Of_Saturation()
    {
        var released = StationKeepGoal.For(
            HoldingHull, Vector3.Zero, lossOfPosition: StationKeepLossOfPosition.ReleaseAndAlert);

        var outcome = Evaluate(released, At(0.0, 0.0), OverwhelmingCurrentMps, hasPositionFix: false);

        outcome.Phase.Should().Be(
            StationKeepPhase.Degraded,
            "the set alone would have saturated this hold, and a hold that has lost its fix cannot "
            + "honestly report on a station it can no longer measure against");
        outcome.DegradedReason.Should().Be(StationKeeping.PositionLostReason);
        outcome.IsDegraded.Should().BeTrue();
        outcome.Setpoint.Should().Be(
            SurfaceSetpoint.Drift, "release-and-alert stops thrusting, and says the vessel is drifting");
        outcome.DriftSpeedMps.Should().BeApproximately(
            CoupledDriftMps(HoldingHull, OverwhelmingCurrentMps), 1e-6,
            "the disturbance is reported even once the hold has released");

        var deadReckoned = Evaluate(
            released with { LossOfPosition = StationKeepLossOfPosition.ContinueDeadReckoned },
            At(0.0, 0.0),
            OverwhelmingCurrentMps,
            hasPositionFix: false);

        deadReckoned.Phase.Should().Be(StationKeepPhase.Degraded);
        deadReckoned.Setpoint.SurgeMps.Should().BeGreaterThan(
            0.0, "continue-dead-reckoned keeps applying the last correction, and still says so");
    }

    // ─── The station-keeping law: heading policies ──────────────────────────

    /// <summary>Each heading policy steers the heading it says it steers.</summary>
    /// <remarks>
    /// A fixed-heading hold points where the operator asked, whatever the water is doing; the
    /// disturbance policies point the bow at where their disturbance comes <em>from</em>, which is
    /// the reciprocal of the direction it sets towards; and a policy whose quantity is degenerate
    /// keeps the heading already held rather than snapping to due north on a zero vector.
    /// <para>
    /// The vessel's own heading is <see cref="LawHeadingRad"/> and is not the answer to any case
    /// except the documented fallback, so a policy that quietly did nothing fails here rather than
    /// looking correct.
    /// </para>
    /// </remarks>
    /// <param name="policy">Heading policy under test.</param>
    /// <param name="currentEastMps">East-setting surface current in metres per second.</param>
    /// <param name="windSouthMps">South-blowing wind in metres per second.</param>
    /// <param name="expectedRad">Heading the law must steer, in radians clockwise from true north.</param>
    [Theory]
    [InlineData(StationKeepHeadingPolicy.FixedHeading, 1.0, 0.0, FixedHeadingRad)]
    [InlineData(StationKeepHeadingPolicy.FixedHeading, 0.0, 2.0, FixedHeadingRad)]
    [InlineData(StationKeepHeadingPolicy.IntoCurrent, 1.0, 0.0, 3.0 * Math.PI / 2.0)]
    [InlineData(StationKeepHeadingPolicy.IntoCurrent, 0.0, 2.0, LawHeadingRad)]
    [InlineData(StationKeepHeadingPolicy.MinimumPower, 1.0, 0.0, 3.0 * Math.PI / 2.0)]
    [InlineData(StationKeepHeadingPolicy.MinimumPower, 0.0, 2.0, 0.0)]
    public void Each_Heading_Policy_Steers_What_It_Says_It_Steers(
        StationKeepHeadingPolicy policy,
        double currentEastMps,
        double windSouthMps,
        double expectedRad)
    {
        var goal = StationKeepGoal.For(
            HoldingHull,
            Vector3.Zero,
            headingPolicy: policy,
            fixedHeadingRad: FixedHeadingRad);

        goal.HeadingPolicy.Should().Be(policy);

        var outcome = Evaluate(goal, At(0.0, 0.0, LawHeadingRad), currentEastMps, windSouthMps);

        outcome.HeadingSetpointRad.Should().BeApproximately(expectedRad, 1e-6);
    }

    // ─── Station keeping, integrated ────────────────────────────────────────

    /// <summary>
    /// A hull that can hold station keeps its position inside the tolerance radius against a
    /// moderate current, stemming the tide rather than being carried by it.
    /// </summary>
    /// <remarks>
    /// The integrated claim behind the band. Speed through water and speed over ground are checked
    /// as the different quantities they are: a vessel holding a station in a set has a healthy log
    /// reading and almost no ground speed, and a model publishing one of them for the other would
    /// report a stationary vessel making four knots — the same class of error the air domain
    /// shipped with airspeed and ground speed inverted.
    /// </remarks>
    [Fact]
    public void A_Capable_Hull_Holds_Its_Station_Inside_The_Tolerance_Radius_Against_A_Set()
    {
        var rig = Rig(
            new Sea(currentEastMps: ModerateCurrentMps), HoldingHull, West, declareStationKeep: true);

        Advertised(rig.Descriptor).Should().Contain(
            CommandKinds.StationKeep, "a hull that can hold a station is offered the command");

        var station = rig.Asset.PositionEus;
        rig.Asset.Apply(Command(AssetCommandKind.StationKeep)).IsAccepted.Should().BeTrue();

        double worstErrorM = 0.0;

        for (int i = 0; i < HoldSteps; i++)
        {
            rig.Step();
            worstErrorM = Math.Max(worstErrorM, Planar(rig.Asset.PositionEus, station));
        }

        var state = rig.Capture();
        var surface = SurfaceState(state);
        var hold = HoldState(surface);

        hold.IsEngaged.Should().BeTrue();
        hold.IsDegraded.Should().BeFalse();
        hold.DegradedReason.Should().BeNull();
        hold.HeadingPolicy.Should().Be(StationKeepHeadingPolicy.MinimumPower);
        hold.ToleranceRadiusM.Should().BeApproximately(HoldingHull.LengthM, 1e-12);
        hold.HeadingSetpointRad.Should().BeApproximately(
            West, 1e-6, "the cheapest attitude puts the bow into the dominant set");

        worstErrorM.Should().BeLessThan(
            hold.ToleranceRadiusM,
            "the hold never left its tolerance radius, so it never had to report Correcting");
        hold.PositionErrorM.Should().BeLessThan(1.0, "sixty seconds is ten surge time constants");
        hold.PositionErrorM.Should().BeApproximately(
            Planar(rig.Asset.PositionEus, station), 1e-6,
            "the published error and the published position have to describe the same vessel");

        surface.SpeedOverGroundMps.Should().BeLessThan(
            0.1, "the vessel is holding a fixed point of the seabed");
        surface.SpeedThroughWaterMps.Should().BeApproximately(
            CoupledDriftMps(HoldingHull, ModerateCurrentMps), 0.02,
            "it is stemming the tide at exactly the set it is cancelling — the log reads what the "
            + "ground track does not");

        state.OperationalState.Should().Be(OperationalState.Holding);
        state.Mode.Should().Be("station-keep");
        state.Health.Overall.Should().Be(ComponentHealthStatus.Nominal);

        rig.Log.Should().ContainSingle(
            e => e.Code == StationKeeping.EngagedCode,
            "engagement is an edge, raised once, not sixty times a second");
        rig.Log.Should().NotContain(e => e.Code == StationKeeping.SaturatedCode);
        rig.Log.Should().NotContain(e => e.Code == StationKeeping.DegradedCode);
    }

    /// <summary>
    /// A hold the set overwhelms says so — in its published state, in its health and once as an
    /// event — and still accepts every command that would recover the vessel.
    /// </summary>
    /// <remarks>
    /// Two failures in one case. The first is silence: a hold that cannot be maintained must not
    /// keep reporting itself nominal. The second matters more — a vessel whose actuators have
    /// saturated must not become one that refuses the commands which get it out, because unlike a
    /// bogged rover it does not stay where it was lost.
    /// </remarks>
    [Fact]
    public void A_Saturated_Hold_Publishes_Its_Failure_And_Stays_Commandable()
    {
        var rig = Rig(
            new Sea(currentEastMps: OverwhelmingCurrentMps), HoldingHull, West,
            declareStationKeep: true);

        rig.Asset.Apply(Command(AssetCommandKind.StationKeep)).IsAccepted.Should().BeTrue();
        rig.Run(UnderWaySteps);

        var state = rig.Capture();
        var surface = SurfaceState(state);
        var hold = HoldState(surface);

        hold.IsEngaged.Should().BeTrue();
        hold.IsDegraded.Should().BeTrue();
        hold.DegradedReason.Should().Be(StationKeeping.SaturatedReason);

        state.Health.Overall.Should().Be(ComponentHealthStatus.Warning);
        state.Health.Faults.Should().Contain(
            f => f.Code == "STATION_KEEP_DEGRADED",
            "a hold losing its fight is a named fault, not a number to be noticed");
        state.Health.Components.Should().Contain(
            c => c.Component == "propulsion.stationKeeping" && c.Detail != null,
            "the remaining authority and the drift it is losing to travel together in the detail");

        surface.CurrentSpeedMps.Should().BeApproximately(
            OverwhelmingCurrentMps, 1e-3, "the current is published as the environment sampled it");
        surface.PositionUncertaintyGrowthMps.Should().BeApproximately(
            CoupledDriftMps(HoldingHull, OverwhelmingCurrentMps), 1e-3,
            "what the hull makes of that current is a different number, and it is the one an "
            + "advisory search radius is built from");

        rig.Log.Should().ContainSingle(
            e => e.Code == StationKeeping.SaturatedCode, "saturation is an edge, raised once");

        // The trap this case exists for: nothing above may have taken the controls away.
        rig.Asset.Apply(Command(AssetCommandKind.Hold)).IsAccepted.Should().BeTrue();
        rig.Asset.Apply(Command(AssetCommandKind.ResumeAutonomy)).IsAccepted.Should().BeTrue();
        rig.Asset.Apply(Command(AssetCommandKind.TransitTo, new Vector3(0f, 0f, -300f)))
            .IsAccepted.Should().BeTrue();
        rig.Asset.Apply(Command(AssetCommandKind.Stop)).IsAccepted.Should().BeTrue();
    }

    // ─── Capability: what may be offered, and to whom ───────────────────────

    /// <summary>
    /// <c>stationKeep</c> is never advertised to a hull that cannot hold one, and is refused with a
    /// machine-readable reason and no side effects if it arrives anyway.
    /// </summary>
    /// <remarks>
    /// A capability report is a promise. The shipped displacement hull declares no
    /// <see cref="AssetCapability.StationKeep"/> precisely because one screw and one rudder cannot
    /// pin a spot against a set, so the command is withheld and refused by the same fact — the
    /// pair that has to stay true together. Accepting "wait here" and then drifting away from it
    /// would be worse than saying no.
    /// </remarks>
    [Fact]
    public void StationKeep_Is_Never_Advertised_To_A_Hull_That_Cannot_Hold_One()
    {
        var rig = Rig(new Sea(currentEastMps: ModerateCurrentMps));

        StationKeeping.IsSupportedBy(DisplacementHull).Should().BeFalse();
        rig.Descriptor.Capabilities.Should().NotHaveFlag(AssetCapability.StationKeep);
        Advertised(rig.Descriptor).Should().NotContain(CommandKinds.StationKeep);

        var result = rig.Asset.Apply(Command(AssetCommandKind.StationKeep));

        result.IsAccepted.Should().BeFalse();
        result.Reason.Should().Be(
            "capability.missing", "a refusal carries a stable token, never prose");

        // Side-effect free: a refused hold leaves behind neither a station nor a mode change.
        rig.Run(60);
        var state = rig.Capture();

        SurfaceState(state).StationKeep.Should().BeNull();
        state.Mode.Should().Be("idle");
        rig.Log.Should().NotContain(e => e.Code == StationKeeping.EngagedCode);
    }

    /// <summary>A descriptor that wrongly declares station keeping is still refused by the hull.</summary>
    /// <remarks>
    /// The second gate. It is unreachable while the capability mask and the profile agree, and it
    /// exists for the day they stop agreeing: the refusal names the hull rather than the
    /// declaration, so the diagnosis points at the profile that cannot do it.
    /// </remarks>
    [Fact]
    public void A_Descriptor_That_Wrongly_Declares_Station_Keeping_Is_Still_Refused_By_The_Hull()
    {
        var rig = Rig(new Sea(), DisplacementHull, declareStationKeep: true);

        var result = rig.Asset.Apply(Command(AssetCommandKind.StationKeep));

        result.IsAccepted.Should().BeFalse();
        result.Reason.Should().Be(StationKeeping.UnsupportedReason);

        rig.Run(60);
        SurfaceState(rig.Capture()).StationKeep.Should().BeNull();
    }

    /// <summary>
    /// <c>hold</c> works without a station-keeping capability, and the state it publishes says the
    /// vessel is drifting rather than calling the result a hold that is somehow working.
    /// </summary>
    /// <remarks>
    /// Hold is the domain-neutral "stop working the mission and stay safe", and the assets that
    /// most need it are exactly the ones that cannot pin a position — requiring the capability
    /// would make it unissuable to them. The honesty half matters as much: a hull satisfying hold
    /// by stopping its propeller is <em>moving</em>, and the published state has to carry that.
    /// </remarks>
    [Fact]
    public void Hold_Works_Without_A_Station_Keep_Capability_And_Reports_The_Drift_It_Causes()
    {
        var rig = Rig(new Sea(currentEastMps: ModerateCurrentMps));

        Advertised(rig.Descriptor).Should().Contain(
            CommandKinds.Hold, "hold is ungated, and the executor agrees with the catalog");

        rig.Asset.Apply(Command(AssetCommandKind.Hold)).IsAccepted.Should().BeTrue();

        var start = rig.Asset.PositionEus;
        rig.Run(UnderWaySteps);

        var state = rig.Capture();
        var surface = SurfaceState(state);
        double expectedDriftMps = CoupledDriftMps(DisplacementHull, ModerateCurrentMps);

        state.Mode.Should().Be("hold");
        state.OperationalState.Should().Be(OperationalState.Holding);

        surface.StationKeep.Should().BeNull(
            "a hull that cannot pin a spot must not publish a station it is maintaining");
        surface.LinkLossBehavior.Should().Be(LinkLossBehavior.DriftAndAlert);
        surface.SpeedOverGroundMps.Should().BeApproximately(expectedDriftMps, 0.01);
        surface.PositionUncertaintyGrowthMps.Should().BeApproximately(expectedDriftMps, 0.01);

        Planar(rig.Asset.PositionEus, start).Should().BeGreaterThan(
            1.0, "ten seconds of set is metres of ground, and the vessel is 'holding'");

        rig.Log.Should().ContainSingle(
            e => e.Code == SurfaceAsset.DriftingCode,
            "the advisory is latched on the transition, not raised on every tick");
    }

    // ─── An all-stop that does not stop the vessel ──────────────────────────

    /// <summary>
    /// An emergency stop on a displacement hull never publishes the vessel as stationary while it
    /// is in fact drifting with the current.
    /// </summary>
    /// <remarks>
    /// <b>The lie this domain exists to avoid.</b> An all-stop stops the propeller; it does not
    /// stop the vessel, which carries its way off and then moves with the water for as long as
    /// nobody intervenes. Every published quantity has to say so: the mode is
    /// <c>emergency-stop</c> rather than anything reading as stopped, the ground speed goes on
    /// reporting the set, the uncertainty growth never settles, and no station is claimed. The two
    /// speeds are asserted apart — the log reads nothing while the ground track reads the whole
    /// drift — because collapsing them is exactly how "stopped" gets published for a hull two
    /// hundred metres down the tide.
    /// <para>
    /// The recovery half travels with it: the latch refuses propulsion, and <c>stop</c> — which
    /// the catalog permits in every operational state — always releases it.
    /// </para>
    /// </remarks>
    [Fact]
    public void An_Emergency_Stop_Never_Claims_A_Drifting_Hull_Is_Stationary()
    {
        var rig = Rig(new Sea(currentEastMps: ModerateCurrentMps));
        var passage = new Vector3(0f, 0f, -400f);

        rig.Asset.Apply(Command(AssetCommandKind.TransitTo, passage)).IsAccepted.Should().BeTrue();
        rig.Run(UnderWaySteps);

        rig.Asset.Apply(Command(AssetCommandKind.EmergencyStop)).IsAccepted.Should().BeTrue();
        rig.Asset.IsEmergencyStopped.Should().BeTrue();

        var stoppedAt = rig.Asset.PositionEus;
        rig.Run(DriftSteps);

        var state = rig.Capture();
        var surface = SurfaceState(state);
        double expectedDriftMps = CoupledDriftMps(DisplacementHull, ModerateCurrentMps);

        state.Mode.Should().Be("emergency-stop", "the token must not read as 'stopped'");
        state.OperationalState.Should().Be(OperationalState.Emergency);
        state.OperationalState.Should().NotBe(
            OperationalState.Standby, "Standby is a secured vessel, and this one is going somewhere");

        surface.SpeedThroughWaterMps.Should().BeLessThan(
            0.05, "thirty seconds is five surge time constants: the way is off");
        surface.SpeedOverGroundMps.Should().BeApproximately(
            expectedDriftMps, 0.02,
            "and yet it is still making good the set — the two speeds are different quantities and "
            + "both are published");
        surface.PositionUncertaintyGrowthMps.Should().BeApproximately(expectedDriftMps, 0.02);
        surface.StationKeep.Should().BeNull(
            "a hull that cannot hold a station does not claim to be holding one after an all-stop");

        CoordinateFrames.SpeedOverGround(state.Twist.Linear).Should().BeApproximately(
            surface.SpeedOverGroundMps, 1e-3,
            "the twist and the domain speed are read off the same realised track");

        Planar(rig.Asset.PositionEus, stoppedAt).Should().BeGreaterThan(
            10.0, "the vessel is metres downstream of where the stop was issued");

        rig.Log.Should().ContainSingle(e => e.Code == EmergencyStopCode);
        rig.Log.Should().ContainSingle(
            e => e.Code == SurfaceAsset.DriftingCode,
            "an operator is told in words, once, that the vessel is moving with nothing driving it");

        // The latch refuses propulsion, and the release is always reachable.
        var refused = rig.Asset.Apply(Command(AssetCommandKind.TransitTo, passage));
        refused.IsAccepted.Should().BeFalse();
        refused.Reason.Should().Be("asset.emergencyStopped");

        rig.Asset.Apply(Command(AssetCommandKind.Stop)).IsAccepted.Should().BeTrue();
        rig.Asset.IsEmergencyStopped.Should().BeFalse();
        rig.Asset.Apply(Command(AssetCommandKind.TransitTo, passage)).IsAccepted.Should().BeTrue();
    }
}
