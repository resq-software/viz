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
using ResQ.Viz.Web.Services;
using ResQ.Viz.Web.Services.Assets;
using ResQ.Viz.Web.Services.Assets.Surface;
using Xunit;

namespace ResQ.Viz.Web.Tests;

// When a berth is turned head-to-stream and when it is left alone: the trigger, the room, the
// time budget and the navigability gate. How the turned berth is then flown is in Routing.cs.
public sealed partial class SurfaceDockingHardeningTests
{
    /// <summary>Range the gate cases put the berth at, in metres.</summary>
    private const float GateRangeM = 150f;

    /// <summary>Every current cell of the yardstick grid, and whether its berth is turned.</summary>
    /// <remarks>
    /// Eight set directions and nine strengths. The starting heading is not an input of the
    /// trigger. The strongest of these sets the straight approach moors is 2.0 m/s ahead or
    /// astern, 0.5 on the quarters and 0.3 on the beam, measured by flying the grid before the
    /// berth could turn. Between the grid's strengths the two do not coincide: a beam set of
    /// 0.4 m/s is turned although the straight approach moors it from 150 m.
    /// </remarks>
    public static TheoryData<double, double, bool> YardstickCells()
    {
        var cells = new TheoryData<double, double, bool>();
        (double Bearing, double Strongest)[] edges =
        [
            (270.0, 2.0), (315.0, 0.5), (0.0, 0.3), (45.0, 0.5),
            (90.0, 2.0), (135.0, 0.5), (180.0, 0.3), (225.0, 0.5),
        ];

        foreach (var (bearing, strongest) in edges)
        {
            foreach (double current in new[] { 0.0, 0.1, 0.2, 0.3, 0.5, 0.75, 1.0, 1.5, 2.0 })
            {
                cells.Add(bearing, current, current > strongest);
            }
        }

        return cells;
    }

    /// <summary>On the yardstick grid the berth is turned for the cells the straight approach cannot moor.</summary>
    /// <param name="bearingDeg">Bearing of the berth from the vessel; the current sets east.</param>
    /// <param name="currentEastMps">Surface current, in metres per second.</param>
    /// <param name="isTurned">Whether the berth must be turned head-to-stream.</param>
    [Theory]
    [MemberData(nameof(YardstickCells))]
    public void On_The_Yardstick_Grid_The_Berth_Is_Turned_Where_The_Straight_Approach_Cannot_Moor(
        double bearingDeg, double currentEastMps, bool isTurned)
    {
        double bearingRad = bearingDeg * Math.PI / 180.0;
        var berth = CoordinateFrames.BearingToEusVector(bearingRad, GateRangeM);
        var state = SurfaceMotionState.DeadInTheWater(0.0, 0.0, bearingRad);
        var drift = Dynamics.Resolve(
            state, new SurfaceConditions(East(currentEastMps), Vector3.Zero, double.PositiveInfinity))
            .DriftVelocityEus;
        var straight = DockingPlan.For(Hull, Vector3.Zero, berth);

        var plan = DockingPlan.Stemming(straight, Hull, Vector3.Zero, drift, _ => true);

        ReferenceEquals(plan, straight).Should().Be(!isTurned);
    }

    /// <summary>A turned berth heads into the drift, with its corridor laid from the stand-by point.</summary>
    [Fact]
    public void A_Turned_Berth_Heads_Into_The_Drift_From_A_Stand_By_Point_Down_Stream()
    {
        var straight = NorthBerth();

        var plan = DockingPlan.Stemming(straight, Hull, Vector3.Zero, East(0.92), _ => true);

        plan.BerthHeadingRad.Should().BeApproximately(1.5 * Math.PI, 1e-6, "an east-going drift is stemmed heading west");
        plan.EntryEus.X.Should().BeApproximately(97.5f, 1e-3f);
        plan.EntryEus.Z.Should().BeApproximately(-GateRangeM, 1e-3f);
        plan.Route!.StandbyEus.Should().Be(plan.EntryEus);
        plan.Route.StandOffRadiusM.Should().BeApproximately(39.0 + 12.0 + (0.92 * 6.0), 1e-5);
        plan.TimeoutSeconds.Should().Be(straight.TimeoutSeconds, "the budget is the straight run's");
    }

