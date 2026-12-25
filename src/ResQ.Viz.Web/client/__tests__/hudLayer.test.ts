// SPDX-License-Identifier: Apache-2.0
//
// The HUD layer: what a label is drawn with, how large it is at range, and what
// state the overlay draw leaves behind. three calls `onBeforeRender` itself in a
// real frame; here the tests call it with a real camera and a stub viewport.

import * as THREE from 'three';
import { describe, expect, it, vi } from 'vitest';

import {
    asHudLabel, HUD_LAYER, HudLayer, keepReadable, NAME_PLATE, READOUT, readoutScale,
    stackOnNamePlate,
} from '../hudLayer';

const VIEWPORT_PX = 1000;
const renderer = {
    getSize: (v: THREE.Vector2) => v.set(1600, VIEWPORT_PX),
} as unknown as THREE.WebGLRenderer;

function mainCamera(): THREE.PerspectiveCamera {
    const camera = new THREE.PerspectiveCamera(60, 1.6, 0.5, 40000);
    camera.updateMatrixWorld();
    new HudLayer(renderer, new THREE.Scene(), camera);
    return camera;
}

type Hook = (r: THREE.WebGLRenderer, s: THREE.Scene, c: THREE.Camera) => void;
const before = (o: THREE.Object3D, c: THREE.Camera): void =>
    (o.onBeforeRender as unknown as Hook).call(o, renderer, new THREE.Scene(), c);
const after = (o: THREE.Object3D, c: THREE.Camera): void =>
    (o.onAfterRender as unknown as Hook).call(o, renderer, new THREE.Scene(), c);

/** Height in pixels of a `worldH`-tall thing `depth` metres ahead. */
const pixels = (worldH: number, depth: number, camera: THREE.PerspectiveCamera): number =>
    (worldH * camera.projectionMatrix.elements[5]! * VIEWPORT_PX) / (2 * depth);

function label(depth: number, minPx?: number): THREE.Sprite {
    const sprite = new THREE.Sprite(new THREE.SpriteMaterial({ transparent: true }));
    sprite.scale.set(18, 3.4, 1);
    sprite.position.set(0, 0, -depth);
    sprite.updateMatrixWorld();
    return asHudLabel(sprite, minPx);
}

describe('asHudLabel', () => {
    it('draws on the HUD layer only, unfogged, untonemapped and over everything', () => {
        const sprite = label(10, 16);
        const mat = sprite.material;
        expect(sprite.layers.mask).toBe(1 << HUD_LAYER);
        expect([mat.fog, mat.toneMapped, mat.depthTest, mat.depthWrite]).toEqual([false, false, false, false]);
    });

});

describe('a label with a size floor', () => {
    it('keeps its world size and centre at close range', () => {
        const camera = mainCamera();
        const sprite = label(50, 16);
        before(sprite, camera);
        expect(sprite.scale.toArray()).toEqual([18, 3.4, 1]);
        expect(sprite.center.y).toBe(0.5);
    });

    it('is held at the floor at survey range, in the matrix it is drawn with', () => {
        const camera = mainCamera();
        const sprite = label(3000, 16);
        before(sprite, camera);
        expect(pixels(sprite.scale.y, 3000, camera)).toBeCloseTo(16);
        expect(sprite.scale.x / sprite.scale.y).toBeCloseTo(18 / 3.4);
        expect(new THREE.Vector3().setFromMatrixScale(sprite.matrixWorld).y).toBeCloseTo(sprite.scale.y);
    });

    it('grows upward, so the plate stays clear of its asset', () => {
        const camera = mainCamera();
        const sprite = label(3000, 16);
        before(sprite, camera);
        const lowerEdge = -sprite.center.y * sprite.scale.y;
        expect(lowerEdge).toBeGreaterThan(-3.4 / 2);
    });

    it('is its natural size in another view, and gets the main view size back', () => {
        const camera = mainCamera();
        const sprite = label(3000, 16);
        before(sprite, camera);
        const held = [sprite.scale.y, sprite.center.y];

        const pip = new THREE.PerspectiveCamera(70, 1.6, 0.5, 40000);
        before(sprite, pip);
        expect([sprite.scale.y, sprite.center.y]).toEqual([3.4, 0.5]);
        after(sprite, pip);
        expect([sprite.scale.y, sprite.center.y]).toEqual(held);
    });

    it('keeps the main view size after drawing, so a click hits what is shown', () => {
        const camera = mainCamera();
        const sprite = label(3000, 16);
        before(sprite, camera);
        after(sprite, camera);
        expect(sprite.scale.y).toBeGreaterThan(3.4);
    });

    it('leaves a label behind the camera alone', () => {
        const camera = mainCamera();
        const sprite = label(-3000, 16);
        before(sprite, camera);
        expect(sprite.scale.y).toBe(3.4);
    });

    it('scales from the natural size its owner last wrote', () => {
        const camera = mainCamera();
        const mesh = new THREE.Mesh();
        const base = keepReadable(mesh, 6, 9);
        mesh.position.z = -10;
        mesh.updateMatrixWorld();
        base.set(1.15, 1, 1.15);
        before(mesh, camera);
        expect(mesh.scale.toArray()).toEqual([1.15, 1, 1.15]);
    });
});

