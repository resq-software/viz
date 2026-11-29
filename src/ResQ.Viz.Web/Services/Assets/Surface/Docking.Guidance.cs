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

// The steering half of Docking: the closure an approach wants over the ground, the throttle and
// heading that make it good through moving water, and the two measurements it steers on — the
// ground velocity and the cross-track error, which the state machine reads as well. Split from the
// state machine in Docking.cs so a change to how an approach is flown cannot silently alter when
// one is moored or abandoned, and so neither file outgrows what a reviewer can hold; the type's
// summary lives on the primary declaration in Docking.cs. The one guidance term the state machine
// reads, SetExceedsAuthority, is here because it is a statement about what this steering can and
// cannot do on the terminal pose.
public static partial class Docking
{
    /// <summary>Share of the terminal heading tolerance the law steers inside once it arrives.</summary>
    /// <remarks>
    /// Half. The helm's lag is allowed for separately, in <see cref="TerminalHeadingBandRad"/>;
    /// this is the margin for a turn being taken out through a first-order yaw response, which
    /// does not stop exactly where the demand does. A hull steered onto the very edge of the
    /// tolerance would wait there, being set off the berth, for its heading to settle.
    /// </remarks>
    private const double TerminalHeadingShare = 0.5;

    /// <summary>Astern commanded per metre per second the ground closure is above the closure wanted.</summary>
    /// <remarks>See <see cref="Steer"/> for what it does to the closed loop together with <see cref="SpeedLoopGain"/>.</remarks>
    private const double OverspeedGain = 1.0;

    /// <summary>Surge commanded per metre per second the hull's own surge is short of the surge wanted.</summary>
    /// <remarks>See <see cref="Steer"/> for what it does to the closed loop together with <see cref="OverspeedGain"/>.</remarks>
    private const double SpeedLoopGain = 1.0;

    /// <summary>Share of the corridor half-width the hull may aim off by against a cross-set.</summary>
    /// <remarks>
    /// Three quarters, leaving half a beam on every hull the plan is derived for — the half-width
    /// is two beams — for the hull's own tracking error before the aimed-for line becomes a
    /// corridor departure.
    /// </remarks>
    private const double AimOffShare = 0.75;

