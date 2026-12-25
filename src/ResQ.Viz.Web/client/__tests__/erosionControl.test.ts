// @vitest-environment happy-dom
// ResQ Viz - Terrain-erosion setting policy tests
// SPDX-License-Identifier: Apache-2.0

import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { apiDelete } from '../api';
import {
    applyErosionChoice, CLEAR_FAILED_MESSAGE, ErosionControl, settleErosionBake,
} from '../erosionControl';

function spies() {
    return { bake: vi.fn(), drawProcedural: vi.fn(), clearHost: vi.fn() };
}

describe('applyErosionChoice', () => {
    it('only bakes when erosion is switched on', () => {
        const deps = spies();
        applyErosionChoice(true, deps);
        expect(deps.bake).toHaveBeenCalledOnce();
        expect(deps.drawProcedural).not.toHaveBeenCalled();
        expect(deps.clearHost).not.toHaveBeenCalled();
    });

    it('takes the eroded ground down in the scene and on the host when switched off', () => {
        const deps = spies();
        applyErosionChoice(false, deps);
        expect(deps.bake).not.toHaveBeenCalled();
        expect(deps.drawProcedural).toHaveBeenCalledOnce();
        expect(deps.clearHost).toHaveBeenCalledOnce();
    });
});

describe('settleErosionBake', () => {
    const live = { enabled: true, importedDem: false, baked: 'alpine', current: 'alpine' };

    it('installs a bake that is still wanted', () => {
        expect(settleErosionBake(live)).toBe('install');
    });

    it('ignores a bake for a preset no longer on screen', () => {
        expect(settleErosionBake({ ...live, current: 'canyon' })).toBe('ignore');
    });

    it.each(['alpine', 'canyon'])('clears the host when switched off mid-bake (now %s)', (current) => {
        expect(settleErosionBake({ ...live, enabled: false, current })).toBe('clear-host');
    });

    it.each([true, false])('leaves an imported DEM alone (enabled %s)', (enabled) => {
        expect(settleErosionBake({ ...live, enabled, importedDem: true })).toBe('ignore');
    });
});

/** A control over fake effects; `answer` resolves the pending bake. */
function control(opts: { enabled?: boolean; gate?: boolean; cleared?: boolean } = {}) {
    const checkbox = document.createElement('input');
    checkbox.type = 'checkbox';
    // A detached checkbox fires no `change` on click.
    document.body.appendChild(checkbox);
    let answer: (grid: string | null) => void = () => {};
    const state = { preset: 'alpine', gate: opts.gate ?? true };
    const fx = {
        persist: vi.fn(),
        load: vi.fn(() => new Promise<string | null>((done) => { answer = done; })),
        install: vi.fn(),
        drawProcedural: vi.fn(),
        clearHost: vi.fn(async () => ({ success: opts.cleared ?? true })),
        alert: vi.fn(),
    };
    const erosion: ErosionControl<string> = new ErosionControl<string>({
        ...fx,
        enabled: opts.enabled ?? true,
        checkbox,
        currentPreset: () => state.preset,
        request: (enabled) => {
            if (state.gate) erosion.set(enabled);
            return state.gate;
        },
    });
    const click = (): void => { checkbox.click(); };
    return { erosion, checkbox, fx, state, click, answer: (g: string | null) => { answer(g); } };
}

const settle = (): Promise<void> => new Promise((done) => { setTimeout(done, 0); });