    /// <summary>The geography the design names refuses the turn, and open water in its place does not.</summary>
    /// <param name="scene">Which piece of land.</param>
    [Theory]
    [InlineData("bank to port")]
    [InlineData("bank to starboard")]
    [InlineData("quay beyond the berth")]
    [InlineData("onshore wind")]
    [InlineData("land behind the berth")]
    public void Land_Where_The_Turn_Would_Go_Leaves_The_Plan_Straight(string scene)
    {
        // Berth, drift and water: the berth 150 m away, the stream across or along the approach.
        var (berth, drift, isWater) = scene switch
        {
            "bank to port" => (new Vector3(GateRangeM, 0f, 0f), new Vector3(0f, 0f, -0.92f), (Func<Vector3, bool>)(p => p.Z > -15f)),
            "bank to starboard" => (new Vector3(GateRangeM, 0f, 0f), new Vector3(0f, 0f, -0.92f), p => p.Z < 15f),
            "quay beyond the berth" => (new Vector3(0f, 0f, -GateRangeM), East(0.92), p => p.Z > -GateRangeM - 15f),
            "onshore wind" => (new Vector3(0f, 0f, -GateRangeM), East(0.48), p => p.X < 15f),
            _ => (new Vector3(GateRangeM, 0f, 0f), East(2.76), p => p.X < GateRangeM + 40f),
        };
        var straight = DockingPlan.For(Hull, Vector3.Zero, berth);

        DockingPlan.Stemming(straight, Hull, Vector3.Zero, drift, _ => true).Route.Should().NotBeNull();
        DockingPlan.Stemming(straight, Hull, Vector3.Zero, drift, isWater).Should().BeSameAs(straight);
    }

    /// <summary>Each piece of water the gate checks, pinned by an obstacle only that piece reaches.</summary>
    /// <param name="eastM">Easting of the obstacle.</param>
    /// <param name="southM">Southing of the obstacle.</param>
    /// <param name="radiusM">Radius of the obstacle.</param>
    [Theory]
    [InlineData(0.0, 24.0, 4.0)]       // behind the vessel: the water it reverses in
    [InlineData(42.0, 0.0, 4.0)]       // down-stream of that
    [InlineData(80.0, -170.0, 2.0)]    // abreast the stand-by point: the turn-in disc
    [InlineData(138.6, -150.0, 3.6)]   // down-stream of the stand-by point
    [InlineData(20.0, -157.0, 1.5)]    // beside the corridor
    [InlineData(68.25, -159.6, 1.0)]   // in the flare a joining hull closes through
    [InlineData(60.5, -67.4, 2.0)]     // beside the route leg
    public void An_Obstacle_In_Any_Water_The_Turn_Needs_Leaves_The_Plan_Straight(
        double eastM, double southM, double radiusM)
    {
        var straight = NorthBerth();

        DockingPlan.Stemming(straight, Hull, Vector3.Zero, East(0.92), Clear((eastM, southM, radiusM)))
            .Should().BeSameAs(straight);
    }

    /// <summary>Going round the berth, the inside of the arc and the probe's reach beyond it are both checked.</summary>
    /// <remarks>
    /// A fair set past the astern limit puts the stand-by point beyond the berth, so the route goes
    /// round it on a 67.6 m circle. At 53 m from the berth only the band about the route reaches,
    /// and at 86.4 m only the probe looking along the tangent. Each is blocked on both sides.
    /// </remarks>
    /// <param name="eastM">Easting of the two obstacles; the berth is at 150.</param>
    /// <param name="abreastM">Distance of each north and south of the berth's line.</param>
    /// <param name="radiusM">Radius of each.</param>
    [Theory]
    [InlineData(150.0, 53.0, 2.5)]
    [InlineData(137.0, 85.4, 2.4)]
    public void The_Arc_Round_The_Berth_Is_Checked_Inside_And_Ahead(double eastM, double abreastM, double radiusM)
    {
        var straight = EastBerth();

        DockingPlan.Stemming(
            straight, Hull, Vector3.Zero, East(2.76),
            Clear((eastM, abreastM, radiusM), (eastM, -abreastM, radiusM)))
            .Should().BeSameAs(straight);
    }

