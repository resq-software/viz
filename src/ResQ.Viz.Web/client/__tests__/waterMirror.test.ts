// @vitest-environment happy-dom
// ResQ Viz - mirror gating, overlay exclusion, sea state and mirror resolution
// SPDX-License-Identifier: Apache-2.0

import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import * as THREE from 'three';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createDetectionMarker } from '../detectionMarkers';
import { gateMirrorRender, isReflectionOverlay } from '../waterMirror';
import { seaStateForWind, windForWeatherCommand, DEFAULT_WIND_MPS } from '../seaState';
import { environmentFor } from '../scenarioEnvironments';

const reducedMotion = vi.hoisted(() => ({ value: false }));
vi.mock('../reducedMotion', () => ({ prefersReducedMotion: () => reducedMotion.value }));

/** Invoke a gated mesh the way WebGLRenderer.renderObject does. */
function draw(mesh: THREE.Mesh, scene: THREE.Scene, material: THREE.Material): void {
    mesh.onBeforeRender(
        {} as THREE.WebGLRenderer, scene, new THREE.PerspectiveCamera(),
        mesh.geometry, material, null as unknown as THREE.Group,
    );
}

describe('isReflectionOverlay', () => {
    it.each([
        ['sprite', new THREE.Sprite()],
        ['line', new THREE.Line()],
        ['line segments', new THREE.LineSegments()],
        ['points', new THREE.Points()],
        ['unlit ring', new THREE.Mesh(new THREE.RingGeometry(), new THREE.MeshBasicMaterial())],
        ['flagged marker', Object.assign(
            new THREE.Mesh(new THREE.SphereGeometry(), new THREE.MeshStandardMaterial()),
            { userData: { overlay: true } },
        )],
    ])('hides a %s', (_name, obj) => {
        expect(isReflectionOverlay(obj)).toBe(true);
    });

    it('keeps lit meshes and groups', () => {
        expect(isReflectionOverlay(new THREE.Mesh(new THREE.BoxGeometry(),
            new THREE.MeshStandardMaterial()))).toBe(false);
        expect(isReflectionOverlay(new THREE.Group())).toBe(false);
    });
});

describe('gateMirrorRender', () => {
    function setup(): {
        scene: THREE.Scene; mesh: THREE.Mesh; own: THREE.Material;
        label: THREE.Sprite; hull: THREE.Mesh; hiddenLabel: THREE.Sprite;
        seen: boolean[][];
    } {
        const scene = new THREE.Scene();
        const own = new THREE.ShaderMaterial();
        const mesh = new THREE.Mesh(new THREE.PlaneGeometry(), own);
        const label = new THREE.Sprite();
        const hiddenLabel = new THREE.Sprite();
        hiddenLabel.visible = false;
        const hull = new THREE.Mesh(new THREE.BoxGeometry(), new THREE.MeshStandardMaterial());
        scene.add(mesh, label, hiddenLabel, hull);
        const seen: boolean[][] = [];
        mesh.onBeforeRender = () => {
            seen.push([label.visible, hiddenLabel.visible, hull.visible]);
        };
        gateMirrorRender(mesh);
        return { scene, mesh, own, label, hull, hiddenLabel, seen };
    }

    it('renders the mirror only for the water material itself', () => {
        const { scene, mesh, own, seen } = setup();
        draw(mesh, scene, new THREE.MeshBasicMaterial());   // bloom darkening swap
        draw(mesh, scene, new THREE.MeshNormalMaterial());  // GTAO override
        expect(seen).toHaveLength(0);
        draw(mesh, scene, own);
        expect(seen).toHaveLength(1);
    });

    it('hides overlays for the mirror render and restores exactly what it hid', () => {
        const { scene, mesh, own, label, hiddenLabel, seen } = setup();
        draw(mesh, scene, own);
        expect(seen[0]).toEqual([false, false, true]);
        expect(label.visible).toBe(true);
        expect(hiddenLabel.visible).toBe(false);
    });

    it('restores overlays when the render throws', () => {
        const scene = new THREE.Scene();
        const own = new THREE.ShaderMaterial();
        const mesh = new THREE.Mesh(new THREE.PlaneGeometry(), own);
        const label = new THREE.Sprite();
        scene.add(mesh, label);
        mesh.onBeforeRender = () => { throw new Error('context lost'); };
        gateMirrorRender(mesh);
        expect(() => draw(mesh, scene, own)).toThrow('context lost');
        expect(label.visible).toBe(true);
    });
});

