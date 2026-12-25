// SPDX-License-Identifier: Apache-2.0
//
// The environment probe: baked from the Sky without its sun disc, once per
// environment, with a studio fallback for a stack that bakes it black.

import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it, vi } from 'vitest';
import * as THREE from 'three';
import { Sky } from 'three/addons/objects/Sky.js';

import { bakeEnvProbe, isProbeBlack } from '../envProbe';
import { Scene } from '../scene';

const LIT = THREE.DataUtils.toHalfFloat(0.5);
const ONE = THREE.DataUtils.toHalfFloat(1);
const NAN = 0x7e00;
const INF = 0x7c00;

const target = () => ({ width: 768, height: 1024, dispose: vi.fn(), texture: {} }) as
    unknown as THREE.WebGLRenderTarget;

/** A renderer whose readback gives `rgb` (alpha 1) for the texels `at` names. */
function reader(rgb: number, at: (x: number, y: number) => boolean = () => true) {
    const reads: Array<[number, number]> = [];
    const renderer = {
        readRenderTargetPixels(
            _rt: unknown, x: number, y: number, _w: number, _h: number, buf: Uint16Array,
        ) {
            reads.push([x, y]);
            for (let i = 0; i < buf.length; i += 4) {
                buf.set(at(x, y) ? [rgb, rgb, rgb, ONE] : [0, 0, 0, ONE], i);
            }
        },
    } as unknown as THREE.WebGLRenderer;
    return { renderer, reads };
}

describe('black probe detection', () => {
    it('samples the middle of all six cube faces', () => {
        const { renderer, reads } = reader(0);
        expect(isProbeBlack(renderer, target())).toBe(true);
        expect(reads).toEqual([
            [126, 126], [382, 126], [638, 126],
            [126, 382], [382, 382], [638, 382],
        ]);
    });

    it('is lit when any one face has light', () => {
        const { renderer } = reader(LIT, (x, y) => x === 638 && y === 382);
        expect(isProbeBlack(renderer, target())).toBe(false);
    });

    it('counts NaN and overflowed texels as no light', () => {
        expect(isProbeBlack(reader(NAN).renderer, target())).toBe(true);
        expect(isProbeBlack(reader(INF).renderer, target())).toBe(true);
    });

    it('does not call a probe black when it cannot be read', () => {
        const renderer = {
            readRenderTargetPixels() { throw new Error('unreadable'); },
        } as unknown as THREE.WebGLRenderer;
        expect(isProbeBlack(renderer, target())).toBe(false);
    });

    it('does not call a probe black when the read fails without throwing', () => {
        const renderer = { readRenderTargetPixels() {} } as unknown as THREE.WebGLRenderer;
        expect(isProbeBlack(renderer, target())).toBe(false);
    });
});

describe('sky bake', () => {
    function setup(rgb: number) {
        const sky = new Sky();
        const home = new THREE.Scene();
        home.add(sky);
        const skyProbe = target();
        const roomProbe = target();
        const seen: Array<{ sky: boolean; disc: unknown; far: number | undefined }> = [];
        const pmrem = {
            fromScene(scene: THREE.Scene, _sigma?: number, _near?: number, far?: number) {
                const isSky = scene.children.includes(sky);
                seen.push({ sky: isSky, disc: sky.material.uniforms['showSunDisc']!.value, far });
                return isSky ? skyProbe : roomProbe;
            },
        } as unknown as THREE.PMREMGenerator;
        const bake = () => bakeEnvProbe(reader(rgb).renderer, pmrem, sky);
        return { sky, home, skyProbe, roomProbe, seen, bake, pmrem };
    }

    it('bakes the sky without its sun disc and puts both back', () => {
        const { sky, home, skyProbe, seen, bake } = setup(LIT);
        expect(bake()).toBe(skyProbe);
        expect(seen).toEqual([{ sky: true, disc: 0, far: 50_000 }]);
        expect(sky.material.uniforms['showSunDisc']!.value).toBe(1);
        expect(sky.parent).toBe(home);
    });

    it('falls back to the room and frees the black bake', () => {
        const { sky, home, skyProbe, roomProbe, seen, bake } = setup(0);
        expect(bake()).toBe(roomProbe);
        expect(seen.map(s => s.sky)).toEqual([true, false]);
        expect(skyProbe.dispose).toHaveBeenCalledOnce();
        expect(sky.parent).toBe(home);
    });

    it('puts the sky back when the bake throws', () => {
        const { sky, home, pmrem, bake } = setup(LIT);
        pmrem.fromScene = () => { throw new Error('context lost'); };
        expect(bake).toThrow('context lost');
        expect(sky.parent).toBe(home);
        expect(sky.material.uniforms['showSunDisc']!.value).toBe(1);
    });
});

describe('Scene environment', () => {
    it('bakes the probe once, after the sun and the sky are set', () => {
        const uniforms = {
            turbidity: { value: 0 }, rayleigh: { value: 0 }, mieDirectionalG: { value: 0 },
        };
        const atBake: unknown[] = [];
        const fake = {
            _sun: { intensity: 0 },
            _sky: { material: { uniforms } },
            _placeSun: vi.fn(),
            _bakeEnv: vi.fn(() => atBake.push(
                fake._placeSun.mock.calls.length, uniforms.turbidity.value, fake._sun.intensity,
            )),
            setAtmosphere: vi.fn(),
            setToneMappingExposure: vi.fn(),
        };
        Scene.prototype.applyEnvironment.call(
            fake as unknown as Scene,
            { sunElevationDeg: 6, sunAzimuthDeg: 200, fogColor: 1, fogDensity: 2, toneMappingExposure: 3 },
            { turbidity: 10, rayleigh: 0.4, mieG: 0.72, sunIntensity: 0.5 },
        );
        expect(fake._bakeEnv).toHaveBeenCalledOnce();
        expect(atBake).toEqual([1, 10, 1]);
        expect(fake._placeSun).toHaveBeenCalledWith(6, 200);
    });

    // The constructor needs a GL context, so its startup bake is checked in the source.
    it('lights the empty world from the same bake', () => {
        const src = readFileSync(resolve(__dirname, '..', 'scene.ts'), 'utf8');
        const init = src.slice(src.indexOf('private _initSky'), src.indexOf('private _bakeEnv('));
        expect(init).toContain('this._bakeEnv();');
    });
});
