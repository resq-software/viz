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

// The guidance half of SurfaceNavigator: the control laws that turn a target, a course, a
// station or a berth into one setpoint. Split from the command half so a change to what an
// operator can ask for cannot silently alter how the vessel is steered; the type's summary
// lives on the primary declaration in SurfaceNavigator.cs.
public sealed partial class SurfaceNavigator
{
    /// <summary>Produces the setpoint for one step, and reports any transition it made.</summary>
    /// <remarks>
    /// Order of precedence, and every step of it matters:
    /// <list type="number">
    ///   <item><description>
    ///     A latched emergency stop, which the policy alone decides the behaviour of.
    ///   </description></item>
    ///   <item><description>
    ///     A settled mode — idle or blocked — stops the propeller and considers nothing else.
    ///   </description></item>
    ///   <item><description>
    ///     A hold or a station keep, which run the same law: a hull that can hold a station
    ///     holds it, and a hull that cannot drifts and says so.
    ///   </description></item>
    ///   <item><description>
    ///     A berthing approach, <em>before</em> the generic look-ahead refusal, so obstructed
    ///     water reaches the operator as a named docking abort rather than as an anonymous
    ///     block. The approach's own machine owns that decision.
    ///   </description></item>
    ///   <item><description>
    ///     Non-navigable water ahead latches <see cref="SurfaceGuidanceMode.Blocked"/> — unless
    ///     the vessel is <em>already</em> aground, where every direction out starts on refused
    ///     water and a look-ahead refusal would strand it. Recovering an aground hull is
    ///     <see cref="WaterConstraints.ResolveMotion"/>'s job, and it only ever permits a move
    ///     towards deeper water.
    ///   </description></item>
    ///   <item><description>Otherwise the mode's own control law runs.</description></item>
    /// </list>
    /// Every commanded speed is clamped to <see cref="SurfaceGuidanceInput.SpeedCeilingMps"/> on
    /// the way out, so the setpoint handed to the motion model is one the water actually permits.
    /// The model clamps again, but a request that was never honest is far harder to debug than
    /// one that was.
    /// </remarks>
    /// <param name="state">Pose and body velocities at the start of the step.</param>
    /// <param name="input">Speed ceiling, resolved velocities, disturbance and the look-ahead verdict.</param>
    /// <returns>The setpoint to integrate, and any transition this call made.</returns>
    public SurfaceGuidanceOutcome Sample(
        in SurfaceMotionState state, in SurfaceGuidanceInput input)
    {
        // Cleared on entry so no path out of this method can leave it latched from a previous
        // step: only the course-hold law sets it, and a vessel that has left that law is no
        // longer being held off a course it asked for.
        IsCourseUnreachable = false;

        if (Mode == SurfaceGuidanceMode.EmergencyStopped)
        {
            RemainingDistanceM = 0.0;
            return Outcome(HoldingSetpoint(in state, in input));
        }

        if (Mode is SurfaceGuidanceMode.Idle or SurfaceGuidanceMode.Blocked)
        {
            // Idle is where a moored vessel sits, and Idle answers Drift — so this is the one
            // branch in which a mooring claim can quietly stop being true.
            ReleaseBerthIfAdrift(in state);

            RemainingDistanceM = _hasTarget ? PlanarDistanceTo(in state) : 0.0;
            StationKeepOutcome = StationKeepOutcome.Disengaged;
            return Outcome(SurfaceSetpoint.Drift);
        }

        if (Mode is SurfaceGuidanceMode.Holding or SurfaceGuidanceMode.StationKeeping)
        {
            RemainingDistanceM = _hasTarget ? PlanarDistanceTo(in state) : 0.0;
            return Outcome(HoldingSetpoint(in state, in input));
        }

        StationKeepOutcome = StationKeepOutcome.Disengaged;

        if (Mode == SurfaceGuidanceMode.Docking && _dockingPlan is { } plan)
        {
            return DockingOutcomeFor(plan, in state, in input);
        }

        if (input.AheadClass == WaterNavigability.Blocked && input.IsHereNavigable)
        {
            RemainingDistanceM = _hasTarget ? PlanarDistanceTo(in state) : 0.0;
            ClearTask();
            BlockingReason = input.AheadReason;
            Mode = SurfaceGuidanceMode.Blocked;
            return Outcome(SurfaceSetpoint.Drift, hasBecomeBlocked: true);
        }

        return Mode == SurfaceGuidanceMode.Steering
            ? CourseOutcome(in state, in input)
            : TransitOutcome(in state, in input);
    }