    /// <summary>The setpoint for one step of an active approach.</summary>
    /// <remarks>
    /// <b>A closure over the ground, less the set, is the water velocity to make.</b> The transit
    /// law's along-track correction (<c>SurfaceNavigator.TransitOutcome</c>) and the station-keeping
    /// law's ground-to-water conversion (<see cref="StationKeeping.Evaluate"/>), applied to an
    /// approach that, unlike a transit, has to stop and, unlike a hold, has to arrive on a heading.
    /// The surge used to be the closure commanded as a speed through the water, floored at zero,
    /// with no term across the line, and so the approach stalled in a head set, was carried
    /// through the berth by a fair one and out of the corridor by a beam one.
    /// <list type="number">
    ///   <item><description>
    ///     <b>The closure wanted</b> is the smaller of the stage ceiling and the coast limit
    ///     <c>(range - CoastAimM) / tau_u</c>. Both are rates over the ground: the berth is a
    ///     fixed point, and the coast limit is a statement about how much range is left.
    ///   </description></item>
    ///   <item><description>
    ///     <b>The course</b> is line-of-sight on a line parallel to the centreline, offset up-set
    ///     by <see cref="AimOffM"/>.
    ///   </description></item>
    ///   <item><description>
    ///     <b>The speed loop.</b> Any ground closure above the closure wanted is taken off astern
    ///     at <see cref="OverspeedGain"/>, and the surge asked for is then driven by its own
    ///     shortfall at <see cref="SpeedLoopGain"/>, measured on <see cref="PropulsiveSurgeMps"/>.
    ///     With the set removed the closure obeys the coast loop it was derived for, and with
    ///     surge answering over <c>tau_u</c> each term raises its damping: the coast limit alone is
    ///     <c>e'' + e'/tau + e/tau^2 = 0</c>, a damping ratio of one half, which crosses the
    ///     terminal circle at about twice the terminal speed; the loop makes it
    ///     <c>e'' + 2e'/tau + 2e/tau^2</c> while the hull gathers way, <c>1/sqrt(2)</c>, the
    ///     ratio station keeping runs at; and the brake on top makes it
    ///     <c>e'' + 4e'/tau + 4e/tau^2</c> while it takes way off — critically damped, at twice
    ///     the natural frequency. Measured on the 160-run envelope: the brake alone moors 83, the
    ///     loop alone 99 and both 99, but both arrive with more margin under the terminal speed
    ///     (mean 0.29 m/s over the ground at the moored step against 0.36) and moor ten more cells
    ///     of a finer sweep between the envelope's strengths.
    ///   </description></item>
    ///   <item><description>
    ///     <b>The crab</b> points the required water velocity along the bow; see
    ///     <see cref="CrabAngleRad"/>. The heading is held inside
    ///     <see cref="TerminalHeadingBandRad"/> of the terminal heading.
    ///   </description></item>
    ///   <item><description>
    ///     <b>The throttle is the required water velocity resolved onto the heading demanded.</b>
    ///     Not its magnitude: once the band is narrower than the crab the hull cannot point where
    ///     the cross-set needs it to, and the full magnitude along a bow pointing down the track
    ///     would turn the effort meant for the cross-set into closure. Astern is allowed, bounded
    ///     by <see cref="SurfaceProfile.MaxReverseSpeedMps"/>, when
    ///     <see cref="SurfaceProfile.CanGoAstern"/>; a hull without it is floored at zero.
    ///   </description></item>
    /// </list>
    /// <para>
    /// In slack water, at or below the closure wanted, every term but the coast aim is zero and
    /// the throttle is the closure, as it always was.
    /// </para>
    /// </remarks>
    /// <param name="profile">Hull flying the approach.</param>
    /// <param name="plan">Plan being flown.</param>
    /// <param name="phase">Stage in force.</param>
    /// <param name="state">Pose and body velocities at the start of the step.</param>
    /// <param name="rangeM">Range to the berth, in metres.</param>
    /// <param name="crossTrackM">Signed cross-track error, positive to starboard.</param>
    /// <param name="ground">Ground velocity the hull is making, east and south, in metres per second.</param>
    /// <param name="setEus">Velocity an unpowered hull makes good here, in the scene frame.</param>
    /// <param name="hasTrack">Whether <paramref name="ground"/> was differenced from two fixes.</param>
    /// <returns>The setpoint, inside the hull's own limits.</returns>
    private static SurfaceSetpoint Steer(
        SurfaceProfile profile,
        DockingPlan plan,
        DockingPhase phase,
        in SurfaceMotionState state,
        double rangeM,
        double crossTrackM,
        (double EastMps, double SouthMps) ground,
        Vector3 setEus,
        bool hasTrack)
    {
        var line = plan.CentrelineEus;
        double setAlongLine = (setEus.X * line.X) + (setEus.Z * line.Z);
        double setAcrossLine = (setEus.X * -line.Z) + (setEus.Z * line.X);

        double closure = Math.Min(
            SpeedCeilingFor(plan, phase),
            Math.Max(0.0, rangeM - CoastAimM(profile, plan)) / profile.SurgeTimeConstantSec);

        double offsetM = AimOffM(plan, rangeM, setAlongLine, setAcrossLine);
        double courseRad = LineOfSightBearingRad(plan, profile, crossTrackM - offsetM);

        // The course and its starboard normal, in the basis CrossTrackM uses.
        double alongEast = Math.Sin(courseRad);
        double alongSouth = -Math.Cos(courseRad);
        double setAlong = (setEus.X * alongEast) + (setEus.Z * alongSouth);
        double setAcross = (setEus.X * -alongSouth) + (setEus.Z * alongEast);

        double madeGood = (ground.EastMps * alongEast) + (ground.SouthMps * alongSouth);
        double wanted = closure - (OverspeedGain * Math.Max(0.0, madeGood - closure));

        // Water velocity required: the ground velocity wanted, less the set.
        double waterEast = (wanted * alongEast) - setEus.X;
        double waterSouth = (wanted * alongSouth) - setEus.Z;
        double waterAlong = wanted - setAlong;

        bool canGoAstern = profile.CanGoAstern;
        double propulsive = PropulsiveSurgeMps(in state, ground, setEus, hasTrack);
        double crab = CrabAngleRad(
            plan,
            -setAcross,
            canGoAstern ? waterAlong : Math.Max(0.0, waterAlong),
            propulsive,
            canGoAstern && waterAlong < 0.0);

        double setAlongBerth = (setEus.X * Math.Sin(plan.BerthHeadingRad))
            - (setEus.Z * Math.Cos(plan.BerthHeadingRad));
        double band = TerminalHeadingBandRad(profile, plan, rangeM, state.SurgeMps, setAlongBerth);
        double heading = plan.BerthHeadingRad + Math.Clamp(
            SurfaceNavigator.ShortestTurnRad(courseRad + crab, plan.BerthHeadingRad), -band, band);

        double surge = (waterEast * Math.Sin(heading)) - (waterSouth * Math.Cos(heading));
        surge += SpeedLoopGain * (surge - propulsive);

        double yaw = Math.Clamp(
            SurfaceNavigator.ShortestTurnRad(heading, state.HeadingRad) * HeadingGainPerSec,
            -profile.MaxYawRateRadPerSec,
            profile.MaxYawRateRadPerSec);

        return new SurfaceSetpoint(
            Math.Clamp(surge, canGoAstern ? -profile.MaxReverseSpeedMps : 0.0, profile.MaxSpeedMps),
            yaw);
    }

