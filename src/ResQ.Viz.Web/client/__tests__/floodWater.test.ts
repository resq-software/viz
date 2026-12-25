// Copyright 2026 ResQ Systems, Inc.
// SPDX-License-Identifier: Apache-2.0
// Licensed under the Apache License, Version 2.0
// (see https://www.apache.org/licenses/LICENSE-2.0)

// @vitest-environment happy-dom

import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import * as THREE from 'three';
import { afterEach, describe, expect, it } from 'vitest';
import { waterLook } from '../floodLook';
import { SCENARIO_ENVIRONMENTS } from '../scenarioEnvironments';
import { buildSceneMarkers } from '../sceneMarkers';
import { buildWaterMesh, setWaterFlood, setWaterWind } from '../water';

const source = (file: string): string => readFileSync(resolve(__dirname, '..', file), 'utf8');

// Ground that falls away eastward: dry west of x = 0, wet east of it.
function build(bedSize?: number): { mat: THREE.ShaderMaterial; geo: THREE.BufferGeometry } {
    const mesh = buildWaterMesh({
        size: 4600, waterLevel: 0, fog: true, depthSampler: (x) => -x / 100,
        ...(bedSize === undefined ? {} : { bedSize }),
    });
    return { mat: mesh.material as THREE.ShaderMaterial, geo: mesh.geometry };
}

const value = (mat: THREE.ShaderMaterial, name: string): number =>
    mat.uniforms[name]!.value as number;

afterEach(() => setWaterFlood(false));

describe('flood water', () => {
    it('leaves open water as it was, with no waterline', () => {
        expect(waterLook(false)).toEqual({
            sunBody: 1, maxReflect: 0.45, grazeReflect: 0.22, chopScale: 1,
            shallowLift: 1, shoreFadeM: 2.5, waterlinePx: 0,
        });
    });

    it('is darker, calmer and edged, so its extent reads without colour', () => {
        const open = waterLook(false);
        const flood = waterLook(true);
        for (const key of ['sunBody', 'maxReflect', 'grazeReflect', 'chopScale', 'shallowLift', 'shoreFadeM'] as const) {
            expect(flood[key], key).toBeLessThan(open[key]);
        }
        expect(flood.waterlinePx).toBeGreaterThan(0);
    });

    it('reaches the live surface, survives a rebuild and switches back off', () => {
        setWaterWind(5, 'scenario');
        const live = build().mat;
        const chop = value(live, 'uChop');
        const check = (mat: THREE.ShaderMaterial, flood: boolean): void => {
            const look = waterLook(flood);
            expect(value(mat, 'uWaterline')).toBe(look.waterlinePx);
            expect(value(mat, 'uSunBody')).toBe(look.sunBody);
            expect(value(mat, 'uMaxReflect')).toBe(look.maxReflect);
            expect(value(mat, 'uGrazeReflect')).toBe(look.grazeReflect);
            expect(value(mat, 'uShallowLift')).toBe(look.shallowLift);
            expect(value(mat, 'uShoreFade')).toBe(look.shoreFadeM);
            expect(value(mat, 'uChop')).toBeCloseTo(chop * look.chopScale);
        };
        setWaterFlood(true);
        check(live, true);
        const rebuilt = build().mat;
        check(rebuilt, true);
        setWaterFlood(false);
        check(rebuilt, false);
    });

    it('is switched on by the flood scenarios and no others', () => {
        const floods = Object.values(SCENARIO_ENVIRONMENTS).filter((e) => e.flood).map((e) => e.key);
        expect(floods.sort()).toEqual(['flood-response', 'flood-riverine']);
        expect(source('app.ts')).toContain('setWaterFlood(env.flood ?? false);');
    });

    it('keeps the depth signed for the waterline, and clamped for the fade', () => {
        const { geo } = build();
        const depth = geo.getAttribute('aDepth').array;
        const shore = geo.getAttribute('aShore').array;
        expect(Math.min(...depth)).toBe(0);
        expect(Math.min(...shore)).toBeLessThan(0);
        expect(shore.every((d, i) => depth[i] === Math.max(d, 0))).toBe(true);
    });
});

describe('world edge', () => {
    it('hazes and thins the sea from inside the ground to the last of the plane', () => {
        const rim = build(4000).mat.uniforms['uRim']!.value as THREE.Vector3;
        expect(rim.x).toBeLessThan(rim.y);
        expect(rim.y).toBe(2000);
        expect(rim.z).toBe(2300);
    });

    it('stays out of reach when the ground has no stated edge', () => {
        const rim = build().mat.uniforms['uRim']!.value as THREE.Vector3;
        expect(rim.x).toBeGreaterThan(1e6);
    });
});

describe('scene markers', () => {
    const heights = (ground: number, water: number): number[] => {
        const [north, ...cross] = buildSceneMarkers(ground, water);
        return [
            north!.position.y,
            ...cross.map((line) => (line as THREE.Line).geometry.getAttribute('position').getY(0)),
        ];
    };

    it('float on the water where it stands over the origin', () => {
        const [north, ...cross] = heights(-20, -3);
        expect(north).toBeCloseTo(-1.5);
        for (const y of cross) expect(y).toBeCloseTo(-2.8);
    });

    it('sit on the ground where it stands above the water', () => {
        const [north, ...cross] = heights(12, -3);
        expect(north).toBeCloseTo(13.5);
        for (const y of cross) expect(y).toBeCloseTo(12.2);
    });

    it('are placed against the level the water mesh is built with', () => {
        expect(source('terrain.ts'))
            .toContain('buildSceneMarkers(terrainHeight(0, 0), activeWaterLevel())');
    });
});
