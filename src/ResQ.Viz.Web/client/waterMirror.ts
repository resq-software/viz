// ResQ Viz - which passes pay for the water's planar reflection, and what is in it
// SPDX-License-Identifier: Apache-2.0
//
// The Water addon renders the whole scene a second time from `onBeforeRender`,
// which three calls in every pass that draws the mesh: the bloom pass (with the
// darkening material swapped in), the GTAO G-buffer (with `overrideMaterial`)
// and the beauty pass. Only the last one samples the mirror, so the render is
// gated on the material actually being drawn. An `overrideMaterial` check would
// miss the bloom pass, which swaps `mesh.material` instead.
//
// The same wrapper keeps HUD drawables and aircraft out of the reflection: a
// mirrored label, ring, track line or drone reads as a second contact. Visibility is toggled rather
// than layers, because picking uses Raycaster layers.

import type * as THREE from 'three';

type BeforeRender = THREE.Object3D['onBeforeRender'];

/**
 * True for an object that must not appear in the water, because it annotates the
 * world or because its reflection would read as another asset.
 *
 * Sprites, lines and points are labels, tracks, vectors, trails and particle
 * volumes (whose `gl_PointSize` is in main-framebuffer pixels and would be
 * wrong in the mirror). Unlit `MeshBasicMaterial` meshes are this client's
 * rings, hazard discs and markers. Anything else opts in with
 * `userData.overlay = true`.
 *
 * `userData.airborne = true` marks the root of an aircraft. Its reflection lands
 * on open water well away from it and reads as a second contact, unlike a
 * hull's or a shoreline vehicle's, which sits under the thing that casts it.
 *
 * @param obj Scene object to classify.
 * @returns True when it should be hidden while the mirror renders.
 */
export function isReflectionOverlay(obj: THREE.Object3D): boolean {
    if (obj.userData['overlay'] === true || obj.userData['airborne'] === true) return true;
    const o = obj as THREE.Object3D & {
        isSprite?: boolean; isLine?: boolean; isPoints?: boolean; isMesh?: boolean;
        material?: { isMeshBasicMaterial?: boolean };
    };
    if (o.isSprite === true || o.isLine === true || o.isPoints === true) return true;
    return o.isMesh === true && o.material?.isMeshBasicMaterial === true;
}

/**
 * Wrap a Water mesh's mirror render so it runs only when the mesh is drawn with
 * its own material, and with every {@link isReflectionOverlay} object hidden.
 *
 * @param water A mesh whose `onBeforeRender` renders the reflection. Its
 *     material at call time is taken to be the reflective one.
 */
export function gateMirrorRender(water: THREE.Mesh): void {
    const render: BeforeRender = water.onBeforeRender;
    const own = water.material;
    const hidden: THREE.Object3D[] = [];
    const hide = (obj: THREE.Object3D): void => {
        if (isReflectionOverlay(obj)) hidden.push(obj);
    };

    water.onBeforeRender = function (renderer, scene, camera, geometry, material, group) {
        if (material !== own) return;
        scene.traverseVisible(hide);
        for (const obj of hidden) obj.visible = false;
        try {
            render.call(this, renderer, scene, camera, geometry, material, group);
        } finally {
            for (const obj of hidden) obj.visible = true;
            hidden.length = 0;
        }
    };
}
