// ResQ Viz - Terrain-erosion setting: what a change, or a late bake, requires
// SPDX-License-Identifier: Apache-2.0
//
// Baking erosion is a write: the host installs the eroded grid as the
// authoritative terrain before it answers. Drawing the procedural terrain again
// therefore takes the host's copy down too, or drones keep clamping to ground
// the operator can no longer see.

import { getLogger } from './log';

const log = getLogger('erosion');

/** The effects a change of the erosion setting draws on. */
export interface ErosionChoiceDeps {
    /** Fetch the eroded grid (the host installs it) and draw it. */
    readonly bake: () => void;
    /** Draw the procedural preset. */
    readonly drawProcedural: () => void;
    /** Take the eroded grid down on the host. */
    readonly clearHost: () => void;
}

/** Applies the operator's choice to both the scene and the host. */
export function applyErosionChoice(enabled: boolean, deps: ErosionChoiceDeps): void {
    if (enabled) {
        deps.bake();
        return;
    }
    deps.drawProcedural();
    deps.clearHost();
}

/** What to do with a bake that has just answered. */
export type ErosionSettlement = 'install' | 'clear-host' | 'ignore';

/**
 * Decides what a bake response means by the time it arrives.
 *
 * Switched off while baking: the host installed the grid regardless, so it has
 * to come down again. A `?heightmap=` DEM owns the terrain: leave it, since
 * clearing the host would take the upload with it.
 */
export function settleErosionBake(state: {
    readonly enabled: boolean;
    readonly importedDem: boolean;
    /** Preset the bake was requested for. */
    readonly baked: string;
    /** Preset on screen now. */
    readonly current: string;
}): ErosionSettlement {
    if (state.importedDem) return 'ignore';
    if (!state.enabled) return 'clear-host';
    return state.baked === state.current ? 'install' : 'ignore';
}

/** Shown when the host would not drop its eroded grid. */
export const CLEAR_FAILED_MESSAGE =
    'Host still has the eroded ground. Re-select the terrain preset to clear it';

/** What {@link ErosionControl} needs from the app. `S` is the baked grid. */
export interface ErosionControlDeps<S> {
    /** The stored setting. */
    readonly enabled: boolean;
    readonly checkbox: HTMLInputElement | null;
    /** Ask for a change through the live-edge gate; false when refused. */
    readonly request: (enabled: boolean) => boolean;
    readonly persist: (enabled: boolean) => void;
    /** Preset on screen now. */
    readonly currentPreset: () => string;
    /** Bake on the host and fetch the grid; null when there is no session. */
    readonly load: (preset: string) => Promise<S | null>;
    /** Draw a baked grid. */
    readonly install: (grid: S) => void;
    readonly drawProcedural: () => void;
    readonly clearHost: () => Promise<{ readonly success: boolean }>;
    /** Tell the operator something went wrong. */
    readonly alert: (message: string) => void;
}

/** Owns the erosion setting, its checkbox and the imported-DEM override. */
export class ErosionControl<S> {
    private _enabled: boolean;
    private _importedDem = false;
    private _live = true;
    /** Settles when every host clear sent so far has answered; null if none is out. */
    private _clearing: Promise<void> | null = null;

    constructor(private readonly _deps: ErosionControlDeps<S>) {
        this._enabled = _deps.enabled;
        const box = _deps.checkbox;
        box?.addEventListener('change', () => {
            // A bake reshapes the running world, so it takes the live-edge gate.
            if (!_deps.request(box.checked)) box.checked = this._enabled;
        });
        this._syncCheckbox();
    }

    /** Whether eroded terrain is wanted. */
    get enabled(): boolean { return this._enabled; }

    /** The operator's change, once the gate has let it through. */
    set(enabled: boolean): void {
        this._enabled = enabled;
        this._deps.persist(enabled);
        applyErosionChoice(enabled, {
            bake: () => { void this.bake(this._deps.currentPreset()); },
            drawProcedural: this._deps.drawProcedural,
            clearHost: () => { void this._startClear(); },
        });
    }

    /**
     * Bake `preset` and draw it, unless the setting, the preset or the terrain's
     * owner has changed by the time the host answers. No-op while switched off.
     */
    async bake(preset: string): Promise<void> {
        if (!this._enabled) return;
        // A bake sent while a DELETE is out can install first and then be
        // cleared by it, so wait, then ask again whether this bake is wanted.
        if (this._clearing !== null) {
            while (this._clearing !== null) await this._clearing;
            if (!this._enabled || preset !== this._deps.currentPreset()) return;
        }
        try {
            const grid = await this._deps.load(preset);
            if (grid === null) return;
            const settled = settleErosionBake({
                enabled: this._enabled, importedDem: this._importedDem,
                baked: preset, current: this._deps.currentPreset(),
            });
            if (settled === 'clear-host') await this._startClear();
            if (settled === 'install') {
                this._deps.install(grid);
                log.info(`eroded terrain installed for '${preset}' — mesh rebuilt`);
            }
        } catch (err) {
            log.warn('eroded terrain load failed; keeping procedural', { err });
        }
    }

    /**
     * An imported DEM owns the terrain from here on. Erosion goes off for this
     * page only: the stored setting is left as the operator had it.
     */
    adoptImportedDem(): void {
        this._enabled = false;
        this._importedDem = true;
        this._syncCheckbox();
    }

    /** Follow the live/replay gate. */
    setLive(live: boolean): void {
        this._live = live;
        this._syncCheckbox();
    }

    private _startClear(): Promise<void> {
        const clear = this._clearHost();
        // allSettled: a clear that throws must not block every later bake.
        const all: Promise<void> = Promise.allSettled([this._clearing, clear]).then(() => {
            if (this._clearing === all) this._clearing = null;
        });
        this._clearing = all;
        return clear;
    }

    private async _clearHost(): Promise<void> {
        const result = await this._deps.clearHost();
        // Switched back on meanwhile: eroded ground is what is wanted again.
        if (!result.success && !this._enabled) this._deps.alert(CLEAR_FAILED_MESSAGE);
    }

    private _syncCheckbox(): void {
        const box = this._deps.checkbox;
        if (!box) return;
        box.checked = this._enabled;
        box.disabled = this._importedDem || !this._live;
        box.title = this._importedDem
            ? 'Terrain is set by ?heightmap='
            : this._live ? '' : 'Unavailable during replay';
    }
}