    /// <summary>The surge the propeller is producing, measured, in metres per second.</summary>
    /// <remarks>
    /// The ground velocity less the set, resolved onto the bow. Not the log's surge: the integrator
    /// adds the wind's leeway to the surge it relaxes, so in a breeze the log reads the propeller
    /// plus the leeway along the bow, while the set this law subtracts already contains that
    /// leeway. A speed loop closed on the log therefore counted the leeway twice — measured, it
    /// moored 2 of the envelope's 16 wind runs where this moors 8. The crab's sense is read from
    /// the same figure, because a crab pushes sideways through the propeller's thrust, not through
    /// the leeway. With no track yet, the log stands in for the first step.
    /// </remarks>
    /// <param name="state">Pose and body velocities at the start of the step.</param>
    /// <param name="ground">Ground velocity the hull is making, east and south.</param>
    /// <param name="setEus">Velocity an unpowered hull makes good here, in the scene frame.</param>
    /// <param name="hasTrack">Whether the ground velocity was differenced from two fixes.</param>
    /// <returns>The propulsive surge, in metres per second.</returns>
    private static double PropulsiveSurgeMps(
        in SurfaceMotionState state,
        (double EastMps, double SouthMps) ground,
        Vector3 setEus,
        bool hasTrack)
    {
        if (!hasTrack)
        {
            return state.SurgeMps;
        }

        double bowEast = Math.Sin(state.HeadingRad);
        double bowSouth = -Math.Cos(state.HeadingRad);
        return ((ground.EastMps - setEus.X) * bowEast) + ((ground.SouthMps - setEus.Z) * bowSouth);
    }

    /// <summary>Bow angle off the course that cancels a cross-set, in radians.</summary>
    /// <remarks>
    /// With no lateral actuator the only way to cancel a cross-set is to point the bow up into
    /// it, so the surge carries a lateral component equal and opposite. Unregularised, the angle
    /// that lays the required water velocity — <paramref name="waterAlongMps"/> along the course,
    /// <paramref name="waterAcrossMps"/> across it — along the hull is
    /// <c>atan(|across| / |along|)</c>: the crab the hull needs at the water speed it is being
    /// brought to, so the heading leads a change of speed rather than trailing it.
    /// <para>
    /// <b>Regularised, so it passes through zero with the along-track water speed.</b> As that
    /// speed falls through zero — a fair set equal to the closure wanted — the unregularised angle
    /// swings to a right angle, asking a hull with almost no way on to turn square to its berth.
    /// <c>atan(|across| |along| / (along^2 + eps^2))</c> equals it at speed and eases it out below
    /// <c>eps</c>, half of <see cref="DockingPlan.TerminalSpeedMps"/>: the closure the coast aim
    /// brings the hull across the terminal circle at, below which a crab buys almost no lateral
    /// speed. Measured: without the easing the envelope is the same and a finer sweep between its
    /// strengths loses nothing, but one fewer off-grid approach moors; d's 0.1 m/s does the same,
    /// and the whole terminal speed the same as half.
    /// </para>
    /// <para>
    /// <b>Which way to crab is decided by the surge the hull is making, not the one it has been
    /// told to make.</b> Astern the stern leads and the same bow angle sets the hull the other
    /// way, so the sign flips. The command can change sign in a single step — at a stage gate,
    /// when the ceiling halves under a fair set — while the hull still carries way the other
    /// direction; taking the branch from the command swings the heading demand through twice the
    /// crab while the hull, still going the old way, is set bodily across the corridor. The surge
    /// passes through zero once, at the rate the hull's own time constant allows, and the crab
    /// follows it over; the command only breaks the tie when the hull has no way on at all.
    /// </para>
    /// </remarks>
    /// <param name="plan">Plan carrying the terminal speed the easing is scaled from.</param>
    /// <param name="waterAcrossMps">Water velocity required across the course, positive to starboard.</param>
    /// <param name="waterAlongMps">Water velocity required along the course.</param>
    /// <param name="surgeMps">Propulsive surge the hull is making.</param>
    /// <param name="isCommandedAstern">Whether the along-track law is commanding the hull astern.</param>
    /// <returns>The crab angle, in <c>[-pi/2, pi/2]</c>, positive to starboard.</returns>
    private static double CrabAngleRad(
        DockingPlan plan,
        double waterAcrossMps,
        double waterAlongMps,
        double surgeMps,
        bool isCommandedAstern)
    {
        if (waterAcrossMps == 0.0)
        {
            return 0.0;
        }

        double along = Math.Abs(waterAlongMps);
        double ease = 0.5 * plan.TerminalSpeedMps;
        double ahead = Math.Sign(waterAcrossMps)
            * Math.Atan2(Math.Abs(waterAcrossMps) * along, (along * along) + (ease * ease));

        bool isAstern = surgeMps < 0.0 || (surgeMps == 0.0 && isCommandedAstern);
        return isAstern ? -ahead : ahead;
    }

