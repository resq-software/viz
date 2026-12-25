// @vitest-environment happy-dom
// SPDX-License-Identifier: Apache-2.0
//
// Each cost the low tier gives up, checked where it is spent. The tier is
// mocked here; how it is decided is covered in qualityTier.test.ts.

import { describe, expect, it, vi } from 'vitest';
import * as THREE from 'three';

vi.mock('../qualityTier', () => ({
    qualityTier: () => ({
        name: 'low', msaaSamples: 0, ssaoDefault: false,
        mirrorSize: 256, maxPixelRatio: 1.5, shadowMapSize: 2048,
    }),
}));

import { renderPixelRatio, Scene } from '../scene';
import { buildBillboardMaterial } from '../treeSprites';
import { buildWaterMesh } from '../water';

describe('low tier', () => {
    it('caps the pixel ratio at 1.5', () => {
        Object.defineProperty(window, 'devicePixelRatio', { value: 3, configurable: true });
        expect(renderPixelRatio()).toBe(1.5);
    });

    it('allocates a 2048 shadow map', () => {
        const fake = {
            scene: new THREE.Scene(),
            _positionSun: () => {},
            _applyShadowExtent: () => {},
        } as unknown as { _sun: THREE.DirectionalLight };
        (Scene.prototype as unknown as { _initLights(): void })._initLights.call(fake);
        expect(fake._sun.shadow.mapSize.toArray()).toEqual([2048, 2048]);
    });

    it('allocates a 256 mirror', () => {
        const mesh = buildWaterMesh({ size: 64, waterLevel: 0, fog: false }) as unknown as THREE.Mesh;
        const mirror = (mesh.material as THREE.ShaderMaterial).uniforms['mirrorSampler']!.value;
        expect([mirror.renderTarget.width, mirror.renderTarget.height]).toEqual([256, 256]);
    });

    it('does not ask for alpha-to-coverage without MSAA', () => {
        const tex = new THREE.Texture() as THREE.CanvasTexture;
        expect(buildBillboardMaterial(tex).alphaToCoverage).toBe(false);
        expect(buildBillboardMaterial(tex, true).alphaToCoverage).toBe(true);
    });
});
