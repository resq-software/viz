// ResQ Viz - survivor detection markers
// SPDX-License-Identifier: Apache-2.0
//
// A marker stands on whatever surface is under the survivor, and is held at a
// size that can still be found from survey range.

import * as THREE from 'three';

import { keepReadable } from './hudLayer';
import { activeWaterLevel, terrainHeight } from './terrain';

/** Marker sphere radius, metres. */
const RADIUS_M = 3;
/** Smallest a marker is drawn, CSS px. */
const MIN_PX = 9;

const _GEO = new THREE.SphereGeometry(RADIUS_M, 8, 8);

/**
 * Build one hidden marker.
 *
 * @returns A mesh to pool and add to the scene.
 */
export function createDetectionMarker(): THREE.Mesh {
    const m = new THREE.Mesh(_GEO, new THREE.MeshStandardMaterial({
        color: 0x22ff66,
        transparent: true,
        opacity: 0.7,
        emissive: new THREE.Color(0x22ff66),
        emissiveIntensity: 1.5,
        fog: false,
    }));
    m.visible = false;
    // A marker, not a thing in the world: kept out of the water mirror.
    m.userData['overlay'] = true;
    keepReadable(m, 2 * RADIUS_M, MIN_PX);
    return m;
}

/**
 * Rest a marker on the ground, or on the water where the ground is under it.
 * Call again when either changes.
 *
 * @param m Marker already at its x and z.
 */
export function placeDetectionMarker(m: THREE.Mesh): void {
    const { x, z } = m.position;
    m.position.y = Math.max(terrainHeight(x, z), activeWaterLevel()) + RADIUS_M;
}

/**
 * Set a marker's footprint pulse.
 *
 * @param m Marker from {@link createDetectionMarker}.
 * @param pulse Horizontal scale factor; drawing may enlarge the result.
 */
export function pulseDetectionMarker(m: THREE.Mesh, pulse: number): void {
    const floor = m.userData['screenFloor'] as { base: THREE.Vector3 };
    m.scale.copy(floor.base.set(pulse, 1, pulse));
}
