// Copyright 2026 ResQ Systems, Inc.
// SPDX-License-Identifier: Apache-2.0
// Licensed under the Apache License, Version 2.0
// (see https://www.apache.org/licenses/LICENSE-2.0)

import * as THREE from 'three';

/**
 * The north arrow and origin cross.
 *
 * Both sit on whatever is visible at the origin: the ground, or the water where
 * it stands above the ground. Placed on the ground alone they vanish in a flood.
 *
 * @param groundY Terrain height at the origin, metres.
 * @param waterY Water-surface level the water mesh is built with, metres.
 */
export function buildSceneMarkers(groundY: number, waterY: number): THREE.Object3D[] {
    const surface = Math.max(groundY, waterY);

    const north = new THREE.ArrowHelper(
        new THREE.Vector3(0, 0, -1), new THREE.Vector3(0, surface + 1.5, 0), 55, 0xff4444, 14, 6,
    );

    const y = surface + 0.2;
    const mat = new THREE.LineBasicMaterial({ color: 0x8b949e });
    const cross = [
        [new THREE.Vector3(-25, y, 0), new THREE.Vector3(25, y, 0)],
        [new THREE.Vector3(0, y, -25), new THREE.Vector3(0, y, 25)],
    ].map((ends) => new THREE.Line(new THREE.BufferGeometry().setFromPoints(ends), mat));

    return [north, ...cross];
}