describe('ErosionControl', () => {
    it('shows the stored setting', () => {
        expect(control({ enabled: true }).checkbox.checked).toBe(true);
        expect(control({ enabled: false }).checkbox.checked).toBe(false);
    });

    it('clears the scene, the host and the stored setting when unticked', async () => {
        const { click, fx, erosion } = control();
        click();
        await settle();
        expect(erosion.enabled).toBe(false);
        expect(fx.persist).toHaveBeenCalledWith(false);
        expect(fx.drawProcedural).toHaveBeenCalledOnce();
        expect(fx.clearHost).toHaveBeenCalledOnce();
        expect(fx.alert).not.toHaveBeenCalled();
    });

    it('bakes and draws the preset on screen when ticked', async () => {
        const { click, fx, answer } = control({ enabled: false });
        click();
        answer('grid');
        await settle();
        expect(fx.load).toHaveBeenCalledWith('alpine');
        expect(fx.install).toHaveBeenCalledWith('grid');
    });

    it('puts the box back when the gate refuses', () => {
        const { click, checkbox, fx } = control({ gate: false });
        click();
        expect(checkbox.checked).toBe(true);
        expect(fx.persist).not.toHaveBeenCalled();
    });

    it('tells the operator when the host keeps the eroded ground', async () => {
        const { click, fx } = control({ cleared: false });
        click();
        await settle();
        expect(fx.alert).toHaveBeenCalledWith(CLEAR_FAILED_MESSAGE);
    });

    it('stays quiet if erosion was switched back on before the clear failed', async () => {
        const { click, fx } = control({ cleared: false });
        click();
        click();
        await settle();
        expect(fx.alert).not.toHaveBeenCalled();
    });

    it('clears the host again when a bake lands after it was switched off', async () => {
        const { erosion, click, fx, answer } = control();
        const baking = erosion.bake('alpine');
        click();
        answer('grid');
        await baking;
        expect(fx.clearHost).toHaveBeenCalledTimes(2);
        expect(fx.install).not.toHaveBeenCalled();
    });

    it('drops a bake for a preset no longer on screen', async () => {
        const { erosion, fx, state, answer } = control();
        const baking = erosion.bake('alpine');
        state.preset = 'canyon';
        answer('grid');
        await baking;
        expect(fx.install).not.toHaveBeenCalled();
    });

    it('does not bake while off, or draw without a session', async () => {
        const off = control({ enabled: false });
        await off.erosion.bake('alpine');
        expect(off.fx.load).not.toHaveBeenCalled();
        const on = control();
        const baking = on.erosion.bake('alpine');
        on.answer(null);
        await baking;
        expect(on.fx.install).not.toHaveBeenCalled();
    });

    it('lets an imported DEM own the terrain against a late bake', async () => {
        const { erosion, checkbox, fx, answer } = control();
        const baking = erosion.bake('alpine');
        erosion.adoptImportedDem();
        answer('grid');
        await baking;
        expect(fx.install).not.toHaveBeenCalled();
        expect(fx.clearHost).not.toHaveBeenCalled();
        expect(fx.persist).not.toHaveBeenCalled();
        expect([checkbox.checked, checkbox.disabled]).toEqual([false, true]);
        erosion.setLive(true);
        expect(checkbox.disabled).toBe(true);
        expect(checkbox.title).toContain('?heightmap=');
    });

    it('disables the box, and says why, during replay', () => {
        const { erosion, checkbox } = control();
        erosion.setLive(false);
        expect(checkbox.disabled).toBe(true);
        expect(checkbox.title).toBe('Unavailable during replay');
        erosion.setLive(true);
        expect([checkbox.disabled, checkbox.title]).toEqual([false, '']);
    });
});

