// @vitest-environment happy-dom
// SPDX-License-Identifier: Apache-2.0
//
// The tier signal, and how a persisted choice interacts with the tier default.

import { beforeEach, describe, expect, it, vi } from 'vitest';

import {
    detectTier, HIGH_TIER, LOW_TIER, readDeviceSignals, type DeviceSignals,
} from '../qualityTier';

const KEY = 'resq-viz-settings';
const desktop: DeviceSignals = { coarsePointer: false, screenShortSide: 1080, deviceMemoryGb: 8 };

describe('detectTier', () => {
    it('keeps a desktop high', () => {
        expect(detectTier(desktop)).toBe(HIGH_TIER);
    });

    it('puts a phone low, up to the size limit', () => {
        for (const side of [390, 600]) {
            expect(detectTier({ ...desktop, coarsePointer: true, screenShortSide: side })).toBe(LOW_TIER);
        }
    });

    it('needs both a coarse pointer and a small screen', () => {
        expect(detectTier({ ...desktop, coarsePointer: true, screenShortSide: 601 })).toBe(HIGH_TIER);
        expect(detectTier({ ...desktop, screenShortSide: 390 })).toBe(HIGH_TIER);
    });

    it('ignores an unknown screen size', () => {
        expect(detectTier({ ...desktop, coarsePointer: true, screenShortSide: 0 })).toBe(HIGH_TIER);
    });

    it('puts a 2 GB device low, and leaves more memory or no report alone', () => {
        expect(detectTier({ ...desktop, deviceMemoryGb: 2 })).toBe(LOW_TIER);
        expect(detectTier({ ...desktop, deviceMemoryGb: 4 })).toBe(HIGH_TIER);
        expect(detectTier({ ...desktop, deviceMemoryGb: undefined })).toBe(HIGH_TIER);
    });

    it('is cheaper on every axis when low', () => {
        expect(LOW_TIER.msaaSamples).toBe(0);
        expect(LOW_TIER.farAlbedo).toBe(false);
        expect(HIGH_TIER.farAlbedo).toBe(true);
        expect(LOW_TIER.ssaoDefault).toBe(false);
        expect(LOW_TIER.mirrorSize).toBe(256);
        expect(LOW_TIER.maxPixelRatio).toBe(1.5);
        expect(LOW_TIER.shadowMapSize).toBe(2048);
    });
});

describe('readDeviceSignals', () => {
    it('reads the pointer, the shorter screen edge and device memory', () => {
        vi.stubGlobal('matchMedia', (q: string) => ({ matches: q === '(pointer: coarse)' }));
        vi.stubGlobal('screen', { width: 844, height: 390 });
        vi.stubGlobal('navigator', { deviceMemory: 4 });
        expect(readDeviceSignals()).toEqual({ coarsePointer: true, screenShortSide: 390, deviceMemoryGb: 4 });
        vi.unstubAllGlobals();
    });
});

describe('qualityTier', () => {
    it('decides from the device on first use and then stays put', async () => {
        vi.resetModules();
        vi.stubGlobal('matchMedia', () => ({ matches: true }));
        vi.stubGlobal('screen', { width: 390, height: 844 });
        const tiers = await import('../qualityTier');
        expect(tiers.qualityTier().name).toBe('low');
        vi.stubGlobal('screen', { width: 1920, height: 1080 });
        expect(tiers.qualityTier().name).toBe('low');
        vi.unstubAllGlobals();
    });
});

describe('Settings under a tier default', () => {
    /** A Settings built as a device of the given tier would build it. */
    async function settingsOn(tier: typeof HIGH_TIER) {
        vi.resetModules();
        vi.doMock('../qualityTier', () => ({ qualityTier: () => tier }));
        const { Settings } = await import('../settings');
        return new Settings();
    }
    const stored = () => JSON.parse(localStorage.getItem(KEY)!) as Record<string, unknown>;

    beforeEach(() => localStorage.clear());

    it('defaults ambient occlusion by tier', async () => {
        expect((await settingsOn(LOW_TIER)).get('ssaoEnabled')).toBe(false);
        expect((await settingsOn(HIGH_TIER)).get('ssaoEnabled')).toBe(true);
    });

    it('does not turn a tier default into a choice by saving something else', async () => {
        (await settingsOn(HIGH_TIER)).set('fov', 70);
        expect('ssaoEnabled' in stored()).toBe(false);
        expect((await settingsOn(LOW_TIER)).get('ssaoEnabled')).toBe(false);
    });

    it('honours an explicit choice over the tier, across reloads and later saves', async () => {
        (await settingsOn(LOW_TIER)).set('ssaoEnabled', true);
        const reloaded = await settingsOn(LOW_TIER);
        expect(reloaded.get('ssaoEnabled')).toBe(true);
        reloaded.set('fov', 70);
        expect((await settingsOn(LOW_TIER)).get('ssaoEnabled')).toBe(true);
    });

    it('treats a pre-v3 stored true as the old default, and a stored false as a choice', async () => {
        localStorage.setItem(KEY, JSON.stringify({ ssaoEnabled: true, showVelocity: true, _v: 2 }));
        const phone = await settingsOn(LOW_TIER);
        expect(phone.get('ssaoEnabled')).toBe(false);
        // The v2 migration must not run again for a v2 blob.
        expect(phone.get('showVelocity')).toBe(true);

        localStorage.setItem(KEY, JSON.stringify({ ssaoEnabled: false, _v: 2 }));
        expect((await settingsOn(HIGH_TIER)).get('ssaoEnabled')).toBe(false);
    });

    it('keeps a v3 stored true', async () => {
        localStorage.setItem(KEY, JSON.stringify({ ssaoEnabled: true, _v: 3 }));
        expect((await settingsOn(LOW_TIER)).get('ssaoEnabled')).toBe(true);
    });
});