    /// <summary>With one way round blocked the other is taken.</summary>
    [Fact]
    public void With_One_Side_Blocked_The_Berth_Is_Rounded_By_The_Other()
    {
        var straight = EastBerth();

        var north = DockingPlan.Stemming(
            straight, Hull, Vector3.Zero, East(2.76), Clear((GateRangeM, -62.0, 10.0)));
        var south = DockingPlan.Stemming(
            straight, Hull, Vector3.Zero, East(2.76), Clear((GateRangeM, 62.0, 10.0)));

        north.Route.Should().NotBeNull();
        south.Route.Should().NotBeNull();
        north.Route!.Clockwise.Should().BeFalse("clockwise from the west is by the north");
        south.Route!.Clockwise.Should().BeTrue();
    }

    /// <summary>With both sides open the shorter way round is taken.</summary>
    /// <param name="berthSouthM">Southing of a berth 150 m east, off the line through the vessel.</param>
    /// <param name="isClockwise">Which way round is shorter.</param>
    [Theory]
    [InlineData(-40.0f, false)]
    [InlineData(40.0f, true)]
    public void The_Shorter_Way_Round_Is_Preferred(float berthSouthM, bool isClockwise)
    {
        var straight = DockingPlan.For(Hull, Vector3.Zero, new Vector3(GateRangeM, 0f, berthSouthM));

        var plan = DockingPlan.Stemming(straight, Hull, Vector3.Zero, East(2.76), _ => true);

        plan.Route!.Clockwise.Should().Be(isClockwise);
    }

    /// <summary>Inside a corridor and a turning radius of the berth there is no room to turn it.</summary>
    /// <param name="rangeM">Range to the berth.</param>
    /// <param name="isTurned">Whether there is room.</param>
    [Theory]
    [InlineData(50.5f, false)]
    [InlineData(52.0f, true)]
    public void A_Berth_Closer_Than_A_Corridor_And_A_Turn_Is_Not_Turned(float rangeM, bool isTurned)
    {
        // A generous budget, so that room is the only thing that can refuse.
        var straight = DockingPlan.For(Hull, Vector3.Zero, new Vector3(0f, 0f, -rangeM))
            with
        { TimeoutSeconds = 1000.0 };

        var plan = DockingPlan.Stemming(straight, Hull, Vector3.Zero, East(0.92), _ => true);

        ReferenceEquals(plan, straight).Should().Be(!isTurned);
    }

    /// <summary>A route the straight run's time budget cannot cover is not taken.</summary>
    [Fact]
    public void A_Route_Longer_Than_The_Time_Budget_Allows_Is_Not_Taken()
    {
        var straight = DockingPlan.For(Hull, Vector3.Zero, new Vector3(55f, 0f, 0f));
        var unhurried = straight with { TimeoutSeconds = 1000.0 };

        DockingPlan.Stemming(straight, Hull, Vector3.Zero, East(2.76), _ => true).Should().BeSameAs(straight);
        DockingPlan.Stemming(unhurried, Hull, Vector3.Zero, East(2.76), _ => true).Route.Should().NotBeNull();
    }