    /// <summary>How far from the terminal heading the law may steer at a range, in radians.</summary>
    /// <remarks>
    /// <b>A crab and a terminal heading tolerance cannot both be honoured at the berth</b>, and
    /// this band is how the law decides between them. Holding the line in a cross-set takes a
    /// crab that grows as the closure runs down; the mooring test refuses any heading more than
    /// <see cref="DockingPlan.TerminalHeadingToleranceRad"/> off. Steering the bare terminal
    /// heading through the whole final stage — what this law used to do — gave up the line
    /// thirteen metres out; holding the full crab to the end arrives pointing the wrong way.
    /// <para>
    /// <b>A heading change of <c>delta</c> costs <c>R_min * delta</c> of path through the
    /// water</b>, because the rate of turn is capped at <c>|u| / R_min</c> with <c>u</c> the speed
    /// through the water. So the crab the hull may still carry beyond
    /// <see cref="TerminalHeadingShare"/> of the tolerance is the water path it has left to run,
    /// from <see cref="WaterPathToGoM"/>, over <c>R_min</c> — less the water it covers while a
    /// proportional helm answering through a first-order yaw response catches up with a demand
    /// that is still narrowing, <c>1 / HeadingGainPerSec + tau_r</c> seconds at the speed it has.
    /// Far out the band is wider than any crab; inside the final stage it narrows as fast as the
    /// hull can follow.
    /// </para>
    /// <para>
    /// It used to be measured in metres of <em>ground</em>, right only in slack water: in a head
    /// set the hull makes more water than ground and the crab came off early, in a fair set less,
    /// and the band let it hold more crab near the berth than it could take out. The yaw authority
    /// at the present speed times the time to go is the other obvious reading, and it is measured
    /// worse: it plans the straightening at the speed the hull has on entering the final stage,
    /// then runs out of rudder as the speed is taken off, and lost both stern-quarter wind runs
    /// arriving fifteen degrees off the terminal heading. Against the ground band this moors the
    /// same approaches, and on the stern quarters at 0.5 m/s no longer passes the berth before
    /// being secured on the way back.
    /// </para>
    /// </remarks>
    /// <param name="profile">Hull, read for its turning radius and yaw time constant.</param>
    /// <param name="plan">Plan carrying the terminal tolerances and stage limits.</param>
    /// <param name="rangeM">Range to the berth, in metres.</param>
    /// <param name="surgeMps">Water-relative surge the hull is making, in metres per second.</param>
    /// <param name="setAlongMps">Set along the terminal heading, in metres per second.</param>
    /// <returns>Half-width of the permitted heading band, in radians.</returns>
    private static double TerminalHeadingBandRad(
        SurfaceProfile profile, DockingPlan plan, double rangeM, double surgeMps, double setAlongMps)
    {
        double lagSec = (1.0 / HeadingGainPerSec) + profile.YawTimeConstantSec;
        double waterM = WaterPathToGoM(profile, plan, rangeM, setAlongMps)
            - (Math.Abs(surgeMps) * lagSec);
        double turnRad = Math.Min(
            Math.Max(0.0, waterM) / profile.MinTurnRadiusM,
            profile.MaxYawRateRadPerSec * Math.Max(0.0, TimeToGoSec(profile, plan, rangeM) - lagSec));

        return (TerminalHeadingShare * plan.TerminalHeadingToleranceRad) + turnRad;
    }

