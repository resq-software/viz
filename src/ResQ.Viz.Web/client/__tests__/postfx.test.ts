// SPDX-License-Identifier: Apache-2.0
//
// The post chain's pass schedule. The three.js passes need a GL context, so
// they are replaced by recorders; what is under test is which renders happen,
// in what order, and what the scene looks like during each.

import { beforeEach, describe, expect, it, vi } from 'vitest';
import * as THREE from 'three';

const h = vi.hoisted(() => ({
    composers: [] as FakeComposer[],
    onRender: (_index: number): void => {},
    onAo: (): void => {},
}));

interface FakeComposer {
    passes: Array<{ enabled: boolean; args: unknown[] }>;
    renderTarget1: { samples: number; texture: object };
    renderTarget2: { samples: number; texture: object };
    renderToScreen: boolean;
    render: () => void;
    setSize: ReturnType<typeof vi.fn>;
    setPixelRatio: ReturnType<typeof vi.fn>;
}

vi.mock('three/addons/postprocessing/EffectComposer.js', () => ({
    EffectComposer: class {
        passes: unknown[] = [];
        renderTarget1 = { samples: 0, texture: {} };
        renderTarget2 = { samples: 0, texture: {} };
        renderToScreen = true;
        setSize = vi.fn();
        setPixelRatio = vi.fn();
        private readonly _index = h.composers.length;
        constructor() { h.composers.push(this as unknown as FakeComposer); }
        addPass(p: unknown) { this.passes.push(p); }
        render() { h.onRender(this._index); }
    },
}));
const passClass = vi.hoisted(() => () => class {
    enabled = true;
    uniforms: Record<string, { value: unknown }> = { bloomTexture: { value: null }, uTime: { value: 0 } };
    args: unknown[];
    constructor(...args: unknown[]) { this.args = args; }
});
vi.mock('three/addons/postprocessing/RenderPass.js', () => ({ RenderPass: passClass() }));
vi.mock('three/addons/postprocessing/UnrealBloomPass.js', () => ({ UnrealBloomPass: passClass() }));
vi.mock('three/addons/postprocessing/ShaderPass.js', () => ({ ShaderPass: passClass() }));
vi.mock('three/addons/postprocessing/OutputPass.js', () => ({ OutputPass: passClass() }));
vi.mock('three/addons/postprocessing/GTAOPass.js', () => ({
    GTAOPass: class {
        static OUTPUT = { Default: 0 };
        enabled = true;
        scene: THREE.Scene;
        setSize = vi.fn();
        constructor(scene: THREE.Scene) { this.scene = scene; }
        updateGtaoMaterial() {}
        render() { h.onAo(); }
    },
}));

import { PostFx } from '../postfx';
import { HIGH_TIER, LOW_TIER, type QualityTier } from '../qualityTier';

function build(tier: QualityTier = HIGH_TIER) {
    let ratio = 1;
    const renderer = {
        shadowMap: { needsUpdate: false },
        getPixelRatio: () => ratio,
    };
    const scene = new THREE.Scene();
    const ground = new THREE.Mesh(new THREE.BoxGeometry(), new THREE.MeshStandardMaterial());
    const label = new THREE.Sprite();
    scene.add(ground, label);
    const fx = new PostFx(
        renderer as unknown as THREE.WebGLRenderer, scene, new THREE.PerspectiveCamera(), 800, 600, tier);
    const [bloom, final] = h.composers as [FakeComposer, FakeComposer];
    return {
        fx, renderer, scene, ground, label, bloom, final,
        gtao: final.passes[1] as unknown as { enabled: boolean; setSize: ReturnType<typeof vi.fn>; render(): void },
        blend: final.passes[2]!,
        setRatio: (v: number) => { ratio = v; },
    };
}

beforeEach(() => {
    h.composers.length = 0;
    h.onRender = () => {};
    h.onAo = () => {};
});