    /// <summary>A route too long to check in one command is not taken.</summary>
    /// <param name="rangeM">Range to the berth.</param>
    /// <param name="isTurned">Whether the route is within the walk's bound.</param>
    [Theory]
    [InlineData(1000f, true)]
    [InlineData(2000f, false)]
    public void A_Route_Too_Long_To_Check_Is_Not_Taken(float rangeM, bool isTurned)
    {
        var straight = DockingPlan.For(Hull, Vector3.Zero, new Vector3(0f, 0f, -rangeM));

        var plan = DockingPlan.Stemming(straight, Hull, Vector3.Zero, East(0.92), _ => true);

        ReferenceEquals(plan, straight).Should().Be(!isTurned);
    }

    /// <summary>A set the hull cannot stem even bows-on has no heading to be turned to.</summary>
    /// <param name="driftEastMps">Drift; the workboat's 6 m/s and its mooring speed lie between the cases.</param>
    /// <param name="isTurned">Whether the berth is turned.</param>
    [Theory]
    [InlineData(5.9, true)]
    [InlineData(6.44, false)]
    public void A_Set_Too_Strong_To_Stem_Bows_On_Leaves_The_Plan_Straight(double driftEastMps, bool isTurned)
    {
        var straight = EastBerth();

        var plan = DockingPlan.Stemming(straight, Hull, Vector3.Zero, East(driftEastMps), _ => true);

        ReferenceEquals(plan, straight).Should().Be(!isTurned);
    }

    /// <summary>However strong the drift, the stand-off circle stays a turning radius short of the stand-by point.</summary>
    [Fact]
    public void The_Stand_Off_Circle_Never_Reaches_The_Stand_By_Point()
    {
        Docking.StandOffRadiusM(39.0, Hull, 10.0).Should().BeApproximately(97.5 - 12.0, 1e-9);
    }

    /// <summary>A hull that turns wider than its stand-by range has no circle to keep outside, so its berth is left alone.</summary>
    /// <remarks>
    /// The stand-off radius is capped a turning radius short of the stand-by point, 97.5 m from
    /// the berth on a 6.5 m hull, so a 100 m turning radius leaves no radius at all. The plan has
    /// to come back straight rather than fail validation inside the command.
    /// </remarks>
    [Fact]
    public void A_Hull_Turning_Wider_Than_Its_Stand_By_Range_Is_Left_Straight()
    {
        var wide = Hull with { MinTurnRadiusM = 100.0 };
        var straight = DockingPlan.For(wide, Vector3.Zero, new Vector3(0f, 0f, -GateRangeM));

        var stemming = () => DockingPlan.Stemming(straight, wide, Vector3.Zero, East(1.0), _ => true);

        ReferenceEquals(stemming.Should().NotThrow().Subject, straight).Should().BeTrue();
    }

    /// <summary>A dock re-issued during an approach is announced when it changes the route the operator was told about, and only then.</summary>
    /// <remarks>
    /// The started event is raised on entering the approach, so a dock re-issued while already in
    /// it raises nothing. That is harmless while every approach is the straight one asked for; a
    /// route the asset chose for itself must not be taken up, or dropped, unannounced.
    /// </remarks>
    [Fact]
    public void A_Redock_Is_Announced_When_It_Changes_The_Route_And_Only_Then()
    {
        var rig = new DockEventRig(new ChangingSea(0.0));
        var berth = new Vector3(0f, 0f, -GateRangeM);

        rig.StartedAfter(Command(AssetCommandKind.Dock, berth)).Should().ContainSingle()
            .Which.Message.Should().NotContain("head-to-stream");
        rig.StartedAfter(Command(AssetCommandKind.Dock, berth)).Should().BeEmpty(
            "a straight approach re-issued as the same straight approach is not news");

        rig.Water.CurrentEastMps = 1.0;
        rig.StartedAfter(Command(AssetCommandKind.Dock, berth)).Should().ContainSingle()
            .Which.Message.Should().Contain("head-to-stream");
        rig.StartedAfter(Command(AssetCommandKind.Dock, berth) with { HeadingRad = North }).Should().ContainSingle()
            .Which.Message.Should().NotContain("head-to-stream");
    }

