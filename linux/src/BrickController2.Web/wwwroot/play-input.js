// play-input.js: browser side of the play page. Combines the physical Gamepad API (standard mapping) and the
// on-screen pad into one "standard mapping" snapshot (4 axes + 17 buttons) and sends changes to the .NET page.
// The mapping to BrickController2 event codes happens on the server (BrowserGamepadMapper).

const AXES = 4;
const BUTTONS = 17;
const state = {
    ref: null,           // DotNetObjectReference of the Play page
    timer: null,         // setInterval handle of the gamepad poll
    pad: { axes: new Array(AXES).fill(0), buttons: new Array(BUTTONS).fill(0) }, // on-screen pad state
    pending: false,      // a frame is on its way to the server
    dirty: false,        // a newer frame is waiting for the previous one to finish
    last: '',            // JSON of the last frame sent
    padName: '',         // name of the physical pad that was last reported
};

/** Short browser name for the controller list ("Chrome", "Firefox", ...). */
function browserName() {
    const ua = navigator.userAgent;
    for (const name of ['Edg', 'Firefox', 'Chrome', 'Safari']) {
        if (ua.includes(name)) return name === 'Edg' ? 'Edge' : name;
    }
    return 'browser';
}

/** First connected gamepad with the standard mapping, or null. */
function physicalPad() {
    const pads = navigator.getGamepads ? navigator.getGamepads() : [];
    for (const p of pads) {
        if (p && p.connected && p.mapping === 'standard') return p;
    }
    return null;
}

/** Builds the merged snapshot: the larger magnitude of physical pad and on-screen pad wins per entry. */
function snapshot() {
    const axes = state.pad.axes.slice();
    const buttons = state.pad.buttons.slice();
    const p = physicalPad();
    if (p) {
        for (let i = 0; i < AXES; i++) {
            const v = p.axes[i] ?? 0;
            if (Math.abs(v) > Math.abs(axes[i])) axes[i] = v;
        }
        for (let i = 0; i < Math.min(BUTTONS, p.buttons.length); i++) {
            const v = p.buttons[i].value ?? (p.buttons[i].pressed ? 1 : 0);
            if (v > buttons[i]) buttons[i] = v;
        }
    }
    return { axes, buttons, name: p ? p.id : '' };
}

/** Sends the snapshot when it changed; never more than one call in flight, the newest frame always wins. */
async function flush() {
    if (!state.ref) return;
    if (state.pending) { state.dirty = true; return; }
    const s = snapshot();
    const key = JSON.stringify([s.axes.map(v => Math.round(v * 100)), s.buttons.map(v => Math.round(v * 100))]);
    if (s.name !== state.padName) {
        state.padName = s.name;
        state.ref.invokeMethodAsync('GamepadInfo', s.name).catch(() => {});
    }
    if (key === state.last) return;
    state.last = key;
    state.pending = true;
    try {
        await state.ref.invokeMethodAsync('PadFrame', s.axes, s.buttons);
    } catch (e) { /* circuit gone: the server side stops play by itself */ }
    state.pending = false;
    if (state.dirty) { state.dirty = false; flush(); }
}

/** Starts polling; returns the browser name. */
export function start(ref) {
    state.ref = ref;
    state.last = '';
    clearInterval(state.timer);
    state.timer = setInterval(flush, 16);
    return browserName();
}

/** Stops polling and drops the reference. */
export function stop() {
    clearInterval(state.timer);
    state.timer = null;
    state.ref = null;
    state.pad.axes.fill(0);
    state.pad.buttons.fill(0);
}

/** Wires pointer events of the on-screen pad (call after the pad was rendered). */
export function bindPad() {
    document.querySelectorAll('.pad .stick').forEach(el => {
        const ax = parseInt(el.dataset.axisx, 10), ay = parseInt(el.dataset.axisy, 10);
        const knob = el.querySelector('.knob');
        const move = ev => {
            const r = el.getBoundingClientRect();
            const radius = r.width / 2 - knob.offsetWidth / 4;
            let dx = (ev.clientX - (r.left + r.width / 2)) / radius;
            let dy = (ev.clientY - (r.top + r.height / 2)) / radius;
            const len = Math.hypot(dx, dy);
            if (len > 1) { dx /= len; dy /= len; }
            state.pad.axes[ax] = dx;
            state.pad.axes[ay] = dy;
            knob.style.transform = `translate(${dx * radius}px, ${dy * radius}px)`;
            flush();
        };
        const release = () => {
            state.pad.axes[ax] = 0; state.pad.axes[ay] = 0;
            knob.style.transform = '';
            flush();
        };
        el.onpointerdown = ev => { el.setPointerCapture(ev.pointerId); move(ev); };
        el.onpointermove = ev => { if (el.hasPointerCapture(ev.pointerId)) move(ev); };
        el.onpointerup = release;
        el.onpointercancel = release;
        el.onlostpointercapture = release;
    });
    document.querySelectorAll('.pad .pbtn').forEach(el => {
        const i = parseInt(el.dataset.btn, 10);
        const set = v => { state.pad.buttons[i] = v; el.classList.toggle('on', v > 0); flush(); };
        el.onpointerdown = ev => { el.setPointerCapture(ev.pointerId); set(1); };
        el.onpointerup = () => set(0);
        el.onpointercancel = () => set(0);
        el.onlostpointercapture = () => set(0);
    });
}
