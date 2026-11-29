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

// The values a berthing approach carries between steps and hands back from each one: the fix it
// differences a ground velocity from, the progress it threads through, and the outcome of a step.
// Split from the state machine in Docking.cs so that file stays within what a reviewer can hold;
// the machine that reads and writes them, and its summary, live there.

/// <summary>Where a berthing approach last fixed the vessel, and the step that followed the fix.</summary>
/// <remarks>
/// Carried between steps so <see cref="Docking.Advance"/> can measure how fast the hull is
/// actually moving over the ground — the quantity the terminal speed and the stage ceilings are
/// about. A berth does not move, so that velocity is ground-relative, and the only way to obtain
/// a ground-relative velocity from a 3-DOF state — whose surge and sway are water-relative by
/// construction — is to difference two positions. Differencing where the
/// vessel really got to also captures every influence at once: the set of the tide, the leeway
/// the wind puts on, the sideslip out of a turn, and any deflection the water mask applied.
/// <see cref="SurfaceAsset"/> publishes its ground track from the same difference and for the
/// same reason.
/// <para>
/// <see cref="IntervalSeconds"/> is the length of the step integrated <em>after</em> this fix
/// was taken, not the step about to be integrated, so a run whose timestep varies still divides
/// the displacement by the interval that produced it.
/// </para>
/// </remarks>
/// <param name="EastM">Scene <c>X</c> coordinate the fix was taken at, in metres.</param>
/// <param name="SouthM">Scene <c>Z</c> coordinate the fix was taken at, in metres.</param>
/// <param name="IntervalSeconds">Length of the step integrated after the fix, in seconds. Zero means no fix has been taken.</param>
public readonly record struct DockingFix(double EastM, double SouthM, double IntervalSeconds)
{
    /// <summary>No fix taken, which is what the first step of every approach starts from.</summary>
    public static DockingFix None => default;

    /// <summary>True when this fix can be differenced against a later position.</summary>
    /// <remarks>
    /// A zero or non-finite interval means there is nothing to divide by, which is the honest
    /// reading of "no measurement yet" rather than an error: the very first step of an approach
    /// has taken one fix and needs two.
    /// </remarks>
    public bool IsUsable =>
        IntervalSeconds > 0.0 && double.IsFinite(EastM) && double.IsFinite(SouthM);

    /// <summary>Takes a fix at the pose a step is about to be integrated from.</summary>
    /// <param name="state">Pose the fix is taken at.</param>
    /// <param name="intervalSeconds">Length of the step about to be integrated, in seconds.</param>
    /// <returns>The fix to carry into the next step.</returns>
    public static DockingFix At(in SurfaceMotionState state, double intervalSeconds) =>
        new(state.EastM, state.SouthM, Math.Max(0.0, intervalSeconds));
}

/// <summary>How far one docking operation has got, carried between steps.</summary>
/// <remarks>
/// A value rather than mutable controller state, so <see cref="Docking.Advance"/> stays a pure
/// function and a recorded run replays. <paramref name="ClosestRangeM"/> is a running minimum
/// rather than the previous range, because a hull surging on a swell opens and closes the range
/// by a few centimetres every second and comparing against the last value alone would call that
/// an overshoot.
/// </remarks>
/// <param name="Phase">Stage reached.</param>
/// <param name="ElapsedSeconds">Simulated seconds since the operation began.</param>
/// <param name="ClosestRangeM">Smallest range to the berth reached so far, in metres.</param>
/// <param name="AbortReason">Why the operation was abandoned, or <see cref="DockingAbortReason.None"/>.</param>
/// <param name="PreviousFix">
/// Where the vessel was at the previous step, and how long the step between then and now was.
/// Optional so that a case stating an approach in literals still constructs, and defaulted to
/// <see cref="DockingFix.None"/>, which <see cref="Docking.Advance"/> reads as "no ground-track
/// measurement available yet" — and on which it will not secure a vessel.
/// </param>
/// <param name="SmoothedSetEus">
/// The set the approach has been flown in, in metres per second in the scene frame, smoothed over
/// the hull's surge time constant: what <see cref="DockingAbortReason.SetExceedsAuthority"/> is
/// decided on. Defaulted to slack water, which is where a freshly begun approach starts it, so a
/// gust at the moment a dock is commanded cannot abandon it; the steering never reads it.
/// </param>
public readonly record struct DockingProgress(
    DockingPhase Phase,
    double ElapsedSeconds,
    double ClosestRangeM,
    DockingAbortReason AbortReason,
    DockingFix PreviousFix = default,
    Vector3 SmoothedSetEus = default)
{
    /// <summary>A freshly begun operation, at the approach stage with nothing elapsed.</summary>
    public static DockingProgress Begin =>
        new(DockingPhase.Approach, 0.0, double.PositiveInfinity, DockingAbortReason.None);

    /// <summary>Nothing running.</summary>
    public static DockingProgress Inactive =>
        new(DockingPhase.Inactive, 0.0, double.PositiveInfinity, DockingAbortReason.None);

    /// <summary>True while the operation is still being flown.</summary>
    public bool IsActive =>
        Phase is DockingPhase.Approach or DockingPhase.Corridor or DockingPhase.Final;

    /// <summary>True once the vessel is secured at the terminal pose.</summary>
    public bool IsMoored => Phase == DockingPhase.Moored;

    /// <summary>True once the operation has been abandoned.</summary>
    public bool HasAborted => Phase == DockingPhase.Aborted;

    /// <summary>Abandons the operation, naming why.</summary>
    /// <param name="reason">Condition that abandoned it.</param>
    /// <returns>Progress in the aborted phase.</returns>
    public DockingProgress AbortedFor(DockingAbortReason reason) =>
        this with { Phase = DockingPhase.Aborted, AbortReason = reason };
}

/// <summary>What one step of a docking operation produced.</summary>
/// <param name="Setpoint">What to ask the actuators for this step.</param>
/// <param name="Progress">Progress to carry into the next step.</param>
/// <param name="RangeM">Range to the berth, in metres.</param>
/// <param name="LateralOffsetM">Distance from the corridor centreline, in metres. Always non-negative.</param>
/// <param name="HeadingErrorRad">Signed error against the terminal heading, in radians.</param>
/// <param name="SpeedLimitMps">Stage ceiling on the closure over the ground in force this step, in metres per second.</param>
/// <param name="ApproachSpeedMps">
/// Rate the vessel is closing on the berth, in metres per second; negative while opening. The
/// component of <paramref name="GroundSpeedMps"/> along the bearing to the berth.
/// </param>
/// <param name="GroundSpeedMps">
/// Speed over the ground, in metres per second: the quantity
/// <see cref="DockingPlan.TerminalSpeedMps"/> is compared against, published so a caller can see
/// the number the decision was made on rather than infer it from a log reading, or from a closing
/// rate, that measures something else.
/// </param>
/// <param name="HasMoored">True only on the step that secured the vessel.</param>
/// <param name="HasAborted">True only on the step that abandoned the operation.</param>
public readonly record struct DockingOutcome(
    SurfaceSetpoint Setpoint,
    DockingProgress Progress,
    double RangeM,
    double LateralOffsetM,
    double HeadingErrorRad,
    double SpeedLimitMps,
    double ApproachSpeedMps,
    double GroundSpeedMps,
    bool HasMoored,
    bool HasAborted);
