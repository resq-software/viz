// ResQ Viz - labels drawn over the finished frame, and held at a readable size
// SPDX-License-Identifier: Apache-2.0
//
// A label is HUD, not scenery. Drawn with the scene it is tone mapped at the
// scenario's exposure, graded, vignetted, grained and fogged, and at survey
// range it shrinks to a few pixels. Labels therefore live on their own layer,
// which the scene, bloom, AO and mirror cameras do not see, and are drawn last,
// straight to the canvas, with their authored colours.
//
// Layers also decide what a Raycaster can hit, so picking has to enable
// {@link HUD_LAYER} too.

import * as THREE from 'three';

/** Layer that only the HUD pass, picking and the onboard camera see. */
export const HUD_LAYER = 1;

/** Gap held between a label's anchor and its plate once it is being enlarged. */
const LABEL_GAP_PX = 4;

/**
 * An asset's name plate: its height in world metres and the smallest it is drawn
 * on screen, in CSS pixels (about 9 px of type).
 */
export const NAME_PLATE = { sizeM: 3.4, minPx: 16 } as const;

/**
 * A second readout, in CSS pixels of plate height: the smallest it is drawn (about
 * 9 px of type), and the natural height under which a plain measurement is not
 * drawn at all. At 1080p the latter is a range of a few hundred metres.
 */
export const READOUT = { minPx: 30, hideBelowPx: 16 } as const;

/**
 * How much to scale a readout in the main view.
 *
 * @param naturalPx Its height on screen at world size; negative behind the camera.
 * @param warning Whether it reports something an operator must not miss.
 * @returns The factor, or 0 to leave it undrawn.
 */
export function readoutScale(naturalPx: number, warning: boolean): number {
    if (!warning && naturalPx < READOUT.hideBelowPx) return 0;
    return Math.max(1, READOUT.minPx / naturalPx);
}

/** Marks the camera whose views hold objects at their floor. */
const MAIN_VIEW = 'holdsScreenFloors';

const _world = new THREE.Vector3();
const _size = new THREE.Vector2();

/**
 * Never let an object be drawn smaller than `minPx` CSS pixels tall in the main
 * view. At close range, and in every other view, it keeps its world size.
 *
 * The size is worked out as the object is drawn, against the camera drawing it.
 * The object keeps it between frames, so a click hits what is on screen.
 *
 * @param obj Object whose current scale is its natural one.
 * @param sizeM Its height in world metres at that scale.
 * @param minPx The floor, in CSS pixels.
 * @returns The natural scale. An owner that animates the object writes here.
 */
export function keepReadable(obj: THREE.Object3D, sizeM: number, minPx: number): THREE.Vector3 {
    const base = obj.scale.clone();
    const sprite = (obj as THREE.Sprite).isSprite ? (obj as THREE.Sprite) : null;
    const held = new THREE.Vector3();
    let heldCentre = 0.5;

    const resize = (scale: THREE.Vector3, centreY: number): void => {
        obj.scale.copy(scale);
        if (sprite) sprite.center.y = centreY;
        obj.updateMatrixWorld();
    };

    obj.userData['screenFloor'] = { base };
    // three culls before onBeforeRender, on the size the object had then, so a
    // culled label would never be enlarged into view. Costs one draw call for
    // each of these that is off screen.
    obj.frustumCulled = false;
    obj.onBeforeRender = (renderer, _scene, camera) => {
        if (camera.userData[MAIN_VIEW] !== true) {
            held.copy(obj.scale);
            heldCentre = sprite?.center.y ?? 0.5;
            resize(base, 0.5);
            return;
        }
        const depth = -_world.setFromMatrixPosition(obj.matrixWorld)
            .applyMatrix4(camera.matrixWorldInverse).z;
        // projectionMatrix[5] is zoom / tan(fov / 2).
        const naturalPx = (sizeM * camera.projectionMatrix.elements[5]!
            * renderer.getSize(_size).y) / (2 * depth);
        // Behind the camera the height comes out negative, so this is 1 there too.
        const k = Math.max(1, minPx / naturalPx);
        // A label grows upward from where its lower edge was, so an enlarged
        // plate does not come down over the asset it names.
        resize(_world.copy(base).multiplyScalar(k), 0.5 / k - (LABEL_GAP_PX * (1 - 1 / k)) / minPx);
    };
    obj.onAfterRender = (_renderer, _scene, camera) => {
        if (camera.userData[MAIN_VIEW] !== true) resize(held, heldCentre);
    };
    return base;
}

