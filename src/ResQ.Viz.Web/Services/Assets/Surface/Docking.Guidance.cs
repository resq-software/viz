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
    ///     the natural frequency. Both gains are pinned exactly, by
    ///     <c>A_Hull_Closing_Faster_Than_Wanted_Is_Braked_By_Both_Terms_Of_The_Speed_Loop</c> and
    ///     <c>A_Hull_Closing_Slower_Than_Wanted_Is_Driven_Harder</c>.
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
    /// <b>The stage ceilings cap the closure wanted over the ground, not this setpoint.</b> In slack
    /// water with the hull making exactly the closure wanted, every term but the coast aim is zero
    /// and the throttle is the closure. Below it the speed loop asks for up to twice the closure,
    /// <c>2c - u</c>, so a hull gathering way from rest in the approach stage is given full
    /// throttle; above it the brake asks for less, down to full astern. What the stage ceiling
    /// caps is the closure wanted — the closure over the ground the loop drives the hull to, which
    /// is the quantity the plan's ceilings are defined on. A damped loop settles on its target
    /// with a small overshoot, so the closure flown runs a few per cent over a stage's ceiling for
    /// a few seconds after the gate where that ceiling halves.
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
    /// <param name="track">Fix <paramref name="ground"/> was differenced from; unusable on the first step.</param>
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
        in DockingFix track)
    {
        var line = plan.CentrelineEus;
        double setAlongLine = (setEus.X * line.X) + (setEus.Z * line.Z);
        double setAcrossLine = (setEus.X * -line.Z) + (setEus.Z * line.X);

        double closure = Math.Min(
            SpeedCeilingFor(plan, phase),
            Math.Max(0.0, rangeM - CoastAimM(profile, plan)) / profile.SurgeTimeConstantSec);

        double offsetM = AimOffM(plan, rangeM, setAlongLine, setAcrossLine);
        double courseRad = LineOfSightBearingRad(plan, profile, crossTrackM - offsetM);

        double setAlongBerth = (setEus.X * Math.Sin(plan.BerthHeadingRad))
            - (setEus.Z * Math.Cos(plan.BerthHeadingRad));
        double band = TerminalHeadingBandRad(profile, plan, rangeM, state.SurgeMps, setAlongBerth);

        return SteerCourse(
            profile, plan, in state, courseRad, closure, band, ground, setEus, in track);
    }

    /// <summary>Turns a course and a closure wanted over the ground into a throttle and a rate of turn.</summary>
    /// <remarks>
    /// The half of <see cref="Steer"/> that does not care where the course came from: the set taken
    /// out, the speed loop, the crab, the astern sense and the hull's own limits. The route to a
    /// stand-by point is flown through it too, with no heading band — see <see cref="Guide"/>.
    /// </remarks>
    /// <param name="profile">Hull flying the approach.</param>
    /// <param name="plan">Plan being flown.</param>
    /// <param name="state">Pose and body velocities at the start of the step.</param>
    /// <param name="courseRad">Course wanted over the ground, in radians clockwise from north.</param>
    /// <param name="closure">Speed wanted over the ground along that course, in metres per second.</param>
    /// <param name="bandRad">
    /// How far from the terminal heading the bow may be put, or null when the hull is not yet on
    /// the approach and may point wherever its course needs.
    /// </param>
    /// <param name="ground">Ground velocity the hull is making, east and south, in metres per second.</param>
    /// <param name="setEus">Velocity an unpowered hull makes good here, in the scene frame.</param>
    /// <param name="track">Fix <paramref name="ground"/> was differenced from; unusable on the first step.</param>
    /// <returns>The setpoint, inside the hull's own limits.</returns>
    private static SurfaceSetpoint SteerCourse(
        SurfaceProfile profile,
        DockingPlan plan,
        in SurfaceMotionState state,
        double courseRad,
        double closure,
        double? bandRad,
        (double EastMps, double SouthMps) ground,
        Vector3 setEus,
        in DockingFix track)
    {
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
        double propulsive = PropulsiveSurgeMps(in state, ground, in track);
        double crab = CrabAngleRad(
            plan,
            -setAcross,
            canGoAstern ? waterAlong : Math.Max(0.0, waterAlong),
            propulsive,
            canGoAstern && waterAlong < 0.0);

        double heading = bandRad is { } limit
            ? plan.BerthHeadingRad + Math.Clamp(
                SurfaceNavigator.ShortestTurnRad(courseRad + crab, plan.BerthHeadingRad), -limit, limit)
            : courseRad + crab;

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
    /// leeway. A speed loop closed on the log therefore counts the leeway twice, which
    /// <c>The_Speed_Loop_Counts_The_Leeway_Once</c> pins, and loses the envelope-edge wind cases.
    /// The crab's sense is read from
    /// the same figure, because a crab pushes sideways through the propeller's thrust, not through
    /// the leeway. With no track yet, the log stands in for the first step.
    /// <para>
    /// The set taken out is the one that acted over the interval the ground velocity was measured
    /// across, carried on the fix — not the set in force now. Mixing the two reads a change of set
    /// as a change of thrust: a hull making 0.2 m/s ahead in slack water reads as going astern at
    /// 0.3 m/s on the step a 0.5 m/s fair set arrives, and the crab flips to the wrong side.
    /// <c>A_Rising_Set_Is_Not_Read_As_Thrust</c> pins it.
    /// </para>
    /// </remarks>
    /// <param name="state">Pose and body velocities at the start of the step.</param>
    /// <param name="ground">Ground velocity the hull is making, east and south.</param>
    /// <param name="track">Fix the ground velocity was differenced from, with the set that acted since.</param>
    /// <returns>The propulsive surge, in metres per second.</returns>
    private static double PropulsiveSurgeMps(
        in SurfaceMotionState state,
        (double EastMps, double SouthMps) ground,
        in DockingFix track)
    {
        if (!track.IsUsable)
        {
            return state.SurgeMps;
        }

        double bowEast = Math.Sin(state.HeadingRad);
        double bowSouth = -Math.Cos(state.HeadingRad);
        return ((ground.EastMps - track.SetEus.X) * bowEast) + ((ground.SouthMps - track.SetEus.Z) * bowSouth);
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
    /// speed. The easing is a small effect on outcomes; what pins it is
    /// <c>A_Beam_Set_Is_Met_With_A_Crab_Into_It</c>, which asserts the eased angle exactly, and
    /// <c>The_Crab_Eases_Out_As_The_Along_Track_Water_Speed_Falls_To_Zero</c>.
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
    /// <see cref="TerminalHeadingShare"/> of the tolerance is the water path it has left to run
    /// ahead, from <see cref="WaterPathToGoM"/>, over <c>R_min</c> — less the water it covers
    /// while a proportional helm answering through a first-order yaw response catches up with a
    /// demand that is still narrowing, <c>1 / HeadingGainPerSec + tau_r</c> seconds at the speed it
    /// has — and never more than the hull's rate-of-turn ceiling allows in the time it has left
    /// after that same lag. The second bound is what holds a hull with little way on near the
    /// berth to the band: its water term is generous because its present speed is small, but the
    /// helm's lag alone outlasts the time it has to go. Far out the band is wider than any crab;
    /// inside the final stage it narrows as fast as the hull can follow.
    /// </para>
    /// <para>
    /// Measured in water rather than in ground because they differ by the set: in a head set the
    /// hull makes more water than ground and a band in metres of ground takes the crab off early,
    /// and in a fair set it makes less and such a band lets it hold more crab near the berth than
    /// it can take out. <c>The_Heading_Band_Is_Measured_In_Path_Through_The_Water</c> pins the
    /// difference; the other band cases in <c>SurfaceDockingHardeningTests.Band.cs</c> pin each
    /// term of the water path and of the time to go.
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

        return TerminalHalfBandRad(plan) + turnRad;
    }

    /// <summary>Half-width of the heading band the law steers inside at the berth, in radians.</summary>
    /// <remarks>
    /// <see cref="TerminalHeadingShare"/> of the plan's heading tolerance, and never negative.
    /// <see cref="DockingPlan.Validated"/> does not range-check that tolerance, and both users
    /// clamp to plus and minus a figure built on this one — the heading in <see cref="Steer"/>,
    /// the cross-set the crab can answer in <see cref="AimOffM"/> — so a negative tolerance
    /// would invert their bounds and throw in the middle of a step.
    /// </remarks>
    /// <param name="plan">Plan being flown.</param>
    /// <returns>The half-band, zero or more.</returns>
    private static double TerminalHalfBandRad(DockingPlan plan) =>
        Math.Max(0.0, TerminalHeadingShare * plan.TerminalHeadingToleranceRad);

    /// <summary>Path the hull will make ahead through the water between a range and the terminal tolerance, in metres.</summary>
    /// <remarks>
    /// The planned closure profile — each stage's ceiling, down onto the coast limit — less the set
    /// along the terminal heading. The closure rises monotonically with range, so it equals the set
    /// at most once, at <c>cross</c>: outside that range the hull out-runs the water and makes
    /// <c>closure - set</c> ahead through it, which is <c>(range - cross)</c> of ground less the
    /// set times the time it takes, from <see cref="TimeToGoSec"/> in closed form. Fixed arithmetic
    /// over three stages.
    /// <para>
    /// <b>Inside <c>cross</c> nothing is counted.</b> There the set out-runs the closure and the
    /// hull is held back by going astern, and the crab's sense follows the way it is making, so
    /// the crab it carried ahead reverses as it goes through zero way — it does not come off.
    /// Counting the astern water as room to straighten in let a hull carried by a strong fair set
    /// hold a line-of-sight crab into the gate where the ceiling halves, and lose the line there
    /// when the crab reversed; with it not counted, the band holds that hull to the terminal band
    /// once it is being carried, and it moors. A fair set stronger than every ceiling it has left
    /// to fly therefore gives no water path at all.
    /// </para>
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

        double outsideSec = TimeToGoSec(profile, plan, rangeM) - TimeToGoSec(profile, plan, cross);

        return Math.Max(0.0, (rangeM - cross) - (setAlongMps * outsideSec));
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
    /// brings the hull up to the edge of the terminal circle asymptotically and never across it,
    /// so not even a calm approach moors; <c>In_Slack_Water_The_Hull_Is_Secured_Crossing_The_Terminal_Circle</c>
    /// pins it, and with the aim at the tolerance the calm heading sweep fails too. Aiming short of the berth by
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
    /// its ceiling — so far out the offset is the final gate's, and it shrinks to the centreline
    /// as the range falls to the terminal tolerance, so the set is what carries the hull onto the
    /// berth. Capped at <see cref="AimOffShare"/> of the corridor half-width: the corridor is a
    /// term of the plan, not of the set.
    /// </para>
    /// <para>
    /// The terminal water speed is the terminal speed less the set along the line, so a head set
    /// leaves the crab more to work with and a fair one less. The deduction is a few centimetres a
    /// second on the shipped hull and makes no difference in steady water, but in gusting wind
    /// from ahead of the beam an approach that aims off by the whole cross-set over-reaches and is
    /// carried past its berth. <c>A_Cross_Set_The_Terminal_Crab_Answers_Needs_No_Aim_Off</c> pins
    /// the deduction and its along-set term, <c>Far_Out_The_Aim_Off_Is_The_Final_Gates</c> the
    /// offset's size where the corridor cap does not bind, and
    /// <c>A_Beam_Set_Is_Answered_By_Aiming_Off_Up_Set</c> that the hull is up-set at the final
    /// gate.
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
            * Math.Tan(TerminalHalfBandRad(plan));
        double residual = setAcross - Math.Clamp(setAcross, -authority, authority);

        // A plan whose final stage ends inside the terminal tolerance validates, and leaves no
        // final-stage water to aim off over; Math.Clamp would throw on the inverted bounds.
        double finalOutsideToleranceM = Math.Max(0.0, plan.FinalLengthM - plan.TerminalToleranceM);
        double secondsToGo = Math.Clamp(rangeM - plan.TerminalToleranceM, 0.0, finalOutsideToleranceM)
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
    /// secured carries sideways motion through the water the steady bow-tie does not count: an
    /// abeam set of 0.40 m/s, just beyond the steady bound, moors on the residual sway of its crab
    /// coming off. The margin is the pivot arm times the yaw ceiling at the terminal speed, the
    /// steady sideslip of a hull turning as hard as it can at that speed.
    /// <c>The_Set_Check_Allows_For_The_Sideslip_Of_A_Turn</c> pins it from both sides. It is an
    /// allowance sized from the model, not a proof: a hull still turning harder than that when it
    /// reaches the berth could moor where this has already named the set.
    /// </para>
    /// <para>
    /// <b>What is and is not claimed.</b> The check is a statement about steady, uniform water,
    /// and is tested there: the envelope-edge cases in <c>SurfaceDockingHardeningTests.Envelope.cs</c>
    /// moor with it in force, and the cells beyond them are named at the corridor gate. It is made
    /// on <see cref="DockingProgress.SmoothedSetEus"/>, so in gusting wind it judges the set the
    /// hull has been in rather than the last gust, which
    /// <c>A_Gust_Beyond_The_Hulls_Authority_Does_Not_Abandon_An_Approach</c> pins; a set whose
    /// average is beyond the limit is still named even though a lull might have let the hull be
    /// secured. It takes the set at the vessel for the set at the berth, which is wrong where
    /// the stream slackens near the berth.
    /// </para>
    /// </remarks>
    /// <param name="profile">Hull, read for its ahead and astern limits, pivot arm and turning.</param>
    /// <param name="plan">Plan carrying the terminal heading, its tolerance and the terminal speed.</param>
    /// <param name="setEus">Set to judge, in the scene frame: the smoothed one, as the machine calls it.</param>
    /// <param name="withSideslipAllowance">
    /// False for the steady bound alone, which is what <see cref="DockingPlan.Stemming"/> turns a
    /// berth on: a cell inside the allowance is let fly by the abort and may still not moor. The
    /// price is that a narrow band which would have moored is turned too.
    /// </param>
    /// <returns>True when no throttle and no heading inside the tolerance can secure the hull.</returns>
    internal static bool SetExceedsAuthority(
        SurfaceProfile profile, DockingPlan plan, Vector3 setEus, bool withSideslipAllowance = true)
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

        double sideslip = withSideslipAllowance
            ? profile.PivotArmM * profile.MaxYawRateAt(plan.TerminalSpeedMps)
            : 0.0;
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
    /// leeway into the surge and sway — and it leaves out the current, all of it, which can be
    /// metres a second. So it steers that one step and is published as that step's
    /// <see cref="DockingOutcome.GroundSpeedMps"/>, and it is never what a vessel is secured on:
    /// <see cref="Advance"/> refuses the terminal test until a second fix gives it a track.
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
