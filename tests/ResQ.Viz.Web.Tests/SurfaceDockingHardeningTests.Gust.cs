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

/// <summary>The set the authority check is decided on: the set the hull has been in, not the last gust.</summary>
/// <remarks>
/// The weather's turbulent mode, which an operator can select, adds gusts of up to thirty per
/// cent of the wind on each axis and redraws them every second. Decided on the instantaneous set,
/// the check abandoned approaches whose mean set the hull could stand against the first time a
/// gust took the set past the limit, at the corridor gate: in a 9 m/s beam wind, every one of ten
/// seeded approaches, each of which moors with the check taken out. The cases here pin the
/// smoothing, what it yields to, and what still comes before it.
/// </remarks>
public sealed partial class SurfaceDockingHardeningTests
{
    /// <summary>Gust peak on the beam, in metres per second: beyond what a crab inside the terminal tolerance can stand against.</summary>
    private const double GustPeakMps = 0.55;

    /// <summary>Lull on the beam between gusts, in metres per second, so the mean is 0.30.</summary>
    private const double GustLullMps = 0.05;

    /// <summary>World steps in one simulated second.</summary>
    private const int StepsPerSecond = 60;

    /// <summary>Base wind of the turbulent case, in metres per second: its mean leeway is inside the hull's authority and its gusts are not.</summary>
    private const double GustingWindMps = 9.0;

    /// <summary>A beam set that gusts past the hull's authority every other second is not abandoned for it; one that stays there is.</summary>
    /// <remarks>
    /// Thirty seconds of a square-wave gust, a second at 0.55 m/s and a second at 0.05, starting on
    /// a peak so the first step is the worst case: the mean is 0.30, which the hull can stand
    /// against, and every peak on its own is beyond the limit — the premise asserts that a set held
    /// at the peak is named. Then the gust stops lulling, and the set the hull has been in reaches
    /// the limit inside two surge time constants and is named.
    /// </remarks>
    [Fact]
    public void A_Gust_Beyond_The_Hulls_Authority_Does_Not_Abandon_An_Approach()
    {
        var state = HeadingNorth(CorridorRangeM, 0.0, surgeMps: 1.5);
        var peak = SetOf(0.0, GustPeakMps);
        var lull = SetOf(0.0, GustLullMps);

        AdvanceInSet(state, Steadied(Tracked(state, 1.5), peak), peak).Progress.AbortReason.Should().Be(
            DockingAbortReason.SetExceedsAuthority, "the case only means anything if a held peak is beyond the limit");

        var progress = Tracked(state, 1.5);
        bool hasAborted = false;
        for (int step = 0; step < 30 * StepsPerSecond && !hasAborted; step++)
        {
            var outcome = AdvanceInSet(state, progress, (step / StepsPerSecond) % 2 == 0 ? peak : lull);
            hasAborted = outcome.HasAborted;
            progress = outcome.Progress;
        }

        hasAborted.Should().BeFalse("a set whose mean the hull can stand against is not a reason to give up");

        int namedAtStep = -1;
        int limit = 2 * (int)(Hull.SurgeTimeConstantSec * StepsPerSecond);
        for (int step = 0; step < limit && namedAtStep < 0; step++)
        {
            var outcome = AdvanceInSet(state, progress, peak);
            if (outcome.HasAborted)
            {
                outcome.Progress.AbortReason.Should().Be(DockingAbortReason.SetExceedsAuthority);
                namedAtStep = step;
            }

            progress = outcome.Progress;
        }

        namedAtStep.Should().BePositive("a set that stays beyond the limit is named once the hull has been in it");
    }

    /// <summary>The set is smoothed from slack water over the hull's surge time constant.</summary>
    /// <remarks>
    /// One surge time constant into a steady set, a first-order filter started from slack has come
    /// <c>1 - 1/e</c> of the way, and it is the step response that fixes both the time constant and
    /// the start: a shorter one, or one started from the first sample, is further along.
    /// </remarks>
    [Fact]
    public void The_Set_Is_Smoothed_From_Slack_Water_Over_The_Hulls_Surge_Time_Constant()
    {
        var state = HeadingNorth(60.0, 0.0, surgeMps: 3.0);
        var set = SetOf(0.0, GustPeakMps);
        var progress = Tracked(state, 3.0);

        progress.SmoothedSetEus.Should().Be(Vector3.Zero, "a fresh approach starts in slack water");

        for (int step = 0; step < (int)Math.Round(Hull.SurgeTimeConstantSec * StepsPerSecond); step++)
        {
            progress = AdvanceInSet(state, progress, set).Progress;
        }

        progress.SmoothedSetEus.X.Should().BeApproximately((float)(GustPeakMps * (1.0 - Math.Exp(-1.0))), 1e-4f);
        progress.SmoothedSetEus.Z.Should().Be(0f);
    }

