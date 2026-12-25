// ResQ Viz - Every settings control app.ts looks up exists in the page
// SPDX-License-Identifier: Apache-2.0

// @vitest-environment happy-dom
//
// app.ts looks each control up by id and silently skips a missing one, which is
// how five settings came to have handlers and no way to change them.

import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';

const read = (file: string): string => readFileSync(resolve(__dirname, '..', file), 'utf8');

const LOOKUP = /getElementById\(\s*['"`](set-[\w-]+)['"`]\s*\)/g;

describe('settings controls', () => {
    const ids = [...new Set([...read('app.ts').matchAll(LOOKUP)].map(m => m[1]!))];
    const page = new DOMParser().parseFromString(read('index.html'), 'text/html');

    it('are found in app.ts at all', () => {
        // Guards the pattern itself: a refactor that hides the ids must not
        // leave the check below passing over an empty list.
        expect(ids).toContain('set-bloom-enabled');
        expect(ids.length).toBeGreaterThanOrEqual(20);
    });

    it('each exist in the settings panel', () => {
        const missing = ids.filter(id => !page.querySelector(`#settings-panel #${id}`));
        expect(missing).toEqual([]);
    });
});
