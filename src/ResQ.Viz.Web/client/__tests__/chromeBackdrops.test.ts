// @vitest-environment happy-dom
// SPDX-License-Identifier: Apache-2.0
//
// Chrome that sits over the 3D scene and must not let it through: the empty
// state has a plate of its own, and the phone rail is opaque.

import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';

const read = (name: string): string => readFileSync(join(__dirname, '..', name), 'utf8');
const rule = (css: string, selector: string): string => {
    const start = css.indexOf(`\n${selector}`);
    expect(start).toBeGreaterThanOrEqual(0);
    return css.slice(start, css.indexOf('}', start));
};

describe('empty state', () => {
    it('wraps its text in the plate', () => {
        const doc = new DOMParser().parseFromString(read('index.html'), 'text/html');
        for (const cls of ['.es-title', '.es-sub']) {
            expect(doc.querySelector(cls)!.closest('.es-card')).not.toBeNull();
        }
    });

    it('sits at the top of the view, clear of the middle of the map', () => {
        const box = rule(read('styles/main.css'), '#empty-state {');
        expect(box).not.toContain('justify-content');
        expect(box).toContain('padding-top: calc(var(--effective-hud-h) + 24px);');
        expect(box).toContain('z-index: 1;'); // over the #scene-container vignette
    });

    it('draws a near-opaque plate and uses the brighter text tiers', () => {
        const css = read('styles/main.css');
        expect(rule(css, '.es-card {')).toContain('background: var(--surface-2);');
        expect(rule(css, '.es-title {')).toContain('color: var(--text);');
        expect(rule(css, '.es-sub   {')).toContain('color: var(--text-dim);');
    });
});

describe('phone operator rail', () => {
    it('is opaque below 760px', () => {
        const css = read('styles/operator.css');
        const phone = css.slice(css.indexOf('@media (width < 760px)'));
        const sidebar = phone.slice(phone.indexOf('  #sidebar {'));
        expect(sidebar.slice(0, sidebar.indexOf('}'))).toContain('background: var(--background);');
    });
});