    /// <summary>Path the hull will make through the water between a range and the terminal tolerance, in metres.</summary>
    /// <remarks>
    /// The planned closure profile — each stage's ceiling, down onto the coast limit — less the set
    /// along the terminal heading. The closure rises monotonically with range, so it equals the set
    /// at most once, at <c>cross</c>: outside that range the hull out-runs the water and makes
    /// <c>closure - set</c> through it, inside it the water out-runs the hull, which makes
    /// <c>set - closure</c> astern. Each part is a ground distance less the set times a time, and
    /// <see cref="TimeToGoSec"/> gives the times in closed form. Fixed arithmetic over three stages.
    /// </remarks>
    /// <param name="profile">Hull, read for its surge time constant.</param>
    /// <param name="plan">Plan carrying the stage boundaries and ceilings.</param>
    /// <param name="rangeM">Range to the berth, in metres.</param>
    /// <param name="setAlongMps">Set along the terminal heading, towards the berth, in metres per second.</param>
    /// <returns>The water path, in metres; never negative.</returns>
    private static double WaterPathToGoM(
        SurfaceProfile profile, DockingPlan plan, double rangeM, double setAlongMps)
    {
        double tolerance = plan.TerminalToleranceM;
        if (rangeM <= tolerance)
        {
            return 0.0;
        }

        double aim = CoastAimM(profile, plan);
        double cross = rangeM;
        (double Low, double High, double Ceiling)[] stages =
        [
            (tolerance, plan.FinalLengthM, plan.FinalSpeedMps),
            (plan.FinalLengthM, plan.CorridorLengthM, plan.CorridorSpeedMps),
            (plan.CorridorLengthM, double.PositiveInfinity, plan.ApproachSpeedMps),
        ];

        foreach (var (low, high, ceiling) in stages)
        {
            double at = Math.Max(low, aim + (setAlongMps * profile.SurgeTimeConstantSec));
            if (setAlongMps <= ceiling && at <= high)
            {
                cross = Math.Min(rangeM, at);
                break;
            }
        }

        double insideSec = TimeToGoSec(profile, plan, cross);
        double outsideSec = TimeToGoSec(profile, plan, rangeM) - insideSec;

        return Math.Max(0.0, (rangeM - cross) - (setAlongMps * outsideSec))
            + Math.Max(0.0, (setAlongMps * insideSec) - (cross - tolerance));
    }

    /// <summary>Time the planned closure takes from a range to the terminal tolerance, in seconds.</summary>
    /// <remarks>
    /// Per stage: above <c>knee = aim + ceiling * tau_u</c> the ceiling binds and the range falls
    /// linearly; below it the coast limit binds and the range decays exponentially onto the coast
    /// aim, taking <c>tau_u ln((from - aim) / (to - aim))</c>. Exact for the planned profile, which
    /// is the one the closure wanted follows.
    /// </remarks>
    /// <param name="profile">Hull, read for its surge time constant.</param>
    /// <param name="plan">Plan carrying the stage boundaries and ceilings.</param>
    /// <param name="rangeM">Range to the berth, in metres.</param>
    /// <returns>The time, in seconds; zero inside the tolerance.</returns>
    private static double TimeToGoSec(SurfaceProfile profile, DockingPlan plan, double rangeM)
    {
        double aim = CoastAimM(profile, plan);
        double tau = profile.SurgeTimeConstantSec;

        double Stage(double fromM, double toM, double ceilingMps)
        {
            if (toM <= fromM)
            {
                return 0.0;
            }

            double knee = aim + (ceilingMps * tau);
            double coastTo = Math.Min(toM, knee);
            double coast = coastTo > fromM ? tau * Math.Log((coastTo - aim) / (fromM - aim)) : 0.0;
            double cruise = toM > knee ? (toM - Math.Max(fromM, knee)) / ceilingMps : 0.0;
            return coast + cruise;
        }

        return Stage(plan.TerminalToleranceM, Math.Min(rangeM, plan.FinalLengthM), plan.FinalSpeedMps)
            + Stage(plan.FinalLengthM, Math.Min(rangeM, plan.CorridorLengthM), plan.CorridorSpeedMps)
            + Stage(plan.CorridorLengthM, rangeM, plan.ApproachSpeedMps);
    }

    /// <summary>Range the coast limit brings the hull to rest at, in metres.</summary>
    /// <remarks>
    /// Inside the terminal tolerance rather than on it. With the speed loop the ground closure
    /// follows the coast line closely, and a coast line reaching zero exactly at the tolerance
    /// brings the hull up to the edge of the terminal circle asymptotically and never across it:
    /// measured, 46 of the 160-run envelope moored with the aim at the tolerance itself, and not
    /// every calm one, against 99 and every calm one with it here. Aiming short of the berth by
    /// half the distance the hull coasts from the terminal speed — <c>tau_u * TerminalSpeedMps / 2</c>
    /// — puts the coast line through the edge of the circle at half the terminal speed, so the
    /// hull is secured as it crosses rather than either stopping outside or sliding through. Only
    /// the guidance aims here: the terminal tolerance the mooring is judged against is untouched.
    /// </remarks>
    /// <param name="profile">Hull, read for its surge time constant.</param>
    /// <param name="plan">Plan carrying the terminal tolerance and speed.</param>
    /// <returns>The aim range, in metres; never negative.</returns>
    private static double CoastAimM(SurfaceProfile profile, DockingPlan plan) =>
        Math.Max(
            0.0,
            plan.TerminalToleranceM - (0.5 * profile.SurgeTimeConstantSec * plan.TerminalSpeedMps));

