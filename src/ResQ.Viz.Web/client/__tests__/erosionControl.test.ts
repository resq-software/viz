// ResQ Viz - Terrain-erosion setting policy tests
// SPDX-License-Identifier: Apache-2.0

import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { apiDeleteOrWarn } from '../api';
import { applyErosionChoice, settleErosionBake } from '../erosionControl';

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

describe('erosion wiring', () => {
    afterEach(() => { vi.unstubAllGlobals(); });

    const app = readFileSync(resolve(__dirname, '..', 'app.ts'), 'utf8');

    it('takes the setting through the live-edge gate', () => {
        expect(app).toContain('operatorActions.setTerrainErosion(erosionChk.checked)');
    });

    it('clears the host with a DELETE of its heightmap', () => {
        expect(app).toContain("apiDeleteOrWarn('/api/sim/heightmap'");
        const fetchSpy = vi.fn(async () => new Response('{}'));
        vi.stubGlobal('fetch', fetchSpy);
        apiDeleteOrWarn('/api/sim/heightmap');
        expect(fetchSpy).toHaveBeenCalledWith(
            '/api/sim/heightmap', expect.objectContaining({ method: 'DELETE' }));
    });
});
