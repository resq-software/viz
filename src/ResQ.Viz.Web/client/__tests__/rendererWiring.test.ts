// @vitest-environment happy-dom
// SPDX-License-Identifier: Apache-2.0
//
// Manual shadow-map updates, the shadows setting, and the high tier's
// billboard edges (the low tier's are in lowTierWiring.test.ts).

import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import * as THREE from 'three';

import { configureShadowMap, Scene } from '../scene';
import { buildBillboardMaterial } from '../treeSprites';

describe('shadow map', () => {
    it('is updated by hand, once per frame', () => {
        const shadowMap = { enabled: false, autoUpdate: true } as THREE.WebGLRenderer['shadowMap'];
        configureShadowMap(shadowMap);
        expect(shadowMap.enabled).toBe(true);
        expect(shadowMap.autoUpdate).toBe(false);
    });

    // The constructor needs a GL context, so its call is checked in the source.
    it('is configured on the live renderer', () => {
        expect(readFileSync(resolve(__dirname, '..', 'scene.ts'), 'utf8'))
            .toContain('configureShadowMap(this.renderer.shadowMap);');
    });

    // Likewise the render loop: the labels are only drawn by this wrapper.
    it('is followed by the HUD pass in the render loop', () => {
        expect(readFileSync(resolve(__dirname, '..', 'scene.ts'), 'utf8'))
            .toContain('this._hud.frame(() => this._postFx.render());');
    });

    it('is switched by the sun light, so three recompiles the lit materials', () => {
        const fake = { _sun: { castShadow: true } };
        const set = (v: boolean) => Scene.prototype.setShadowsEnabled.call(fake as unknown as Scene, v);
        set(false);
        expect(fake._sun.castShadow).toBe(false);
        set(true);
        expect(fake._sun.castShadow).toBe(true);
    });
});

describe('rendering toggles', () => {
    // app.ts looks each of these up by id and silently skips a missing one,
    // which is how the ambient-occlusion handler once had no control at all.
    it('each have a control in the settings panel', () => {
        const html = readFileSync(resolve(__dirname, '..', 'index.html'), 'utf8');
        for (const id of ['set-bloom-enabled', 'set-shadows', 'set-ssao']) {
            expect(html).toContain(`id="${id}"`);
        }
    });
});

describe('billboard edges', () => {
    it('are resolved by alpha-to-coverage where the frame is multisampled', () => {
        const tex = new THREE.Texture() as THREE.CanvasTexture;
        expect(buildBillboardMaterial(tex).alphaToCoverage).toBe(true);
    });
});