    /// <summary>A dock re-issued from inside a corridor onto a route is announced as it falls back to the approach.</summary>
    /// <remarks>25 m from its berth the first plan is in its corridor from the first step.</remarks>
    [Fact]
    public void A_Redock_From_The_Corridor_Onto_A_Route_Is_Announced()
    {
        var rig = new DockEventRig(new ChangingSea(0.0));
        rig.StartedAfter(Command(AssetCommandKind.Dock, new Vector3(0f, 0f, -25f)));

        rig.Water.CurrentEastMps = 1.0;

        rig.StartedAfter(Command(AssetCommandKind.Dock, new Vector3(0f, 0f, -GateRangeM))).Should().ContainSingle()
            .Which.Message.Should().Contain("head-to-stream");
    }

    /// <summary>The turn is decided on the weather at the command, not the weather at the last step.</summary>
    /// <remarks>A paused room changes its weather without stepping its assets.</remarks>
    /// <param name="steppedEastMps">Current as the asset was built.</param>
    /// <param name="commandedEastMps">Current as the dock command arrives, with no step between.</param>
    /// <param name="isTurned">Whether the berth is turned.</param>
    [Theory]
    [InlineData(1.0, 0.0, false)]
    [InlineData(0.0, 1.0, true)]
    public void The_Turn_Is_Decided_On_The_Set_At_The_Command(
        double steppedEastMps, double commandedEastMps, bool isTurned)
    {
        var water = new ChangingSea(steppedEastMps);
        var asset = new SurfaceAsset(
            AssetProfiles.Create(RigId, VehicleClass.SurfaceVessel),
            SurfaceDynamics.For(Hull),
            water,
            Vector3.Zero,
            North);
        water.CurrentEastMps = commandedEastMps;

        asset.Apply(Command(AssetCommandKind.Dock, new Vector3(0f, 0f, -GateRangeM))).IsAccepted.Should().BeTrue();
        asset.Step(new AssetStepContext(
            DeltaSeconds: Dt,
            SimulationTimeSeconds: Dt,
            Tick: 1,
            Environment: water.Sample(Vector3.Zero, Hull.FootprintRadiusM),
            Peers: [],
            Random: new Random(FixedSeed)));

        var started = asset.DrainEvents().Should().ContainSingle(e => e.Code == Docking.StartedCode).Subject;

        started.Message.Contains("head-to-stream", StringComparison.Ordinal).Should().Be(isTurned);
    }

    /// <summary>Through the asset, the gate refuses cautionary and unsurveyed water and a position-denied zone.</summary>
    /// <param name="patch">What lies across the route, halfway to the stand-by point.</param>
    /// <param name="isTurned">Whether the berth is still turned.</param>
    [Theory]
    [InlineData("nothing", true)]
    [InlineData("speed limit", false)]
    [InlineData("unsurveyed", false)]
    [InlineData("gnss-denied", false)]
    public void The_Asset_Routes_Only_Through_Open_Water(string patch, bool isTurned)
    {
        var water = new PatchedSea(patch);
        var asset = new SurfaceAsset(
            AssetProfiles.Create(RigId, VehicleClass.SurfaceVessel),
            SurfaceDynamics.For(Hull),
            water,
            Vector3.Zero,
            North);

        asset.Apply(Command(AssetCommandKind.Dock, new Vector3(0f, 0f, -GateRangeM))).IsAccepted.Should().BeTrue();
        asset.Step(new AssetStepContext(
            DeltaSeconds: Dt,
            SimulationTimeSeconds: Dt,
            Tick: 1,
            Environment: water.Sample(Vector3.Zero, Hull.FootprintRadiusM),
            Peers: [],
            Random: new Random(FixedSeed)));

        var started = asset.DrainEvents().Should().ContainSingle(e => e.Code == Docking.StartedCode).Subject;

        started.Message.Contains("head-to-stream", StringComparison.Ordinal).Should().Be(isTurned);
    }

