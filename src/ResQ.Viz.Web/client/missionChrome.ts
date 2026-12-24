// ResQ Viz - Mission chrome (top-center scenario / time strip)
// SPDX-License-Identifier: Apache-2.0
//
// Strip rendered above the center of the canvas in legacy mode. Reads its
// state from the last scenario-start event plus the sim-time in each frame.
//
//     MULTI-AGENCY   ·   T+ 00:42

import { scenarioCardFor } from './scenarioCatalog';

/** Pretty-prints elapsed seconds as `HH:MM:SS` (or `MM:SS` under 1h). */
function formatElapsed(sec: number): string {
    const s = Math.max(0, Math.floor(sec));
    const hh = Math.floor(s / 3600);
    const mm = Math.floor((s % 3600) / 60);
    const ss = s % 60;
    const p2 = (n: number) => n < 10 ? `0${n}` : String(n);
    return hh > 0 ? `${p2(hh)}:${p2(mm)}:${p2(ss)}` : `${p2(mm)}:${p2(ss)}`;
}

export class MissionChrome {
    private readonly _el: HTMLDivElement;
    private readonly _nameEl: HTMLSpanElement;
    private readonly _timeEl: HTMLSpanElement;

    private _scenarioName: string | null = null;
    /** Sim time at which the current scenario was anchored as t=0. */
    private _scenarioStartTime = 0;
    /** True until the first frame arrives after a scenario-start. */
    private _needsAnchor = false;
    /** False while the authoritative v2 mission card owns scenario presentation. */
    private _enabled = true;

    constructor() {
        this._el = document.createElement('div');
        this._el.className = 'mission-chrome hidden';
        this._el.setAttribute('aria-hidden', 'true');

        this._nameEl  = document.createElement('span');
        this._timeEl  = document.createElement('span');
        this._nameEl.className  = 'mc-name';
        this._timeEl.className  = 'mc-time';

        const sep1 = document.createElement('span');
        sep1.className = 'mc-sep';
        sep1.textContent = '·';

        this._el.append(this._nameEl, sep1, this._timeEl);
        document.body.appendChild(this._el);

        document.addEventListener('resq:scenario-start', (ev) => {
            const name = (ev as CustomEvent<{ name: string }>).detail?.name;
            if (this._enabled && name) this._onScenarioStart(name);
        });
    }

    /** Enables the legacy-only strip, or clears and hides it while v2 owns mission state. */
    setEnabled(enabled: boolean): void {
        if (this._enabled === enabled) return;
        this._enabled = enabled;
        if (enabled) return;

        // Never reveal a pre-v2 scenario if this page later returns to legacy.
        this._scenarioName = null;
        this._scenarioStartTime = 0;
        this._needsAnchor = false;
        this._nameEl.textContent = '';
        this._timeEl.textContent = '';
        this._el.classList.add('hidden');
        this._el.setAttribute('aria-hidden', 'true');
    }

    /**
     * Call each frame with the authoritative sim-time from the VizFrame.
     * First frame after a scenario-start anchors t=0 to the current sim
     * clock so elapsed counts from _now_, not from whatever the long-
     * running sim clock had already accumulated.
     */
    update(simTime: number): void {
        if (!this._enabled || this._scenarioName === null) return;
        if (this._needsAnchor) {
            this._scenarioStartTime = simTime;
            this._needsAnchor = false;
        }
        const elapsed = Math.max(0, simTime - this._scenarioStartTime);

        // Called at ~10 Hz. The formatted time flips once per second — guard
        // the DOM write so we don't churn layout on every frame.
        const timeStr = `T+ ${formatElapsed(elapsed)}`;
        if (this._timeEl.textContent !== timeStr) this._timeEl.textContent = timeStr;
    }

    private _onScenarioStart(name: string): void {
        this._scenarioName = name;
        this._needsAnchor = true;
        this._nameEl.textContent  = scenarioCardFor(name).label;
        this._timeEl.textContent  = 'T+ 00:00';
        this._el.classList.remove('hidden');
        this._el.setAttribute('aria-hidden', 'false');
    }
}
