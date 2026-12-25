// @vitest-environment happy-dom
// SPDX-License-Identifier: Apache-2.0
//
// LiDAR returns are effect particles: fogged and quiet, under the assets.

import * as THREE from 'three';
import { describe, expect, it, vi } from 'vitest';

vi.mock('../webgpu/registry', () => ({
    LIDAR_MANAGER_CAPACITY: 1024,
    getSensorContext: () => ({ lidar: { capacity: 1_000_000 } }),
}));
vi.mock('../webgpu/lidar', () => ({
    LidarScan: class {
        readonly rayCount = 4;
        scan(): Promise<never[]> { return Promise.resolve([]); }
    },
}));

import { EffectsManager } from '../effects';
import { createLidarMaterial } from '../lidarCloud';
import type { VizFrame } from '../types';

describe('the LiDAR cloud', () => {
    it('takes the fog and stays fainter than a status ring', () => {
        const mat = createLidarMaterial();
        expect(mat.fog).toBe(true);
        expect(mat.transparent).toBe(true);
        expect(mat.opacity).toBeLessThanOrEqual(0.5);
        expect(mat.size).toBeLessThanOrEqual(1.2);
        expect(mat.depthWrite).toBe(false);
    });

    it('is what the effects manager draws its returns with', () => {
        const scene = new THREE.Scene();
        new EffectsManager(scene).update({
            drones: [{ id: 'a', pos: [0, 40, 0], rot: [0, 0, 0, 1], vel: [0, 0, 0], status: 'flying' }],
            hazards: [],
            detections: [],
        } as unknown as VizFrame);
        const clouds = scene.children.filter((o) => (o as THREE.Points).isPoints) as THREE.Points[];
        expect(clouds).toHaveLength(1);
        const mat = clouds[0]!.material as THREE.PointsMaterial;
        expect([mat.fog, mat.opacity]).toEqual([true, createLidarMaterial().opacity]);
    });
});
