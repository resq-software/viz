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
        for (const fragment of [
            'uniform float uShoreFade;',
            'mix( waterColor, uShallowColor, shoal * shoal )',
            'min( reflectance, uMaxReflect )',
            'smoothstep( 0.0, uShoreFade, vDepth )',
        ]) {
            expect(fragmentShader).toContain(fragment);
        }
    });
});
