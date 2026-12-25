// @vitest-environment happy-dom
// ResQ Viz - mirror gating, overlay exclusion, sea state and mirror target
// SPDX-License-Identifier: Apache-2.0

import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import * as THREE from 'three';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createDetectionMarker } from '../detectionMarkers';
import { gateMirrorRender, isReflectionOverlay } from '../waterMirror';
import { qualityTier } from '../qualityTier';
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

    it('hides an airborne asset, but not a hull or a rover', () => {
        const air = new THREE.Group();
        air.userData['airborne'] = true;
        expect(isReflectionOverlay(air)).toBe(true);
        const hull = new THREE.Group();
        hull.userData['airborne'] = false;
        expect(isReflectionOverlay(hull)).toBe(false);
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

    // An aircraft root carries the tag; its meshes are hidden with it.
    function aircraft(scene: THREE.Scene): THREE.Group {
        const asset = new THREE.Group();
        const root = new THREE.Group();
        root.userData['airborne'] = true;
        root.add(new THREE.Mesh(new THREE.BoxGeometry(), new THREE.MeshStandardMaterial()));
        asset.add(root);
        scene.add(asset);
        return root;
    }

    it.each([false, true])('keeps an aircraft out of the mirror and restores it (throws: %s)', (throws) => {
        const scene = new THREE.Scene();
        const own = new THREE.ShaderMaterial();
        const mesh = new THREE.Mesh(new THREE.PlaneGeometry(), own);
        scene.add(mesh);
        const root = aircraft(scene);
        const seen: boolean[] = [];
        mesh.onBeforeRender = () => {
            seen.push(root.visible);
            if (throws) throw new Error('context lost');
        };
        gateMirrorRender(mesh);
        if (throws) expect(() => draw(mesh, scene, own)).toThrow('context lost');
        else draw(mesh, scene, own);
        expect(seen).toEqual([false]);
        expect(root.visible).toBe(true);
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

    const CELL = 4600 / 256;
    /** Depth at every vertex of a 4600 m surface over 4000 m of ground, with its
     *  distance from the centre along the longer axis. */
    const rimDepths = (bed: (x: number, z: number) => number): [number, number][] => {
        const mesh = water.buildWaterMesh({
            size: 4600, waterLevel: 0, fog: false, depthSampler: bed, bedSize: 4000,
        }) as unknown as THREE.Mesh;
        const pos = mesh.geometry.getAttribute('position');
        const depth = mesh.geometry.getAttribute('aDepth');
        return Array.from({ length: pos.count }, (_, i) =>
            [Math.max(Math.abs(pos.getX(i)), Math.abs(pos.getY(i))), depth.getX(i)]);
    };

    it('stays opaque past the ground, so no sky shows through its rim', () => {
        // Dry right to the edge of the ground, and past it.
        for (const [reach, depth] of rimDepths(() => 3)) {
            if (reach > 2000 - CELL) expect(depth).toBeGreaterThanOrEqual(2.5);
            else expect(depth).toBe(0);
        }
    });

    it('carries the depth at the edge outward, with no step at the rim', () => {
        // Deeper the further out, so sampling past the edge cannot pass for it.
        const edge = 2000 - CELL;
        for (const bed of [(x: number): number => -Math.abs(x) / 100, (_x: number, z: number): number => -Math.abs(z) / 100]) {
            const depths = rimDepths(bed).map(([, d]) => d);
            expect(Math.max(...depths)).toBeCloseTo(edge / 100, 3);
        }
        for (const [, depth] of rimDepths(() => -6)) expect(depth).toBeCloseTo(6);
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

    it('takes no cast shadows and sorts before the other transparent surfaces', () => {
        const mesh = build();
        // A drone's shadow on the water read as another contact.
        expect(mesh.receiveShadow).toBe(false);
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

    const target = (mesh: THREE.Mesh): THREE.WebGLRenderTarget =>
        (mesh.material as THREE.ShaderMaterial).uniforms['mirrorSampler']!.value
            .renderTarget as THREE.WebGLRenderTarget;

    it('sizes the mirror target by the quality tier', () => {
        const { width, height } = target(build());
        expect([width, height]).toEqual(Array(2).fill(qualityTier().mirrorSize));
    });

    // Only the target's own `dispose` frees its framebuffer: three ignores one
    // on the target's texture.
    it('frees the mirror render target with the surface', () => {
        const freed = vi.fn();
        target(build()).addEventListener('dispose', freed);
        water.disposeWaterMesh();
        expect(freed).toHaveBeenCalledOnce();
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

    it('tells the water where the ground ends', () => {
        expect(source('terrain.ts')).toContain('bedSize:      TERRAIN_SIZE,');
    });

    it('gives the storm scenario a rougher sea than the default', () => {
        expect(environmentFor('hurricane-melissa')!.windMps).toBeGreaterThan(DEFAULT_WIND_MPS * 4);
    });
});