    /// <summary>A routed plan with an unusable route does not validate.</summary>
    /// <param name="eastM">Easting of the stand-by point.</param>
    /// <param name="radiusM">Stand-off radius.</param>
    [Theory]
    [InlineData(float.NaN, 60.0)]
    [InlineData(97.5f, 0.0)]
    [InlineData(97.5f, double.NaN)]
    public void A_Route_That_Cannot_Be_Flown_Does_Not_Validate(float eastM, double radiusM)
    {
        var plan = NorthBerth() with { Route = new DockingRoute(new Vector3(eastM, 0f, -150f), radiusM, true) };

        var validate = () => plan.Validated(nameof(plan));

        validate.Should().Throw<ArgumentException>();
    }

    private static Vector3 East(double mps) => new((float)mps, 0f, 0f);

    private static DockingPlan NorthBerth() =>
        DockingPlan.For(Hull, Vector3.Zero, new Vector3(0f, 0f, -GateRangeM));

    private static DockingPlan EastBerth() =>
        DockingPlan.For(Hull, Vector3.Zero, new Vector3(GateRangeM, 0f, 0f));

    /// <summary>Open water everywhere but inside the given discs.</summary>
    private static Func<Vector3, bool> Clear(params (double EastM, double SouthM, double RadiusM)[] obstacles) =>
        p => obstacles.All(o => Math.Sqrt(Math.Pow(p.X - o.EastM, 2.0) + Math.Pow(p.Z - o.SouthM, 2.0)) > o.RadiusM);

    /// <summary>Deep water whose east-going current can be changed between calls.</summary>
    /// <param name="currentEastMps">Current to start with.</param>
    private sealed class ChangingSea(double currentEastMps) : IEnvironmentSampler
    {
        private readonly Sea _still = new();

        /// <summary>Surface current setting east, in metres per second.</summary>
        public double CurrentEastMps { get; set; } = currentEastMps;

        /// <inheritdoc />
        public double SeaLevelM => _still.SeaLevelM;

        /// <inheritdoc />
        public IWindField Wind => _still.Wind;

        /// <inheritdoc />
        public double GetElevation(double x, double z) => _still.GetElevation(x, z);

        /// <inheritdoc />
        public Vector3 GetTerrainNormal(double x, double z, double spacingM) => Vector3.UnitY;

        /// <inheritdoc />
        public EnvironmentSample Sample(Vector3 positionEus, double normalSpacingM) =>
            _still.Sample(positionEus, normalSpacingM) with { SurfaceCurrentEus = East(CurrentEastMps) };
    }

    /// <summary>A dock re-issued off a route onto a berth inside the corridor is announced, though it never re-enters the approach.</summary>
    [Fact]
    public void A_Redock_Off_A_Route_Into_The_Corridor_Is_Announced()
    {
        var rig = new DockEventRig(new ChangingSea(1.0));
        rig.StartedAfter(Command(AssetCommandKind.Dock, new Vector3(0f, 0f, -GateRangeM))).Should().ContainSingle()
            .Which.Message.Should().Contain("head-to-stream");

        rig.Water.CurrentEastMps = 0.0;

        rig.StartedAfter(Command(AssetCommandKind.Dock, rig.Asset.PositionEus + new Vector3(0f, 0f, -25f)))
            .Should().ContainSingle()
            .Which.Message.Should().NotContain("head-to-stream");
    }

