// @vitest-environment happy-dom
// SPDX-License-Identifier: Apache-2.0
//
// The readout plate holds its whole text, and the vessel overlay marks the
// readouts that must stay on screen at any range.

import * as THREE from 'three';
import { describe, expect, it, vi } from 'vitest';

import { SurfaceOverlays } from '../assets/overlays/SurfaceOverlays';
import { drawReadout, READOUT_CANVAS } from '../assets/overlays/vesselReadout';
import type { SurfaceDomainState } from '../assets/types';

/** A 2D context whose glyphs are 0.6 em wide, as a monospace face draws them. */
function recorder() {
    const texts: { text: string; x: number; y: number; width: number; colour: string }[] = [];
    const plates: { x: number; y: number; w: number; h: number }[] = [];
    const ctx = {
        font: '',
        fillStyle: '',
        textAlign: '',
        textBaseline: '',
        clearRect: vi.fn(),
        fillRect: (x: number, y: number, w: number, h: number) => plates.push({ x, y, w, h }),
        measureText: (t: string) => ({ width: t.length * 0.6 * Number(/(\d+)px/.exec(ctx.font)![1]) }),
        fillText: (text: string, x: number, y: number) =>
            texts.push({ text, x, y, width: ctx.measureText(text).width, colour: ctx.fillStyle }),
    };
    return { ctx: ctx as unknown as CanvasRenderingContext2D, texts, plates };
}

function expectInsidePlate(r: ReturnType<typeof recorder>): void {
    const [plate] = r.plates;
    expect(plate!.x).toBeGreaterThanOrEqual(0);
    expect(plate!.x + plate!.w).toBeLessThanOrEqual(READOUT_CANVAS.width);
    for (const t of r.texts) {
        expect(t.x - t.width / 2).toBeGreaterThan(plate!.x);
        expect(t.x + t.width / 2).toBeLessThan(plate!.x + plate!.w);
        expect(t.y).toBeGreaterThan(plate!.y);
        expect(t.y).toBeLessThan(plate!.y + plate!.h);
    }
}

describe('drawReadout', () => {
    it('holds a clearance line whole at its full type size', () => {
        const r = recorder();
        drawReadout(r.ctx, 'UKC 14.9 m  draft 0.6 m');
        expect(r.texts.map((t) => t.text)).toEqual(['UKC 14.9 m  draft 0.6 m']);
        expect(r.texts[0]!.width).toBeCloseTo(23 * 24);
        expectInsidePlate(r);
    });

    it('puts a single line on the bottom edge with no band under it', () => {
        const r = recorder();
        drawReadout(r.ctx, 'UKC 4.9 m');
        expect(r.plates[0]!.y).toBeGreaterThanOrEqual(READOUT_CANVAS.height / 2);
        expect(r.plates[0]!.y + r.plates[0]!.h).toBe(READOUT_CANVAS.height - 4);
        expect(r.plates[0]!.w).toBeLessThan(READOUT_CANVAS.width / 2);
    });

    it('sets a long advisory smaller instead of cutting it off, in red', () => {
        const r = recorder();
        drawReadout(r.ctx, 'UKC 4.9 m  draft 0.6 m\nHOLD DEGRADED (current exceeds thrust) — ADVISORY');
        expect(r.texts).toHaveLength(2);
        expect(r.texts[1]!.width).toBeLessThanOrEqual(600);
        expect(r.texts[1]!.colour).toBe('#ff7b72');
        expect(r.texts[0]!.y).toBeLessThan(r.texts[1]!.y);
        expectInsidePlate(r);
    });
});

describe('a vessel readout', () => {
    const state = (over: Partial<SurfaceDomainState>): SurfaceDomainState => ({
        underKeelClearanceM: 4.9,
        draftM: 0.6,
        isInsideWaterMask: true,
        hasUnsafeUnderKeelClearance: false,
        stationKeep: null,
        waterSurfaceElevationM: 0,
        speedThroughWaterMps: 0,
        headingRad: 0,
        ...over,
    }) as unknown as SurfaceDomainState;

    it('is marked as a warning only while it carries an advisory', () => {
        const scene = new THREE.Scene();
        const overlays = new SurfaceOverlays(scene);
        overlays.ensure('v');
        const readout = scene.children.find((o) => (o as THREE.Sprite).isSprite) as THREE.Sprite;
        overlays.setState('v', state({}));
        expect(readout.userData['warning']).toBe(false);
        overlays.setState('v', state({ hasUnsafeUnderKeelClearance: true }));
        expect(readout.userData['warning']).toBe(true);
        expect(readout.scale.x / readout.scale.y).toBeCloseTo(READOUT_CANVAS.width / READOUT_CANVAS.height);
    });
});
