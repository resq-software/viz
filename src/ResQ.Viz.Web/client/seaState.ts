// ResQ Viz - wind speed to water surface parameters (pure)
// SPDX-License-Identifier: Apache-2.0
//
// Frames carry no wind, so the sea is driven by the two things the client does
// know: the scenario's authored wind and a weather command the server accepted.
// It is presentation only; nothing here feeds the simulation.

/** Uniform values that decide how rough the water looks. */
export interface SeaState {
    /** Addon uniform: how far ripples displace the reflection sample. */
    readonly distortionScale: number;
    /** Addon uniform: normal-map frequency. Lower means longer swells. */
    readonly size: number;
    /** Multiplier on the water shader clock. */
    readonly timeScale: number;
    /** Horizontal weight of the surface normal; the addon hardcodes 1.5. */
    readonly chop: number;
}

/** Wind assumed when a scenario or the empty world declares none, m/s. */
export const DEFAULT_WIND_MPS = 5;

const _ANCHORS: ReadonlyArray<SeaState & { readonly windMps: number }> = [
    { windMps: 0,                distortionScale: 1.8, size: 7.0, timeScale: 0.5, chop: 0.9 },
    { windMps: DEFAULT_WIND_MPS, distortionScale: 3.6, size: 6.0, timeScale: 1.0, chop: 1.5 },
    { windMps: 30,               distortionScale: 8.0, size: 3.0, timeScale: 2.2, chop: 2.8 },
];

/**
 * Water parameters for a wind speed, interpolated between calm, a fresh breeze
 * and storm force, and held flat outside that range.
 *
 * @param windMps Wind speed in metres per second. Non-finite is read as
 *     {@link DEFAULT_WIND_MPS}.
 */
export function seaStateForWind(windMps: number): SeaState {
    const wind = Number.isFinite(windMps) ? windMps : DEFAULT_WIND_MPS;
    const first = _ANCHORS[0]!;
    const last = _ANCHORS[_ANCHORS.length - 1]!;
    const clamped = Math.min(Math.max(wind, first.windMps), last.windMps);
    const upper = _ANCHORS.findIndex((a, i) => i > 0 && clamped <= a.windMps);
    const a = _ANCHORS[upper - 1]!;
    const b = _ANCHORS[upper]!;
    const t = (clamped - a.windMps) / (b.windMps - a.windMps);
    const mix = (from: number, to: number): number => from + (to - from) * t;
    return {
        distortionScale: mix(a.distortionScale, b.distortionScale),
        size:            mix(a.size, b.size),
        timeScale:       mix(a.timeScale, b.timeScale),
        chop:            mix(a.chop, b.chop),
    };
}

/**
 * Wind the water should show for an accepted weather command. The server's
 * `calm` mode blows nothing whatever speed the sliders happened to carry.
 */
export function windForWeatherCommand(mode: string, windSpeed: number): number {
    return mode === 'calm' ? 0 : windSpeed;
}