    /// <summary>Runs the station-keeping law, or stops the propeller when no station can be held.</summary>
    /// <remarks>
    /// The single site both <c>hold</c> and <c>stationKeep</c> resolve through, and the reason a
    /// hull without the capability is never left without an answer to <c>hold</c>: no goal means
    /// no thrust, which is the safest thing a displacement hull can do and is reported as a
    /// drift rather than as a hold that is somehow working.
    /// </remarks>
    /// <param name="state">Pose and body velocities at the start of the step.</param>
    /// <param name="input">Speed ceiling, resolved velocities and the disturbance.</param>
    /// <returns>The setpoint to integrate.</returns>
    private SurfaceSetpoint HoldingSetpoint(
        in SurfaceMotionState state, in SurfaceGuidanceInput input)
    {
        if (_stationKeep is not { } goal)
        {
            StationKeepOutcome = StationKeepOutcome.Disengaged;
            return SurfaceSetpoint.Drift;
        }

        StationKeepOutcome = StationKeeping.Evaluate(
            _profile,
            goal,
            new StationKeepInput(
                State: state,
                Velocities: input.Velocities,
                PassiveDriftEus: input.PassiveDriftEus,
                WindEus: input.WindEus,
                SpeedCeilingMps: input.SpeedCeilingMps,
                HasPositionFix: input.HasPositionFix));

        // The policy that gives the station up rather than holding it blind. Falling back to a
        // plain hold keeps the vessel commandable and stops the law reporting a station it is no
        // longer trying to hold.
        //
        // Guarded on the mode, and the guard is load-bearing: this method also serves a latched
        // emergency stop, and dropping that into Holding here would silently release a latch
        // nothing had released. A latch may only be left by the command that releases it.
        if (Mode == SurfaceGuidanceMode.StationKeeping
            && StationKeepOutcome.Phase == StationKeepPhase.Degraded
            && goal.LossOfPosition == StationKeepLossOfPosition.DisengageToHold)
        {
            _stationKeep = null;
            Mode = SurfaceGuidanceMode.Holding;
        }

        return StationKeepOutcome.Setpoint;
    }

    /// <summary>Advances the berthing approach by one step and folds its transitions into the mode.</summary>
    /// <param name="plan">Approach being flown.</param>
    /// <param name="state">Pose and body velocities at the start of the step.</param>
    /// <param name="input">Speed ceiling and the look-ahead verdict.</param>
    /// <returns>The setpoint to integrate, and the mode after any completion or abort.</returns>
    private SurfaceGuidanceOutcome DockingOutcomeFor(
        DockingPlan plan, in SurfaceMotionState state, in SurfaceGuidanceInput input)
    {
        bool clear = input.IsTargetNavigable && input.AheadClass != WaterNavigability.Blocked;

        // The passive drift, current and leeway together, because that is the whole of what the
        // water and the air add to the propulsive velocity. Passing nothing here is what left the
        // approach stalling in a head set and being carried through its berth by a fair one.
        var outcome = Docking.Advance(
            _profile,
            plan,
            DockingProgress,
            in state,
            input.DeltaSeconds,
            clear,
            input.HasPositionFix,
            input.PassiveDriftEus);

        DockingProgress = outcome.Progress;
        RemainingDistanceM = outcome.RangeM;

        if (outcome.HasMoored)
        {
            IsDocked = true;
            HasLeftBerthUncommanded = false;

            // Kept because the plan is dropped on the next line and the berth would otherwise be
            // gone: a mooring claim has to stay measurable against something after the approach
            // that made it has finished.
            RememberBerth(plan);

            _dockingPlan = null;
            RemainingDistanceM = 0.0;
            Mode = SurfaceGuidanceMode.Idle;
        }
        else if (outcome.HasAborted)
        {
            // An abort leaves a commandable vessel and nothing else: no latch, no fault, no
            // refusal. The reason is kept so the asset can name it once, on the transition.
            DockingAbortReason = outcome.Progress.AbortReason;
            IsDocked = false;
            _dockingPlan = null;
            RemainingDistanceM = 0.0;
            Mode = SurfaceGuidanceMode.Idle;
        }

        // The stage ceilings cap the closure wanted over the ground, inside Docking.Advance; this
        // clamps the throttle through the water to the water's own ceiling, because a berthing
        // approach through a no-wake zone or thin water obeys both.
        return Outcome(Clamped(outcome.Setpoint, input.SpeedCeilingMps));
    }