    /// <summary>A hull that has reached its terminal pose is secured, not abandoned for a set predicted to stop it.</summary>
    /// <remarks>
    /// The set check is a prediction that the terminal pose cannot be reached, so it yields to a
    /// step that has reached it. This hull is a metre off its berth, on its heading and creeping
    /// onto it at 0.1 m/s over the ground, in a smoothed beam set of 0.6 m/s that the same check
    /// names half a metre outside the terminal circle.
    /// </remarks>
    [Fact]
    public void A_Hull_On_Its_Terminal_Pose_Is_Secured_Not_Abandoned_For_The_Set()
    {
        var plan = BerthingPlan();
        var set = SetOf(0.0, 0.6);
        var outside = HeadingNorth(plan.TerminalToleranceM + 0.5, 0.0, surgeMps: 0.1);
        var onThePose = HeadingNorth(1.0, 0.0, surgeMps: 0.1);

        AdvanceInSet(outside, Steadied(Tracked(outside, 0.1), set), set).Progress.AbortReason
            .Should().Be(DockingAbortReason.SetExceedsAuthority);

        var outcome = AdvanceInSet(onThePose, Steadied(Tracked(onThePose, 0.1), set), set);

        outcome.HasAborted.Should().BeFalse();
        outcome.HasMoored.Should().BeTrue();
    }

    /// <summary>An obstruction and a lost fix are named ahead of a set beyond the hull's authority.</summary>
    /// <remarks>
    /// The rest of the documented order. An obstructed berth or a lost fix makes the terminal pose
    /// meaningless, which is a stronger statement than that it is out of reach; the companion case
    /// pins the set ahead of the corridor departure.
    /// </remarks>
    [Fact]
    public void An_Obstruction_Or_A_Lost_Fix_Is_Named_Ahead_Of_The_Set()
    {
        var plan = BerthingPlan();
        var state = HeadingNorth(CorridorRangeM, 0.0, surgeMps: 1.5);
        var set = SetOf(0.0, 0.6);
        var progress = Steadied(Tracked(state, 1.5), set);

        Docking.Advance(Hull, plan, progress, state, Dt, isApproachClear: true, hasPositionFix: true, set)
            .Progress.AbortReason.Should().Be(DockingAbortReason.SetExceedsAuthority);
        Docking.Advance(Hull, plan, progress, state, Dt, isApproachClear: false, hasPositionFix: true, set)
            .Progress.AbortReason.Should().Be(DockingAbortReason.ObstructedApproach);
        Docking.Advance(Hull, plan, progress, state, Dt, isApproachClear: true, hasPositionFix: false, set)
            .Progress.AbortReason.Should().Be(DockingAbortReason.PositionLost);
    }