describe('ErosionControl with a clear still out', () => {
    /** A host that applies each request only when the test completes it. */
    function host() {
        let ground: string | null = 'eroded';
        const clears: Array<(ok?: boolean) => void> = [];
        const bakes: Array<() => void> = [];
        const state = { preset: 'alpine' };
        const fx = {
            load: vi.fn((preset: string) => new Promise<string>((done) => {
                bakes.push(() => { ground = preset; done(preset); });
            })),
            clearHost: vi.fn(() => new Promise<{ success: boolean }>((done, fail) => {
                clears.push((ok = true) => {
                    if (!ok) { fail(new Error('dropped')); return; }
                    ground = null;
                    done({ success: true });
                });
            })),
            install: vi.fn(),
        };
        const erosion = new ErosionControl<string>({
            ...fx,
            enabled: true,
            checkbox: null,
            persist: () => {},
            drawProcedural: vi.fn(),
            alert: () => {},
            request: () => true,
            currentPreset: () => state.preset,
        });
        return { erosion, fx, clears, bakes, state, ground: () => ground };
    }

    it('holds the next bake until the host has cleared', async () => {
        const { erosion, fx, clears, bakes, ground } = host();
        erosion.set(false);
        erosion.set(true);
        await settle();
        // Without the wait the bake is already out, and may be answered first.
        bakes.shift()?.();
        clears[0]!();
        await settle();
        bakes.shift()?.();
        await settle();
        expect(fx.install).toHaveBeenCalledWith('alpine');
        expect(ground()).toBe('alpine');
    });

    it('waits for the clear a late bake triggered, too', async () => {
        const { erosion, fx, clears, bakes } = host();
        void erosion.bake('alpine');
        erosion.set(false);
        clears[0]!();
        await settle();
        bakes[0]!(); // lands while off: a second clear goes out
        await settle();
        erosion.set(true);
        await settle();
        expect(fx.clearHost).toHaveBeenCalledTimes(2);
        expect(fx.load).toHaveBeenCalledTimes(1);
        clears[1]!();
        await settle();
        expect(fx.load).toHaveBeenCalledTimes(2);
    });

    it('waits for every clear, including one sent while already waiting', async () => {
        const { erosion, fx, clears } = host();
        erosion.set(false);
        erosion.set(true);
        erosion.set(false);
        erosion.set(true);
        clears[0]!();
        await settle();
        expect(fx.load).not.toHaveBeenCalled();
        clears[1]!();
        await settle();
        expect(fx.load).toHaveBeenCalled();
    });

    it.each([
        ['switched off again', (t: ReturnType<typeof host>) => { t.erosion.set(false); t.clears[1]!(); }],
        ['on another preset', (t: ReturnType<typeof host>) => { t.state.preset = 'canyon'; }],
        ['under an imported DEM', (t: ReturnType<typeof host>) => { t.erosion.adoptImportedDem(); }],
    ])('drops a waiting bake that is %s by then', async (_name, change) => {
        const t = host();
        t.erosion.set(false);
        t.erosion.set(true);
        change(t);
        t.clears[0]!();
        await settle();
        expect(t.fx.load).not.toHaveBeenCalled();
    });

    it('still bakes after a clear that throws', async () => {
        const { erosion, fx, clears } = host();
        const unhandled = vi.fn();
        process.on('unhandledRejection', unhandled);
        erosion.set(false);
        erosion.set(true);
        clears[0]!(false);
        await settle();
        process.off('unhandledRejection', unhandled);
        expect(unhandled).not.toHaveBeenCalled();
        expect(fx.load).toHaveBeenCalledOnce();
    });
});

describe('erosion wiring', () => {
    afterEach(() => { vi.unstubAllGlobals(); });

    const app = readFileSync(resolve(__dirname, '..', 'app.ts'), 'utf8');

    it.each([
        'request: enabled => operatorActions.setTerrainErosion(enabled).success',
        'setTerrainErosion: enabled => { erosion.set(enabled); }',
        "clearHost: () => apiDelete('/api/sim/heightmap')",
        "interactionMode.subscribe(value => { erosion.setLive(value === 'live'); });",
        'erosion.adoptImportedDem();',
        'void erosion.bake(key);',
    ])('app.ts has %s', (line) => {
        expect(app).toContain(line);
    });

    it('reports a failed DELETE instead of swallowing it', async () => {
        const fetchSpy = vi.fn(async () => new Response('{}', { status: 500 }));
        vi.stubGlobal('fetch', fetchSpy);
        expect((await apiDelete('/api/sim/heightmap')).success).toBe(false);
        expect(fetchSpy).toHaveBeenCalledWith(
            '/api/sim/heightmap', expect.objectContaining({ method: 'DELETE' }));
    });
});
