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
using ResQ.Simulation.Engine.Environment;
using ResQ.Viz.Web.Models;
using ResQ.Viz.Web.Services.Assets;
using ResQ.Viz.Web.Services.Assets.Surface;
using Xunit;

namespace ResQ.Viz.Web.Tests;

/// <summary>The berthing envelope in a set, pinned at its edge, and the berths beside a bank that must still moor.</summary>
/// <remarks>
/// <b>The edge, not the middle.</b> Each case is the strongest set, in its direction and from its
/// starting heading, that moors among 0, 0.1, 0.3, 0.5, 0.75, 1.0, 1.5 and 2.0 m/s of current;
/// the next strength on that grid is asserted to
/// fail by name. A law that shrinks the envelope fails the first kind, and a law that buys a
/// wider one by securing hulls still sliding past the berth fails the speed assertion: the
/// ground speed on the step that secured the vessel has to be inside the terminal speed.
/// <para>
/// The set always runs east and the berth is put on a bearing from the vessel, so the set's
/// angle to the approach is <c>90 - bearing</c>: 270 is dead ahead, 90 dead astern, 0 and 180 on
/// the beam, the rest on the quarters. The edge is where the terminal pose puts it, not where
/// the steering gives out: with no lateral thrust and ten degrees of heading tolerance, a hull
/// secured at 0.36 m/s over the ground can stand against about 0.37 m/s on the beam, and so
/// 0.30 m/s of current moors there and 0.50 cannot.
/// </para>
/// </remarks>
public sealed partial class SurfaceDockingHardeningTests
{
    /// <summary>Resolution of a single-precision scene position 150 m from the origin, over one step, in metres per second.</summary>
    /// <remarks>
    /// The ground speed here is differenced from the asset's published position, which is a
    /// <see cref="Vector3"/>; the machine differences the double-precision pose. Two float ulps at
    /// 150 m over a sixtieth of a second is about 0.002 m/s, which is the slack a speed measured
    /// from the published position needs against a limit the machine enforced exactly.
    /// </remarks>
    private const double PublishedSpeedResolutionMps = 0.002;

    /// <summary>The strongest set that moors, per direction and starting heading, plus the wind runs that moor.</summary>
    public static TheoryData<double, double, double, double> EnvelopeEdges => new()
    {
        { 270.0, 0.0, 2.0, 0.0 }, { 270.0, 90.0, 2.0, 0.0 },
        { 315.0, 0.0, 0.5, 0.0 }, { 315.0, 90.0, 0.5, 0.0 },
        { 0.0, 0.0, 0.3, 0.0 }, { 0.0, 90.0, 0.3, 0.0 },
        { 45.0, 0.0, 0.5, 0.0 }, { 45.0, 90.0, 0.5, 0.0 },
        { 90.0, 0.0, 2.0, 0.0 }, { 90.0, 90.0, 1.5, 0.0 },
        { 135.0, 0.0, 0.5, 0.0 }, { 135.0, 90.0, 0.5, 0.0 },
        { 180.0, 0.0, 0.3, 0.0 }, { 180.0, 90.0, 0.3, 0.0 },
        { 225.0, 0.0, 0.5, 0.0 }, { 225.0, 90.0, 0.5, 0.0 },
        { 270.0, 0.0, 0.0, BeamWindMps }, { 315.0, 0.0, 0.0, BeamWindMps },
        { 45.0, 0.0, 0.0, BeamWindMps }, { 90.0, 0.0, 0.0, BeamWindMps },
        { 270.0, 0.0, 0.5, BeamWindMps }, { 90.0, 0.0, 0.5, BeamWindMps },
    };

    /// <summary>The first cell beyond the edge in each cross-set direction, and the reason a commanded heading must be refused for.</summary>
    /// <remarks>
    /// On the beam, and in the wind, the set is beyond what a crab inside the terminal heading
    /// tolerance can stand against by a clear margin, and the approach is abandoned by name at the
    /// corridor gate. On the quarters at 0.75 m/s it is beyond the steady bound by only 0.03 m/s,
    /// inside the allowance for the sideslip a turn leaves behind, so the check lets it fly and it
    /// is carried out of the corridor in the final stage: still by name, never by timing out.
    /// <para>
    /// Commanded along the approach bearing, which is the plan an uncommanded dock used to get:
    /// without a commanded heading these cells are now turned head-to-stream, and moor.
    /// </para>
    /// </remarks>
    public static TheoryData<double, double, double, DockingAbortReason> BeyondTheEdge => new()
    {
        { 0.0, 0.5, 0.0, DockingAbortReason.SetExceedsAuthority },
        { 180.0, 0.5, 0.0, DockingAbortReason.SetExceedsAuthority },
        { 0.0, 0.0, BeamWindMps, DockingAbortReason.SetExceedsAuthority },
        { 315.0, 0.5, BeamWindMps, DockingAbortReason.SetExceedsAuthority },
        { 45.0, 0.5, BeamWindMps, DockingAbortReason.SetExceedsAuthority },
        { 315.0, 0.75, 0.0, DockingAbortReason.OutsideCorridor },
        { 45.0, 0.75, 0.0, DockingAbortReason.OutsideCorridor },
    };