    /// <summary>How far up-set of the centreline to be, so the set carries the hull onto the berth.</summary>
    /// <remarks>
    /// <b>The physical limit this works around.</b> Near the berth the hull is held within a few
    /// degrees of the terminal heading, and a crab only buys lateral speed in proportion to way
    /// through the water: <c>u * tan(crab)</c>. At a berthing speed that is a few centimetres a
    /// second, so a cross-set much stronger than that carries the hull sideways for the last of
    /// the approach, and a hull that started it on the centreline is carried past the berth
    /// outside the terminal tolerance.
    /// <para>
    /// <b>So it does what a coxswain does: it aims off.</b> The part of the cross-set the crab on
    /// the terminal band cannot answer at the terminal water speed is the residual, and the hull
    /// is put that much up-set of the line for every second the final stage has left to run at
    /// its ceiling. The offset shrinks to the centreline as the range falls to the terminal
    /// tolerance, so the set is what carries the hull onto the berth. Capped at
    /// <see cref="AimOffShare"/> of the corridor half-width: the corridor is a term of the plan,
    /// not of the set.
    /// </para>
    /// <para>
    /// Measured under the honest terminal test, which refuses a hull secured while sliding faster
    /// than the terminal speed: removing the offset loses 10 of the 160-run envelope's 99
    /// moorings and 2 of its 8 wind moorings. Capping the residual at the most sideways speed an
    /// honest mooring allows changed nothing — the corridor cap binds first — and dropping the
    /// offset where the residual exceeds that lost 4, so the residual is used as measured.
    /// </para>
    /// </remarks>
    /// <param name="plan">Plan being flown.</param>
    /// <param name="rangeM">Range to the berth, in metres.</param>
    /// <param name="setAlong">Set along the line, towards the berth, in metres per second.</param>
    /// <param name="setAcross">Set across the line, to starboard, in metres per second.</param>
    /// <returns>Signed offset from the centreline to aim for, positive to starboard, in metres.</returns>
    private static double AimOffM(DockingPlan plan, double rangeM, double setAlong, double setAcross)
    {
        double terminalWater = Math.Abs(plan.TerminalSpeedMps - setAlong);
        double authority = terminalWater
            * Math.Tan(TerminalHeadingShare * plan.TerminalHeadingToleranceRad);
        double residual = setAcross - Math.Clamp(setAcross, -authority, authority);

        double secondsToGo = Math.Clamp(
            rangeM - plan.TerminalToleranceM, 0.0, plan.FinalLengthM - plan.TerminalToleranceM)
            / plan.FinalSpeedMps;

        double limit = AimOffShare * plan.CorridorHalfWidthM;
        return Math.Clamp(-residual * secondsToGo, -limit, limit);
    }

