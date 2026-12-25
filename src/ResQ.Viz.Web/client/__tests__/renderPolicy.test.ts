// SPDX-License-Identifier: Apache-2.0
//
// When the frame is multisampled: the decision per tier and pixel-ratio band,
// and the alpha-cut materials that have to follow it.

import { afterEach, describe, expect, it, vi } from 'vitest';
import * as THREE from 'three';
import { HIGH_TIER, LOW_TIER } from '../qualityTier';
import {
    applyCutoutMsaa, deviceMsaaSamples, MSAA_CUTOUT, msaaSamplesFor,
} from '../renderPolicy';
import { buildBillboardMaterial } from '../treeSprites';

afterEach(() => { vi.unstubAllGlobals(); });

describe('msaaSamplesFor', () => {
    it.each([
        [1, 2], [1.25, 2], [1.49, 2], [1.5, 0], [2, 0], [3, 0],
    ])('high tier at ratio %s uses %s samples', (ratio, samples) => {
        expect(msaaSamplesFor(HIGH_TIER, ratio)).toBe(samples);
    });

    it.each([1, 1.5, 3])('low tier never multisamples (ratio %s)', (ratio) => {
        expect(msaaSamplesFor(LOW_TIER, ratio)).toBe(0);
    });

    it.each([0, -2, Number.NaN, Number.POSITIVE_INFINITY, 0.5])(
        'reads an unusable or sub-1 ratio (%s) as 1', (ratio) => {
            expect(msaaSamplesFor(HIGH_TIER, ratio)).toBe(2);
        });

    it('judges the ratio the renderer will use, not the display\'s', () => {
        const capped = { ...HIGH_TIER, maxPixelRatio: 1.25 };
        expect(msaaSamplesFor(capped, 3)).toBe(2);
    });
});

describe('deviceMsaaSamples', () => {
    it('follows the current devicePixelRatio, and is 1x density without one', () => {
        expect(deviceMsaaSamples(HIGH_TIER)).toBe(2);
        vi.stubGlobal('devicePixelRatio', 2);
        expect(deviceMsaaSamples(HIGH_TIER)).toBe(0);
    });

    it('decides the tree edges built at that density', () => {
        const tex = new THREE.Texture() as THREE.CanvasTexture;
        const at1 = buildBillboardMaterial(tex);
        expect(at1.alphaToCoverage).toBe(true);
        expect(at1.userData[MSAA_CUTOUT]).toBe(true);
        vi.stubGlobal('devicePixelRatio', 2);
        expect(buildBillboardMaterial(tex).alphaToCoverage).toBe(false);
    });
});

describe('applyCutoutMsaa', () => {
    it('changes marked materials only, and recompiles only those that changed', () => {
        const marked = new THREE.MeshStandardMaterial({ alphaToCoverage: true });
        marked.userData[MSAA_CUTOUT] = true;
        const other = new THREE.MeshStandardMaterial({ alphaToCoverage: true });
        const root = new THREE.Group();
        root.add(new THREE.Mesh(new THREE.BoxGeometry(), [marked, other]), new THREE.Object3D());

        const before = marked.version;
        applyCutoutMsaa(root, true);
        expect(marked.version).toBe(before);

        applyCutoutMsaa(root, false);
        expect(marked.alphaToCoverage).toBe(false);
        expect(marked.version).toBe(before + 1);
        expect(other.alphaToCoverage).toBe(true);
    });
});
