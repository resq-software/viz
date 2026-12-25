// SPDX-License-Identifier: Apache-2.0
//
// The empty-state plate on a short viewport. There is no layout engine here, so
// this pins the rule that keeps the instructions above the timeline at 800x240.

import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';

const css = readFileSync(resolve(__dirname, '..', 'styles', 'main.css'), 'utf8');

describe('empty state on a short viewport', () => {
    const block = /@media \(max-height: 300px\) \{\n([\s\S]*?)\n\}/.exec(css)?.[1] ?? '';

    it.each([
        /#empty-state \{ padding-top: calc\(var\(--effective-hud-h\) \+ 8px\); \}/,
        /\.es-card \{ gap: 4px; padding-block: 8px; \}/,
        /\.es-icon \{ display: none; \}/,
    ])('tightens the plate: %s', (rule) => {
        expect(block).toMatch(rule);
    });

    it('comes after the rules it overrides', () => {
        expect(css.indexOf('@media (max-height: 300px)'))
            .toBeGreaterThan(css.indexOf('\n.es-icon  {'));
    });
});