    /// <summary>Whether the set is beyond what this hull can stand against on the terminal pose.</summary>
    /// <remarks>
    /// <b>Derived from the terminal test, not tuned.</b> To be secured the hull must be inside
    /// <see cref="DockingPlan.TerminalHeadingToleranceRad"/> of the terminal heading and moving at
    /// no more than <see cref="DockingPlan.TerminalSpeedMps"/> over the ground. Its ground velocity
    /// is the water velocity it makes plus the set, and with no sway actuator the water velocity
    /// it can make points along its bow: <c>u (cos d, sin d)</c> in the berth's axes, with
    /// <c>u</c> between the astern and ahead limits and <c>|d|</c> inside the tolerance — a
    /// bow-tie of two sectors. It can be secured only if <c>-set</c> lies within the terminal
    /// speed of that bow-tie. Along the terminal heading that is the transit law's
    /// <see cref="WaterBlockReason.SetExceedsPropulsion"/> plus the terminal allowance: a head set
    /// beyond the top speed, or a fair set beyond the astern limit — any fair set beyond the
    /// terminal speed for a hull that cannot go astern. Across it, it is the most lateral speed a
    /// crab inside the tolerance buys.
    /// <para>
    /// <b>One margin, for the sideslip a turn leaves behind.</b> Sway relaxes towards
    /// <c>-r * PivotArmM</c> over <c>tau_r</c>, so a hull that was turning shortly before it is
    /// secured carries sideways motion through the water the steady bow-tie does not count.
    /// Measured: an abeam set of 0.40 m/s, 0.0024 m/s beyond the steady bound, moors on the residual
    /// sway of its crab coming off. The margin is the pivot arm times the yaw ceiling at the
    /// terminal speed. Every sideslip measured at a moored step, across 224 approaches at 14
    /// strengths in 8 directions from two starting headings, is inside it — at most 0.038 m/s
    /// against 0.049.
    /// </para>
    /// <para>
    /// The zero-loss check: across the 160-run envelope, a finer sweep between its strengths, the
    /// 192-run off-grid sweep, a bank 15 m from the berth and a shelving basin, no approach that
    /// moors with this check removed aborts with it. It names 52 of the 61 envelope approaches that
    /// would otherwise fail by leaving the corridor, at the corridor gate rather than up to a minute
    /// later.
    /// </para>
    /// </remarks>
    /// <param name="profile">Hull, read for its ahead and astern limits, pivot arm and turning.</param>
    /// <param name="plan">Plan carrying the terminal heading, its tolerance and the terminal speed.</param>
    /// <param name="setEus">Velocity an unpowered hull makes good here, in the scene frame.</param>
    /// <returns>True when no throttle and no heading inside the tolerance can secure the hull.</returns>
    private static bool SetExceedsAuthority(SurfaceProfile profile, DockingPlan plan, Vector3 setEus)
    {
        // The set in the berth's axes: along the terminal heading, and to starboard of it.
        double sin = Math.Sin(plan.BerthHeadingRad);
        double cos = Math.Cos(plan.BerthHeadingRad);
        double along = (setEus.X * sin) - (setEus.Z * cos);
        double across = (setEus.X * cos) + (setEus.Z * sin);

        double tolerance = plan.TerminalHeadingToleranceRad;
        double astern = profile.CanGoAstern ? profile.MaxReverseSpeedMps : 0.0;
        double shortfall = Math.Min(
            SectorDistance(-along, -across, tolerance, profile.MaxSpeedMps),
            SectorDistance(along, across, tolerance, astern));

        double sideslip = profile.PivotArmM * profile.MaxYawRateAt(plan.TerminalSpeedMps);
        return shortfall > plan.TerminalSpeedMps + sideslip;
    }

