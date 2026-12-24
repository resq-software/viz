// ResQ Viz - what each auxiliary scene pass (bloom mask, AO G-buffer) may draw
// SPDX-License-Identifier: Apache-2.0
//
// Both passes render the whole scene a second time with a stand-in material, so
// anything whose shape lives in its own material (sprites, alpha cut-outs, the
// sky dome, see-through surfaces) comes out wrong unless it is handled here.

import * as THREE from 'three';

/**
 * Peak emissive channel times intensity above which a material is a bloom
 * source. Status LEDs, beacons, lights and windows are all well above it; the
 * tree billboards' faint fill tint (peak 0.06) is below it, as is a default
 * `MeshStandardMaterial`, whose intensity is 1 on a black emissive.
 */
const BLOOM_SOURCE_MIN = 0.15;

/**
 * True when a material emits enough light to glow.
 *
 * @param mat Material to classify.
 * @returns True for a bloom source.
 */
export function isBloomSource(mat: THREE.Material): boolean {
    const m = mat as Partial<THREE.MeshStandardMaterial>;
    if (!m.emissive) return false;
    const peak = Math.max(m.emissive.r, m.emissive.g, m.emissive.b);
    return peak * (m.emissiveIntensity ?? 0) > BLOOM_SOURCE_MIN;
}

type Drawable = THREE.Object3D & {
    isMesh?: boolean; isSprite?: boolean; isLine?: boolean; isPoints?: boolean; isSky?: boolean;
    material?: THREE.Material | THREE.Material[];
};

const _materials = (m: THREE.Material | THREE.Material[]): THREE.Material[] =>
    Array.isArray(m) ? m : [m];

/** Unfogged, so distance never adds fog colour to the mask. */
const _BLACK = new THREE.MeshBasicMaterial({ color: 0x000000, fog: false, side: THREE.DoubleSide });
const _blackCutouts = new WeakMap<THREE.Material, THREE.MeshBasicMaterial>();

/** Black stand-in that keeps an alpha cut-out's silhouette. */
function _blackFor(mat: THREE.Material): THREE.MeshBasicMaterial {
    const { map, alphaTest, side } = mat as THREE.MeshStandardMaterial;
    if (!map || !(alphaTest > 0)) return _BLACK;
    let black = _blackCutouts.get(mat);
    if (!black) {
        black = new THREE.MeshBasicMaterial({ color: 0x000000, fog: false, map, alphaTest, side });
        _blackCutouts.set(mat, black);
    }
    return black;
}

/**
 * Leave only bloom sources visible: other opaque meshes turn black (so they
 * still occlude), while see-through meshes, sprites, lines and points are
 * hidden (black would make a transparent ring an opaque occluder).
 *
 * @param scene Scene to mask.
 * @returns Restores every material and visibility flag.
 */
export function maskForBloom(scene: THREE.Object3D): () => void {
    const swapped: Array<[THREE.Mesh, THREE.Material | THREE.Material[]]> = [];
    const hidden: THREE.Object3D[] = [];
    scene.traverseVisible((obj) => {
        const o = obj as Drawable;
        const nonMesh = o.isSprite === true || o.isLine === true || o.isPoints === true;
        if (!nonMesh && o.isMesh !== true) return;
        const mat = o.material;
        const mats = mat ? _materials(mat) : [];
        if (!nonMesh && mats.some(isBloomSource)) {
            if (Array.isArray(mat)) {
                swapped.push([o as THREE.Mesh, mat]);
                (o as THREE.Mesh).material = mat.map((m) => (isBloomSource(m) ? m : _blackFor(m)));
            }
            return;
        }
        if (nonMesh || mats.every((m) => m.transparent)) {
            hidden.push(obj);
            return;
        }
        swapped.push([o as THREE.Mesh, mat!]);
        (o as THREE.Mesh).material = Array.isArray(mat) ? mat.map(_blackFor) : _blackFor(mat!);
    });
    // After the walk: hiding during it would prune the hidden object's children.
    for (const obj of hidden) obj.visible = false;
    return () => {
        for (const [mesh, mat] of swapped) mesh.material = mat;
        for (const obj of hidden) obj.visible = true;
    };
}

/**
 * True for a drawable that must not write into the AO G-buffer: sprites, the
 * sky dome, alpha cut-outs (the override material would fill their quads) and
 * see-through meshes. `userData.aoOccluder` keeps a transparent surface that is
 * really solid, the water, so the bed under it does not print AO through it.
 * Lines and points are already skipped by `GTAOPass` itself.
 *
 * @param obj Scene object to classify.
 * @returns True when it should be hidden for the G-buffer render.
 */
export function isAoExcluded(obj: THREE.Object3D): boolean {
    const o = obj as Drawable;
    if (o.isSprite === true || o.isSky === true) return true;
    if (o.isMesh !== true || !o.material || obj.userData['aoOccluder'] === true) return false;
    return _materials(o.material).every((m) => m.transparent || m.alphaTest > 0);
}

/**
 * Hide every {@link isAoExcluded} object.
 *
 * @param scene Scene to filter.
 * @returns Restores their visibility.
 */
export function hideForAo(scene: THREE.Object3D): () => void {
    const hidden: THREE.Object3D[] = [];
    scene.traverseVisible((obj) => {
        if (isAoExcluded(obj)) hidden.push(obj);
    });
    for (const obj of hidden) obj.visible = false;
    return () => {
        for (const obj of hidden) obj.visible = true;
    };
}