    /// <summary>An attempt that has ended takes its route with it: the next attempt announces as if there had been none.</summary>
    /// <remarks>
    /// Compared with a vessel that never routed rather than with a fixed count, so the case pins
    /// only that the route is not carried over, whatever a dock from inside the corridor raises.
    /// </remarks>
    [Fact]
    public void A_Route_From_An_Ended_Attempt_Is_Not_Carried_Into_The_Next()
    {
        var control = new DockEventRig(new ChangingSea(0.0));
        int expected = control.StartedAfter(Command(AssetCommandKind.Dock, new Vector3(0f, 0f, -25f))).Count;

        var rig = new DockEventRig(new ChangingSea(1.0));
        rig.StartedAfter(Command(AssetCommandKind.Dock, new Vector3(0f, 0f, -GateRangeM))).Should().ContainSingle()
            .Which.Message.Should().Contain("head-to-stream");
        rig.StartedAfter(Command(AssetCommandKind.Stop));
        rig.Water.CurrentEastMps = 0.0;

        rig.StartedAfter(Command(AssetCommandKind.Dock, rig.Asset.PositionEus + new Vector3(0f, 0f, -25f)))
            .Should().HaveCount(expected);
    }

    /// <summary>One vessel on a changing sea, for counting docking started events across re-issued commands.</summary>
    private sealed class DockEventRig
    {
        private long _tick;

        /// <summary>Spawns the vessel at the origin, heading north.</summary>
        /// <param name="water">Sea the vessel floats on.</param>
        public DockEventRig(ChangingSea water)
        {
            Water = water;
            Asset = new SurfaceAsset(
                AssetProfiles.Create(RigId, VehicleClass.SurfaceVessel),
                SurfaceDynamics.For(Hull),
                water,
                Vector3.Zero,
                North);
        }

        /// <summary>Sea the vessel floats on, whose current a case may change between commands.</summary>
        public ChangingSea Water { get; }

        /// <summary>The vessel.</summary>
        public SurfaceAsset Asset { get; }

        /// <summary>Applies a command, steps half a second, and returns the started events raised.</summary>
        /// <param name="command">Command to apply; it must be accepted.</param>
        /// <returns>The docking started events raised over the half second.</returns>
        public List<AssetEvent> StartedAfter(SimulatedAssetCommand command)
        {
            Asset.Apply(command).IsAccepted.Should().BeTrue();
            var events = new List<AssetEvent>();

            for (int step = 0; step < 30; step++)
            {
                var before = Asset.PositionEus;
                _tick++;
                Asset.Step(new AssetStepContext(
                    DeltaSeconds: Dt,
                    SimulationTimeSeconds: _tick * Dt,
                    Tick: _tick,
                    Environment: Water.Sample(before, Hull.FootprintRadiusM),
                    Peers: [],
                    Random: new Random(FixedSeed)));
                events.AddRange(Asset.DrainEvents());
            }

            return events.FindAll(e => e.Code == Docking.StartedCode);
        }
    }

    /// <summary>Deep water with an east-going current and one patch across the turned route.</summary>
    /// <param name="patch">What the patch is.</param>
    private sealed class PatchedSea(string patch) : IEnvironmentSampler
    {
        private readonly Sea _sea = new(currentEastMps: 1.0);

        /// <inheritdoc />
        public double SeaLevelM => _sea.SeaLevelM;

        /// <inheritdoc />
        public IWindField Wind => _sea.Wind;

        /// <inheritdoc />
        public double GetElevation(double x, double z) => _sea.GetElevation(x, z);

        /// <inheritdoc />
        public Vector3 GetTerrainNormal(double x, double z, double spacingM) => Vector3.UnitY;

        /// <inheritdoc />
        public EnvironmentSample Sample(Vector3 positionEus, double normalSpacingM)
        {
            var sample = _sea.Sample(positionEus, normalSpacingM);

            if (Math.Sqrt(Math.Pow(positionEus.X - 48.75, 2.0) + Math.Pow(positionEus.Z + 75.0, 2.0)) > 6.0)
            {
                return sample;
            }

            return patch switch
            {
                "speed limit" => sample with { Zones = [new EnvironmentZone("z", "no-wake", false, 2.0)] },
                "gnss-denied" => sample with { Zones = [new EnvironmentZone("z", "gnss-denied", false)] },
                "unsurveyed" => sample with { BathymetricElevationM = null, TerrainElevationM = double.NaN },
                _ => sample,
            };
        }
    }
}