    /// <summary>The envelope's edge cells moor, at a ground speed that is a mooring.</summary>
    /// <param name="bearingDeg">Bearing of the berth from the vessel; the set always runs east.</param>
    /// <param name="startOffsetDeg">How far the vessel starts turned off the berth, in degrees.</param>
    /// <param name="currentEastMps">Surface current, in metres per second.</param>
    /// <param name="windEastMps">Wind, in metres per second.</param>
    [Theory]
    [MemberData(nameof(EnvelopeEdges))]
    public void The_Envelope_Edge_Moors_At_A_Ground_Speed_That_Is_A_Mooring(
        double bearingDeg, double startOffsetDeg, double currentEastMps, double windEastMps)
    {
        double terminalSpeedMps = DockingPlan.For(Hull, Vector3.Zero, Vector3.UnitX).TerminalSpeedMps;

        var run = FlyEnvelopeCell(bearingDeg, startOffsetDeg, currentEastMps, windEastMps);

        run.Moored.Should().BeTrue($"this is inside the envelope ({run.Abort})");
        run.GroundSpeedAtEndMps.Should().BeLessThanOrEqualTo(
            terminalSpeedMps + PublishedSpeedResolutionMps,
            "a hull secured faster than the terminal speed over the ground is sliding past its berth");
    }

    /// <summary>The cell beyond the edge fails by name, and not by loitering until the clock runs out.</summary>
    /// <param name="bearingDeg">Bearing of the berth from the vessel; the set always runs east.</param>
    /// <param name="currentEastMps">Surface current, in metres per second.</param>
    /// <param name="windEastMps">Wind, in metres per second.</param>
    /// <param name="expected">Reason the approach must be abandoned for.</param>
    [Theory]
    [MemberData(nameof(BeyondTheEdge))]
    public void Beyond_The_Edge_The_Approach_Fails_By_Name(
        double bearingDeg, double currentEastMps, double windEastMps, DockingAbortReason expected)
    {
        var run = FlyEnvelopeCell(
            bearingDeg, 0.0, currentEastMps, windEastMps, headingRad: bearingDeg * Math.PI / 180.0);

        run.Moored.Should().BeFalse();
        run.Abort.Should().Contain(Docking.ReasonCode(expected));

        if (expected == DockingAbortReason.SetExceedsAuthority)
        {
            run.RangeAtEndM.Should().BeGreaterThan(
                DockingPlan.FinalLengths * Hull.LengthM, "named at the corridor gate, before the final stage");
        }
    }

    /// <summary>With no commanded heading the cells beyond the edge are turned head-to-stream, and moor.</summary>
    /// <remarks>
    /// The rows of <see cref="BeyondTheEdge"/>, then the strongest beam and quarter sets of the
    /// grid from both starting headings, and a fair set past the astern limit, which is reached
    /// by going round the berth.
    /// </remarks>
    /// <param name="bearingDeg">Bearing of the berth from the vessel; the set always runs east.</param>
    /// <param name="startOffsetDeg">How far the vessel starts turned off the berth, in degrees.</param>
    /// <param name="currentEastMps">Surface current, in metres per second.</param>
    /// <param name="windEastMps">Wind, in metres per second.</param>
    [Theory]
    [InlineData(0.0, 0.0, 0.5, 0.0)]
    [InlineData(180.0, 0.0, 0.5, 0.0)]
    [InlineData(0.0, 0.0, 0.0, BeamWindMps)]
    [InlineData(315.0, 0.0, 0.5, BeamWindMps)]
    [InlineData(45.0, 0.0, 0.5, BeamWindMps)]
    [InlineData(315.0, 0.0, 0.75, 0.0)]
    [InlineData(45.0, 0.0, 0.75, 0.0)]
    [InlineData(0.0, 0.0, 2.0, 0.0)]
    [InlineData(180.0, 90.0, 2.0, 0.0)]
    [InlineData(225.0, 0.0, 2.0, 0.0)]
    [InlineData(135.0, 90.0, 2.0, 0.0)]
    [InlineData(0.0, 90.0, 0.5, 0.0)]
    [InlineData(315.0, 90.0, 0.75, 0.0)]
    [InlineData(90.0, 0.0, 3.0, 0.0)]
    public void Head_To_Stream_The_Cells_Beyond_The_Edge_Moor(
        double bearingDeg, double startOffsetDeg, double currentEastMps, double windEastMps)
    {
        double terminalSpeedMps = DockingPlan.For(Hull, Vector3.Zero, Vector3.UnitX).TerminalSpeedMps;

        var run = FlyEnvelopeCell(bearingDeg, startOffsetDeg, currentEastMps, windEastMps);

        run.Moored.Should().BeTrue($"the berth is turned into the stream ({run.Abort})");
        run.GroundSpeedAtEndMps.Should().BeLessThanOrEqualTo(terminalSpeedMps + PublishedSpeedResolutionMps);
    }