    /// <summary>Runs the autonomous transit law against the assigned position.</summary>
    /// <param name="state">Pose and body velocities at the start of the step.</param>
    /// <param name="input">Speed ceiling and resolved velocities.</param>
    /// <returns>The setpoint, and the arrival transition when this call completed the target.</returns>
    private SurfaceGuidanceOutcome TransitOutcome(
        in SurfaceMotionState state, in SurfaceGuidanceInput input)
    {
        if (!_hasTarget)
        {
            RemainingDistanceM = 0.0;
            Mode = SurfaceGuidanceMode.Idle;
            return Outcome(SurfaceSetpoint.Drift);
        }

        double distance = PlanarDistanceTo(in state);
        RemainingDistanceM = distance;

        if (distance <= ArrivalToleranceM)
        {
            ClearTask();
            Mode = SurfaceGuidanceMode.Idle;
            return Outcome(SurfaceSetpoint.Drift, hasReachedTarget: true);
        }

        var toTarget = new Vector3(
            (float)(_targetEus.X - state.EastM), 0f, (float)(_targetEus.Z - state.SouthM));

        double bearing = CoordinateFrames.BearingFromEusVector(toTarget, state.HeadingRad);

        double error = ShortestTurnRad(bearing, state.HeadingRad);

        // The exact coast distance of a first-order surge response: cutting the throttle from
        // v covers v * tau_u. Inverted, it is the fastest speed from which this hull can still
        // stop inside its arrival tolerance without going astern.
        double coast = Math.Max(0.0, distance - ArrivalToleranceM) / _profile.SurgeTimeConstantSec;
        double available = Math.Min(_cruiseSpeedMps, input.SpeedCeilingMps);

        // The set has to be taken out of the speed command, and this is the only law that does
        // it. `coast` is a closure rate OVER THE GROUND, but SurfaceSetpoint.SurgeMps is
        // water-relative: the drift is added downstream, in the same step, by the integrator.
        // Commanding the closure rate as surge therefore under-delivers by exactly the set's
        // component along the track, and the vessel settles where the two balance — at
        // ArrivalToleranceM + tau_u * setAlongTrack, short of its target, with way on and
        // nothing left to reduce the range. That is a permanent stall: `distance` stops
        // falling, so `coast` stops falling, so the surge command never changes again.
        //
        // Subtracting it is the speed-axis counterpart of the crab angle a line-of-sight law
        // takes out of the heading. The heading needs no equivalent here because YawFor closes
        // on the live bearing to the target and so absorbs the cross-track component already;
        // it is only the along-track component that no other term accounts for.
        double setAlongTrack = AlongTrackComponent(input.PassiveDriftEus, toTarget);
        double required = coast - setAlongTrack;

        // A set that no throttle setting can stem. Not the same as a saturated command: this is
        // the case where the best achievable closure is zero or negative, so the range can only
        // grow. Reporting it is the whole point — the alternative, which is what shipped, is a
        // vessel that holds station on the spot forever with mode `transit` and execution
        // `Executing`, and an operator with no way to tell that from a long passage.
        if (available + setAlongTrack <= MinClosureRateMps)
        {
            ClearTask();
            BlockingReason = WaterBlockReason.SetExceedsPropulsion;
            Mode = SurfaceGuidanceMode.Blocked;
            return Outcome(SurfaceSetpoint.Drift, hasBecomeBlocked: true);
        }

        double speed = Math.Min(available, Math.Max(0.0, required));
        double alignment = Math.Max(MinManoeuvreSpeedFraction, Math.Cos(error));

        return Outcome(new SurfaceSetpoint(speed * alignment, YawFor(error)));
    }

    /// <summary>Component of a scene-frame velocity along a track, in metres per second.</summary>
    /// <remarks>
    /// Positive when the velocity carries the vessel toward the far end of <paramref name="track"/>,
    /// negative when it sets the vessel back down it. A degenerate track contributes nothing
    /// rather than a NaN: a zero-length track means the vessel is on its target and the caller
    /// has already returned.
    /// </remarks>
    /// <param name="velocityEus">Velocity in the scene frame, in metres per second.</param>
    /// <param name="track">Vector from the vessel to the far end of the leg, in the scene frame.</param>
    /// <returns>The signed along-track component.</returns>
    private static double AlongTrackComponent(Vector3 velocityEus, Vector3 track)
    {
        float length = track.Length();
        if (length <= float.Epsilon)
        {
            return 0.0;
        }

        return ((velocityEus.X * track.X) + (velocityEus.Z * track.Z)) / length;
    }

    /// <summary>Runs the course-hold law.</summary>
    /// <param name="state">Pose and body velocities at the start of the step.</param>
    /// <param name="input">Speed ceiling and resolved velocities, read for the course made good.</param>
    /// <returns>The setpoint.</returns>
    private SurfaceGuidanceOutcome CourseOutcome(
        in SurfaceMotionState state, in SurfaceGuidanceInput input)
    {
        RemainingDistanceM = 0.0;

        double speed = Math.Min(_cruiseSpeedMps, input.SpeedCeilingMps);
        double steered = ReachableCourseRad(
            _commandedCourseRad, speed, input.PassiveDriftEus, input.Velocities.CourseOverGroundRad);

        // The error is closed against the course actually being made good, not against the
        // heading. With no way on there is no course, and SurfaceVelocities falls the value back
        // to the heading, which is the only sensible thing to steer from at a standstill.
        double error = ShortestTurnRad(steered, input.Velocities.CourseOverGroundRad);

        return Outcome(new SurfaceSetpoint(speed, YawFor(error)));
    }