    /// <summary>An approach in a gusting beam wind whose mean the hull can stand against moors, end to end.</summary>
    /// <remarks>
    /// The weather system the scene uses, in its turbulent mode, blowing on the beam of a 150 m
    /// approach. The premise is asserted from the winds the hull actually met: at some step the
    /// instantaneous leeway alone was beyond the steady abeam limit, which is where the check used
    /// to abandon it.
    /// </remarks>
    /// <param name="seed">Turbulence seed.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void An_Approach_In_A_Gusting_Beam_Wind_It_Can_Stand_Against_Moors(int seed)
    {
        var berth = new Vector3(0f, 0f, -(float)SetApproachRangeM);
        var plan = DockingPlan.For(Hull, Vector3.Zero, berth);
        var weather = new WeatherSystem(new WeatherConfig(
            Mode: WeatherMode.Turbulent, WindDirection: 90.0, WindSpeed: GustingWindMps, TurbulenceSeed: seed));
        var water = new GustingSea(weather);
        var asset = new SurfaceAsset(
            AssetProfiles.Create(RigId, VehicleClass.SurfaceVessel), SurfaceDynamics.For(Hull), water, Vector3.Zero, North);
        var random = new Random(FixedSeed);
        var log = new List<AssetEvent>();

        double sideslipMps = Hull.PivotArmM * Hull.MaxYawRateAt(plan.TerminalSpeedMps);
        double steadyBeamLimitMps = (plan.TerminalSpeedMps + sideslipMps) / Math.Cos(plan.TerminalHeadingToleranceRad);

        asset.Apply(Command(AssetCommandKind.Dock, berth)).IsAccepted.Should().BeTrue();

        double strongestBeamLeewayMps = 0.0;
        double speedMps = double.NaN;
        var previous = asset.PositionEus;
        for (long tick = 1; tick <= SetApproachSteps; tick++)
        {
            var here = asset.PositionEus;
            if (log.Exists(e => e.Code is Docking.MooredCode or Docking.AbortedCode))
            {
                break;
            }

            speedMps = Vector3.Distance(here with { Y = 0f }, previous with { Y = 0f }) / Dt;
            previous = here;

            var sample = water.Sample(here, Hull.FootprintRadiusM);
            strongestBeamLeewayMps = Math.Max(strongestBeamLeewayMps, Math.Abs(sample.WindEus.X) * Hull.LeewayFraction);

            asset.Step(new AssetStepContext(
                DeltaSeconds: Dt, SimulationTimeSeconds: tick * Dt, Tick: tick, Environment: sample, Peers: [], Random: random));
            log.AddRange(asset.DrainEvents());
            weather.Step(Dt);
        }

        strongestBeamLeewayMps.Should().BeGreaterThan(
            steadyBeamLimitMps, "the gusts have to take the instantaneous set past the limit for the case to bite");
        log.Should().NotContain(e => e.Code == Docking.AbortedCode);
        log.Should().ContainSingle(e => e.Code == Docking.MooredCode);
        log.Should().ContainSingle(e => e.Code == Docking.StartedCode)
            .Which.Message.Should().NotContain("head-to-stream", "the drift as commanded is within the hull's authority");
        speedMps.Should().BeLessThanOrEqualTo(plan.TerminalSpeedMps + PublishedSpeedResolutionMps);
    }

    /// <summary>Deep water under the scene's own weather system, stepped by the case.</summary>
    /// <remarks>
    /// No current, so the gusting set is the leeway alone. The wind is read at the surface, which
    /// is the altitude the weather system's steady part is scaled to there.
    /// </remarks>
    /// <param name="weather">Weather system to read the wind from.</param>
    private sealed class GustingSea(WeatherSystem weather) : IEnvironmentSampler
    {
        /// <inheritdoc />
        public double SeaLevelM => 0.0;

        /// <inheritdoc />
        public IWindField Wind { get; } = new WeatherWind(weather);

        /// <inheritdoc />
        public double GetElevation(double x, double z) => -30.0;

        /// <inheritdoc />
        public Vector3 GetTerrainNormal(double x, double z, double spacingM) => Vector3.UnitY;

        /// <inheritdoc />
        public EnvironmentSample Sample(Vector3 positionEus, double normalSpacingM) => new(
            PositionEus: positionEus,
            WindEus: weather.GetWind(positionEus.X, 0.0, positionEus.Z),
            Visibility: 1.0,
            Precipitation: 0.0,
            SurfaceCurrentEus: Vector3.Zero,
            TerrainElevationM: -30.0,
            TerrainNormalEus: Vector3.UnitY,
            SurfaceMaterial: SurfaceType.Water,
            WaterSurfaceElevationM: SeaLevelM,
            BathymetricElevationM: -30.0,
            Zones: []);
    }

    /// <summary>The weather system's wind, read at the surface, as the scene's wind field.</summary>
    /// <param name="weather">Weather system to read.</param>
    private sealed class WeatherWind(WeatherSystem weather) : IWindField
    {
        /// <inheritdoc />
        public double Visibility => 1.0;

        /// <inheritdoc />
        public double Precipitation => 0.0;

        /// <inheritdoc />
        public Vector3 GetWind(double x, double y, double z) => weather.GetWind(x, 0.0, z);
    }
}
