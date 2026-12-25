// ResQ Viz - MSAA sample count for a quality tier and render pixel ratio
// SPDX-License-Identifier: Apache-2.0
//
// The quality tier says what a device class may spend; this says what is worth
// spending at the density the frame is rendered at. At a high pixel ratio the
// pixels themselves resolve most edges, while multisampled buffers four times
// the size cost several milliseconds a frame.
//
// The mirror resolution is not decided here: it follows the tier alone, since
// 512, 384 and 256 measured the same frame time.
//
// Nor is the canvas's own `antialias` flag (scene.ts): it stays on for the
// direct-render fallback and the onboard PiP, which bypass the post chain.

import type * as THREE from 'three';
import { qualityTier, type QualityTier } from './qualityTier';

/** Render pixel ratio at and above which the frame is not multisampled. */
export const MSAA_OFF_PIXEL_RATIO = 1.5;

/** `material.userData` key of an alpha-cut material that resolves with MSAA. */
export const MSAA_CUTOUT = 'msaaCutout';

/**
 * Pure sample-count decision.
 *
 * @param tier Device class; its `msaaSamples` is the count at low densities.
 * @param pixelRatio Device or render pixel ratio. It is clamped to what the
 *     renderer uses, `[1, tier.maxPixelRatio]`; anything that is not a
 *     positive finite number reads as 1.
 * @returns MSAA samples for the post chain's colour buffers; 0 disables.
 */
export function msaaSamplesFor(tier: QualityTier, pixelRatio: number): number {
    const ratio = Number.isFinite(pixelRatio)
        ? Math.min(Math.max(pixelRatio, 1), tier.maxPixelRatio)
        : 1;
    return ratio < MSAA_OFF_PIXEL_RATIO ? tier.msaaSamples : 0;
}

/**
 * The sample count for this device as it is now, for materials built outside
 * the post chain.
 *
 * @param tier Device class; the page's own by default.
 * @returns Samples at the current `devicePixelRatio` (1 where there is none).
 */
export function deviceMsaaSamples(tier: QualityTier = qualityTier()): number {
    const dpr = (globalThis as { devicePixelRatio?: number }).devicePixelRatio;
    return msaaSamplesFor(tier, dpr ?? 1);
}

/**
 * Re-apply alpha-to-coverage to the materials marked {@link MSAA_CUTOUT}, after
 * the sample count has changed. Without MSAA the cut edge has to fall back to a
 * plain alpha test.
 *
 * @param root Scene to search.
 * @param msaa Whether the frame is multisampled now.
 */
export function applyCutoutMsaa(root: THREE.Object3D, msaa: boolean): void {
    root.traverse((obj) => {
        const material = (obj as THREE.Mesh).material;
        if (!material) return;
        for (const m of Array.isArray(material) ? material : [material]) {
            if (m.userData[MSAA_CUTOUT] !== true || m.alphaToCoverage === msaa) continue;
            m.alphaToCoverage = msaa;
            m.needsUpdate = true;
        }
    });
}