    /// <summary>A heading that is not a number is no commanded heading.</summary>
    [Fact]
    public void A_Heading_That_Is_Not_A_Number_Leaves_The_Plan_Free_To_Turn_The_Berth()
    {
        var run = FlyEnvelopeCell(0.0, 0.0, 0.5, 0.0, headingRad: double.NaN);

        run.Moored.Should().BeTrue($"the berth is turned into the stream ({run.Abort})");
    }

    // ─── Beside a bank ──────────────────────────────────────────────────────

    /// <summary>Berths beside a bank, with the stream along it, that moored before the set was compensated still moor.</summary>
    /// <remarks>
    /// A river berth 150 m east with the bank 15 m to one side, and a quay berth 150 m north with
    /// the quay face 15 m beyond it; the stream runs east or west along both. Every case here moored
    /// on the old law, so the steering this replaced it with must not lose it near land — including
    /// the gentle following river and the quay's gentle cross-set, which a law that re-laid the
    /// corridor into the set aborted as an obstructed approach.
    /// </remarks>
    /// <param name="isQuay">True for the quay berth, false for the river berth.</param>
    /// <param name="bankSide">Which side of the river approach the bank lies, plus or minus one; ignored for the quay.</param>
    /// <param name="currentEastMps">Stream along the bank, in metres per second.</param>
    [Theory]
    [InlineData(false, -1, -0.1)]
    [InlineData(false, -1, 0.0)]
    [InlineData(false, -1, 0.1)]
    [InlineData(false, 1, -0.1)]
    [InlineData(false, 1, 0.0)]
    [InlineData(false, 1, 0.1)]
    [InlineData(true, 0, -0.1)]
    [InlineData(true, 0, 0.0)]
    [InlineData(true, 0, 0.1)]
    public void A_Berth_Beside_A_Bank_That_Moored_Before_Still_Moors(bool isQuay, int bankSide, double currentEastMps)
    {
        var (moored, abort) = FlyBesideBank(isQuay, bankSide, currentEastMps);

        moored.Should().BeTrue($"this berth moored before the set was compensated ({abort})");
    }

    /// <summary>What one envelope cell did.</summary>
    /// <param name="Moored">Whether it reached the terminal pose.</param>
    /// <param name="Abort">The abort message, or empty.</param>
    /// <param name="GroundSpeedAtEndMps">Speed over the ground over the step that ended the approach.</param>
    /// <param name="RangeAtEndM">Range to the berth on the step that ended the approach.</param>
    private sealed record EnvelopeRun(bool Moored, string Abort, double GroundSpeedAtEndMps, double RangeAtEndM);

    /// <summary>Flies one envelope cell from the origin to a berth on a bearing.</summary>
    /// <param name="bearingDeg">Bearing of the berth, in degrees.</param>
    /// <param name="startOffsetDeg">Starting heading off the bearing, in degrees.</param>
    /// <param name="currentEastMps">East-setting current, in metres per second.</param>
    /// <param name="windEastMps">East-blowing wind, in metres per second.</param>
    /// <param name="headingRad">Commanded berth heading, or null to command none.</param>
    /// <returns>What the approach did.</returns>
    private static EnvelopeRun FlyEnvelopeCell(
        double bearingDeg,
        double startOffsetDeg,
        double currentEastMps,
        double windEastMps,
        double? headingRad = null)
    {
        double bearingRad = bearingDeg * Math.PI / 180.0;
        var berth = new Vector3(
            (float)(SetApproachRangeM * Math.Sin(bearingRad)), 0f, (float)(-SetApproachRangeM * Math.Cos(bearingRad)));
        var rig = new VesselRig(
            new Sea(currentEastMps, windEastMps), bearingRad + (startOffsetDeg * Math.PI / 180.0), Vector3.Zero);
        rig.Asset.Apply(Command(AssetCommandKind.Dock, berth) with { HeadingRad = headingRad })
            .IsAccepted.Should().BeTrue();

        var previous = rig.Asset.PositionEus;
        double speed = double.NaN;

        for (int step = 0; step < SetApproachSteps; step++)
        {
            var here = rig.Asset.PositionEus;
            if (rig.Log.Exists(e => e.Code is Docking.MooredCode or Docking.AbortedCode))
            {
                break;
            }

            speed = Vector3.Distance(here with { Y = 0f }, previous with { Y = 0f }) / Dt;
            previous = here;
            rig.Step();
        }

        return new EnvelopeRun(
            rig.Log.Exists(e => e.Code == Docking.MooredCode),
            rig.Log.Find(e => e.Code == Docking.AbortedCode)?.Message ?? string.Empty,
            speed,
            Vector3.Distance(previous with { Y = 0f }, berth));
    }

