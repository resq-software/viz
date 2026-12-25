// @vitest-environment happy-dom
// ResQ Viz - the patched Water addon program must declare what it uses
// SPDX-License-Identifier: Apache-2.0
//
// `_patchShoreShading` rewrites the addon's GLSL as strings. An identifier used
// without a declaration is invisible to the type checker and to every test that
// does not own a GL context: the program fails to link on the first real frame
// and the lake drops to the plain fallback surface. That shipped once.

import * as THREE from 'three';
import { describe, expect, it } from 'vitest';
import { buildWaterMesh } from '../water';

function build(): THREE.ShaderMaterial {
    const mesh = buildWaterMesh({
        size: 256, waterLevel: 0, fog: true, waterColor: 0x102c3d,
        depthSampler: () => -5,
    });
    return mesh.material as THREE.ShaderMaterial;
}

describe('patched water shader', () => {
    it.each(['vertexShader', 'fragmentShader'] as const)(
        'declares and binds every u* uniform the %s names',
        (stage) => {
            const mat = build();
            const source = mat[stage];
            const used = new Set(source.match(/\bu[A-Z]\w*/g) ?? []);
            const declared = new Set(
                [...source.matchAll(/\buniform\s+\w+\s+(u[A-Z]\w*)/g)].map((m) => m[1]),
            );
            expect([...used].filter((name) => !declared.has(name))).toEqual([]);
            expect([...used].filter((name) => !(name in mat.uniforms))).toEqual([]);
        },
    );

    it('applies every rewrite, so a changed addon cannot silently drop one', () => {
        const { vertexShader, fragmentShader } = build();
        expect(vertexShader).toContain('vDepth = aDepth;');
        expect(vertexShader).toContain('vShore = aShore;');
        for (const fragment of [
            'uniform float uShoreFade;',
            'mix( waterColor, uShallowColor, shoal * shoal * uShallowLift )',
            'min( reflectance, mix( uMaxReflect, uGrazeReflect, graze ) )',
            'uReflectCeiling / max( mirrorLum, uReflectCeiling )',
            'mix( vec3( 1.0 ), waterHue, uReflectHue )',
            'mix( mirrored, bodyColor, uReflectTint )',
            'smoothstep( 0.0, uShoreFade, vDepth )',
            'sunColor * diffuseLight * 0.3 * uSunBody',
            'mix( outgoingLight, uLineColor, line )',
            'max( farSolid, line )',
            'mix( shaded, fogColor, smoothstep( uRim.x, uRim.z, rimDist ) )',
            '1.0 - smoothstep( uRim.y, uRim.z, rimDist )',
        ]) {
            expect(fragmentShader).toContain(fragment);
        }
    });

    // The values are tuned by eye. What must hold is that each correction is on:
    // any one of them at its neutral value brings the white sea back.
    it('holds the reflected sky down where the sea met it', () => {
        const value = (name: string): number => build().uniforms[name]!.value as number;
        expect(value('uReflectCeiling')).toBeLessThanOrEqual(1);
        expect(value('uReflectHue')).toBeGreaterThan(0);
        expect(value('uGrazeReflect')).toBeLessThan(value('uMaxReflect'));
        expect(value('uGrazeSine')).toBeGreaterThan(0);
    });
});
