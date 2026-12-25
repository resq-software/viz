// ResQ Viz - how the LiDAR point cloud is drawn
// SPDX-License-Identifier: Apache-2.0

import * as THREE from 'three';

/**
 * The material of one drone's LiDAR returns.
 *
 * A dense cloud of effect particles, not a status overlay: it takes the scene
 * fog and stays quiet, so drones, rings and labels read over it.
 *
 * @returns A new material, owned by the caller.
 */
export function createLidarMaterial(): THREE.PointsMaterial {
    return new THREE.PointsMaterial({
        color: 0x00ddff,
        size: 1.2,
        sizeAttenuation: true,
        transparent: true,
        opacity: 0.45,
        depthWrite: false,
    });
}