describe('frustum culling of resized labels', () => {
    // three 0.186 `projectObject` tests the frustum before it calls onBeforeRender.
    function setup() {
        const camera = mainCamera();
        const frustum = new THREE.Frustum().setFromProjectionMatrix(
            new THREE.Matrix4().multiplyMatrices(camera.projectionMatrix, camera.matrixWorldInverse));
        const sprite = label(3000);
        // Just under the bottom edge: its authored bounds miss, an enlarged plate would not.
        sprite.position.y = -3000 * Math.tan(THREE.MathUtils.degToRad(30)) - 20;
        sprite.updateMatrixWorld();
        const submitted = (o: THREE.Sprite): boolean => !o.frustumCulled || frustum.intersectsSprite(o);
        return { sprite, submitted };
    }

    it.each([
        ['keepReadable', (s: THREE.Sprite) => { keepReadable(s, s.scale.y, NAME_PLATE.minPx); }],
        ['stackOnNamePlate', (s: THREE.Sprite) => { stackOnNamePlate(s); }],
    ])('%s reaches its resize even when the authored bounds are off screen', (_name, hold) => {
        const { sprite, submitted } = setup();
        expect(submitted(sprite)).toBe(false);
        hold(sprite);
        expect(submitted(sprite)).toBe(true);
    });
});

describe('a readout stacked on a name plate', () => {
    /** Screen gap between the name plate's top and the readout's lower edge. */
    function gapPx(depth: number, camera: THREE.PerspectiveCamera): number {
        const name = label(depth, NAME_PLATE.minPx);
        name.scale.y = NAME_PLATE.sizeM;
        const readout = label(depth);
        readout.scale.set(26, 6.5, 1);
        stackOnNamePlate(readout);
        readout.userData['warning'] = true; // drawn at every range
        before(name, camera);
        before(readout, camera);
        const nameTop = (1 - name.center.y) * name.scale.y;
        const readoutBottom = -readout.center.y * readout.scale.y;
        return pixels(readoutBottom - nameTop, depth, camera);
    }

    it('sits on the plate at close range', () => {
        expect(gapPx(50, mainCamera())).toBeCloseTo(0);
    });

    it('sits on the plate when the plate has been enlarged', () => {
        expect(gapPx(3000, mainCamera())).toBeCloseTo(0);
    });

    it('sits on the natural plate in another view', () => {
        const camera = new THREE.PerspectiveCamera(70, 1.6, 0.5, 40000);
        camera.updateMatrixWorld();
        expect(gapPx(3000, camera)).toBeCloseTo(0);
    });
});

describe('readoutScale', () => {
    it('leaves a readout that is already large enough alone', () => {
        expect(readoutScale(60, false)).toBe(1);
        expect(readoutScale(READOUT.minPx, false)).toBe(1);
    });

    it('enlarges one that is nearly legible to the floor', () => {
        expect(readoutScale(READOUT.hideBelowPx, false) * READOUT.hideBelowPx).toBeCloseTo(READOUT.minPx);
        expect(readoutScale(23, false) * 23).toBeCloseTo(READOUT.minPx);
    });

    it('drops a measurement too small to read, and one behind the camera', () => {
        expect(readoutScale(READOUT.hideBelowPx - 0.1, false)).toBe(0);
        expect(readoutScale(-5, false)).toBe(0);
    });

    it('never drops a warning', () => {
        expect(readoutScale(2, true) * 2).toBeCloseTo(READOUT.minPx);
        expect(readoutScale(-5, true)).toBe(1);
    });
});

