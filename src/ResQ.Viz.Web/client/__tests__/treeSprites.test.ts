// @vitest-environment happy-dom
// ResQ Viz - tree billboards: upright, sRGB, out of step, still when asked
// SPDX-License-Identifier: Apache-2.0

import * as THREE from 'three';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const motion = vi.hoisted(() => ({ reduced: false }));
vi.mock('../reducedMotion', () => ({ prefersReducedMotion: () => motion.reduced }));

import {
    buildBillboardMaterial, buildDeciduousTexture, buildPineTexture, tickWind,
} from '../treeSprites';

/** What the painters drew, in canvas coordinates (y grows downward). */
let rects: number[][];
let points: number[][];
let arcs: number[][];

beforeEach(() => {
    rects = [];
    points = [];
    arcs = [];
    const gradient = { addColorStop: () => {} };
    const ctx = {
        beginPath: () => {}, closePath: () => {}, fill: () => {},
        rect: (...a: number[]) => rects.push(a),
        moveTo: (...a: number[]) => points.push(a),
        lineTo: (...a: number[]) => points.push(a),
        arc: (...a: number[]) => arcs.push(a),
        createLinearGradient: () => gradient,
        createRadialGradient: () => gradient,
    };
    vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(ctx as never);
});

afterEach(() => {
    vi.restoreAllMocks();
    motion.reduced = false;
});

// `flipY` puts the canvas bottom at the quad's foot, so the trunk has to reach
// canvas y = H with the crown above it.
describe('tree textures stand upright', () => {
    it('draws the pine trunk to the foot, under every crown tier', () => {
        const { height } = buildPineTexture().image as HTMLCanvasElement;
        expect(rects).toHaveLength(1);
        const [, top, , tall] = rects[0]!;
        expect(top! + tall!).toBe(height);
        const crownFoot = Math.max(...points.map((p) => p[1]!));
        expect(crownFoot).toBeLessThan(height * 0.9);
        expect(top!).toBeLessThan(crownFoot);
    });

    it('draws the deciduous canopy high and its trunk to the foot', () => {
        const { height } = buildDeciduousTexture().image as HTMLCanvasElement;
        expect(rects).toHaveLength(1);
        const [, top, , tall] = rects[0]!;
        expect(top! + tall!).toBe(height);
        const canopyFoot = Math.max(...arcs.map(([, y, r]) => y! + r!));
        expect(canopyFoot).toBeLessThan(height * 0.8);
        expect(top!).toBeLessThan(canopyFoot);
        expect(Math.min(...arcs.map(([, y, r]) => y! - r!))).toBeLessThan(height * 0.2);
    });

    it.each([buildPineTexture, buildDeciduousTexture])('tags the canvas as sRGB (%o)', (build) => {
        expect(build().colorSpace).toBe(THREE.SRGBColorSpace);
    });
});

describe('billboard wind', () => {
    function compile(): { uniforms: Record<string, { value: number }>; vertexShader: string } {
        const material = buildBillboardMaterial(new THREE.Texture() as THREE.CanvasTexture);
        const shader = {
            uniforms: {},
            vertexShader: THREE.ShaderLib.standard.vertexShader,
            fragmentShader: THREE.ShaderLib.standard.fragmentShader,
        };
        material.onBeforeCompile(shader as never, null as never);
        return shader;
    }

    it('takes each tree\'s phase from where it stands', () => {
        const { vertexShader } = compile();
        expect(vertexShader).toContain('vec2 _resqTreeAt = instanceMatrix[3].xz;');
        expect(vertexShader).toContain('float _resqWindT = uTime + dot(_resqTreeAt,');
    });

    it('advances, but holds still under prefers-reduced-motion', () => {
        const time = compile().uniforms['uTime']!;
        const start = time.value;
        tickWind(0.5);
        expect(time.value).toBeCloseTo(start + 0.5);
        motion.reduced = true;
        tickWind(0.5);
        expect(time.value).toBeCloseTo(start + 0.5);
    });
});
