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
using ResQ.Viz.Web.Services.Assets;
using ResQ.Viz.Web.Services.Assets.Surface;
using Xunit;

namespace ResQ.Viz.Web.Tests;

// The berthing half of SurfaceWaterTests: approaches flown on the shelving basin, where the berth
// is in four metres of water with dry land eighty metres beyond it and the under-keel clearance
// derates the speed on the way in. Split from the transit cases so each file stays one subject;
// the type's summary lives on the primary declaration in SurfaceWaterTests.cs.
public sealed partial class SurfaceWaterTests
{
    /// <summary>Step budget for one basin berthing: five simulated minutes, past the plan's own timeout.</summary>
    private const int BerthingSteps = 18_000;

    /// <summary>Berths on the shelving basin that moored before the set was compensated still moor.</summary>
    /// <remarks>
    /// Shallowing water and a shoreline behind the berth are what the steering must not lose to:
    /// the speed ceiling the clearance imposes clips the throttle the approach law asks for, and
    /// a law that stems or brakes with astern has to keep working through that clip. Each case
    /// moored on the law this replaced.
    /// </remarks>
    /// <param name="currentEastMps">Onshore current, in metres per second.</param>
    /// <param name="startHeadingRad">Heading the vessel starts on.</param>
    [Theory]
    [InlineData(0.0, East)]
    [InlineData(0.0, North)]
    [InlineData(0.3, North)]
    public void A_Berth_Off_A_Shoaling_Shore_That_Moored_Before_Still_Moors(double currentEastMps, double startHeadingRad)
    {
        var water = new Basin(new Vector3((float)currentEastMps, 0f, 0f));
        var rig = new VesselRig(water, spawnDepthM: 11.5, startHeadingRad);
        var berth = new Vector3((float)water.EastingForDepthM(4.0), (float)water.SeaLevelM, 0f);

        rig.Apply(new SimulatedAssetCommand(
            Kind: AssetCommandKind.Dock,
            AssetId: rig.Asset.AssetId,
            Target: new FramedPose(CoordinateFrame.LocalEus, OriginId: null, berth, Quaternion.Identity)))
            .IsAccepted.Should().BeTrue();

        var events = rig.RunUntil(Docking.MooredCode, BerthingSteps);

        events.Should().Contain(
            e => e.Code == Docking.MooredCode,
            "this berth moored before the set was compensated: "
            + (events.FirstOrDefault(e => e.Code == Docking.AbortedCode)?.Message ?? "no abort"));
    }
}