describe('seaStateForWind', () => {
    it('roughens monotonically from calm to storm', () => {
        const calm = seaStateForWind(0);
        const fresh = seaStateForWind(DEFAULT_WIND_MPS);
        const storm = seaStateForWind(30);
        for (const [a, b] of [[calm, fresh], [fresh, storm]] as const) {
            expect(b.distortionScale).toBeGreaterThan(a.distortionScale);
            expect(b.timeScale).toBeGreaterThan(a.timeScale);
            expect(b.chop).toBeGreaterThan(a.chop);
            expect(b.size).toBeLessThan(a.size);
        }
    });

    it('interpolates between anchors and clamps outside them', () => {
        expect(seaStateForWind(17.5).distortionScale).toBeCloseTo(5.8);
        expect(seaStateForWind(-4)).toEqual(seaStateForWind(0));
        expect(seaStateForWind(100)).toEqual(seaStateForWind(30));
        expect(seaStateForWind(Number.NaN)).toEqual(seaStateForWind(DEFAULT_WIND_MPS));
    });

    it('reads calm mode as no wind whatever the slider says', () => {
        expect(windForWeatherCommand('calm', 25)).toBe(0);
        expect(windForWeatherCommand('steady', 25)).toBe(25);
    });
});

describe('water surface state', () => {
    let water: typeof import('../water');

    beforeEach(async () => {
        vi.resetModules();
        reducedMotion.value = false;
        water = await import('../water');
    });

    const build = (): THREE.Mesh => water.buildWaterMesh({
        size: 256, waterLevel: 0, fog: false, depthSampler: () => -5,
    }) as unknown as THREE.Mesh;
    const uniform = (mesh: THREE.Mesh, name: string): number =>
        (mesh.material as THREE.ShaderMaterial).uniforms[name]!.value as number;

    it('stays in the AO G-buffer although its shore fade makes it transparent', () => {
        expect(build().userData['aoOccluder']).toBe(true);
    });

    it('lies flat with its mirror plane facing up', () => {
        const mesh = build();
        mesh.updateMatrixWorld();
        // The addon reads the reflection plane from the mesh's local +Z, not
        // from the geometry. Rotating the geometry leaves a vertical mirror.
        const normal = new THREE.Vector3(0, 0, 1).transformDirection(mesh.matrixWorld);
        expect(normal.y).toBeCloseTo(1);
        const box = new THREE.Box3().setFromObject(mesh);
        expect(box.max.y - box.min.y).toBeCloseTo(0);
        expect(box.max.z - box.min.z).toBeCloseTo(256);
    });

    it('samples each vertex depth at the world point the vertex lands on', () => {
        // Asymmetric in z, so a flipped axis cannot pass.
        const bed = (x: number, z: number): number => -(20 + x * 0.05 + z * 0.1);
        const mesh = water.buildWaterMesh({
            size: 256, waterLevel: 0, fog: false, depthSampler: bed,
        }) as unknown as THREE.Mesh;
        mesh.updateMatrixWorld();
        const pos = mesh.geometry.getAttribute('position');
        const depth = mesh.geometry.getAttribute('aDepth');
        const world = new THREE.Vector3();
        for (const i of [0, 256, 1000, pos.count - 1]) {
            world.fromBufferAttribute(pos, i).applyMatrix4(mesh.matrixWorld);
            expect(depth.getX(i)).toBeCloseTo(-bed(world.x, world.z), 3);
        }
    });

    it('renders its mirror for its own material only', () => {
        const mesh = build();
        const scene = new THREE.Scene();
        const label = new THREE.Sprite();
        scene.add(mesh, label);
        mesh.updateMatrixWorld();
        const camera = new THREE.PerspectiveCamera();
        camera.position.set(0, 50, 50);
        camera.lookAt(0, 0, 0);
        camera.updateMatrixWorld();
        const labelSeen: boolean[] = [];
        const renderer = {
            autoClear: true,
            xr: { enabled: false },
            shadowMap: { autoUpdate: true },
            state: { buffers: { depth: { setMask: () => {} } } },
            getRenderTarget: () => null,
            setRenderTarget: () => {},
            render: () => { labelSeen.push(label.visible); },
        } as unknown as THREE.WebGLRenderer;
        const drawWith = (material: THREE.Material): void => {
            mesh.onBeforeRender(renderer, scene, camera, mesh.geometry, material,
                null as unknown as THREE.Group);
        };
        drawWith(new THREE.MeshBasicMaterial());
        expect(labelSeen).toEqual([]);
        drawWith(mesh.material as THREE.Material);
        expect(labelSeen).toEqual([false]);
    });

    it('receives shadows and sorts before the other transparent surfaces', () => {
        const mesh = build();
        expect(mesh.receiveShadow).toBe(true);
        expect(mesh.renderOrder).toBe(-1);
    });

    it('derives the shallow colour from each preset deep colour', () => {
        const shallow = (waterColor: number): THREE.Color => {
            const mesh = water.buildWaterMesh({
                size: 256, waterLevel: 0, fog: false, waterColor, depthSampler: () => -5,
            }) as unknown as THREE.Mesh;
            return (mesh.material as THREE.ShaderMaterial).uniforms['uShallowColor']!.value;
        };
        const blue = shallow(0x102c3d);
        const brown = shallow(0x5c3820);
        expect(blue.b).toBeGreaterThan(blue.r);
        expect(brown.r).toBeGreaterThan(brown.b);
        expect(blue.g).toBeGreaterThan(new THREE.Color(0x102c3d).g);
    });

    it('applies wind to the live surface and to a rebuild', () => {
        const mesh = build();
        water.setWaterWind(30, 'scenario');
        const storm = seaStateForWind(30);
        for (const m of [mesh, build()]) {
            expect(uniform(m, 'distortionScale')).toBe(storm.distortionScale);
            expect(uniform(m, 'size')).toBe(storm.size);
            expect(uniform(m, 'uChop')).toBe(storm.chop);
        }
    });

    it('lets an operator command outrank later scenario wind', () => {
        const mesh = build();
        water.setWaterWind(0, 'operator');
        water.setWaterWind(30, 'scenario');
        expect(uniform(mesh, 'distortionScale')).toBe(seaStateForWind(0).distortionScale);
        water.setWaterWind(30, 'operator');
        expect(uniform(mesh, 'distortionScale')).toBe(seaStateForWind(30).distortionScale);
    });

    it('runs the clock at the sea state rate, and freezes it under reduced motion', () => {
        const mesh = build();
        water.setWaterWind(30, 'scenario');
        water.tickWater(0.5);
        const expected = 0.5 * seaStateForWind(30).timeScale;
        expect(uniform(mesh, 'time')).toBeCloseTo(expected);
        reducedMotion.value = true;
        water.tickWater(0.5);
        expect(uniform(mesh, 'time')).toBeCloseTo(expected);
    });

    it('resizes the live mirror target and keeps the size across rebuilds', () => {
        const target = (mesh: THREE.Mesh): { width: number; height: number } =>
            (mesh.material as THREE.ShaderMaterial).uniforms['mirrorSampler']!.value
                .renderTarget;
        const mesh = build();
        expect(target(mesh).width).toBe(512);
        water.setWaterMirrorResolution(256);
        expect([target(mesh).width, target(mesh).height]).toEqual([256, 256]);
        water.setWaterMirrorResolution(0);
        water.setWaterMirrorResolution(12.5);
        expect(target(build()).width).toBe(256);
    });
});

// The setters above are inert unless something calls them, and the call sites
// live in modules that cannot be stood up without a WebGL context.
describe('water wiring', () => {
    const source = (file: string): string =>
        readFileSync(resolve(__dirname, '..', file), 'utf8');

    it('drives the sea from the scenario and from an accepted weather command', () => {
        expect(source('app.ts')).toContain(
            "setWaterWind(env.windMps ?? DEFAULT_WIND_MPS, 'scenario');");
        expect(source('app.ts')).toMatch(
            /if \(result\.success\) \{\s+setWaterWind\(windForWeatherCommand\(command\.mode, command\.windSpeed\), 'operator'\);/);
        expect(source('controls.ts')).toMatch(
            /if \(await this\._post\('\/api\/sim\/weather',[^\n]+\) \{\s+setWaterWind\(windForWeatherCommand\(mode, windSpeed\), 'operator'\);/);
    });

    it('keeps survivor detection markers out of the mirror', () => {
        expect(isReflectionOverlay(createDetectionMarker())).toBe(true);
    });

    it('gives the storm scenario a rougher sea than the default', () => {
        expect(environmentFor('hurricane-melissa')!.windMps).toBeGreaterThan(DEFAULT_WIND_MPS * 4);
    });
});