    /// <summary>Distance from a point to a circular sector about the +x axis, apex at the origin.</summary>
    /// <param name="x">Point's component along the sector's axis.</param>
    /// <param name="y">Point's component across it.</param>
    /// <param name="halfAngleRad">Sector half-angle, in radians.</param>
    /// <param name="radius">Sector radius; zero makes the sector its apex.</param>
    /// <returns>The distance; zero inside the sector.</returns>
    private static double SectorDistance(double x, double y, double halfAngleRad, double radius)
    {
        double across = Math.Abs(y);
        if (Math.Atan2(across, x) <= halfAngleRad)
        {
            return Math.Max(0.0, Math.Sqrt((x * x) + (y * y)) - radius);
        }

        // Nearest point on the sector's edge, clamped to its length.
        double edgeX = Math.Cos(halfAngleRad);
        double edgeY = Math.Sin(halfAngleRad);
        double t = Math.Clamp((x * edgeX) + (across * edgeY), 0.0, radius);
        double dx = x - (t * edgeX);
        double dy = across - (t * edgeY);
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    /// <summary>Ground velocity the hull is making, east and south, in metres per second.</summary>
    /// <remarks>
    /// The berth does not move, so every terminal quantity is ground-relative, and the only way to
    /// obtain a ground-relative velocity from a 3-DOF state — whose surge and sway are
    /// water-relative by construction — is to difference two positions. Differencing where the
    /// vessel actually got to captures every influence at once: the tide, the leeway, the
    /// sideslip out of a turn and any deflection the water mask applied, so nothing has to be
    /// plumbed in alongside it and nothing can be left out by a caller that forgot a term.
    /// <para>
    /// An approach that has taken only one fix has nothing to difference, so its first step falls
    /// back to the water-relative velocity, resolved through the same basis
    /// <see cref="SurfaceDynamics"/> integrates the pose with — the bow along
    /// <c>(sin h, -cos h)</c> and starboard along <c>(cos h, sin h)</c>, because north is
    /// <c>-Z</c> — restated here rather than reached for, so this file stays arithmetic over its
    /// arguments. That is exact in slack water — leeway included, since the integrator puts the
    /// leeway into the surge and sway — and misses only the current otherwise, for one step. It
    /// is why <see cref="DockingProgress.Begin"/> may be handed to this machine from literals and
    /// still produce the velocity those literals describe.
    /// </para>
    /// </remarks>
    /// <param name="progress">Progress carrying the previous fix, if one has been taken.</param>
    /// <param name="state">Pose and body velocities at the start of the step.</param>
    /// <returns>The east and south components.</returns>
    private static (double EastMps, double SouthMps) GroundVelocity(
        in DockingProgress progress, in SurfaceMotionState state)
    {
        var fix = progress.PreviousFix;

        if (fix.IsUsable)
        {
            return (
                (state.EastM - fix.EastM) / fix.IntervalSeconds,
                (state.SouthM - fix.SouthM) / fix.IntervalSeconds);
        }

        double sin = Math.Sin(state.HeadingRad);
        double cos = Math.Cos(state.HeadingRad);

        return (
            (state.SurgeMps * sin) + (state.SwayMps * cos),
            (-state.SurgeMps * cos) + (state.SwayMps * sin));
    }

    /// <summary>Cross-track error: signed distance from the corridor centreline, in metres.</summary>
    /// <remarks>
    /// Positive to starboard of the centreline, looking along it towards the berth. The sign is
    /// the whole reason this is not the magnitude the corridor test wants: a steering law that
    /// only knows how far off the line it is cannot know which way to turn, and until one
    /// existed this quantity was measured, reported, compared against the corridor, and never
    /// steered on.
    /// <para>
    /// In EUS with <c>line</c> the unit vector from entry to berth, the unit vector 90 degrees
    /// to starboard of it is <c>(-line.Z, 0, line.X)</c>: a bearing of <c>b</c> is
    /// <c>(sin b, 0, -cos b)</c>, so a bearing of <c>b + pi/2</c> is <c>(cos b, 0, sin b)</c>,
    /// which is that rotation of the components.
    /// </para>
    /// </remarks>
    /// <param name="plan">Plan whose centreline applies.</param>
    /// <param name="state">Vessel pose.</param>
    /// <returns>Signed distance in metres, positive to starboard.</returns>
    private static double CrossTrackM(DockingPlan plan, in SurfaceMotionState state)
    {
        var line = plan.CentrelineEus;
        double east = state.EastM - plan.BerthEus.X;
        double south = state.SouthM - plan.BerthEus.Z;

        return (east * -line.Z) + (south * line.X);
    }

    /// <summary>Course that converges on a line parallel to the centreline, in radians clockwise from north.</summary>
    /// <remarks>
    /// Lookahead-based line-of-sight guidance, the standard way a surface vessel is made to
    /// follow a straight leg: steer the path's own bearing, plus a correction that points at a
    /// spot on the line <see cref="DockingPlan.LookaheadLengths"/> hull lengths ahead of the
    /// vessel's projection onto it. <c>atan</c> bounds that correction below a right angle, so a
    /// hull a long way off closes the line at ninety degrees and eases onto it as the error falls.
    /// <para>
    /// The bearing comes from the centreline rather than from
    /// <see cref="DockingPlan.BerthHeadingRad"/>, because those two are only the same when no
    /// berth heading was commanded, and an operator who supplied one would otherwise steer down a
    /// line the corridor is not measured against. The lookahead stays comfortably above the
    /// minimum turning radius — 19.5 m against 12 m on the shipped vessel — or the law asks for a
    /// turn tighter than the rudder can hold and the track weaves.
    /// </para>
    /// <para>
    /// This used to steer at the berth, and in calm water from 150 m 13 of 24 initial headings
    /// aborted for <c>OutsideCorridor</c> the first step their range crossed the corridor gate:
    /// the turn onto a berth swings a 12 m-radius hull up to 28 m off a line it started on.
    /// </para>
    /// </remarks>
    /// <param name="plan">Plan whose centreline is being tracked.</param>
    /// <param name="profile">Hull the lookahead is scaled from.</param>
    /// <param name="crossTrackM">Signed error from the line being tracked, positive to starboard.</param>
    /// <returns>The demanded course in radians.</returns>
    private static double LineOfSightBearingRad(
        DockingPlan plan, SurfaceProfile profile, double crossTrackM)
    {
        double pathRad = CoordinateFrames.BearingFromEusVector(
            plan.CentrelineEus, plan.BerthHeadingRad);

        double lookahead = DockingPlan.LookaheadLengths * profile.LengthM;

        return pathRad + Math.Atan2(-crossTrackM, lookahead);
    }
}
