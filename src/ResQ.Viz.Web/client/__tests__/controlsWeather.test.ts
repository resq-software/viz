// @vitest-environment happy-dom
// SPDX-License-Identifier: Apache-2.0
//
// Overlapping weather commands: the host keeps the last one to reach it, so the
// water must end on that one however the responses are timed.

import { beforeEach, describe, expect, it, vi } from 'vitest';

const h = vi.hoisted(() => ({ setWaterWind: vi.fn() }));
vi.mock('../water', () => ({ setWaterWind: h.setWaterWind }));

import { ControlPanel } from '../controls';

interface Sent {
    readonly body: { mode: string; windSpeed: number };
    readonly signal: AbortSignal | undefined;
    respond(status?: number): void;
}

const settle = (): Promise<void> => new Promise((done) => { setTimeout(done, 0); });

/** Mounts the weather form; each POST stays pending until the test answers it. */
function mount() {
    document.body.innerHTML = `
        <section id="legacy-console">
            <select id="weather-mode"><option>steady</option><option>calm</option></select>
            <input id="wind-speed" value="5"><input id="wind-dir" value="0">
            <button id="btn-weather"></button>
        </section>`;
    const sent: Sent[] = [];
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
        if (url !== '/api/sim/weather') return Promise.resolve(new Response('[]'));
        return new Promise<Response>((done, fail) => {
            const signal = init?.signal ?? undefined;
            signal?.addEventListener('abort', () => { fail(new Error('timed out')); });
            sent.push({
                body: JSON.parse(String(init?.body)) as Sent['body'],
                signal,
                respond: (status = 200) => { done(new Response('{}', { status })); },
            });
        });
    }));
    new ControlPanel(document.getElementById('legacy-console') as HTMLElement);
    const apply = (mode: string, speed: number): void => {
        (document.getElementById('weather-mode') as HTMLSelectElement).value = mode;
        (document.getElementById('wind-speed') as HTMLInputElement).value = String(speed);
        document.getElementById('btn-weather')!.click();
    };
    return { sent, apply, winds: () => h.setWaterWind.mock.calls.map((c) => c[0] as number) };
}

beforeEach(() => {
    h.setWaterWind.mockClear();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
});

describe('overlapping weather commands', () => {
    it('sends the next only once the last has answered, with the values clicked', async () => {
        const { sent, apply, winds } = mount();
        apply('steady', 5);
        apply('calm', 9);
        apply('steady', 12);
        await settle();
        // Answer whatever is out, newest first, until nothing new goes out.
        for (let answered = 0; answered < sent.length;) {
            const out = sent.slice(answered);
            answered = sent.length;
            for (const request of out.reverse()) {
                request.respond();
                await settle();
            }
        }
        expect(sent.map((s) => [s.body.mode, s.body.windSpeed]))
            .toEqual([['steady', 5], ['calm', 9], ['steady', 12]]);
        expect(winds()).toEqual([5, 0, 12]);
    });

    it('holds the second back while the first is out', async () => {
        const { sent, apply } = mount();
        apply('steady', 5);
        apply('calm', 5);
        await settle();
        expect(sent).toHaveLength(1);
    });

    it('is not blocked by a refused command', async () => {
        const { sent, apply, winds } = mount();
        apply('steady', 5);
        apply('steady', 7);
        await settle();
        sent[0]!.respond(500);
        await settle();
        sent[1]!.respond();
        await settle();
        expect(winds()).toEqual([7]);
    });

    it('is not blocked by one that never answers', async () => {
        const abort = new AbortController();
        const timeout = vi.spyOn(AbortSignal, 'timeout').mockReturnValueOnce(abort.signal);
        const { sent, apply } = mount();
        apply('steady', 5);
        apply('steady', 7);
        await settle();
        expect(timeout).toHaveBeenCalledWith(8_000);
        abort.abort();
        await settle();
        expect(sent).toHaveLength(2);
    });

    it('is not blocked when the water update throws', async () => {
        const { sent, apply } = mount();
        h.setWaterWind.mockImplementationOnce(() => { throw new Error('no water'); });
        apply('steady', 5);
        apply('steady', 7);
        await settle();
        sent[0]!.respond();
        await settle();
        expect(sent).toHaveLength(2);
    });
});
