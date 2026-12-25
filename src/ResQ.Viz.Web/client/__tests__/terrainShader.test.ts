// @vitest-environment happy-dom
// ResQ Viz - the patched terrain material: normal space, biome tint, tiling
// SPDX-License-Identifier: Apache-2.0
//
// The terrain GLSL is string-spliced into three's standard material, so nothing
// type-checks it and no test here has a GL context. These run the splice on
// three's own source, through the material a real `Terrain` builds.

import * as THREE from 'three';
import { describe, expect, it, vi } from 'vitest';

const tier = vi.hoisted(() => ({ farAlbedo: true }));
vi.mock('../qualityTier', () => ({ qualityTier: () => tier }));
vi.mock('../water', () => ({
    buildWaterMesh: () => new THREE.Object3D(),
    disposeWaterMesh: () => {},
}));
vi.mock('../treeSprites', () => ({
    buildCrossGeo: () => new THREE.PlaneGeometry(1, 1),
    buildBillboardMaterial: () => new THREE.MeshStandardMaterial(),
    buildPineTexture: () => new THREE.Texture(),
    buildDeciduousTexture: () => new THREE.Texture(),
}));
// Never settles: the tiles are not needed to compile the material.
vi.mock('../assetLoader', () => ({ loadTexture: () => new Promise(() => {}) }));

import { Terrain } from '../terrain';
import { PRESETS, type PresetKey } from '../terrainPresets';

interface Compiled {
    uniforms: Record<string, { value: unknown }>;
    vertexShader: string;
    fragmentShader: string;
}

/** Build a preset's ground and run its material's `onBeforeCompile`. */
function compile(preset: PresetKey): Compiled {
    const terrain = new Terrain(new THREE.Scene(), preset);
    const material = terrain.getGroundMesh()!.material as THREE.MeshStandardMaterial;
    const shader = {
        uniforms: {},
        vertexShader: THREE.ShaderLib.standard.vertexShader,
        fragmentShader: THREE.ShaderLib.standard.fragmentShader,
    };
    material.onBeforeCompile(shader as never, null as never);
    return shader;
}

const KEYS = Object.keys(PRESETS) as PresetKey[];

describe.each(KEYS)('terrain material, %s preset', (preset) => {
    it('dims the sky probe on the ground, after three has gathered it', () => {
        const { fragmentShader } = compile(preset);
        const gathered = fragmentShader.indexOf('#include <lights_fragment_maps>');
        const applied = fragmentShader.indexOf('#include <lights_fragment_end>');
        const between = fragmentShader.slice(gathered, applied);
        expect(gathered).toBeGreaterThan(-1);
        expect(between).toMatch(/iblIrradiance \*= 0\.5;/);
        expect(between).toMatch(/\sradiance \*= 0\.5;/);
    });

    it('applies every rewrite, so a changed three chunk cannot drop one', () => {
        const { vertexShader, fragmentShader } = compile(preset);
        expect(vertexShader).toContain('vWorldNormal = normalize(');
        expect(vertexShader).toContain('vTerrainWorld = (');
        for (const varying of ['varying vec3 vTerrainWorld;', 'varying vec3 vWorldNormal;']) {
            expect(vertexShader).toContain(varying);
        }
        for (const added of [
            'vec3 _pbrBiome(',
            'float _bandShade = 1.0;',
            'diffuseColor.rgb = _pbrTint(',
            'diffuseColor.rgb *= _cloudShadow(',
            'roughnessFactor = _pbrRoughness(',
            'normal = normalize(mat3(viewMatrix) * _pbrNormalWS(',
        ]) {
            expect(fragmentShader).toContain(added);
        }
    });

    it('binds every uniform the added GLSL declares', () => {
        const { uniforms, fragmentShader } = compile(preset);
        // three's own uniforms are `uniform float roughness;`, never u-capital.
        const declared = [...fragmentShader.matchAll(/\buniform\s+\w+\s+(u[A-Z]\w*)/g)]
            .map((m) => m[1]!);
        expect(declared.length).toBeGreaterThan(20);
        expect(declared.filter((name) => !(name in uniforms))).toEqual([]);
    });
});

describe('triplanar normals', () => {
    // three lights in view space. A world-space result made the lit side of a
    // hill follow the camera around.
    it('never assigns the world-space result to the view-space normal', () => {
        expect(compile('alpine').fragmentShader).not.toMatch(/\bnormal\s*=\s*_pbrNormalWS\(/);
    });

    it('signs only the axis component by the face, so -X and -Z bumps stay bumps', () => {
        const { fragmentShader } = compile('alpine');
        for (const axis of ['x', 'y', 'z']) {
            expect(fragmentShader).toContain(`n${axis}.z *= sign(wn.${axis});`);
            expect(fragmentShader).not.toMatch(new RegExp(`\\bn${axis} \\*= sign`));
        }
    });
});

describe('biome tint', () => {
    it('tints the tile with the preset colour rather than replacing it', () => {
        const { uniforms, fragmentShader } = compile('canyon');
        expect(fragmentShader).toMatch(
            /_pbrTint\(\s*_pbrBiome\([^)]*\), diffuseColor\.rgb\) \* _bandShade;/);
        expect(uniforms['uBiomeTint']!.value).toBeGreaterThan(0.5);
    });

    it('carries the canyon strata past the tint', () => {
        expect(compile('canyon').fragmentShader).toContain('_bandShade = mix(1.0,');
        expect(compile('alpine').fragmentShader).not.toContain('_bandShade = mix(1.0,');
    });

    // The tile tint keeps only the biome's hue and the sky fill is blue, so a
    // pale caprock renders grey.
    it.each(['c3', 'c4'])('keeps the canyon mesa colour %s a red-brown hue', (name) => {
        const found = compile('canyon').fragmentShader
            .match(new RegExp(`vec3 ${name} = vec3\\(([\\d., ]+)\\)`));
        const [r, g, b] = found![1]!.split(',').map(Number) as [number, number, number];
        expect(r / g).toBeGreaterThan(1.8);
        expect(r / b).toBeGreaterThan(5);
    });

    it('lifts only the canyon rock slots, and resets on the next preset', () => {
        const gain = (p: PresetKey): number[] =>
            (compile(p).uniforms['uTierGain']!.value as THREE.Vector3).toArray();
        const [low, mid, high] = gain('canyon');
        expect(low).toBe(1);
        expect(mid).toBeGreaterThan(1);
        expect(high).toBe(mid);
        expect(gain('alpine')).toEqual([1, 1, 1]);
    });
});

describe('anti-tiling', () => {
    it.each([true, false])('follows the quality tier (farAlbedo %s)', (farAlbedo) => {
        tier.farAlbedo = farAlbedo;
        const { uniforms, fragmentShader } = compile('alpine');
        expect(uniforms['uFarAlbedo']!.value).toBe(farAlbedo);
        // Both the warp and the second scale sit behind the switch.
        expect(fragmentShader.match(/if \(uFarAlbedo\) \{/g)).toHaveLength(2);
        tier.farAlbedo = true;
    });

    it('adds the second albedo scale on the top plane only', () => {
        const { fragmentShader } = compile('alpine');
        expect(fragmentShader.match(/texture2D\(uT\w+,\s+farUv\)/g)).toHaveLength(3);
        expect(fragmentShader).toContain('c = mix(c, far, blend.y *');
    });
});
