// ResQ Viz - Static quality tier, decided once per page from device signals
// SPDX-License-Identifier: Apache-2.0
//
// Two tiers. `high` is the desktop renderer. `low` is for phones and very
// low-memory devices, and gives up the costs that do not help an operator read
// the picture: MSAA, ambient occlusion, mirror resolution, pixel density and
// shadow-map texels, and the terrain's second albedo scale.
//
// The signals, and why these:
//   • A coarse primary pointer AND a screen short side of 600 CSS px or less is
//     a phone. Tablets and touch laptops fail the size test and stay `high`.
//     The screen is measured, not the window, so resizing a desktop window
//     cannot change the tier.
//   • `navigator.deviceMemory` of 2 GB or less (Chromium only).
//   • `hardwareConcurrency` is deliberately unused: Safari caps it and many
//     capable desktops and VMs report 4.
//
// Persisted settings: the tier only supplies DEFAULTS. A choice the operator
// made (ticking ambient occlusion on a phone) is honoured; see `settings.ts`.

/** Renderer costs that differ by device class. */
export interface QualityTier {
    readonly name: 'high' | 'low';
    /**
     * MSAA samples of the post chain's colour buffers; 0 disables. Applies
     * below the pixel ratio in `renderPolicy.ts`, above which there are none.
     */
    readonly msaaSamples: number;
    /** Ambient occlusion state when the operator has made no choice. */
    readonly ssaoDefault: boolean;
    /** Edge length of the water's planar-reflection target, pixels. */
    readonly mirrorSize: number;
    /** Upper bound on the renderer's device pixel ratio. */
    readonly maxPixelRatio: number;
    /** Edge length of the sun's shadow map, texels. */
    readonly shadowMapSize: number;
    /** Whether the terrain samples a second albedo scale to hide tiling. */
    readonly farAlbedo: boolean;
}

/** Desktop renderer. */
export const HIGH_TIER: QualityTier = {
    name: 'high', msaaSamples: 2, ssaoDefault: true,
    mirrorSize: 512, maxPixelRatio: 2, shadowMapSize: 4096, farAlbedo: true,
};

/** Phone and low-memory renderer. */
export const LOW_TIER: QualityTier = {
    name: 'low', msaaSamples: 0, ssaoDefault: false,
    mirrorSize: 256, maxPixelRatio: 1.5, shadowMapSize: 2048, farAlbedo: false,
};

/** What the tier is decided from. */
export interface DeviceSignals {
    readonly coarsePointer: boolean;
    /** Shorter screen edge, CSS px; 0 when unknown. */
    readonly screenShortSide: number;
    /** `navigator.deviceMemory`, GB; undefined where unsupported. */
    readonly deviceMemoryGb: number | undefined;
}

const PHONE_MAX_SHORT_SIDE = 600;
const LOW_MEMORY_GB = 2;

/**
 * Pure tier decision.
 *
 * @param s Device signals.
 * @returns The tier those signals call for.
 */
export function detectTier(s: DeviceSignals): QualityTier {
    const phone = s.coarsePointer
        && s.screenShortSide > 0
        && s.screenShortSide <= PHONE_MAX_SHORT_SIDE;
    const lowMemory = s.deviceMemoryGb !== undefined && s.deviceMemoryGb <= LOW_MEMORY_GB;
    return phone || lowMemory ? LOW_TIER : HIGH_TIER;
}

/**
 * Read the signals from the current environment. Missing APIs (node, older
 * browsers) read as "not a constrained device".
 *
 * @returns Signals for {@link detectTier}.
 */
export function readDeviceSignals(): DeviceSignals {
    const g = globalThis as {
        matchMedia?: (q: string) => { matches: boolean };
        screen?: { width: number; height: number };
        navigator?: { deviceMemory?: number };
    };
    return {
        coarsePointer: g.matchMedia?.('(pointer: coarse)').matches === true,
        screenShortSide: g.screen ? Math.min(g.screen.width, g.screen.height) : 0,
        deviceMemoryGb: g.navigator?.deviceMemory,
    };
}

let _tier: QualityTier | null = null;

/**
 * The page's tier, decided on first use and fixed afterwards: render targets,
 * shadow maps and materials are built from it.
 *
 * @returns The memoised tier.
 */
export function qualityTier(): QualityTier {
    return (_tier ??= detectTier(readDeviceSignals()));
}