describe('PostFx bloom', () => {
    it('by default renders neither the bloom composer nor the blend', () => {
        const t = build();
        const rendered: number[] = [];
        h.onRender = (i) => rendered.push(i);
        t.fx.render();
        expect(rendered).toEqual([1]);
        expect(t.blend.enabled).toBe(false);
    });

    it('when on, masks the scene for the bloom render only', () => {
        const t = build();
        const lit = t.ground.material;
        const seen: Array<[number, boolean, boolean]> = [];
        h.onRender = (i) => seen.push([i, t.ground.material === lit, t.label.visible]);
        t.fx.setBloomEnabled(true);
        t.fx.render();
        expect(t.blend.enabled).toBe(true);
        expect(seen).toEqual([[0, false, false], [1, true, true]]);
    });

    it('turns off again', () => {
        const t = build();
        const rendered: number[] = [];
        h.onRender = (i) => rendered.push(i);
        t.fx.setBloomEnabled(true);
        t.fx.setBloomEnabled(false);
        t.fx.render();
        expect(rendered).toEqual([1]);
        expect(t.blend.enabled).toBe(false);
    });

    it('restores the scene if the bloom render throws', () => {
        const t = build();
        const lit = t.ground.material;
        h.onRender = () => { throw new Error('lost context'); };
        t.fx.setBloomEnabled(true);
        expect(() => t.fx.render()).toThrow('lost context');
        expect(t.ground.material).toBe(lit);
        expect(t.label.visible).toBe(true);
    });

    it('clears its target to black, not the fog colour', () => {
        const t = build();
        const args = t.bloom.passes[0]!.args;
        expect((args[3] as THREE.Color).getHex()).toBe(0);
        expect(args[4]).toBe(1);
    });
});

describe('PostFx shadow map', () => {
    it('asks for it for the final render, after the bloom mask is gone', () => {
        const t = build();
        const flags: Array<[number, boolean]> = [];
        h.onRender = (i) => flags.push([i, t.renderer.shadowMap.needsUpdate]);
        t.fx.setBloomEnabled(true);
        t.fx.render();
        expect(flags).toEqual([[0, false], [1, true]]);
    });
});

describe('PostFx ambient occlusion', () => {
    it('hides sprites for the G-buffer render and restores them', () => {
        const t = build();
        let during: boolean | null = null;
        h.onAo = () => { during = t.label.visible; };
        t.gtao.render();
        expect(during).toBe(false);
        expect(t.label.visible).toBe(true);
    });

    it('follows the tier until told otherwise, and the toggle works', () => {
        const low = build(LOW_TIER);
        expect(low.gtao.enabled).toBe(false);
        low.fx.setSsaoEnabled(true);
        expect(low.gtao.enabled).toBe(true);
        h.composers.length = 0;
        expect(build(HIGH_TIER).gtao.enabled).toBe(true);
    });

    it('is sized by the composer in device pixels, not again in CSS pixels', () => {
        const t = build();
        t.fx.setSize(1000, 500);
        expect(t.gtao.setSize).not.toHaveBeenCalled();
        expect(t.final.setSize).toHaveBeenCalledWith(1000, 500);
        expect(t.bloom.setSize).toHaveBeenLastCalledWith(500, 250);
    });
});

describe('PostFx resolution', () => {
    it('multisamples both colour buffers on the high tier and neither on the low', () => {
        const high = build(HIGH_TIER).final;
        expect([high.renderTarget1.samples, high.renderTarget2.samples]).toEqual([4, 4]);
        h.composers.length = 0;
        const low = build(LOW_TIER).final;
        expect([low.renderTarget1.samples, low.renderTarget2.samples]).toEqual([0, 0]);
    });

    it('follows a changed pixel ratio', () => {
        const t = build();
        t.fx.setSize(800, 600);
        expect(t.final.setPixelRatio).not.toHaveBeenCalled();
        t.setRatio(2);
        t.fx.setSize(800, 600);
        expect(t.final.setPixelRatio).toHaveBeenCalledWith(2);
        expect(t.bloom.setPixelRatio).toHaveBeenCalledWith(2);
    });
});
