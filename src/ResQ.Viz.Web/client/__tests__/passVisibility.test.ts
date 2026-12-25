// SPDX-License-Identifier: Apache-2.0
//
// What the bloom mask and the AO G-buffer are allowed to draw.

import { describe, expect, it } from 'vitest';
import * as THREE from 'three';
import { Sky } from 'three/addons/objects/Sky.js';

import { hideForAo, isAoExcluded, isBloomSource, maskForBloom } from '../passVisibility';

const geo = new THREE.BoxGeometry();
const mesh = (mat: THREE.Material | THREE.Material[]) => new THREE.Mesh(geo, mat);
const std = (p: THREE.MeshStandardMaterialParameters = {}) => new THREE.MeshStandardMaterial(p);
const led = () => std({ emissive: 0x0088ff, emissiveIntensity: 1.5 });
const ring = () => new THREE.MeshBasicMaterial({ transparent: true, opacity: 0.4 });

describe('isBloomSource', () => {
    it('rejects a default standard material, whose intensity is 1 on a black emissive', () => {
        expect(isBloomSource(std())).toBe(false);
    });

    it('rejects the tree billboards’ fill tint', () => {
        expect(isBloomSource(std({ emissive: new THREE.Color(0.04, 0.06, 0.02) }))).toBe(false);
    });

    it('accepts a light, including a saturated blue one', () => {
        expect(isBloomSource(led())).toBe(true);
    });

    it('counts intensity, so a dark LED does not glow', () => {
        expect(isBloomSource(std({ emissive: 0x333333, emissiveIntensity: 0.1 }))).toBe(false);
    });

    it('rejects materials with no emissive channel', () => {
        expect(isBloomSource(new THREE.MeshBasicMaterial({ color: 0xffffff }))).toBe(false);
    });
});

describe('maskForBloom', () => {
    it('blackens terrain, hides see-through and non-mesh drawables, keeps lights, and restores', () => {
        const scene = new THREE.Scene();
        const terrainMat = std({ color: 0x668844 });
        const terrain = mesh(terrainMat);
        const lamp = mesh(led());
        const hazard = mesh(ring());
        const label = new THREE.Sprite();
        const track = new THREE.Line();
        const cloud = new THREE.Points();
        // A light carried by a see-through parent must survive the parent hiding rule.
        const child = mesh(terrainMat);
        hazard.add(child);
        scene.add(terrain, lamp, hazard, label, track, cloud);

        const restore = maskForBloom(scene);

        const black = terrain.material as THREE.MeshBasicMaterial;
        expect(black).not.toBe(terrainMat);
        expect(black.color.getHex()).toBe(0);
        expect(black.fog).toBe(false);
        expect(black.side).toBe(THREE.DoubleSide);
        expect(child.material).toBe(black);
        expect(lamp.material).not.toBe(black);
        expect([hazard.visible, label.visible, track.visible, cloud.visible]).toEqual([false, false, false, false]);
        expect(lamp.visible && terrain.visible).toBe(true);

        restore();
        expect(terrain.material).toBe(terrainMat);
        expect(child.material).toBe(terrainMat);
        expect([hazard.visible, label.visible, track.visible, cloud.visible]).toEqual([true, true, true, true]);
    });

    it('keeps an alpha cut-out’s silhouette', () => {
        const map = new THREE.Texture();
        const tree = mesh(std({ map, alphaTest: 0.4 }));
        const scene = new THREE.Scene().add(tree);
        const restore = maskForBloom(scene);
        const black = tree.material as THREE.MeshBasicMaterial;
        expect(black.map).toBe(map);
        expect(black.alphaTest).toBe(0.4);
        expect(black.color.getHex()).toBe(0);
        restore();
    });

    it('blackens only the unlit slots of a multi-material light', () => {
        const mats = [std(), led()];
        const hull = mesh(mats);
        const restore = maskForBloom(new THREE.Scene().add(hull));
        const masked = hull.material as THREE.Material[];
        expect(masked[0]).not.toBe(mats[0]);
        expect(masked[1]).toBe(mats[1]);
        restore();
        expect(hull.material).toBe(mats);
    });
});

describe('AO G-buffer filter', () => {
    it('excludes sprites, the sky, see-through meshes and alpha cut-outs', () => {
        expect(isAoExcluded(new THREE.Sprite())).toBe(true);
        expect(isAoExcluded(new Sky())).toBe(true);
        expect(isAoExcluded(mesh(ring()))).toBe(true);
        expect(isAoExcluded(mesh(std({ alphaTest: 0.4 })))).toBe(true);
    });

    it('keeps solid meshes, partly solid multi-materials and groups', () => {
        expect(isAoExcluded(mesh(std()))).toBe(false);
        expect(isAoExcluded(mesh([ring(), std()]))).toBe(false);
        expect(isAoExcluded(new THREE.Group())).toBe(false);
    });

    it('keeps a transparent surface marked as solid, like the water', () => {
        const water = mesh(ring());
        water.userData['aoOccluder'] = true;
        expect(isAoExcluded(water)).toBe(false);
    });

    it('hides and restores, leaving already hidden objects hidden', () => {
        const label = new THREE.Sprite();
        const off = new THREE.Sprite();
        off.visible = false;
        const solid = mesh(std());
        const restore = hideForAo(new THREE.Scene().add(label, off, solid));
        expect([label.visible, off.visible, solid.visible]).toEqual([false, false, true]);
        restore();
        expect([label.visible, off.visible, solid.visible]).toEqual([true, false, true]);
    });
});
