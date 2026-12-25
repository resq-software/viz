// Copyright 2026 ResQ Systems, Inc.
// SPDX-License-Identifier: Apache-2.0
// Licensed under the Apache License, Version 2.0
// (see https://www.apache.org/licenses/LICENSE-2.0)

/** Water-surface appearance that differs between open water and a flood. */
export interface WaterLook {
    /** Scale on the sunlit share of the water body, the grey-brown part of its colour. */
    readonly sunBody: number;
    /** Ceiling on reflectance. */
    readonly maxReflect: number;
    /** Ceiling on reflectance for sight lines that skim the surface. */
    readonly grazeReflect: number;
    /** Multiplier on the sea state's chop, which drives the large blotches. */
    readonly chopScale: number;
    /** How far shallow water is lifted toward its lighter shade, 0 to 1. */
    readonly shallowLift: number;
    /** Metres of depth over which the surface fades in from the shore. */
    readonly shoreFadeM: number;
    /** Width of the pale line drawn along the water's edge, pixels. 0 draws none. */
    readonly waterlinePx: number;
}

const OPEN_WATER: WaterLook = {
    sunBody: 1,
    maxReflect: 0.45,
    grazeReflect: 0.22,
    chopScale: 1,
    shallowLift: 1,
    shoreFadeM: 2.5,
    waterlinePx: 0,
};

// A flood's extent is operator information: a dark, even body with a pale edge
// reads against green land by luminance alone, so it survives greyscale and
// colour-blindness.
const FLOOD_WATER: WaterLook = {
    sunBody: 0.15,
    maxReflect: 0.14,
    grazeReflect: 0.08,
    chopScale: 0.4,
    shallowLift: 0,
    shoreFadeM: 0.3,
    waterlinePx: 1.2,
};

/**
 * The water appearance for a scenario.
 *
 * @param flood Whether the scenario's subject is how far the water reaches.
 */
export function waterLook(flood: boolean): WaterLook {
    return flood ? FLOOD_WATER : OPEN_WATER;
}
