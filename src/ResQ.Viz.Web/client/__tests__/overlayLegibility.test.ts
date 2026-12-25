// @vitest-environment happy-dom
// SPDX-License-Identifier: Apache-2.0
//
// What each overlay builder hands the renderer: unfogged materials, labels on
// the HUD layer, detection markers on the surface, and picking that still
// reaches a label.

import * as THREE from 'three';
import { afterEach, describe, expect, it } from 'vitest';

import { AssetManager } from '../assets/AssetManager';
import { AssetRegistry } from '../assets/AssetRegistry';
import { GroundOverlayLayer } from '../assets/overlays/GroundOverlays';
import { SurfaceOverlays } from '../assets/overlays/SurfaceOverlays';
import { AssetDomain, DataFreshness, OperationalState, VehicleClass } from '../assets/types';
import { EffectsManager } from '../effects';
import { HUD_LAYER, HudLayer } from '../hudLayer';
import { OverlayManager } from '../overlays';
import { Scene } from '../scene';
import { OnboardPip, type OnboardPipOptions } from '../sensors/onboardPip';
import { activeWaterLevel, setHeightmapOverride } from '../terrain';
import type { DroneState, VizFrame } from '../types';
import { isReflectionOverlay } from '../waterMirror';

type Drawn = THREE.Object3D & { material?: THREE.Material & { fog?: boolean } };

/** Every annotation in the scene, by the same rule the water mirror uses. */
function overlaysIn(scene: THREE.Object3D): Drawn[] {
    const found: Drawn[] = [];
    scene.traverse((o) => {
        if (isReflectionOverlay(o) && (o as Drawn).material) found.push(o as Drawn);
    });
    return found;
}

function expectUnfogged(scene: THREE.Object3D, atLeast: number): void {
    const found = overlaysIn(scene);
    expect(found.length).toBeGreaterThanOrEqual(atLeast);
    expect(found.filter((o) => o.material!.fog !== false).map((o) => o.type)).toEqual([]);
}

const drone = (id: string, x: number): DroneState =>
    ({ id, pos: [x, 40, 0], rot: [0, 0, 0, 1], vel: [5, 5, 5], status: 'flying' }) as unknown as DroneState;

function frame(over: Partial<VizFrame> = {}): VizFrame {
    return { drones: [], hazards: [], detections: [], ...over } as unknown as VizFrame;
}

afterEach(() => setHeightmapOverride(null));

describe('overlays are exempt from fog', () => {
    it('trails, hazard zones, mesh links and detection markers', () => {
        const scene = new THREE.Scene();
        const fx = new EffectsManager(scene);
        const drones = [drone('a', 0), drone('b', 40)];
        const next = frame({
            drones,
            hazards: [{ id: 'h', type: 'fire', center: [120, 0, -80], radius: 60 }],
            mesh: { links: [], idLinks: [['a', 'b']] },
        } as unknown as Partial<VizFrame>);
        fx.update(next);
        fx.update(next);
        // 32 markers, 2 trails, 1 link, the hazard's fill, rings and crosshair.
        expectUnfogged(scene, 32 + 2 + 1 + 3);
    });

    it('rover ground overlays', () => {
        const scene = new THREE.Scene();
        new GroundOverlayLayer(scene).update(
            [{ id: 'r', x: 0, z: 0, headingRad: 0, dimensions: null } as never], 0);
        expectUnfogged(scene, 5);
    });

    it('vessel vectors, wake, rings and readout', () => {
        const scene = new THREE.Scene();
        new SurfaceOverlays(scene).ensure('v');
        expectUnfogged(scene, 5);
        const readout = scene.children.find((o) => (o as THREE.Sprite).isSprite) as THREE.Sprite;
        expect(readout.layers.mask).toBe(1 << HUD_LAYER);
        const camera = new THREE.PerspectiveCamera(60, 1.6, 0.5, 40000);
        camera.position.z = 100;
        camera.updateMatrixWorld();
        const renderer = { getSize: (v: THREE.Vector2) => v.set(1600, 1000) } as never;
        readout.onBeforeRender(renderer, scene, camera, readout.geometry, readout.material, null as never);
        expect(readout.center.y).toBeLessThan(0);
    });

    it('halos, formation lines and velocity arrows', () => {
        const scene = new THREE.Scene();
        new OverlayManager(scene).update([drone('a', 0)]);
        const arrows: THREE.Material[] = [];
        scene.traverse((o) => {
            const m = (o as Drawn).material;
            if (m) arrows.push(m);
        });
        expect(arrows.length).toBeGreaterThanOrEqual(8);
        expect(arrows.filter((m) => (m as { fog?: boolean }).fog !== false)).toEqual([]);
    });
});