    /// <summary>Flies one berth beside a bank, through the asset, on the bank's own water.</summary>
    /// <param name="isQuay">True for the quay berth, false for the river berth.</param>
    /// <param name="bankSide">Side of the river approach the bank lies on.</param>
    /// <param name="currentEastMps">Stream along the bank, in metres per second.</param>
    /// <returns>Whether it moored, and any abort message.</returns>
    private static (bool Moored, string? Abort) FlyBesideBank(bool isQuay, int bankSide, double currentEastMps)
    {
        var berth = isQuay ? new Vector3(0f, 0f, -(float)SetApproachRangeM) : new Vector3((float)SetApproachRangeM, 0f, 0f);
        Func<double, double, double> towardsBankM = isQuay
            ? (_, south) => -(south + SetApproachRangeM)
            : (_, south) => bankSide * south;
        var water = new Bank(currentEastMps, towardsBankM);
        var asset = new SurfaceAsset(
            AssetProfiles.Create(RigId, VehicleClass.SurfaceVessel),
            SurfaceDynamics.For(Hull),
            water,
            Vector3.Zero,
            isQuay ? North : Math.PI / 2.0);
        var random = new Random(FixedSeed);
        var log = new List<AssetEvent>();

        asset.Apply(Command(AssetCommandKind.Dock, berth)).IsAccepted.Should().BeTrue();

        for (long tick = 1; tick <= SetApproachSteps; tick++)
        {
            if (log.Exists(e => e.Code is Docking.MooredCode or Docking.AbortedCode))
            {
                break;
            }

            asset.Step(new AssetStepContext(
                DeltaSeconds: Dt,
                SimulationTimeSeconds: tick * Dt,
                Tick: tick,
                Environment: water.Sample(asset.PositionEus, Hull.FootprintRadiusM),
                Peers: [],
                Random: random));
            log.AddRange(asset.DrainEvents());
        }

        return (log.Exists(e => e.Code == Docking.MooredCode), log.Find(e => e.Code == Docking.AbortedCode)?.Message);
    }

    /// <summary>Deep water with a straight bank and a stream along it.</summary>
    /// <remarks>
    /// The bed rises from 30 m deep to 3 m above the surface over the ten metres before the bank
    /// line, 15 m from the berth, and the stream runs only over water. Analytic, like
    /// <see cref="Sea"/>, so the bank is exactly where the case says it is.
    /// </remarks>
    /// <param name="currentEastMps">Stream, east-going, in metres per second.</param>
    /// <param name="towardsBankM">Distance towards the bank from a point's easting and southing, in metres.</param>
    private sealed class Bank(double currentEastMps, Func<double, double, double> towardsBankM) : IEnvironmentSampler
    {
        /// <summary>Distance from the berth's line to the bank, in metres.</summary>
        private const double BankAtM = 15.0;

        private readonly Vector3 _current = new((float)currentEastMps, 0f, 0f);

        /// <inheritdoc />
        public double SeaLevelM => 0.0;

        /// <inheritdoc />
        public IWindField Wind { get; } = new UniformWind(Vector3.Zero);

        /// <inheritdoc />
        public double GetElevation(double x, double z) =>
            -30.0 + (33.0 * Math.Clamp((towardsBankM(x, z) - (BankAtM - 10.0)) / 10.0, 0.0, 1.0));

        /// <inheritdoc />
        public Vector3 GetTerrainNormal(double x, double z, double spacingM) => Vector3.UnitY;

        /// <inheritdoc />
        public EnvironmentSample Sample(Vector3 positionEus, double normalSpacingM)
        {
            double elevation = GetElevation(positionEus.X, positionEus.Z);
            bool isWater = elevation < SeaLevelM;

            return new EnvironmentSample(
                PositionEus: positionEus,
                WindEus: Vector3.Zero,
                Visibility: 1.0,
                Precipitation: 0.0,
                SurfaceCurrentEus: isWater ? _current : Vector3.Zero,
                TerrainElevationM: elevation,
                TerrainNormalEus: Vector3.UnitY,
                SurfaceMaterial: isWater ? SurfaceType.Water : SurfaceType.BareGround,
                WaterSurfaceElevationM: isWater ? SeaLevelM : null,
                BathymetricElevationM: isWater ? elevation : null,
                Zones: []);
        }
    }
}
