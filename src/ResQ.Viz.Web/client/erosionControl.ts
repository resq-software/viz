// ResQ Viz - Terrain-erosion setting: what a change, or a late bake, requires
// SPDX-License-Identifier: Apache-2.0
//
// Baking erosion is a write: the host installs the eroded grid as the
// authoritative terrain before it answers. Drawing the procedural terrain again
// therefore takes the host's copy down too, or drones keep clamping to ground
// the operator can no longer see.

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