describe('a readout held legible', () => {
    function readout(depth: number, warning = false): THREE.Sprite {
        const sprite = label(depth);
        sprite.scale.set(32.5, 6.5, 1);
        stackOnNamePlate(sprite);
        sprite.userData['warning'] = warning;
        return sprite;
    }
    const drawnY = (o: THREE.Object3D): number => new THREE.Vector3().setFromMatrixScale(o.matrixWorld).y;

    it('is enlarged to the floor in the matrix it is drawn with', () => {
        const camera = mainCamera();
        const sprite = readout(250);
        before(sprite, camera);
        expect(pixels(drawnY(sprite), 250, camera)).toBeCloseTo(READOUT.minPx);
        expect(sprite.scale.x / sprite.scale.y).toBeCloseTo(5);
    });

    it('is not drawn at survey range, and returns when the camera closes in', () => {
        const camera = mainCamera();
        const sprite = readout(3000);
        before(sprite, camera);
        expect(drawnY(sprite)).toBe(0);
        sprite.position.z = -50;
        sprite.updateMatrixWorld();
        before(sprite, camera);
        expect(sprite.scale.toArray()).toEqual([32.5, 6.5, 1]);
    });

    it('is still drawn at survey range when it is a warning', () => {
        const camera = mainCamera();
        const sprite = readout(3000, true);
        before(sprite, camera);
        expect(pixels(drawnY(sprite), 3000, camera)).toBeCloseTo(READOUT.minPx);
    });

    it('is its world size in another view, and gets the main view size back', () => {
        const camera = mainCamera();
        const sprite = readout(250);
        before(sprite, camera);
        after(sprite, camera);
        const [height, centre] = [drawnY(sprite), sprite.center.y];
        const onboard = new THREE.PerspectiveCamera(70, 1.6, 0.5, 40000);
        onboard.updateMatrixWorld();
        before(sprite, onboard);
        expect(drawnY(sprite)).toBeCloseTo(6.5);
        after(sprite, onboard);
        expect(drawnY(sprite)).toBeCloseTo(height);
        expect(sprite.center.y).toBeCloseTo(centre);
        expect(height).toBeGreaterThan(6.5);
    });
});

describe('HudLayer.frame', () => {
    function setup() {
        const scene = new THREE.Scene();
        const background = new THREE.Color(0x123456);
        scene.background = background;
        const camera = new THREE.PerspectiveCamera();
        const calls: string[] = [];
        const seen: unknown[] = [];
        const gl = {
            autoClear: true,
            render: vi.fn(() => {
                calls.push('hud');
                seen.push({
                    autoClear: gl.autoClear,
                    background: scene.background,
                    mask: camera.layers.mask,
                    matrixWorldAutoUpdate: scene.matrixWorldAutoUpdate,
                });
            }),
        };
        const hud = new HudLayer(gl as unknown as THREE.WebGLRenderer, scene, camera);
        const restored = () => {
            expect(gl.autoClear).toBe(true);
            expect(scene.background).toBe(background);
            expect(scene.matrixWorldAutoUpdate).toBe(true);
            expect(camera.layers.mask).toBe(1);
        };
        return { hud, gl, calls, seen, restored };
    }

    it('draws only the HUD layer, over the scene, without clearing it', () => {
        const { hud, calls, seen, restored } = setup();
        hud.frame(() => calls.push('scene'));
        expect(calls).toEqual(['scene', 'hud']);
        expect(seen).toEqual([
            { autoClear: false, background: null, mask: 1 << HUD_LAYER, matrixWorldAutoUpdate: false },
        ]);
        restored();
    });

    it('restores the renderer, scene and camera when the draw throws', () => {
        const { hud, gl, restored } = setup();
        gl.render.mockImplementation(() => { throw new Error('lost context'); });
        expect(() => hud.frame(() => {})).toThrow('lost context');
        restored();
    });
});