/**
 * Keep a second readout sitting on top of the name plate that shares its anchor,
 * however far the name plate has been enlarged, so neither covers the other.
 *
 * In the main view it is held legible by {@link readoutScale}: enlarged to its
 * floor, or left undrawn at a range where only a warning is worth the space.
 * `userData.warning` on the sprite marks one. Other views get its world size.
 *
 * @param readout Sprite anchored where the name plate is, scaled to world size.
 */
export function stackOnNamePlate(readout: THREE.Sprite): void {
    const base = readout.scale.clone();
    const held = new THREE.Vector3();
    let heldCentre = 0.5;

    const resize = (scale: THREE.Vector3, centreY: number): void => {
        readout.scale.copy(scale);
        readout.center.y = centreY;
        readout.updateMatrixWorld();
    };

    readout.frustumCulled = false; // as in keepReadable
    readout.onBeforeRender = (renderer, _scene, camera) => {
        const pxPerM = (camera.projectionMatrix.elements[5]! * renderer.getSize(_size).y)
            / (-2 * _world.setFromMatrixPosition(readout.matrixWorld)
                .applyMatrix4(camera.matrixWorldInverse).z);
        const plate = NAME_PLATE.sizeM * pxPerM;
        const main = camera.userData[MAIN_VIEW] === true;
        const k = main ? Math.max(1, NAME_PLATE.minPx / plate) : 1;
        const top = -plate / 2 + LABEL_GAP_PX * (1 - 1 / k) + k * plate;
        const own = main
            ? readoutScale(base.y * pxPerM, readout.userData['warning'] === true)
            : 1;
        if (!main) {
            held.copy(readout.scale);
            heldCentre = readout.center.y;
        }
        // Behind the camera nothing is drawn, so any centre does.
        resize(_world.copy(base).multiplyScalar(own),
            own === 0 ? 0.5 : -top / (base.y * own * pxPerM));
    };
    readout.onAfterRender = (_renderer, _scene, camera) => {
        if (camera.userData[MAIN_VIEW] !== true) resize(held, heldCentre);
    };
}

/**
 * Turn a label sprite into HUD: on the HUD layer, over everything, with no fog
 * and no tone mapping.
 *
 * @param label Sprite already scaled to its world size.
 * @param minPx Smallest plate height in CSS pixels; omit to keep world size.
 * @returns The same sprite.
 */
export function asHudLabel(label: THREE.Sprite, minPx?: number): THREE.Sprite {
    const mat = label.material;
    mat.depthTest = false;
    mat.depthWrite = false;
    mat.fog = false;
    mat.toneMapped = false;
    label.layers.set(HUD_LAYER);
    if (minPx !== undefined) {
        keepReadable(label, label.scale.y, minPx);
    }
    return label;
}

/** Draws the HUD layer over a frame some other pipeline has already produced. */
export class HudLayer {
    constructor(
        private readonly _renderer: THREE.WebGLRenderer,
        private readonly _scene: THREE.Scene,
        private readonly _camera: THREE.Camera,
    ) {
        _camera.userData[MAIN_VIEW] = true;
    }

    /**
     * Run the scene pipeline, then draw the HUD over its output.
     *
     * @param drawScene Renders the world to the canvas.
     */
    frame(drawScene: () => void): void {
        drawScene();
        this._overlay();
    }

    private _overlay(): void {
        const renderer = this._renderer;
        const scene = this._scene;
        const { autoClear } = renderer;
        const { background, matrixWorldAutoUpdate } = scene;
        const mask = this._camera.layers.mask;

        renderer.autoClear = false;
        // A colour background clears even with autoClear off.
        scene.background = null;
        scene.matrixWorldAutoUpdate = false; // the scene render just did it
        this._camera.layers.set(HUD_LAYER);
        try {
            renderer.render(scene, this._camera);
        } finally {
            this._camera.layers.mask = mask;
            scene.matrixWorldAutoUpdate = matrixWorldAutoUpdate;
            scene.background = background;
            renderer.autoClear = autoClear;
        }
    }
}
