// ResQ Viz - Event log (left-edge SIGINT ticker)
// SPDX-License-Identifier: Apache-2.0
//
// Rolling buffer of timestamped events rendered bottom-up on the left
// edge of the canvas. Makes the swarm feel alive in screen recordings —
// scenario starts, mesh partitions, detections, etc. pop as one-liners
// so a viewer without voiceover knows what's happening.
//
//     12:03:42  [OP]    Scenario begin · MULTI-AGENCY
//     12:03:44  [LINK]  Simulated link restored
//
// Auto-subscribes to `resq:scenario-start` so ScenarioIntro /
// MissionChrome / EventLog all fire off the same dispatch.

import { scenarioCardFor } from './scenarioCatalog';

const MAX_ROWS = 8;
const FADE_MS  = 600;

type EventLevel = 'info' | 'mesh' | 'sar' | 'alert';

interface EventOptions {
    level?: EventLevel;
    /** Short tag shown in brackets. Defaults to an auto-label per level. */
    tag?: string;
}

const DEFAULT_TAG: Record<EventLevel, string> = {
    info:  'SYS',
    mesh:  'LINK',
    sar:   'SAR',
    alert: 'ALERT',
};

function clockStamp(d: Date = new Date()): string {
    const p2 = (n: number) => n < 10 ? `0${n}` : String(n);
    return `${p2(d.getHours())}:${p2(d.getMinutes())}:${p2(d.getSeconds())}`;
}

export class EventLog {
    private readonly _el: HTMLDivElement;
    // Visually-hidden ASSERTIVE region for life-safety hazard entries only.
    // The visual ticker (`_el`) is polite so routine detections don't interrupt
    // a screen-reader operator mid-sentence — but a new fire/high-wind hazard is
    // time-critical for someone directing drones, so it gets its own role="alert"
    // channel (implicitly assertive) that announces immediately. WCAG 4.1.3.
    private readonly _alertEl: HTMLDivElement;
    /** Hazard types seen in the current synchronous pass, flushed as one announcement. */
    private _pendingAlerts: string[] = [];
    /** rAF handle for the pending flush, or null when none is scheduled. */
    private _alertFlush: number | null = null;

    constructor() {
        this._el = document.createElement('div');
        this._el.className = 'event-log';
        this._el.setAttribute('role', 'log');
        this._el.setAttribute('aria-live', 'polite');
        this._el.setAttribute('aria-relevant', 'additions');
        document.body.appendChild(this._el);

        this._alertEl = document.createElement('div');
        this._alertEl.className = 'sr-only';
        this._alertEl.setAttribute('role', 'alert');       // implies aria-live=assertive
        this._alertEl.setAttribute('aria-atomic', 'true');
        document.body.appendChild(this._alertEl);

        document.addEventListener('resq:scenario-start', (ev) => {
            const name = (ev as CustomEvent<{ name: string }>).detail?.name;
            if (name) {
                this.push(`Scenario begin · ${scenarioCardFor(name).label}`, { level: 'info', tag: 'OP' });
            }
        });
    }

    /**
     * Append a one-line event. Oldest row evicted once the buffer hits
     * `MAX_ROWS`. Each row fades in on insertion and inherits a level-
     * specific accent color.
     */
    push(message: string, opts: EventOptions = {}): void {
        const level = opts.level ?? 'info';
        const tag   = opts.tag ?? DEFAULT_TAG[level];

        const row = document.createElement('div');
        row.className = `el-row el-${level} el-enter`;

        const time = document.createElement('span');
        time.className = 'el-time';
        time.textContent = clockStamp();

        const tagEl = document.createElement('span');
        tagEl.className = 'el-tag';
        tagEl.textContent = `[${tag}]`;

        const msg = document.createElement('span');
        msg.className = 'el-msg';
        msg.textContent = message;

        row.append(time, tagEl, msg);
        this._el.appendChild(row);

        // Force a reflow so the browser commits the initial `.el-enter`
        // styles before we remove the class — rAF doesn't guarantee paint.
        // eslint-disable-next-line @typescript-eslint/no-unused-expressions
        void row.offsetHeight;
        row.classList.remove('el-enter');

        // Cap the buffer. `children` is live; evict from the front and
        // fade the victim out before removing from the DOM so the exit
        // mirrors the enter transition.
        while (this._el.children.length > MAX_ROWS) {
            const victim = this._el.firstElementChild;
            if (!victim) break;
            // If it's already being removed, just drop it (avoids runaway
            // children counts during bursts).
            if (victim.classList.contains('el-exit')) {
                victim.remove();
                continue;
            }
            victim.classList.add('el-exit');
            window.setTimeout(() => victim.remove(), FADE_MS);
            break;
        }
    }

    /** Convenience for simulated link transitions. */
    pushPartition(up: boolean): void {
        this.push(up ? 'Simulated link restored' : 'Simulated link down', {
            level: up ? 'mesh' : 'alert',
        });
    }

    /** Convenience for new detection reports. Formatted as
     *  `DET  d-003 · survivor` under the SAR level so it picks up the
     *  green accent in the log. */
    pushDetection(droneId: string, type: string): void {
        this.push(`${droneId} · simulated ${type}`, { level: 'sar', tag: 'DET' });
    }

    /** Convenience for hazard lifecycle transitions. `kind='enter'` fires
     *  when a new hazard appears (alert level); `kind='exit'` fires when
     *  a hazard clears (mesh level, since "clearance" is the good news). */
    pushHazard(kind: 'enter' | 'exit', type: string): void {
        const verb  = kind === 'enter' ? 'detected' : 'cleared';
        const level: EventLevel = kind === 'enter' ? 'alert' : 'mesh';
        this.push(`simulated ${type} ${verb}`, { level, tag: 'HAZ' });
        // Escalate hazard *entries* to the assertive channel so a screen reader
        // announces the danger immediately. Clear-then-set on the next frame so
        // an identical consecutive hazard type still re-announces (role="alert"
        // only fires on a content change).
        if (kind === 'enter') {
            // app.ts walks frame.hazards and calls this once per newly-seen hazard
            // in a single synchronous pass. Scheduling one rAF write per call made
            // them all land in the same frame, each clobbering the previous, so
            // only the last hazard was ever announced — dropping information on
            // the life-safety channel. Buffer the pass and flush it as one message.
            this._pendingAlerts.push(type);
            this._alertEl.textContent = '';
            if (this._alertFlush !== null) return;
            this._alertFlush = requestAnimationFrame(() => {
                this._alertFlush = null;
                const types = this._pendingAlerts;
                this._pendingAlerts = [];
                if (types.length === 0) return;
                this._alertEl.textContent =
                    types.length === 1
                        ? `Simulated hazard: ${types[0]} detected`
                        : `Simulated hazards: ${types.join(', ')} detected`;
            });
        }
    }
}