describe('asset overlays', () => {
    function managed(): THREE.Scene {
        const scene = new THREE.Scene();
        const registry = new AssetRegistry();
        const manager = new AssetManager(scene, registry);
        manager.update([{
            id: 'a',
            displayName: 'a',
            domain: AssetDomain.Air,
            vehicleClass: VehicleClass.Multirotor,
            visualProfile: '',
            capabilities: 0,
            position: [0, 10, 0],
            orientation: [0, 0, 0, 1],
            velocity: [0, 0, 0],
            operationalState: OperationalState.Active,
            mode: 'flying',
            freshness: DataFreshness.Fresh,
            ageSeconds: null,
            powerPercent: 80,
            vendor: null,
            domainState: null,
        }]);
        return scene;
    }

    it('are unfogged, with the name plate on the HUD layer and held readable', () => {
        const scene = managed();
        const group = scene.children.find((o) => o.children.some((c) => (c as THREE.Sprite).isSprite))!;
        const label = group.children.find((c) => (c as THREE.Sprite).isSprite) as THREE.Sprite;
        const rings = group.children.filter((c) => (c as THREE.Mesh).geometry?.type === 'RingGeometry');
        expect(rings).toHaveLength(2);
        for (const ring of rings) expect((ring as Drawn).material!.fog).toBe(false);
        expect(label.material.fog).toBe(false);
        expect(label.layers.mask).toBe(1 << HUD_LAYER);
        expect(label.userData['screenFloor']).toBeDefined();
    });
});

describe('detection markers', () => {
    const detected = frame({ detections: [{ id: 'd', pos: [50, 90, -30] }] } as never);
    const shown = (scene: THREE.Scene): THREE.Mesh =>
        scene.children.find((o) => o.visible && o.userData['overlay'] === true) as THREE.Mesh;

    it('rest on the ground under the survivor, not at a fixed height', () => {
        setHeightmapOverride({ sample: () => 500 } as never);
        const scene = new THREE.Scene();
        new EffectsManager(scene).update(detected);
        expect(shown(scene).position.toArray()).toEqual([50, 503, -30]);
    });

    it('rest on the water where the ground is under it', () => {
        setHeightmapOverride({ sample: () => -1000 } as never);
        const scene = new THREE.Scene();
        new EffectsManager(scene).update(detected);
        expect(shown(scene).position.y).toBe(activeWaterLevel() + 3);
    });

    it('move with the terrain when it is replaced', () => {
        const scene = new THREE.Scene();
        new EffectsManager(scene).update(detected);
        setHeightmapOverride({ sample: () => 250 } as never);
        expect(shown(scene).position.y).toBe(253);
    });

    it('are held at a minimum size on screen, through the pulse', () => {
        const scene = new THREE.Scene();
        const fx = new EffectsManager(scene);
        fx.update(detected);
        fx.tick(0.5);
        const marker = shown(scene);
        const pulse = marker.scale.x;
        expect(pulse).not.toBe(1);

        const camera = new THREE.PerspectiveCamera(60, 1.6, 0.5, 40000);
        camera.position.set(50, 0, 3000);
        camera.updateMatrixWorld();
        const renderer = { getSize: (v: THREE.Vector2) => v.set(1600, 1000) } as never;
        new HudLayer(renderer, scene, camera);
        marker.updateMatrixWorld();
        marker.onBeforeRender(renderer, scene, camera, marker.geometry, marker.material as never, null as never);
        const depth = -marker.position.clone().applyMatrix4(camera.matrixWorldInverse).z;
        const px = (6 * marker.scale.y * camera.projectionMatrix.elements[5]! * 1000) / (2 * depth);
        expect(px).toBeCloseTo(9);
        expect(marker.scale.x / marker.scale.y).toBeCloseTo(pulse);
    });
});

describe('cameras that are not the main view', () => {
    it('picking still hits an object on the HUD layer', () => {
        const target = new THREE.Mesh(new THREE.PlaneGeometry(4, 4), new THREE.MeshBasicMaterial());
        target.layers.set(HUD_LAYER);
        target.updateMatrixWorld();
        const camera = new THREE.PerspectiveCamera(60, 1, 0.1, 100);
        camera.position.z = 10;
        camera.updateMatrixWorld();
        const fake = {
            renderer: { domElement: { getBoundingClientRect: () => ({ left: 0, top: 0, width: 100, height: 100 }) } },
            _camera: camera,
        };
        const hits = Scene.prototype.getIntersections.call(fake as unknown as Scene, 55, 48, [target]);
        expect(hits).toHaveLength(1);
    });

    it('the onboard camera draws the labels', () => {
        const pip = new OnboardPip({
            store: { subscribe: () => () => {}, current: null },
            addPostRender: () => {},
        } as unknown as OnboardPipOptions);
        const camera = (pip as unknown as { _camera: THREE.PerspectiveCamera })._camera;
        expect(camera.layers.isEnabled(HUD_LAYER)).toBe(true);
    });
});
