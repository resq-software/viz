// ResQ Viz - Image-based lighting probe baked from the sky
// SPDX-License-Identifier: Apache-2.0
//
// One probe for every view: the empty world and the scenarios are both lit by
// the Sky, so a surface does not change its lighting model when a scenario
// starts. The studio box of RoomEnvironment is only the fallback for a stack
// whose sky bake comes out black.

import * as THREE from 'three';
import { RoomEnvironment } from 'three/addons/environments/RoomEnvironment.js';
import type { Sky } from 'three/addons/objects/Sky.js';
import { getLogger } from './log';

const log = getLogger('envProbe');

/** The Sky mesh is scaled 40000; `fromScene`'s default far plane of 100 clips all of it. */
const PROBE_FAR = 50_000;

/** Texels per side read back from the middle of each cube face. */
const SAMPLE_TEXELS = 4;

/** Linear radiance at or below which a probe texel carries no light. */
const BLACK_RADIANCE = 1e-3;

/** 1.0 as a half float. */
const HALF_ONE = 0x3c00;

/**
 * Read the middle of each of the six full-resolution faces of a PMREM target
 * (CubeUV layout: three across, two up, each a quarter of the height) and say
 * whether all of it is dark. A NaN texel carries no light either. A read that
 * throws proves nothing, so it answers false.
 */
export function isProbeBlack(
    renderer: THREE.WebGLRenderer,
    probe:    THREE.WebGLRenderTarget,
): boolean {
    const face = probe.height / 4;
    const buf = new Uint16Array(SAMPLE_TEXELS * SAMPLE_TEXELS * 4);
    try {
        for (let i = 0; i < 6; i++) {
            const x = face * (i % 3) + (face - SAMPLE_TEXELS) / 2;
            const y = face * Math.floor(i / 3) + (face - SAMPLE_TEXELS) / 2;
            // A failed readPixels only raises the GL error flag and leaves the
            // buffer alone, so start from 1.0: unwritten then reads as lit.
            buf.fill(HALF_ONE);
            renderer.readRenderTargetPixels(probe, x, y, SAMPLE_TEXELS, SAMPLE_TEXELS, buf);
            for (let t = 0; t < buf.length; t++) {
                // Alpha is 1 even in a black bake.
                if (t % 4 === 3) continue;
                const v = THREE.DataUtils.fromHalfFloat(buf[t]!);
                if (Number.isFinite(v) && v > BLACK_RADIANCE) return false;
            }
        }
    } catch (err) {
        log.debug('env probe readback unavailable', { err });
        return false;
    }
    return true;
}

/**
 * Bake the sky into a prefiltered environment map, without its sun disc: the
 * DirectionalLight already is the sun, and the disc is bright enough to
 * overflow the half-float target. The Sky mesh is lent to a throwaway scene,
 * because `fromScene` captures a whole scene, and is put back even if the bake
 * throws. Falls back to a RoomEnvironment probe when the result is black.
 *
 * The caller owns the returned target and disposes it.
 */
export function bakeEnvProbe(
    renderer: THREE.WebGLRenderer,
    pmrem:    THREE.PMREMGenerator,
    sky:      Sky,
): THREE.WebGLRenderTarget {
    const home = sky.parent;
    const disc = sky.material.uniforms['showSunDisc']!;
    const shownBefore: unknown = disc.value;
    const skyOnly = new THREE.Scene();
    let baked: THREE.WebGLRenderTarget;
    try {
        disc.value = 0;
        skyOnly.add(sky);
        baked = pmrem.fromScene(skyOnly, 0, 0.1, PROBE_FAR);
    } finally {
        disc.value = shownBefore;
        if (home) home.add(sky);
        else skyOnly.remove(sky);
    }
    if (!isProbeBlack(renderer, baked)) return baked;

    log.warn('sky environment probe baked black; lighting from RoomEnvironment instead');
    baked.dispose();
    const room = new RoomEnvironment();
    try {
        return pmrem.fromScene(room);
    } finally {
        room.dispose();
    }
}