    /// <summary>The commanded course, or the nearest one the set actually permits.</summary>
    /// <remarks>
    /// Ground velocity is water-relative velocity plus the set, so the reachable ground tracks are
    /// a disc of radius <c>speed</c> centred on the set. While the set is the slower of the two
    /// that disc contains the origin and every bearing is reachable. Once the set is the faster,
    /// the disc no longer contains the origin and the reachable courses collapse to a cone about
    /// the set's own direction, of half-angle
    /// <code>
    ///     asin(speed / driftSpeed)
    /// </code>
    /// A course outside that cone has no fixed point at all, and closing a proportional loop on
    /// it turns the hull forever: the error never changes sign, so the vessel rotates, reports
    /// mode `course` and execution `Executing`, and is measured spinning through seven and a half
    /// revolutions in a quarter of an hour while its health reads `Nominal.`.
    /// <para>
    /// Clamping to the edge of the cone is the honest answer: it is the closest course the vessel
    /// can actually make good, it is stable, and <see cref="IsCourseUnreachable"/> says the
    /// commanded one was refused so an operator is told rather than left watching a pirouette.
    /// </para>
    /// </remarks>
    /// <param name="courseRad">Course the operator asked for, radians clockwise from true north.</param>
    /// <param name="speedMps">Speed through the water the law is permitted to command.</param>
    /// <param name="driftEus">Velocity an unpowered hull makes good here, in the scene frame.</param>
    /// <param name="madeGoodRad">Course currently being made good, used only to break an exact tie.</param>
    /// <returns>A course the vessel can hold.</returns>
    private double ReachableCourseRad(
        double courseRad, double speedMps, Vector3 driftEus, double madeGoodRad)
    {
        double driftSpeed = CoordinateFrames.SpeedOverGround(driftEus);

        // The set is the slower of the two, so the reachable disc covers every bearing.
        if (driftSpeed <= speedMps)
        {
            IsCourseUnreachable = false;
            return courseRad;
        }

        double driftBearing = CoordinateFrames.BearingFromEusVector(driftEus, courseRad);
        double halfAngle = Math.Asin(Math.Clamp(speedMps / driftSpeed, 0.0, 1.0));
        double offAxis = ShortestTurnRad(courseRad, driftBearing);

        if (Math.Abs(offAxis) <= halfAngle)
        {
            IsCourseUnreachable = false;
            return courseRad;
        }

        IsCourseUnreachable = true;

        double lower = CoordinateFrames.NormalizeAngle(driftBearing - halfAngle);
        double upper = CoordinateFrames.NormalizeAngle(driftBearing + halfAngle);

        // Dead against the set, both edges are exactly as near the commanded course and the sign
        // of the error is a convention rather than a fact. Break toward the course already being
        // made good, so a vessel a few degrees from one edge does not turn most of a circle to
        // reach the other — which would look, and cost, exactly like the spin this replaces.
        if (Math.Abs(Math.Abs(offAxis) - Math.PI) <= AntipodalToleranceRad)
        {
            return Math.Abs(ShortestTurnRad(lower, madeGoodRad))
                <= Math.Abs(ShortestTurnRad(upper, madeGoodRad))
                ? lower
                : upper;
        }

        return offAxis > 0.0 ? upper : lower;
    }

    /// <summary>Rate of turn to command for a heading or course error.</summary>
    /// <param name="errorRad">Signed error in <c>(-pi, pi]</c>, positive to starboard.</param>
    /// <returns>The commanded rate in radians per second, inside the profile's own ceiling.</returns>
    private double YawFor(double errorRad) => Math.Clamp(
        errorRad * HeadingGainPerSec, -_profile.MaxYawRateRadPerSec, _profile.MaxYawRateRadPerSec);

    /// <summary>Clamps a setpoint's surge into an externally resolved ceiling.</summary>
    /// <param name="setpoint">Setpoint produced by a control law.</param>
    /// <param name="ceilingMps">Ceiling the water permits, in metres per second.</param>
    /// <returns>The clamped setpoint.</returns>
    private static SurfaceSetpoint Clamped(SurfaceSetpoint setpoint, double ceilingMps)
    {
        double ceiling = double.IsFinite(ceilingMps) ? Math.Max(0.0, ceilingMps) : double.MaxValue;
        return setpoint with { SurgeMps = Math.Clamp(setpoint.SurgeMps, -ceiling, ceiling) };
    }
}
